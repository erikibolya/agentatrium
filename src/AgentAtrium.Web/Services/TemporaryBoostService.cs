using System.Text.Json;
using AgentAtrium.Core.Domain;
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
    IProjectAccess? access = null)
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

    /// <summary>Starts a duration or task-set boost after applying the visible capacity plan.</summary>
    public async Task<TemporaryBoostStartResult> StartAsync(
        Guid projectId,
        TemporaryBoostStartRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!await access.AllowsAsync(projectId, ProjectCapability.HireAgent, cancellationToken))
        {
            return new TemporaryBoostStartResult(
                null,
                TemporaryBoostPreviewResult.Failed(UiText.Messages.AdminOnly),
                UiText.Messages.AdminOnly);
        }

        // A previous duration boost may have passed its boundary while the page was open. Settle it
        // first so the new plan counts only live temporary agents.
        await EvaluateProjectAsync(projectId, TemporaryBoostActors.Human, cancellationToken);

        // The remaining worker lanes are a shared resource across projects. Serialize the whole
        // preview-and-create decision on a transaction-scoped advisory lock, otherwise two
        // concurrent starts can both see the same free lane and together open more temporary
        // sessions than the worker can serve. The lock is released by commit or rollback.
        await using var strategyDb = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyDb.Database.CreateExecutionStrategy();
        var outcome = await strategy.ExecuteAsync(async () =>
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended('temporary-boost-start', 0))",
                cancellationToken);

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
                Mode = request.Mode,
                Status = TemporaryBoostStatus.Active,
                RequestedAgents = preview.RequestedAgents,
                GrantedAgents = preview.GrantedAgents,
                Roles = preview.RoleMix
                    .Select(role => new TemporaryBoostRoleAllocation(role.RoleId, role.Role, role.Agents))
                    .ToList(),
                TaskSetTaskIds = request.Mode == TemporaryBoostMode.TaskSet
                    ? preview.TaskIds.ToList()
                    : [],
                Warning = preview.Warning,
                CreatedBy = string.IsNullOrWhiteSpace(request.Actor) ? TemporaryBoostActors.Human : request.Actor,
                CreatedAt = now,
                StatusChangedAt = now,
                ExpiresAt = request.Mode == TemporaryBoostMode.Duration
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

            var nextDesk = (await db.Agents
                .Where(agent => agent.ProjectId == projectId
                    && (agent.TemporaryUntil == null || agent.TemporaryUntil > now)
                    && (agent.TemporaryBoostId == null
                        || agent.TemporaryBoost!.Status == TemporaryBoostStatus.Active))
                .Select(agent => (int?)agent.DeskIndex)
                .MaxAsync(cancellationToken) ?? -1) + 1;

            var avatars = AgentAvatars.All;
            foreach (var rolePlan in preview.RoleMix)
            {
                for (var index = 0; index < rolePlan.Agents; index++)
                {
                    var desk = nextDesk++;
                    db.Agents.Add(new AgentInstance
                    {
                        ProjectId = projectId,
                        RoleId = rolePlan.RoleId,
                        DisplayName = $"Externist {desk + 1}",
                        Initials = $"EX{desk + 1}",
                        Color = "#fbbf24",
                        Avatar = avatars[(desk + index) % avatars.Count].Id,
                        DeskIndex = desk,
                        State = AgentState.Idle,
                        StateChangedAt = now,
                        CostToday = 0m,
                        WorkerId = project.DefaultWorkerId,
                        TemporaryUntil = boost.ExpiresAt,
                        TemporaryBoostId = boost.Id
                    });
                }
            }

            AddEvent(db, boost, TemporaryBoostEventTypes.Started, boost.CreatedBy, now,
                $"{preview.GrantedAgents} temporary externalist(s) started" +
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

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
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

        if (boosts.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            signal.Signal();
            events.NotifyChanged();
        }

        return new TemporaryBoostActionResults(views, null);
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

        return new TemporaryBoostActiveStatus(
            active.Sum(boost => boost.GrantedAgents),
            until,
            roles,
            active[0].Id,
            active[0].Mode,
            active[0].Warning,
            active);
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
    public async Task<IReadOnlyList<TemporaryBoostView>> EvaluateProjectAsync(
        Guid projectId,
        string actor,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await EvaluateAsync(db, projectId, actor, cancellationToken);
    }

    /// <summary>
    /// Reaps every active boost in every project. Startup and the periodic reaper call this, so a
    /// boost survives a restart and is completed by its persisted boundary/snapshot, not memory.
    /// </summary>
    public async Task<IReadOnlyList<TemporaryBoostView>> EvaluateAllAsync(
        string actor,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await EvaluateAsync(db, projectId: null, actor, cancellationToken);
    }

    private async Task<IReadOnlyList<TemporaryBoostView>> EvaluateAsync(
        AtriumDbContext db,
        Guid? projectId,
        string actor,
        CancellationToken cancellationToken)
    {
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
                TemporaryBoostMode.TaskSet when boost.TaskSetTaskIds.Count == 0 =>
                    TemporaryBoostStatus.Completed,
                TemporaryBoostMode.TaskSet when boost.TaskSetTaskIds.All(terminal.Contains) =>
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
            signal.Signal();
            events.NotifyChanged();
        }

        return views;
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
                    $"Duration boundary {boost.ExpiresAt:O} passed; new claims stop.");
                break;
            case TemporaryBoostStatus.Completed:
                boost.CompletedAt = now;
                AddEvent(db, boost, TemporaryBoostEventTypes.Completed, actor, now,
                    "The task-set snapshot is terminal.");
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

    private async Task<TemporaryBoostPreviewResult> BuildPreviewAsync(
        AtriumDbContext db,
        Guid projectId,
        TemporaryBoostStartRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (request.Mode is not (TemporaryBoostMode.Duration or TemporaryBoostMode.TaskSet))
        {
            return TemporaryBoostPreviewResult.Failed("Choose duration or task-set mode.");
        }

        var project = await db.Projects
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == projectId && row.ArchivedAt == null, cancellationToken);
        if (project is null)
        {
            return TemporaryBoostPreviewResult.Failed("The project is missing or archived.");
        }

        if (request.Roles.Count == 0)
        {
            return TemporaryBoostPreviewResult.Failed("Choose at least one role.");
        }

        if (request.Mode == TemporaryBoostMode.Duration &&
            request.DurationMinutes is < MinMinutes or > MaxMinutes)
        {
            return TemporaryBoostPreviewResult.Failed(
                $"A duration boost lasts between {MinMinutes} and {MaxMinutes} minutes; the board offers 15, 30, 60 and 120.");
        }

        var requestedRoles = new List<TemporaryBoostRoleAllocation>();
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

            requestedRoles.Add(new TemporaryBoostRoleAllocation(role.Id, role.Name, requestedRole.Count));
        }

        var requested = requestedRoles.Sum(role => role.Agents);
        if (requested == 0)
        {
            return TemporaryBoostPreviewResult.Failed("A boost needs at least one externalist.");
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
                && agent.TemporaryUntil == null,
            cancellationToken);
        var activeTemporaryInProject = await db.Agents.CountAsync(
            agent => agent.ProjectId == projectId
                && agent.TemporaryBoostId != null
                && (agent.TemporaryUntil == null || agent.TemporaryUntil > now)
                && agent.TemporaryBoost!.Status == TemporaryBoostStatus.Active,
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
            MaxAgents,
            MaxActiveAgentsPerProject,
            activeTemporaryInProject,
            permanent,
            totalPermanent,
            activeTemporaryGlobal,
            worker.LaneCapacity,
            ReviewerReservedLanes,
            otherReadyProjects));

        var grantedRoles = TemporaryBoostPlanner.DistributeRoles(requestedRoles, plan.GrantedAgents);
        var estimate = await EstimateAsync(db, projectId, request, taskIds, plan, now, cancellationToken);

        DateTimeOffset? expiresAt = request.Mode == TemporaryBoostMode.Duration
            ? now.AddMinutes(request.DurationMinutes)
            : null;

        return new TemporaryBoostPreviewResult(
            Error: plan.GrantedAgents == 0
                ? plan.Warning ?? "No worker capacity is available for a temporary boost."
                : null,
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
            Warning: plan.Warning);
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
            .Select(run => new { run.StartedAt, run.EndedAt, run.CostUsd })
            .ToListAsync(cancellationToken);

        var averageMinutes = runs.Count == 0
            ? 5d
            : Math.Max(1d, runs.Average(run => (run.EndedAt!.Value - run.StartedAt).TotalMinutes));
        var averageCost = runs.Count == 0 ? 0m : runs.Average(run => run.CostUsd);

        if (request.Mode == TemporaryBoostMode.Duration)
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

        var online = await db.Workers
            .AsNoTracking()
            .Where(worker => worker.RevokedAt == null
                && worker.LastSeenAt != null
                && worker.LastSeenAt > now.AddSeconds(-WorkerTokens.OnlineSeconds))
            .OrderByDescending(worker => worker.LastSeenAt)
            .FirstOrDefaultAsync(cancellationToken);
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
            boost.CreatedBy);

    private sealed record TemporaryBoostTaskSet(IReadOnlyList<Guid> TaskIds, string? Error);

    private sealed record TemporaryBoostWorkerCapacity(int LaneCapacity, string Source);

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

