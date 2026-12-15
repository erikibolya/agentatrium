using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Localization;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Starts, previews, stops and reaps temporary capacity boosts.
/// </summary>
/// <remarks>
/// The permanent roster is never mutated: every boost creates separate <see cref="AgentInstance"/>
/// rows carrying <see cref="AgentInstance.TemporaryBoostId"/>, and every permanent-roster read
/// (hiring projection, metric baseline, desk allocation) excludes them. A boost is additive; the
/// planner subtracts the reviewer lane and the physical worker's reported OpenCode capacity before
/// it grants anything, and a TaskSet boost has an immutable task snapshot that the queue enforces.
/// </remarks>
public sealed class TemporaryBoostService(
    IDbContextFactory<AtriumDbContext> factory,
    SupervisorSignal signal,
    SupervisorEvents events,
    TimeProvider time,
    IProjectAccess? access = null,
    ITaskQueue? queue = null)
{
    /// <summary>Hard ceiling for one boost request.</summary>
    public const int MaxAgents = 8;

    /// <summary>Hard ceiling for active temporary agents in one project.</summary>
    public const int MaxActiveAgentsPerProject = 8;

    /// <summary>Configured duration choices. The API also accepts any minute value in the range.</summary>
    public static readonly IReadOnlyList<int> DurationChoices = [15, 30, 60, 120];

    public const int MinMinutes = 1;
    public const int MaxMinutes = 240;

    /// <summary>
    /// Conservative capacity used when no worker has reported its run + review + live lane width.
    /// It is deliberately small: over-opening sessions is the failure this cap prevents.
    /// </summary>
    public const int DefaultWorkerLaneCapacity = 8;

    /// <summary>One lane is always reserved so a boost can never starve the reviewer/QA session.</summary>
    public const int ReviewerReservedLanes = 1;

    /// <summary>
    /// Transaction-scoped advisory lock shared by every writer that reads worker capacity and then
    /// creates or removes externalists: a duration/task-set start, the auto scheduler, a human stop
    /// and the reaper. It serialises "read capacity then create/remove externalists" so two wakes or
    /// a start and a pass cannot both spend the same free lane, and a stop cannot race a creation.
    /// </summary>
    private const string AutoLockSql =
        "SELECT pg_advisory_xact_lock(hashtextextended('temporary-boost-auto', 0))";

    private static readonly JsonSerializerOptions EventJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Presents the current capacity constraints without creating anything.</summary>
    public async Task<TemporaryBoostPreviewResult> PreviewAsync(
        Guid projectId,
        TemporaryBoostStartRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!await access.AllowsAsync(projectId, ProjectCapability.HireAgent, cancellationToken))
        {
            return TemporaryBoostPreviewResult.Failed(UiText.Messages.AdminOnly);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await BuildPreviewAsync(db, projectId, request, time.GetUtcNow(), cancellationToken);
    }

    /// <summary>
    /// Compatibility overload for callers that do not resolve an account. The legacy constant is
    /// honest about an unattributed human action; the HTTP and board paths always pass the
    /// authenticated account through the overload below.
    /// </summary>
    public Task<TemporaryBoostStartResult> StartAsync(
        Guid projectId,
        TemporaryBoostStartRequest request,
        CancellationToken cancellationToken = default) =>
        StartAsync(projectId, request, TemporaryBoostActors.Human, cancellationToken);

    /// <summary>
    /// Starts a duration, task-set or auto boost after applying the visible capacity plan.
    /// </summary>
    /// <remarks>
    /// <paramref name="actor"/> comes from the trusted calling code, never from the request payload:
    /// the HTTP surface resolves the authenticated account id and internal callers pass their own
    /// system label. A request body therefore cannot attribute a boost to another account.
    /// </remarks>
    public async Task<TemporaryBoostStartResult> StartAsync(
        Guid projectId,
        TemporaryBoostStartRequest request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        actor = NormalizeActor(actor);

        if (!await access.AllowsAsync(projectId, ProjectCapability.HireAgent, cancellationToken))
        {
            return new TemporaryBoostStartResult(
                null,
                TemporaryBoostPreviewResult.Failed(UiText.Messages.AdminOnly),
                UiText.Messages.AdminOnly);
        }

        // A previous duration boost may have passed its boundary while the page was open. Settle it
        // first so the new plan counts only live temporary agents.
        await EvaluateProjectAsync(projectId, actor, cancellationToken);

        // The remaining worker lanes are a shared resource across projects. Serialize the whole
        // preview-and-create decision on the same transaction-scoped advisory lock the auto
        // scheduler, the stop path and the reaper take, otherwise a concurrent start and an auto
        // pass can both see the same free lane and together open more temporary sessions than the
        // worker can serve. The lock is released by commit or rollback.
        await using var strategyDb = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyDb.Database.CreateExecutionStrategy();
        var outcome = await strategy.ExecuteAsync(async () =>
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            await db.Database.ExecuteSqlRawAsync(AutoLockSql, cancellationToken);

            var now = time.GetUtcNow();
            var preview = await BuildPreviewAsync(db, projectId, request, now, cancellationToken);
            if (!preview.CanStart)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new StartTransaction(null, preview, preview.Error, now);
            }

            var project = await db.Projects
                .SingleAsync(row => row.Id == projectId && row.ArchivedAt == null, cancellationToken);

            var boost = new TemporaryBoost
            {
                ProjectId = projectId,
                TeamId = preview.TeamId,
                Mode = request.Mode,
                Status = TemporaryBoostStatus.Active,
                RequestedAgents = preview.RequestedAgents,
                // Auto mode stores no role/count. It starts empty and the reconcile after commit
                // (and every supervisor wake) fills only the roles that actually have waiting work.
                GrantedAgents = request.Mode == TemporaryBoostMode.Auto ? 0 : preview.GrantedAgents,
                Ceiling = request.Mode == TemporaryBoostMode.Auto ? preview.Ceiling : null,
                Roles = request.Mode == TemporaryBoostMode.Auto
                    ? []
                    : preview.RoleMix
                        .Select(role => new TemporaryBoostRoleAllocation(role.RoleId, role.Role, role.Agents))
                        .ToList(),
                TaskSetTaskIds = request.Mode == TemporaryBoostMode.TaskSet
                    ? preview.TaskIds.ToList()
                    : [],
                Warning = preview.Warning,
                CreatedBy = actor,
                CreatedAt = now,
                StatusChangedAt = now,
                ExpiresAt = request.Mode is TemporaryBoostMode.Duration or TemporaryBoostMode.Auto
                    ? now.AddMinutes(request.DurationMinutes)
                    : null
            };

            db.TemporaryBoosts.Add(boost);
            AddEvent(db, boost, TemporaryBoostEventTypes.Created, boost.CreatedBy, now,
                $"Requested {preview.RequestedAgents} externalist(s) in {request.Mode} mode.");
            if (preview.Warning is not null)
            {
                AddEvent(db, boost, TemporaryBoostEventTypes.Capped, boost.CreatedBy, now, preview.Warning);
            }

            if (request.Mode != TemporaryBoostMode.Auto)
            {
                var nextDesk = await NextDeskAsync(db, projectId, now, cancellationToken);
                AddTemporaryAgents(
                    db,
                    projectId,
                    boost,
                    preview.RoleMix
                        .Select(role => new TemporaryBoostRoleAllocation(role.RoleId, role.Role, role.Agents))
                        .ToArray(),
                    project.DefaultWorkerId,
                    ref nextDesk,
                    now);
            }

            AddEvent(db, boost, TemporaryBoostEventTypes.Started, boost.CreatedBy, now,
                request.Mode == TemporaryBoostMode.Auto
                    ? $"Auto boost started with a ceiling of {boost.Ceiling} externalist(s); the scheduler staffs only roles with waiting work."
                    : $"{preview.GrantedAgents} temporary externalist(s) started" +
                      (boost.ExpiresAt is { } expires ? $" until {expires:O}." : " for the task-set snapshot."));

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new StartTransaction(boost, preview, null, now);
        });

        if (outcome.Boost is null)
        {
            return new TemporaryBoostStartResult(null, outcome.Preview, outcome.Error);
        }

        signal.Signal();
        events.NotifyChanged();

        var view = ToView(outcome.Boost, outcome.Now, outcome.Preview.RemainingTaskSetTasks);
        if (outcome.Boost.Mode == TemporaryBoostMode.Auto)
        {
            // An auto boost stores no role/count: the scheduler fills it from the current claimable
            // demand. Run the same reconcile the supervisor wake runs, so the first response already
            // shows exactly the externalists the visible plan promised.
            try
            {
                await ReconcileAutoAsync(projectId, TemporaryBoostActors.Supervisor, cancellationToken);
                var refreshed = await GetBoostsAsync(projectId, cancellationToken);
                view = refreshed.FirstOrDefault(boost => boost.Id == outcome.Boost.Id) ?? view;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // The boost row is committed and durable. A reconcile failure must not turn a
                // successful start into an error; the reaper/supervisor retry the same durable row.
                view = view with
                {
                    Warning = "The auto boost started, but the first capacity pass failed; it retries on the next supervisor wake."
                };
            }
        }

        return new TemporaryBoostStartResult(view, outcome.Preview, null);
    }

    /// <summary>Compatibility overload for the old single-role duration form.</summary>
    public Task<TemporaryBoostStartResult> StartAsync(
        Guid projectId,
        Guid roleId,
        int count,
        int durationMinutes,
        CancellationToken cancellationToken = default) =>
        StartAsync(
            projectId,
            new TemporaryBoostStartRequest(
                TemporaryBoostMode.Duration,
                [new TemporaryBoostRoleRequest(roleId, count)],
                durationMinutes),
            cancellationToken);

    /// <summary>
    /// Stops one boost or every active boost in the project. The status is written before cleanup,
    /// so a concurrent claim sees the boundary immediately; in-flight runs keep their session.
    /// </summary>
    public async Task<TemporaryBoostActionResults> StopAsync(
        Guid projectId,
        Guid? boostId = null,
        string actor = TemporaryBoostActors.Human,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.HireAgent, cancellationToken))
        {
            return new TemporaryBoostActionResults([], UiText.Messages.AdminOnly);
        }

        await using var strategyDb = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyDb.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            // The same lock the auto scheduler and the reaper take: a stop cannot overlap a pass
            // that just read "Active" and is about to create another externalist for this boost.
            await db.Database.ExecuteSqlRawAsync(AutoLockSql, cancellationToken);

            var now = time.GetUtcNow();
            var query = db.TemporaryBoosts
                .Where(boost => boost.ProjectId == projectId
                    && boost.Status == TemporaryBoostStatus.Active);
            if (boostId is { } id)
            {
                query = query.Where(boost => boost.Id == id);
            }

            var boosts = await query.ToListAsync(cancellationToken);
            var views = new List<TemporaryBoostView>(boosts.Count);
            var desks = new HighDeskCursor();
            foreach (var boost in boosts)
            {
                await EndBoostAsync(db, boost, TemporaryBoostStatus.Stopped, now, actor, cancellationToken, desks);
                views.Add(ToView(boost, now, remainingTaskSet: 0));
            }

            if (boosts.Count == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new TemporaryBoostActionResults(views, null);
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            signal.Signal();
            events.NotifyChanged();
            return new TemporaryBoostActionResults(views, null);
        });
    }

    /// <summary>Compatibility overload used by older callers; stops every active boost in a project.</summary>
    public async Task<TemporaryBoostResult> StopAllAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        var result = await StopAsync(projectId, null, TemporaryBoostActors.Human, cancellationToken);
        var count = result.Boosts.Sum(boost => boost.GrantedAgents);
        return result.Boosts.Count == 0
            ? new TemporaryBoostResult(null, 0, null, null)
            : new TemporaryBoostResult(
                null,
                count,
                string.Join(", ", result.Boosts.SelectMany(boost => boost.Roles).Select(role => role.Role).Distinct()),
                result.Boosts.Max(boost => boost.ExpiresAt),
                result.Boosts.FirstOrDefault()?.Id,
                result.Boosts.FirstOrDefault()?.Warning);
    }

    /// <summary>Reads the aggregate active capacity for the board's compact status.</summary>
    public async Task<TemporaryBoostActiveStatus?> GetActiveAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        var views = await GetBoostsAsync(projectId, cancellationToken);
        var active = views.Where(boost => boost.IsActive).ToArray();
        if (active.Length == 0)
        {
            return null;
        }

        var until = active
            .Where(boost => boost.ExpiresAt is not null)
            .Select(boost => boost.ExpiresAt!.Value)
            .DefaultIfEmpty(time.GetUtcNow())
            .Max();
        var roles = active
            .SelectMany(boost => boost.Roles)
            .GroupBy(role => role.Role, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new TemporaryBoostRole(group.Key, group.Sum(role => role.Agents)))
            .ToArray();

        // The active card shows the same physical constraint the planner uses: work lanes after the
        // reviewer reserve, minus this project's permanent roster and its active externalists.
        // Reading it here keeps the dialog honest without inventing a second capacity system.
        var now = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken);
        var capacity = new TemporaryBoostCapacityView(0, 0, 0);
        if (project is not null)
        {
            var worker = await ReadWorkerCapacityAsync(db, project, now, cancellationToken);
            var used = await db.Agents.CountAsync(
                agent => agent.ProjectId == projectId
                    && (agent.TemporaryUntil == null || agent.TemporaryUntil > now)
                    && (agent.TemporaryBoostId == null
                        || agent.TemporaryBoost!.Status == TemporaryBoostStatus.Active),
                cancellationToken);
            var workLanes = Math.Max(0, worker.LaneCapacity - ReviewerReservedLanes);
            capacity = new TemporaryBoostCapacityView(
                worker.LaneCapacity,
                used,
                Math.Max(0, workLanes - used));
        }

        return new TemporaryBoostActiveStatus(
            active.Sum(boost => boost.GrantedAgents),
            until,
            roles,
            active[0].Id,
            active[0].Mode,
            active[0].Warning,
            active,
            capacity.WorkerLaneCapacity,
            capacity.Used,
            capacity.Remaining);
    }

    /// <summary>Reads every boost for a project, newest first, for the dialog and API.</summary>
    public async Task<IReadOnlyList<TemporaryBoostView>> GetBoostsAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        var boosts = await db.TemporaryBoosts
            .AsNoTracking()
            .Where(boost => boost.ProjectId == projectId)
            .OrderByDescending(boost => boost.CreatedAt)
            .ThenByDescending(boost => boost.Id)
            .Take(20)
            .ToListAsync(cancellationToken);

        var taskIds = boosts.SelectMany(boost => boost.TaskSetTaskIds).Distinct().ToArray();
        var terminal = taskIds.Length == 0
            ? new HashSet<Guid>()
            : (await db.TaskItems
                .AsNoTracking()
                .Where(task => taskIds.Contains(task.Id)
                    && (task.Status == WorkItemStatus.Done
                        || task.Status == WorkItemStatus.Blocked
                        || task.Status == WorkItemStatus.Cancelled))
                .Select(task => task.Id)
                .ToListAsync(cancellationToken))
                .ToHashSet();

        return boosts
            .Select(boost => ToView(
                boost,
                now,
                boost.Mode == TemporaryBoostMode.TaskSet
                    ? Math.Max(0, boost.TaskSetTaskIds.Count - boost.TaskSetTaskIds.Count(terminal.Contains))
                    : null))
            .ToArray();
    }

    /// <summary>
    /// Reaps every active boost in one project: a duration past its boundary expires, a task-set
    /// whose whole snapshot is terminal completes. Cleanup stops new claims and frees desks.
    /// </summary>
    public Task<IReadOnlyList<TemporaryBoostView>> EvaluateProjectAsync(
        Guid projectId,
        string actor,
        CancellationToken cancellationToken = default) =>
        EvaluateAsync(projectId, actor, cancellationToken);

    /// <summary>
    /// Reaps every active boost in every project. Startup and the periodic reaper call this, so a
    /// boost survives a restart and is completed by its persisted boundary/snapshot, not memory.
    /// </summary>
    public Task<IReadOnlyList<TemporaryBoostView>> EvaluateAllAsync(
        string actor,
        CancellationToken cancellationToken = default) =>
        EvaluateAsync(projectId: null, actor, cancellationToken);

    private async Task<IReadOnlyList<TemporaryBoostView>> EvaluateAsync(
        Guid? projectId,
        string actor,
        CancellationToken cancellationToken)
    {
        // The reaper and the auto scheduler both decide whether a boost still exists. Take the same
        // lock so an expiry/completion cannot delete an externalist while a reconcile is adding one
        // to a boost it read as Active a moment earlier.
        await using var strategyDb = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyDb.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.Database.ExecuteSqlRawAsync(AutoLockSql, cancellationToken);

            var now = time.GetUtcNow();
            var query = db.TemporaryBoosts
                .Where(boost => boost.Status == TemporaryBoostStatus.Active);
            if (projectId is { } id)
            {
                query = query.Where(boost => boost.ProjectId == id);
            }

            var boosts = await query.ToListAsync(cancellationToken);
            if (boosts.Count == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                return [];
            }

            var taskIds = boosts.SelectMany(boost => boost.TaskSetTaskIds).Distinct().ToArray();
            var terminal = taskIds.Length == 0
                ? new HashSet<Guid>()
                : (await db.TaskItems
                    .AsNoTracking()
                    .Where(task => taskIds.Contains(task.Id)
                        && (task.Status == WorkItemStatus.Done
                            || task.Status == WorkItemStatus.Blocked
                            || task.Status == WorkItemStatus.Cancelled))
                    .Select(task => task.Id)
                    .ToListAsync(cancellationToken))
                    .ToHashSet();

            // Auto boosts complete when no claimable work is left for the project and none of their
            // externalists still has a run in flight. The demand read is the claim predicate, so a
            // dependency-blocked Ready row does not keep an idle auto boost alive, and an unstaffed
            // role still counts as work the scheduler could staff on the next pass.
            var autoBoosts = boosts
                .Where(boost => boost.Mode == TemporaryBoostMode.Auto && boost.IsActive(now))
                .ToArray();
            var autoDemand = new Dictionary<Guid, int>();
            if (queue is not null)
            {
                foreach (var autoProjectId in autoBoosts.Select(boost => boost.ProjectId).Distinct())
                {
                    var demand = await queue.GetClaimableReadyByRoleAsync(autoProjectId, cancellationToken);
                    autoDemand[autoProjectId] = demand.Sum(role => role.ReadyCount);
                }
            }

            var autoBoostIds = autoBoosts.Select(boost => boost.Id).ToArray();
            var autoAgentIds = autoBoostIds.Length == 0
                ? []
                : await db.Agents
                    .AsNoTracking()
                    .Where(agent => agent.TemporaryBoostId != null
                        && autoBoostIds.Contains(agent.TemporaryBoostId.Value))
                    .Select(agent => agent.Id)
                    .ToListAsync(cancellationToken);
            var autoBusyAgentIds = autoAgentIds.Count == 0
                ? new HashSet<Guid>()
                : (await db.Runs
                    .AsNoTracking()
                    .Where(run => autoAgentIds.Contains(run.AgentInstanceId)
                        && (run.Status == RunStatus.Starting
                            || run.Status == RunStatus.Running
                            || run.Status == RunStatus.WaitingForApproval))
                    .Select(run => run.AgentInstanceId)
                    .Distinct()
                    .ToListAsync(cancellationToken))
                    .ToHashSet();
            if (autoAgentIds.Count > 0)
            {
                // A claim can exist a moment before its run row. That externalist is already working
                // for the boost, so "no work remains" must not complete the boost out from under it.
                var claimedAgentIds = await db.TaskItems
                    .AsNoTracking()
                    .Where(task => task.ClaimedAgentId != null
                        && autoAgentIds.Contains(task.ClaimedAgentId!.Value)
                        && task.Status == WorkItemStatus.Running)
                    .Select(task => task.ClaimedAgentId!.Value)
                    .ToListAsync(cancellationToken);
                autoBusyAgentIds.UnionWith(claimedAgentIds);
            }

            var autoAgentCountByBoost = autoAgentIds.Count == 0
                ? new Dictionary<Guid, int>()
                : (await db.Agents
                    .AsNoTracking()
                    .Where(agent => agent.TemporaryBoostId != null
                        && autoBoostIds.Contains(agent.TemporaryBoostId.Value))
                    .Select(agent => new { agent.TemporaryBoostId, agent.Id })
                    .ToListAsync(cancellationToken))
                    .GroupBy(row => row.TemporaryBoostId!.Value)
                    .ToDictionary(
                        group => group.Key,
                        group => group.Count(row => autoBusyAgentIds.Contains(row.Id)));

            var views = new List<TemporaryBoostView>(boosts.Count);
            var changed = false;
            var desks = new HighDeskCursor();
            foreach (var boost in boosts)
            {
                boost.LastEvaluatedAt = now;
                var reason = boost.Mode switch
                {
                    TemporaryBoostMode.Duration when boost.ExpiresAt is { } expires && expires <= now =>
                        TemporaryBoostStatus.Expired,
                    TemporaryBoostMode.Auto when boost.ExpiresAt is { } autoExpires && autoExpires <= now =>
                        TemporaryBoostStatus.Expired,
                    TemporaryBoostMode.TaskSet when boost.TaskSetTaskIds.Count == 0 =>
                        TemporaryBoostStatus.Completed,
                    TemporaryBoostMode.TaskSet when boost.TaskSetTaskIds.All(terminal.Contains) =>
                        TemporaryBoostStatus.Completed,
                    TemporaryBoostMode.Auto when queue is not null
                        && autoDemand.GetValueOrDefault(boost.ProjectId) == 0
                        && autoAgentCountByBoost.GetValueOrDefault(boost.Id) == 0 =>
                        TemporaryBoostStatus.Completed,
                    _ => (TemporaryBoostStatus?)null
                };

                int? remaining = boost.Mode == TemporaryBoostMode.TaskSet
                    ? Math.Max(0, boost.TaskSetTaskIds.Count - boost.TaskSetTaskIds.Count(terminal.Contains))
                    : null;

                if (reason is { } endStatus)
                {
                    await EndBoostAsync(db, boost, endStatus, now, actor, cancellationToken, desks);
                    changed = true;
                }

                views.Add(ToView(boost, now, remaining));
            }

            if (changed)
            {
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                signal.Signal();
                events.NotifyChanged();
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken);
            }

            return views;
        });
    }

    private async Task EndBoostAsync(
        AtriumDbContext db,
        TemporaryBoost boost,
        TemporaryBoostStatus status,
        DateTimeOffset now,
        string actor,
        CancellationToken cancellationToken,
        HighDeskCursor? desks = null)
    {
        desks ??= new HighDeskCursor();
        boost.Status = status;
        boost.StatusChangedAt = now;
        boost.LastEvaluatedAt = now;
        switch (status)
        {
            case TemporaryBoostStatus.Expired:
                boost.CompletedAt = now;
                AddEvent(db, boost, TemporaryBoostEventTypes.Expired, actor, now,
                    $"Boost boundary {boost.ExpiresAt:O} passed; new claims and auto capacity stop.");
                break;
            case TemporaryBoostStatus.Completed:
                boost.CompletedAt = now;
                AddEvent(db, boost, TemporaryBoostEventTypes.Completed, actor, now,
                    boost.Mode == TemporaryBoostMode.Auto
                        ? "No claimable work remains for the project; the auto boost stopped creating externalists."
                        : "The task-set snapshot is terminal.");
                break;
            case TemporaryBoostStatus.Stopped:
                boost.StoppedAt = now;
                AddEvent(db, boost, TemporaryBoostEventTypes.Stopped, actor, now,
                    "Stopped by a human; new claims stop and in-flight runs may finish.");
                break;
        }

        var agents = await db.Agents
            .Where(agent => agent.TemporaryBoostId == boost.Id)
            .ToListAsync(cancellationToken);
        if (agents.Count == 0)
        {
            return;
        }

        var agentIds = agents.Select(agent => agent.Id).ToArray();
        var runAgentIds = (await db.Runs
            .AsNoTracking()
            .Where(run => agentIds.Contains(run.AgentInstanceId))
            .Select(run => run.AgentInstanceId)
            .Distinct()
            .ToListAsync(cancellationToken))
            .ToHashSet();

        // A claim can be granted a moment before its Run row exists. Deleting that agent would
        // break the in-flight pipeline, so a live claimed task keeps the row too.
        var claimedAgentIds = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ClaimedAgentId != null
                && agentIds.Contains(task.ClaimedAgentId!.Value)
                && task.Status == WorkItemStatus.Running)
            .Select(task => task.ClaimedAgentId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken);
        runAgentIds.UnionWith(claimedAgentIds);

        // Run history needs the row, but the normal desk range must stay free for permanent hires.
        // Park retained externalists above a reserved offset; the next free desk scan ignores them.
        // The cursor carries assignments made earlier in the same pass: SaveChanges has not run
        // yet, so the database still reports the pre-pass maximum and two boosts would otherwise
        // both pick 100000 and trip the unique (ProjectId, DeskIndex) index.
        var deleted = 0;
        var deactivated = 0;
        foreach (var agent in agents)
        {
            if (!runAgentIds.Contains(agent.Id))
            {
                // No run history: remove the row entirely, so the desk and the name are released.
                db.Agents.Remove(agent);
                deleted++;
                continue;
            }

            // Run history needs its agent row. Deactivate it and move it out of the normal desk
            // range, which releases the desk for a permanent hire without deleting evidence.
            agent.TemporaryUntil = now;
            agent.State = AgentState.Idle;
            agent.CurrentTask = null;
            agent.StateChangedAt = now;
            agent.DeskIndex = await desks.TakeAsync(db, boost.ProjectId, cancellationToken);
            deactivated++;
        }

        AddEvent(db, boost, TemporaryBoostEventTypes.Cleaned, actor, now,
            $"{deleted} temporary agent row(s) removed, {deactivated} retained for run history and moved off the active desks.");
    }

    /// <summary>
    /// Runs one durable auto-capacity pass over every project, or over one project. It is called on
    /// every supervisor/worker wake and on the reaper's bounded interval. The pass reads the
    /// claimable demand per role, the current agents and their in-flight claims, the effective
    /// worker lanes and the fair share; it then adds an externalist only where a role has waiting
    /// work without an available agent. Existing externalists count as available and are never
    /// duplicated. The transaction-scoped advisory lock makes concurrent supervisor/reaper passes
    /// (and a human stop) serial and idempotent.
    /// </summary>
    public Task<IReadOnlyList<TemporaryBoostView>> ReconcileAutoAsync(
        string actor,
        CancellationToken cancellationToken = default) =>
        ReconcileAutoAsync(projectId: null, actor, cancellationToken);

    /// <inheritdoc cref="ReconcileAutoAsync(string, CancellationToken)"/>
    public async Task<IReadOnlyList<TemporaryBoostView>> ReconcileAutoAsync(
        Guid? projectId,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (queue is null)
        {
            return [];
        }

        await using var strategyDb = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyDb.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.Database.ExecuteSqlRawAsync(AutoLockSql, cancellationToken);

            var now = time.GetUtcNow();
            var query = db.TemporaryBoosts
                .Where(boost => boost.Status == TemporaryBoostStatus.Active
                    && boost.Mode == TemporaryBoostMode.Auto);
            if (projectId is { } selectedProjectId)
            {
                query = query.Where(boost => boost.ProjectId == selectedProjectId);
            }

            var boosts = await query
                .OrderBy(boost => boost.CreatedAt)
                .ThenBy(boost => boost.Id)
                .ToListAsync(cancellationToken);
            var views = new List<TemporaryBoostView>(boosts.Count);
            var desks = new Dictionary<Guid, int>();
            var changed = false;

            // One read of the global temporary footprint: a later project in this pass must see the
            // agents an earlier project created, even though those rows are still pending.
            var activeTemporaryGlobalAtStart = boosts.Count == 0
                ? 0
                : await db.Agents.CountAsync(
                    agent => agent.Project.ArchivedAt == null
                        && agent.TemporaryBoostId != null
                        && (agent.TemporaryUntil == null || agent.TemporaryUntil > now)
                        && agent.TemporaryBoost!.Status == TemporaryBoostStatus.Active,
                    cancellationToken);
            var createdGlobalThisPass = 0;

            // Several Auto boosts may be active in one project. They share one worker lane pool and
            // one per-project temporary budget, so the pass must read the project's demand and
            // capacity once and hand the grant out boost by boost. Planning each boost from the same
            // pre-pass snapshot would let two boosts each spend the same free lanes.
            foreach (var projectBoosts in boosts.GroupBy(boost => boost.ProjectId))
            {
                var liveBoosts = projectBoosts.Where(boost => boost.IsActive(now)).ToList();
                if (liveBoosts.Count == 0)
                {
                    // The reaper owns the end state; the scheduler must never add capacity to a
                    // boost whose boundary has passed even before the status row is written.
                    continue;
                }

                var project = await db.Projects
                    .AsNoTracking()
                    .SingleOrDefaultAsync(row => row.Id == projectBoosts.Key && row.ArchivedAt == null,
                        cancellationToken);
                if (project is null)
                {
                    continue;
                }

                var demand = await ReadAutoDemandAsync(db, project.Id, now, cancellationToken);
                if (demand.Count == 0)
                {
                    continue;
                }

                var existing = await db.Agents
                    .AsNoTracking()
                    .Where(agent => agent.ProjectId == project.Id
                        && agent.TemporaryBoostId != null
                        && (agent.TemporaryUntil == null || agent.TemporaryUntil > now)
                        && agent.TemporaryBoost!.Status == TemporaryBoostStatus.Active)
                    .Select(agent => new
                    {
                        BoostId = agent.TemporaryBoostId!.Value,
                        agent.RoleId,
                        Role = agent.Role.Name
                    })
                    .ToListAsync(cancellationToken);
                var existingByBoost = existing
                    .GroupBy(agent => agent.BoostId)
                    .ToDictionary(group => group.Key, group => group.ToList());

                var permanent = await db.Agents.CountAsync(
                    agent => agent.ProjectId == project.Id
                        && agent.TemporaryBoostId == null
                        && agent.TemporaryUntil == null,
                    cancellationToken);
                // The live temporary agents of every active boost in this project, including the
                // ones created earlier in this pass (see the increments below).
                var activeTemporaryInProject = existing.Count;
                var totalPermanent = await db.Agents.CountAsync(
                    agent => agent.Project.ArchivedAt == null
                        && agent.TemporaryBoostId == null
                        && agent.TemporaryUntil == null,
                    cancellationToken);
                var activeTemporaryGlobal = activeTemporaryGlobalAtStart + createdGlobalThisPass;
                var otherReadyProjects = await db.TaskItems
                    .AsNoTracking()
                    .Where(task => task.ProjectId != project.Id
                        && task.Project.ArchivedAt == null
                        && task.Status == WorkItemStatus.Ready
                        && task.AvailableAt <= now)
                    .Select(task => task.ProjectId)
                    .Distinct()
                    .CountAsync(cancellationToken);

                var worker = await ReadWorkerCapacityAsync(db, project, now, cancellationToken);
                var remainingDemand = demand.ToList();
                var remainingDeficit = remainingDemand.Sum(role => role.Agents);

                foreach (var boost in liveBoosts)
                {
                    var boostExisting = existingByBoost.GetValueOrDefault(boost.Id) ?? [];
                    var remainingCeiling = Math.Min(MaxAgents, boost.Ceiling ?? MaxAgents) - boostExisting.Count;
                    if (remainingCeiling <= 0 || remainingDeficit <= 0)
                    {
                        continue;
                    }

                    // Only the demand no earlier boost in this pass already staffed is requested.
                    // The planner then applies the still-unchanged worker, project and fair-share
                    // caps against the live counters that include this pass's creations.
                    var requested = Math.Min(remainingDeficit, remainingCeiling);
                    var plan = TemporaryBoostPlanner.Plan(new TemporaryBoostPlanningInput(
                        requested,
                        remainingCeiling,
                        MaxActiveAgentsPerProject,
                        activeTemporaryInProject,
                        permanent,
                        totalPermanent,
                        activeTemporaryGlobal,
                        worker.LaneCapacity,
                        ReviewerReservedLanes,
                        otherReadyProjects));
                    if (plan.GrantedAgents == 0)
                    {
                        if (boost.Warning != plan.Warning)
                        {
                            boost.Warning = plan.Warning;
                            changed = true;
                        }

                        continue;
                    }

                    var allocations = TemporaryBoostPlanner.DistributeDemand(remainingDemand, plan.GrantedAgents);
                    if (!desks.TryGetValue(project.Id, out var nextDesk))
                    {
                        nextDesk = await NextDeskAsync(db, project.Id, now, cancellationToken);
                        desks[project.Id] = nextDesk;
                    }

                    var created = AddTemporaryAgents(
                        db,
                        project.Id,
                        boost,
                        allocations,
                        project.DefaultWorkerId,
                        ref nextDesk,
                        now);
                    desks[project.Id] = nextDesk;

                    // Pending rows are invisible to the next SQL read but they are real capacity:
                    // count them now so a second boost in this project cannot spend the same lane.
                    activeTemporaryInProject += created;
                    activeTemporaryGlobal += created;
                    createdGlobalThisPass += created;
                    remainingDemand = SubtractAutoDemand(remainingDemand, allocations).ToList();
                    remainingDeficit = remainingDemand.Sum(role => role.Agents);

                    // The role mix is the actual live composition: what the boost already had plus
                    // what this pass added. A later pass recomputes it from persisted rows, so it can
                    // never drift from the agents the office renders.
                    var roleCounts = boostExisting
                        .GroupBy(row => row.RoleId)
                        .ToDictionary(
                            group => group.Key,
                            group => new TemporaryBoostRoleAllocation(
                                group.Key,
                                group.First().Role,
                                group.Count()));
                    foreach (var allocation in allocations)
                    {
                        roleCounts[allocation.RoleId] = roleCounts.TryGetValue(allocation.RoleId, out var current)
                            ? current with { Agents = current.Agents + allocation.Agents }
                            : allocation;
                    }

                    boost.Roles = roleCounts.Values
                        .OrderBy(role => role.RoleName, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(role => role.RoleId)
                        .ToList();
                    boost.GrantedAgents = boost.Roles.Sum(role => role.Agents);
                    var warning = plan.Warning;
                    var warningChanged = boost.Warning != warning;
                    boost.Warning = warning;

                    AddEvent(db, boost, TemporaryBoostEventTypes.Expanded, actor, now,
                        $"Added {created} externalist(s) for the waiting roles: " +
                        string.Join(", ", allocations.Select(role => $"{role.RoleName} × {role.Agents}")) + ".");
                    if (warningChanged && warning is not null)
                    {
                        AddEvent(db, boost, TemporaryBoostEventTypes.Capped, actor, now, warning);
                    }

                    views.Add(ToView(boost, now, remainingTaskSet: null));
                    changed = true;
                }
            }

            if (changed)
            {
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                signal.Signal();
                events.NotifyChanged();
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken);
            }

            return views;
        });
    }

    /// <summary>
    /// The next free desk above the permanent roster and every active externalist. Desk order is a
    /// stable display choice, not a capacity input.
    /// </summary>
    private static async Task<int> NextDeskAsync(
        AtriumDbContext db,
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        (await db.Agents
            .Where(agent => agent.ProjectId == projectId
                && (agent.TemporaryUntil == null || agent.TemporaryUntil > now)
                && (agent.TemporaryBoostId == null
                    || agent.TemporaryBoost!.Status == TemporaryBoostStatus.Active))
            .Select(agent => (int?)agent.DeskIndex)
            .MaxAsync(cancellationToken) ?? -1) + 1;

    /// <summary>
    /// Resolves the one team a boost staffs. An explicit request must name a live team of the
    /// project; an omitted team falls back to the project's default team, then to its oldest active
    /// team. A hand-built project with no team row keeps a null team instead of inventing one.
    /// </summary>
    private static async Task<(Guid? TeamId, string? Error)> ResolveBoostTeamAsync(
        AtriumDbContext db,
        Guid projectId,
        Guid? requestedTeamId,
        CancellationToken cancellationToken)
    {
        if (requestedTeamId is { } explicitTeamId)
        {
            var team = await db.Teams
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    row => row.Id == explicitTeamId && row.ProjectId == projectId,
                    cancellationToken);
            if (team is null)
            {
                return (null, "The selected team does not exist in this project.");
            }

            if (team.ArchivedAt is not null)
            {
                return (null, "The selected team is archived and cannot be boosted.");
            }

            return (team.Id, null);
        }

        var fallback = await db.Teams
            .AsNoTracking()
            .Where(row => row.ProjectId == projectId && row.ArchivedAt == null)
            .OrderByDescending(row => row.IsDefault)
            .ThenBy(row => row.CreatedAt)
            .ThenBy(row => row.Id)
            .Select(row => (Guid?)row.Id)
            .FirstOrDefaultAsync(cancellationToken);
        return (fallback, null);
    }

    /// <summary>
    /// Creates ordinary temporary <see cref="AgentInstance"/> rows for a boost. The caller owns the
    /// transaction and the capacity decision; this helper only names and seats the externalists.
    /// </summary>
    private static int AddTemporaryAgents(
        AtriumDbContext db,
        Guid projectId,
        TemporaryBoost boost,
        IReadOnlyList<TemporaryBoostRoleAllocation> allocations,
        Guid? workerId,
        ref int nextDesk,
        DateTimeOffset now)
    {
        var avatars = AgentAvatars.All;
        var created = 0;
        foreach (var rolePlan in allocations)
        {
            for (var index = 0; index < rolePlan.Agents; index++)
            {
                var desk = nextDesk++;
                db.Agents.Add(new AgentInstance
                {
                    ProjectId = projectId,
                    TeamId = boost.TeamId,
                    RoleId = rolePlan.RoleId,
                    DisplayName = $"Externist {desk + 1}",
                    Initials = $"EX{desk + 1}",
                    Color = "#fbbf24",
                    Avatar = avatars[(desk + index) % avatars.Count].Id,
                    DeskIndex = desk,
                    State = AgentState.Idle,
                    StateChangedAt = now,
                    CostToday = 0m,
                    WorkerId = workerId,
                    TemporaryUntil = boost.ExpiresAt,
                    TemporaryBoostId = boost.Id
                });
                created++;
            }
        }

        return created;
    }

    /// <summary>
    /// Removes the externalists an earlier auto boost already staffed from the project's remaining
    /// per-role deficit, so a later boost in the same pass never asks for the same waiting task twice.
    /// </summary>
    private static IReadOnlyList<TemporaryBoostRoleAllocation> SubtractAutoDemand(
        IReadOnlyList<TemporaryBoostRoleAllocation> demand,
        IReadOnlyList<TemporaryBoostRoleAllocation> created)
    {
        var createdByRole = created
            .GroupBy(role => role.RoleId)
            .ToDictionary(group => group.Key, group => group.Sum(role => role.Agents));
        return demand
            .Select(role => role with
            {
                Agents = Math.Max(0, role.Agents - createdByRole.GetValueOrDefault(role.RoleId))
            })
            .Where(role => role.Agents > 0)
            .ToArray();
    }

    private async Task<TemporaryBoostPreviewResult> BuildPreviewAsync(
        AtriumDbContext db,
        Guid projectId,
        TemporaryBoostStartRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (request.Mode is not (TemporaryBoostMode.Duration
            or TemporaryBoostMode.TaskSet
            or TemporaryBoostMode.Auto))
        {
            return TemporaryBoostPreviewResult.Failed("Choose duration, task-set or auto mode.");
        }

        var project = await db.Projects
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == projectId && row.ArchivedAt == null, cancellationToken);
        if (project is null)
        {
            return TemporaryBoostPreviewResult.Failed("The project is missing or archived.");
        }

        // The boost belongs to one team. An explicit request is validated; otherwise the project's
        // default team (or its oldest active team) is chosen, exactly as the team picker defaults.
        var teamResolution = await ResolveBoostTeamAsync(db, project.Id, request.TeamId, cancellationToken);
        if (teamResolution.Error is not null)
        {
            return TemporaryBoostPreviewResult.Failed(teamResolution.Error);
        }

        var boostTeamId = teamResolution.TeamId;

        if (request.Mode != TemporaryBoostMode.Auto && request.Roles.Count == 0)
        {
            return TemporaryBoostPreviewResult.Failed("Choose at least one role.");
        }

        if (request.Mode is TemporaryBoostMode.Duration or TemporaryBoostMode.Auto
            && request.DurationMinutes is < MinMinutes or > MaxMinutes)
        {
            return TemporaryBoostPreviewResult.Failed(
                $"A timed boost lasts between {MinMinutes} and {MaxMinutes} minutes; the board offers 15, 30, 60 and 120.");
        }

        var requestedRoles = new List<TemporaryBoostRoleAllocation>();
        var perBoostLimit = MaxAgents;
        int requested;
        if (request.Mode == TemporaryBoostMode.Auto)
        {
            if (request.Ceiling is not { } ceiling || ceiling is < 1 or > MaxAgents)
            {
                return TemporaryBoostPreviewResult.Failed(
                    $"An auto boost needs a ceiling between 1 and {MaxAgents} externalist(s).");
            }

            if (queue is null)
            {
                return TemporaryBoostPreviewResult.Failed(
                    "The task queue is unavailable, so an auto boost cannot read waiting work.");
            }

            requestedRoles.AddRange(await ReadAutoDemandAsync(db, projectId, now, cancellationToken));
            requested = requestedRoles.Sum(role => role.Agents);
            perBoostLimit = ceiling;
        }
        else
        {
            foreach (var requestedRole in request.Roles)
            {
                if (requestedRole.Count is < 1 or > MaxAgents)
                {
                    return TemporaryBoostPreviewResult.Failed(
                        $"A role can add 1 to {MaxAgents} externalists.");
                }

                var role = await db.Roles
                    .AsNoTracking()
                    .SingleOrDefaultAsync(row => row.Id == requestedRole.RoleId, cancellationToken);
                if (role is null)
                {
                    return TemporaryBoostPreviewResult.Failed("The selected role does not exist.");
                }

                if (boostTeamId is { } roleTeamScope
                    && role.TeamId is { } roleTeam
                    && roleTeam != roleTeamScope)
                {
                    return TemporaryBoostPreviewResult.Failed(
                        "The selected role belongs to another team and cannot staff this boost.");
                }

                requestedRoles.Add(new TemporaryBoostRoleAllocation(role.Id, role.Name, requestedRole.Count));
            }

            requested = requestedRoles.Sum(role => role.Agents);
            if (requested == 0)
            {
                return TemporaryBoostPreviewResult.Failed("A boost needs at least one externalist.");
            }
        }

        IReadOnlyList<Guid> taskIds = [];
        if (request.Mode == TemporaryBoostMode.TaskSet)
        {
            var snapshot = await ResolveTaskSetAsync(db, projectId, request, now, cancellationToken);
            if (snapshot.Error is not null)
            {
                return TemporaryBoostPreviewResult.Failed(snapshot.Error);
            }

            taskIds = snapshot.TaskIds;
        }

        var permanent = await db.Agents.CountAsync(
            agent => agent.ProjectId == projectId
                && agent.TemporaryBoostId == null
                && agent.TemporaryUntil == null
                && (boostTeamId == null || agent.TeamId == boostTeamId),
            cancellationToken);
        var activeTemporaryInProject = await db.Agents.CountAsync(
            agent => agent.ProjectId == projectId
                && agent.TemporaryBoostId != null
                && (agent.TemporaryUntil == null || agent.TemporaryUntil > now)
                && agent.TemporaryBoost!.Status == TemporaryBoostStatus.Active
                && (boostTeamId == null || agent.TeamId == boostTeamId),
            cancellationToken);
        var totalPermanent = await db.Agents.CountAsync(
            agent => agent.Project.ArchivedAt == null
                && agent.TemporaryBoostId == null
                && agent.TemporaryUntil == null,
            cancellationToken);
        var activeTemporaryGlobal = await db.Agents.CountAsync(
            agent => agent.Project.ArchivedAt == null
                && agent.TemporaryBoostId != null
                && (agent.TemporaryUntil == null || agent.TemporaryUntil > now)
                && agent.TemporaryBoost!.Status == TemporaryBoostStatus.Active,
            cancellationToken);
        var otherReadyProjects = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId != projectId
                && task.Project.ArchivedAt == null
                && task.Status == WorkItemStatus.Ready
                && task.AvailableAt <= now)
            .Select(task => task.ProjectId)
            .Distinct()
            .CountAsync(cancellationToken);

        var worker = await ReadWorkerCapacityAsync(db, project, now, cancellationToken);
        var plan = TemporaryBoostPlanner.Plan(new TemporaryBoostPlanningInput(
            requested,
            perBoostLimit,
            MaxActiveAgentsPerProject,
            activeTemporaryInProject,
            permanent,
            totalPermanent,
            activeTemporaryGlobal,
            worker.LaneCapacity,
            ReviewerReservedLanes,
            otherReadyProjects));

        var grantedRoles = request.Mode == TemporaryBoostMode.Auto
            ? TemporaryBoostPlanner.DistributeDemand(requestedRoles, plan.GrantedAgents)
            : TemporaryBoostPlanner.DistributeRoles(requestedRoles, plan.GrantedAgents);
        var estimate = await EstimateAsync(db, projectId, request, taskIds, plan, now, cancellationToken);

        DateTimeOffset? expiresAt = request.Mode is TemporaryBoostMode.Duration or TemporaryBoostMode.Auto
            ? now.AddMinutes(request.DurationMinutes)
            : null;

        // An auto boost may start with no waiting work or with work it cannot staff right now: it
        // holds zero externalists and the next supervisor/reaper pass either staffs a waiting role
        // once a lane frees or completes it because no work is left. An explicit mode must grant at
        // least one externalist to be meaningful.
        var error = plan.GrantedAgents == 0 && request.Mode != TemporaryBoostMode.Auto
            ? plan.Warning ?? "No worker capacity is available for a temporary boost."
            : null;

        return new TemporaryBoostPreviewResult(
            Error: error,
            Mode: request.Mode,
            RequestedAgents: requested,
            GrantedAgents: plan.GrantedAgents,
            ExtraSlots: plan.ExtraSlots,
            RoleMix: grantedRoles
                .Select(role => new TemporaryBoostRole(role.RoleName, role.Agents, role.RoleId))
                .ToArray(),
            WorkerLaneCapacity: worker.LaneCapacity,
            WorkerSource: worker.Source,
            ReviewerReservedLanes: plan.ReviewerReservedLanes,
            WorkerAvailableSlots: plan.WorkerAvailableSlots,
            FairShareLimit: plan.FairShareLimit,
            OtherReadyProjects: plan.OtherReadyProjects,
            PermanentAgents: permanent,
            ActiveTemporaryAgents: activeTemporaryInProject,
            TaskIds: taskIds,
            TaskSetSize: taskIds.Count,
            RemainingTaskSetTasks: taskIds.Count,
            ExpiresAt: expiresAt,
            EstimatedMinutes: estimate.Minutes,
            EstimatedCostUsd: estimate.CostUsd,
            Warning: plan.Warning,
            Ceiling: request.Mode == TemporaryBoostMode.Auto ? request.Ceiling : null,
            WaitingTasks: requested,
            TeamId: boostTeamId);
    }

    /// <summary>
    /// Reads the auto scheduler's per-role demand: claimable Ready work per role minus the agents
    /// that could actually claim that work and are idle right now. An agent already holding a run or
    /// a claimed task is not available, so a second waiting task still needs another externalist.
    /// A task-set externalist may claim only a task in its own immutable snapshot, so it is counted
    /// as available only while that snapshot still holds claimable work of the same role; it must
    /// never mask demand for a Ready task outside the snapshot. The result is ordered by the
    /// highest-priority waiting task so a tightly capped boost staffs the urgent role first.
    /// </summary>
    private async Task<IReadOnlyList<TemporaryBoostRoleAllocation>> ReadAutoDemandAsync(
        AtriumDbContext db,
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (queue is null)
        {
            return [];
        }

        var demand = await queue.GetClaimableReadyByRoleAsync(projectId, cancellationToken);
        if (demand.Count == 0)
        {
            return [];
        }

        var claimableTaskIds = (await queue.GetClaimableReadyTaskIdsAsync(projectId, cancellationToken))
            .ToHashSet();

        var agents = await db.Agents
            .AsNoTracking()
            .Where(agent => agent.ProjectId == projectId
                && (agent.TemporaryUntil == null || agent.TemporaryUntil > now)
                && (agent.TemporaryBoostId == null
                    || agent.TemporaryBoost!.Status == TemporaryBoostStatus.Active))
            .Select(agent => new { agent.Id, agent.RoleId, agent.TemporaryBoostId })
            .ToListAsync(cancellationToken);

        var agentIds = agents.Select(agent => agent.Id).ToArray();
        var busy = new HashSet<Guid>();
        if (agentIds.Length > 0)
        {
            var claimed = await db.TaskItems
                .AsNoTracking()
                .Where(task => task.ClaimedAgentId != null
                    && agentIds.Contains(task.ClaimedAgentId!.Value)
                    && task.Status == WorkItemStatus.Running)
                .Select(task => task.ClaimedAgentId!.Value)
                .ToListAsync(cancellationToken);
            busy.UnionWith(claimed);

            var running = await db.Runs
                .AsNoTracking()
                .Where(run => agentIds.Contains(run.AgentInstanceId)
                    && (run.Status == RunStatus.Starting
                        || run.Status == RunStatus.Running
                        || run.Status == RunStatus.WaitingForApproval))
                .Select(run => run.AgentInstanceId)
                .ToListAsync(cancellationToken);
            busy.UnionWith(running);
        }

        // The live task-set snapshots. A task-set externalist can only claim inside its own
        // snapshot, so those agents are counted separately from the unrestricted duration/auto and
        // permanent agents. A task-set boost past its own boundary can claim nothing and must not
        // be mistaken for an unrestricted agent either.
        var projectBoosts = await db.TemporaryBoosts
            .AsNoTracking()
            .Where(boost => boost.ProjectId == projectId
                && boost.Status == TemporaryBoostStatus.Active)
            .ToListAsync(cancellationToken);
        var snapshots = projectBoosts
            .Where(boost => boost.Mode == TemporaryBoostMode.TaskSet
                && (boost.ExpiresAt == null || boost.ExpiresAt > now))
            .ToDictionary(boost => boost.Id, boost => boost.TaskSetTaskIds);
        var unavailableTaskSetBoosts = projectBoosts
            .Where(boost => boost.Mode == TemporaryBoostMode.TaskSet
                && !snapshots.ContainsKey(boost.Id))
            .Select(boost => boost.Id)
            .ToHashSet();

        var unrestrictedIdleByRole = new Dictionary<Guid, int>();
        var taskSetIdleByBoostRole = new Dictionary<(Guid BoostId, Guid RoleId), int>();
        foreach (var agent in agents)
        {
            if (busy.Contains(agent.Id))
            {
                continue;
            }

            if (agent.TemporaryBoostId is { } boostId)
            {
                if (unavailableTaskSetBoosts.Contains(boostId))
                {
                    continue;
                }

                if (snapshots.ContainsKey(boostId))
                {
                    var key = (boostId, agent.RoleId);
                    taskSetIdleByBoostRole[key] = taskSetIdleByBoostRole.GetValueOrDefault(key) + 1;
                    continue;
                }
            }

            unrestrictedIdleByRole[agent.RoleId] =
                unrestrictedIdleByRole.GetValueOrDefault(agent.RoleId) + 1;
        }

        var snapshotTaskIds = snapshots.Values.SelectMany(ids => ids).Distinct().ToArray();
        var snapshotTaskRoles = snapshotTaskIds.Length == 0
            ? new Dictionary<Guid, Guid?>()
            : await db.TaskItems
                .AsNoTracking()
                .Where(task => snapshotTaskIds.Contains(task.Id))
                .Select(task => new { task.Id, task.RoleId })
                .ToDictionaryAsync(task => task.Id, task => task.RoleId, cancellationToken);

        // The claimable tasks inside each snapshot per role. A snapshot may contain several tasks
        // for one role but only one idle externalist can claim one task at a time, so the capacity
        // is the smaller of the idle agents and the claimable snapshot tasks.
        var taskSetAvailableByRole = new Dictionary<Guid, int>();
        var distinctSnapshotTasksByRole = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var snapshot in snapshots)
        {
            var claimableByRole = snapshot.Value
                .Where(claimableTaskIds.Contains)
                .Select(id => snapshotTaskRoles.TryGetValue(id, out var roleId) ? roleId : null)
                .Where(roleId => roleId.HasValue)
                .Select(roleId => roleId!.Value)
                .GroupBy(roleId => roleId)
                .ToDictionary(group => group.Key, group => group.ToArray());

            foreach (var (roleId, taskIds) in claimableByRole)
            {
                var idle = taskSetIdleByBoostRole.GetValueOrDefault((snapshot.Key, roleId));
                var capacity = Math.Min(idle, taskIds.Length);
                if (capacity > 0)
                {
                    taskSetAvailableByRole[roleId] =
                        taskSetAvailableByRole.GetValueOrDefault(roleId) + capacity;
                }

                if (!distinctSnapshotTasksByRole.TryGetValue(roleId, out var distinct))
                {
                    distinct = [];
                    distinctSnapshotTasksByRole[roleId] = distinct;
                }

                distinct.UnionWith(taskIds);
            }
        }

        var deficits = new List<TemporaryBoostRoleAllocation>();
        foreach (var role in demand)
        {
            // Several boosts can snapshot the same task; cap the summed per-boost capacity by the
            // distinct tasks they can actually consume, so one waiting task is never subtracted
            // twice and no role goes unstaffed while claimable work remains.
            var taskSetAvailable = Math.Min(
                taskSetAvailableByRole.GetValueOrDefault(role.RoleId),
                distinctSnapshotTasksByRole.TryGetValue(role.RoleId, out var tasks) ? tasks.Count : 0);
            var deficit = Math.Max(
                0,
                role.ReadyCount - unrestrictedIdleByRole.GetValueOrDefault(role.RoleId) - taskSetAvailable);
            if (deficit > 0)
            {
                deficits.Add(new TemporaryBoostRoleAllocation(role.RoleId, role.Role, deficit));
            }
        }

        return deficits;
    }

    private async Task<TemporaryBoostTaskSet> ResolveTaskSetAsync(
        AtriumDbContext db,
        Guid projectId,
        TemporaryBoostStartRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (request.TaskIds is { Count: > 0 } selected)
        {
            var ids = selected.Distinct().ToArray();
            var rows = await db.TaskItems
                .AsNoTracking()
                .Where(task => ids.Contains(task.Id))
                .Select(task => new { task.Id, task.ProjectId, task.Status })
                .ToListAsync(cancellationToken);
            if (rows.Count != ids.Length || rows.Any(row => row.ProjectId != projectId))
            {
                return new TemporaryBoostTaskSet([], "Every selected task must belong to this project.");
            }

            if (rows.All(row => row.Status is WorkItemStatus.Done or WorkItemStatus.Blocked or WorkItemStatus.Cancelled))
            {
                return new TemporaryBoostTaskSet([], "Every selected task is already terminal.");
            }

            return new TemporaryBoostTaskSet(ids, null);
        }

        if (!request.SnapshotClaimableTasks && request.TaskIds is { Count: 0 })
        {
            return new TemporaryBoostTaskSet([], "Select at least one task or snapshot every claimable task.");
        }

        var ready = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == projectId
                && task.Status == WorkItemStatus.Ready
                && task.AvailableAt <= now
                && task.AgentAttempts < task.MaxAttempts)
            .OrderBy(task => task.Priority)
            .ThenBy(task => task.CreatedAt)
            .ThenBy(task => task.Id)
            .Select(task => new
            {
                task.Id,
                task.DependsOnTaskIds,
                task.WorkScope,
                task.CreatedAt
            })
            .ToListAsync(cancellationToken);

        if (ready.Count == 0)
        {
            return new TemporaryBoostTaskSet([], "No claimable task exists to snapshot.");
        }

        var dependencyIds = ready.SelectMany(task => task.DependsOnTaskIds).Distinct().ToArray();
        var dependencyStatuses = dependencyIds.Length == 0
            ? new Dictionary<Guid, WorkItemStatus>()
            : await db.TaskItems
                .AsNoTracking()
                .Where(task => dependencyIds.Contains(task.Id))
                .Select(task => new { task.Id, task.Status })
                .ToDictionaryAsync(row => row.Id, row => row.Status, cancellationToken);

        var claimable = ready
            .Where(task => task.DependsOnTaskIds.All(id =>
                dependencyStatuses.TryGetValue(id, out var status) && status == WorkItemStatus.Done))
            .Where(task => task.WorkScope is null
                || !ready.Any(earlier =>
                    earlier.Id != task.Id
                    && earlier.WorkScope == task.WorkScope
                    // A dependency is explicit scope order: an earlier-sorting dependent must
                    // not defer its own prerequisite, or the pair can never become claimable.
                    && !earlier.DependsOnTaskIds.Contains(task.Id)
                    && (earlier.CreatedAt < task.CreatedAt
                        || (earlier.CreatedAt == task.CreatedAt && earlier.Id.CompareTo(task.Id) < 0))))
            .Select(task => task.Id)
            .ToArray();

        return claimable.Length == 0
            ? new TemporaryBoostTaskSet([], "No claimable task exists to snapshot.")
            : new TemporaryBoostTaskSet(claimable, null);
    }

    private async Task<(int Minutes, decimal CostUsd)> EstimateAsync(
        AtriumDbContext db,
        Guid projectId,
        TemporaryBoostStartRequest request,
        IReadOnlyList<Guid> taskIds,
        TemporaryBoostPlan plan,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var since = now.AddDays(-30);
        var runs = await db.Runs
            .AsNoTracking()
            .Where(run => run.Task.ProjectId == projectId
                && run.StartedAt >= since
                && run.EndedAt != null)
            .Select(run => new { run.StartedAt, run.EndedAt, Cost = run.CostUsd + run.ReviewCostUsd })
            .ToListAsync(cancellationToken);

        var averageMinutes = runs.Count == 0
            ? 5d
            : Math.Max(1d, runs.Average(run => (run.EndedAt!.Value - run.StartedAt).TotalMinutes));
        var averageCost = runs.Count == 0 ? 0m : runs.Average(run => run.Cost);

        if (request.Mode is TemporaryBoostMode.Duration or TemporaryBoostMode.Auto)
        {
            var cycles = request.DurationMinutes / averageMinutes;
            var cost = (decimal)Math.Max(0, plan.GrantedAgents) * averageCost * (decimal)cycles;
            return (request.DurationMinutes, decimal.Round(cost, 2));
        }

        var parallel = Math.Max(1, plan.GrantedAgents);
        var minutes = (int)Math.Ceiling(taskIds.Count * averageMinutes / parallel);
        var taskCost = taskIds.Count * averageCost;
        return (minutes, decimal.Round(taskCost, 2));
    }

    private async Task<TemporaryBoostWorkerCapacity> ReadWorkerCapacityAsync(
        AtriumDbContext db,
        Project project,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (project.DefaultWorkerId is { } defaultWorkerId)
        {
            var worker = await db.Workers
                .AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == defaultWorkerId && row.RevokedAt == null, cancellationToken);
            if (worker is not null)
            {
                return new TemporaryBoostWorkerCapacity(
                    worker.OpenCodeLaneCapacity > 0 ? worker.OpenCodeLaneCapacity : DefaultWorkerLaneCapacity,
                    worker.OpenCodeLaneCapacity > 0
                        ? $"worker {worker.Name}"
                        : $"default (worker {worker.Name} has not reported its lane width)");
            }
        }

        var candidates = await db.Workers
            .AsNoTracking()
            .Where(worker => worker.RevokedAt == null
                && worker.LastSeenAt != null
                && worker.LastSeenAt > now - WorkerHealthPolicy.MaxOnlineWindow)
            .OrderByDescending(worker => worker.LastSeenAt)
            .ToListAsync(cancellationToken);
        var online = candidates.FirstOrDefault(worker =>
            worker.LastSeenAt is { } seen &&
            seen > now - WorkerHealthPolicy.OnlineWindowFor(worker.HeartbeatSeconds));
        if (online is not null)
        {
            return new TemporaryBoostWorkerCapacity(
                online.OpenCodeLaneCapacity > 0 ? online.OpenCodeLaneCapacity : DefaultWorkerLaneCapacity,
                online.OpenCodeLaneCapacity > 0
                    ? $"worker {online.Name}"
                    : $"default (worker {online.Name} has not reported its lane width)");
        }

        var known = await db.Workers
            .AsNoTracking()
            .Where(worker => worker.RevokedAt == null && worker.OpenCodeLaneCapacity > 0)
            .OrderByDescending(worker => worker.OpenCodeLaneCapacity)
            .FirstOrDefaultAsync(cancellationToken);
        return known is null
            ? new TemporaryBoostWorkerCapacity(DefaultWorkerLaneCapacity, "default (no worker has reported a lane width)")
            : new TemporaryBoostWorkerCapacity(known.OpenCodeLaneCapacity, $"worker {known.Name} (offline)");
    }

    /// <summary>
    /// The caller-supplied actor is an account id or a trusted internal label. A blank value falls
    /// back to the legacy constant for old service callers; the HTTP and board paths always pass an
    /// account id.
    /// </summary>
    private static string NormalizeActor(string? actor) =>
        string.IsNullOrWhiteSpace(actor) ? TemporaryBoostActors.Human : actor.Trim();

    private static void AddEvent(
        AtriumDbContext db,
        TemporaryBoost boost,
        string type,
        string actor,
        DateTimeOffset now,
        string detail)
    {
        db.TemporaryBoostEvents.Add(new TemporaryBoostEvent
        {
            BoostId = boost.Id,
            Type = type,
            Actor = actor,
            Detail = detail.Length > 2048 ? detail[..2048] : detail,
            PayloadJson = JsonSerializer.Serialize(new
            {
                boost.Mode,
                boost.Status,
                boost.RequestedAgents,
                boost.GrantedAgents,
                boost.ExpiresAt,
                TaskSetSize = boost.TaskSetTaskIds.Count
            }, EventJsonOptions),
            CreatedAt = now
        });
    }

    private static TemporaryBoostView ToView(
        TemporaryBoost boost,
        DateTimeOffset now,
        int? remainingTaskSet) =>
        new(
            boost.Id,
            boost.ProjectId,
            boost.Mode,
            boost.Status,
            boost.RequestedAgents,
            boost.GrantedAgents,
            boost.Ceiling,
            boost.Roles
                .Select(role => new TemporaryBoostRole(role.RoleName, role.Agents, role.RoleId))
                .ToArray(),
            boost.TaskSetTaskIds.Count,
            remainingTaskSet,
            boost.ExpiresAt,
            boost.CreatedAt,
            boost.CompletedAt,
            boost.StoppedAt,
            boost.Warning,
            boost.IsActive(now),
            boost.CreatedBy,
            boost.TeamId);

    private sealed record TemporaryBoostTaskSet(IReadOnlyList<Guid> TaskIds, string? Error);

    private sealed record TemporaryBoostWorkerCapacity(int LaneCapacity, string Source);

    /// <summary>The physical work-lane picture shown on the active boost card.</summary>
    private sealed record TemporaryBoostCapacityView(int WorkerLaneCapacity, int Used, int Remaining);

    /// <summary>
    /// One committed start decision. The boost row is detached from the disposed context, but the
    /// view only needs its scalars and its loaded role/snapshot lists.
    /// </summary>
    private sealed record StartTransaction(
        TemporaryBoost? Boost,
        TemporaryBoostPreviewResult Preview,
        string? Error,
        DateTimeOffset Now);

    /// <summary>
    /// Hands out parked desks above the reserved offset for retained externalists, one per call.
    /// A cleanup pass can end several boosts before the context is saved, so the cursor must keep
    /// advancing in memory instead of re-reading the maximum on every boost.
    /// </summary>
    private sealed class HighDeskCursor
    {
        private const int ReservedOffset = 100_000;
        private readonly Dictionary<Guid, int> _next = new();

        public async Task<int> TakeAsync(
            AtriumDbContext db,
            Guid projectId,
            CancellationToken cancellationToken)
        {
            if (!_next.TryGetValue(projectId, out var next))
            {
                var highest = await db.Agents
                    .AsNoTracking()
                    .Where(agent => agent.ProjectId == projectId)
                    .Select(agent => (int?)agent.DeskIndex)
                    .MaxAsync(cancellationToken) ?? 0;
                next = Math.Max(ReservedOffset, highest + 1);
            }

            _next[projectId] = next + 1;
            return next;
        }
    }
}

/// <summary>One role request inside a boost.</summary>
public sealed record TemporaryBoostRoleRequest(Guid RoleId, int Count);

/// <summary>
/// The complete request for a temporary boost preview or start. It deliberately carries no actor:
/// the durable audit actor is supplied by the trusted caller (the authenticated account for a human
/// action), never by a request payload.
/// </summary>
public sealed record TemporaryBoostStartRequest(
    TemporaryBoostMode Mode,
    IReadOnlyList<TemporaryBoostRoleRequest> Roles,
    int DurationMinutes = 30,
    IReadOnlyList<Guid>? TaskIds = null,
    bool SnapshotClaimableTasks = true,
    int? Ceiling = null,
    Guid? TeamId = null)
{
    public static TemporaryBoostStartRequest Auto(int minutes, int ceiling, Guid? teamId = null) =>
        new(
            TemporaryBoostMode.Auto,
            [],
            minutes,
            Ceiling: ceiling,
            TeamId: teamId);

    public static TemporaryBoostStartRequest Duration(
        Guid roleId,
        int count,
        int minutes,
        Guid? teamId = null) =>
        new(
            TemporaryBoostMode.Duration,
            [new TemporaryBoostRoleRequest(roleId, count)],
            minutes,
            TeamId: teamId);

    public static TemporaryBoostStartRequest TaskSet(
        Guid roleId,
        int count,
        IReadOnlyList<Guid>? taskIds = null,
        Guid? teamId = null) =>
        new(
            TemporaryBoostMode.TaskSet,
            [new TemporaryBoostRoleRequest(roleId, count)],
            TaskIds: taskIds,
            SnapshotClaimableTasks: taskIds is null or { Count: 0 },
            TeamId: teamId);
}