/// <summary>The complete request for a temporary boost preview or start.</summary>
public sealed record TemporaryBoostStartRequest(
    TemporaryBoostMode Mode,
    IReadOnlyList<TemporaryBoostRoleRequest> Roles,
    int DurationMinutes = 30,
    IReadOnlyList<Guid>? TaskIds = null,
    bool SnapshotClaimableTasks = true,
    string Actor = TemporaryBoostActors.Human)
{
    public static TemporaryBoostStartRequest Duration(
        Guid roleId,
        int count,
        int minutes,
        string actor = TemporaryBoostActors.Human) =>
        new(TemporaryBoostMode.Duration, [new TemporaryBoostRoleRequest(roleId, count)], minutes, Actor: actor);

    public static TemporaryBoostStartRequest TaskSet(
        Guid roleId,
        int count,
        IReadOnlyList<Guid>? taskIds = null,
        string actor = TemporaryBoostActors.Human) =>
        new(
            TemporaryBoostMode.TaskSet,
            [new TemporaryBoostRoleRequest(roleId, count)],
            TaskIds: taskIds,
            SnapshotClaimableTasks: taskIds is null or { Count: 0 },
            Actor: actor);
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
    string? Warning)
{
    public bool CanStart => Error is null && GrantedAgents > 0;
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
        null);
}

/// <summary>The persisted state of one boost for the UI and API.</summary>
public sealed record TemporaryBoostView(
    Guid Id,
    Guid ProjectId,
    TemporaryBoostMode Mode,
    TemporaryBoostStatus Status,
    int RequestedAgents,
    int GrantedAgents,
    IReadOnlyList<TemporaryBoostRole> Roles,
    int TaskSetSize,
    int? RemainingTaskSetTasks,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? StoppedAt,
    string? Warning,
    bool IsActive,
    string CreatedBy);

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
    IReadOnlyList<TemporaryBoostView>? Boosts = null);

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
    IReadOnlyList<Guid>? TaskIds = null)
{
    public TemporaryBoostStartRequest ToRequest() =>
        Mode == TemporaryBoostMode.Duration
            ? TemporaryBoostStartRequest.Duration(RoleId, Count, Minutes)
            : TemporaryBoostStartRequest.TaskSet(
                RoleId,
                Count,
                UseClaimableSnapshot ? null : TaskIds);
}