/// <summary>The transparent result of a preview or estimate.</summary>
public sealed record TemporaryBoostPreviewResult(
    string? Error,
    TemporaryBoostMode Mode,
    int RequestedAgents,
    int GrantedAgents,
    int ExtraSlots,
    IReadOnlyList<TemporaryBoostRole> RoleMix,
    int WorkerLaneCapacity,
    string WorkerSource,
    int ReviewerReservedLanes,
    int WorkerAvailableSlots,
    int? FairShareLimit,
    int OtherReadyProjects,
    int PermanentAgents,
    int ActiveTemporaryAgents,
    IReadOnlyList<Guid> TaskIds,
    int TaskSetSize,
    int RemainingTaskSetTasks,
    DateTimeOffset? ExpiresAt,
    int EstimatedMinutes,
    decimal EstimatedCostUsd,
    string? Warning,
    int? Ceiling = null,
    int WaitingTasks = 0,
    Guid? TeamId = null)
{
    /// <summary>
    /// An explicit boost must grant at least one externalist. An auto boost may start empty: the
    /// scheduler waits for claimable work, adds the needed roles and ignores an empty snapshot.
    /// </summary>
    public bool CanStart => Error is null && (GrantedAgents > 0 || Mode == TemporaryBoostMode.Auto);
    public bool Capped => GrantedAgents < RequestedAgents;

    public static TemporaryBoostPreviewResult Failed(string error) => new(
        error,
        TemporaryBoostMode.Duration,
        0,
        0,
        0,
        [],
        TemporaryBoostService.DefaultWorkerLaneCapacity,
        "default",
        TemporaryBoostService.ReviewerReservedLanes,
        0,
        null,
        0,
        0,
        0,
        [],
        0,
        0,
        null,
        0,
        0m,
        null,
        null,
        0);
}

/// <summary>The persisted state of one boost for the UI and API.</summary>
public sealed record TemporaryBoostView(
    Guid Id,
    Guid ProjectId,
    TemporaryBoostMode Mode,
    TemporaryBoostStatus Status,
    int RequestedAgents,
    int GrantedAgents,
    int? Ceiling,
    IReadOnlyList<TemporaryBoostRole> Roles,
    int TaskSetSize,
    int? RemainingTaskSetTasks,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? StoppedAt,
    string? Warning,
    bool IsActive,
    string CreatedBy,
    Guid? TeamId = null);

public sealed record TemporaryBoostStartResult(
    TemporaryBoostView? Boost,
    TemporaryBoostPreviewResult Preview,
    string? Error)
{
    public bool Succeeded => Boost is not null && Error is null;
}

public sealed record TemporaryBoostActionResults(
    IReadOnlyList<TemporaryBoostView> Boosts,
    string? Error)
{
    public bool Succeeded => Error is null;
}

/// <summary>Compatibility aggregate used by the older board status line.</summary>
public sealed record TemporaryBoostActiveStatus(
    int Agents,
    DateTimeOffset Until,
    IReadOnlyList<TemporaryBoostRole> Roles,
    Guid? Id = null,
    TemporaryBoostMode Mode = TemporaryBoostMode.Duration,
    string? Warning = null,
    IReadOnlyList<TemporaryBoostView>? Boosts = null,
    int WorkerLaneCapacity = 0,
    int CapacityUsed = 0,
    int CapacityRemaining = 0);

public sealed record TemporaryBoostResult(
    string? Error,
    int Count,
    string? Role,
    DateTimeOffset? Until,
    Guid? BoostId = null,
    string? Warning = null)
{
    public bool Succeeded => Error is null;

    public static TemporaryBoostResult Failed(string error) => new(error, 0, null, null);
}

public sealed record TemporaryBoostRole(string Role, int Agents, Guid RoleId = default);

/// <summary>The small form payload for the board's temporary boost.</summary>
public sealed record TemporaryBoostInput(
    Guid RoleId,
    int Count,
    int Minutes,
    TemporaryBoostMode Mode = TemporaryBoostMode.Duration,
    bool UseClaimableSnapshot = true,
    IReadOnlyList<Guid>? TaskIds = null,
    int Ceiling = 4)
{
    public TemporaryBoostStartRequest ToRequest() =>
        Mode switch
        {
            TemporaryBoostMode.Auto => TemporaryBoostStartRequest.Auto(Minutes, Ceiling),
            TemporaryBoostMode.Duration => TemporaryBoostStartRequest.Duration(RoleId, Count, Minutes),
            _ => TemporaryBoostStartRequest.TaskSet(
                RoleId,
                Count,
                UseClaimableSnapshot ? null : TaskIds)
        };
}
