using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Services;

/// <summary>The summary of one platform maintenance tick.</summary>
public sealed record PlatformMaintenanceTickResult(
    int ProjectsChecked,
    int LoopsRecovered,
    int LoopsNeedingAttention,
    int StaleCommandsFailed,
    bool SkippedForDrain = false);

/// <summary>
/// The loop and worker side of platform maintenance. It runs the deterministic recovery policy for
/// every active project that has a worker, fails commands whose worker went silent or whose lease
/// expired, and records one durable audit row per action. The hosted
/// <see cref="PlatformMaintenanceService"/> only supplies the bounded timer.
/// </summary>
public sealed class PlatformMaintenanceCoordinator(
    IDbContextFactory<AtriumDbContext> factory,
    ProjectLoopStore loops,
    WorkerCommandService commands,
    PlatformMaintenanceAuditStore audits,
    SupervisorEvents events,
    TimeProvider time,
    IOptions<SupervisorOptions> supervisorOptions,
    ILogger<PlatformMaintenanceCoordinator> logger,
    IPlatformBuildIdentity? buildIdentity = null,
    ITaskQueue? queue = null,
    MaintenanceGate? maintenanceGate = null,
    SupervisorScheduleStore? schedules = null)
{
    private static readonly RunStatus[] TerminalRunStatuses =
    [
        RunStatus.Succeeded,
        RunStatus.Failed,
        RunStatus.TimedOut,
        RunStatus.Cancelled
    ];

    private readonly ITaskQueue _queue = queue ?? new DapperTaskQueue(factory, time);
    private readonly SemaphoreSlim _mutex = new(1, 1);

    /// <summary>
    /// Runs one bounded maintenance pass. Every write is guarded by the durable row (the loop status
    /// or the command status) and the audit key, so a repeated tick is a no-op.
    /// </summary>
    public async Task<PlatformMaintenanceTickResult> RunTickAsync(
        CancellationToken cancellationToken = default)
    {
        await _mutex.WaitAsync(cancellationToken);
        try
        {
            // A deployment drain owns loop recovery. Starting a stopped loop while its claims are
            // blocked would reset the loop to Running and make the board claim work is advancing
            // even though the scheduler cannot claim anything until the drain ends.
            if (maintenanceGate?.ClaimsBlocked == true)
            {
                logger.LogDebug(
                    "Platform maintenance skipped this tick because a deployment drain blocks claims.");
                return new PlatformMaintenanceTickResult(0, 0, 0, 0, SkippedForDrain: true);
            }

            var now = time.GetUtcNow();
            var changed = false;

            var staleCommands = await commands.FailStaleCommandsAsync(cancellationToken);

            var projectIds = await LoadActiveWorkerProjectIdsAsync(now, cancellationToken);
            var recovered = 0;
            var needingAttention = 0;

            foreach (var projectId in projectIds)
            {
                try
                {
                    var loop = await loops.GetOrCreateAsync(projectId, cancellationToken);
                    var decision = await ClassifyAsync(loop, projectId, cancellationToken);
                    switch (decision.Disposition)
                    {
                        case LoopMaintenanceDisposition.RestartQueueEmpty:
                        case LoopMaintenanceDisposition.RestartInfrastructure:
                            // Classification reads the queue and run history, so a drain can start
                            // after the tick-wide check. Never start a loop while its claims are
                            // blocked; the next tick after the drain recovers it.
                            if (maintenanceGate?.ClaimsBlocked == true)
                            {
                                logger.LogDebug(
                                    "Platform maintenance kept project {ProjectId} stopped because a deployment drain blocks claims.",
                                    projectId);
                                break;
                            }

                            // Keep-alive and platform maintenance are the two paths that could
                            // restart a QueueEmpty loop outside the working-hours fence. The
                            // schedule must be authoritative here too.
                            if (schedules is not null &&
                                !await schedules.IsWithinEffectiveWindowAsync(projectId, now, cancellationToken))
                            {
                                logger.LogDebug(
                                    "Platform maintenance kept project {ProjectId} stopped because the current instant is outside its working hours.",
                                    projectId);
                                break;
                            }

                            var start = await loops.StartWithAuditAsync(
                                projectId,
                                ProjectLoopActors.Supervisor,
                                now,
                                new PlatformMaintenanceAction
                                {
                                    Kind = PlatformMaintenanceActionKinds.LoopRecovered,
                                    ProjectId = projectId,
                                    Reason = decision.TypedReason,
                                    Detail = decision.Detail,
                                    IdempotencyKey = $"loop.recovered:{projectId}:{loop.UpdatedAt:O}",
                                    CreatedAt = now
                                },
                                cancellationToken);
                            if (start.Outcome == ProjectLoopTransitionOutcome.Changed)
                            {
                                recovered++;
                                changed = true;
                                logger.LogInformation(
                                    "Platform maintenance restarted project {ProjectId} loop from {StopReason} ({Reason}).",
                                    projectId,
                                    loop.StopReason?.ToString() ?? "no stop reason",
                                    decision.TypedReason);
                            }

                            break;

                        case LoopMaintenanceDisposition.NeedsAttention:
                            if (await audits.RecordAsync(
                                    new PlatformMaintenanceAction
                                    {
                                        Kind = PlatformMaintenanceActionKinds.LoopNeedsAttention,
                                        ProjectId = projectId,
                                        Reason = decision.TypedReason,
                                        Detail = decision.Detail,
                                        IdempotencyKey = $"loop.attention:{projectId}:{loop.UpdatedAt:O}:{decision.TypedReason}",
                                        CreatedAt = now
                                    },
                                    cancellationToken))
                            {
                                needingAttention++;
                            }

                            break;

                        case LoopMaintenanceDisposition.StoppedByHuman:
                            // A deliberate human stop is not a fault and maintenance never
                            // overrides it; there is no action to audit.
                            break;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Platform maintenance could not process project {ProjectId}; the other projects continue.",
                        projectId);
                }
            }

            if (changed)
            {
                events.NotifyChanged();
            }

            return new PlatformMaintenanceTickResult(
                projectIds.Count,
                recovered,
                needingAttention,
                staleCommands.Count);
        }
        finally
        {
            _mutex.Release();
        }
    }

    /// <summary>
    /// The read-only health of one project: the loop's maintenance disposition, its typed attention
    /// reason and every worker assigned to the project. While a deployment drain blocks claims, a
    /// recoverable loop is reported as <see cref="LoopMaintenanceDisposition.HeldByDrain"/> and the
    /// view carries <see cref="ProjectPlatformHealthView.ClaimsBlocked"/>. It never writes loop or
    /// command state.
    /// </summary>
    public async Task<ProjectPlatformHealthView> GetProjectHealthAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        // This is a read path called on every board render. A project that never had a loop row is
        // treated as Stopped without inserting the row; only the maintenance tick and a human
        // action create loop state.
        var loop = await loops.GetAsync(projectId, cancellationToken)
            ?? new ProjectLoop { ProjectId = projectId, Status = LoopStatus.Stopped };
        var claimsBlocked = maintenanceGate?.ClaimsBlocked == true;
        var decision = await ClassifyAsync(loop, projectId, cancellationToken);
        if (claimsBlocked && decision.ShouldRestart)
        {
            // The recovery evidence is real, but a deployment drain owns the loop right now. Saying
            // "Ready to recover" while claims are blocked is not honest; the next tick after the
            // drain will classify it again and recover it.
            decision = new LoopMaintenanceDecision(
                LoopMaintenanceDisposition.HeldByDrain,
                decision.TypedReason,
                "A deployment drain blocks platform claims; the loop will be recovered after the drain ends.");
        }

        var workers = await LoadProjectWorkersAsync(projectId, cancellationToken);
        return new ProjectPlatformHealthView(
            decision.Disposition.ToString(),
            // Every disposition keeps its typed reason. The view derives the attention reason only
            // for the safety gates, so a pause, a human stop or an idle wait stays a normal state.
            decision.TypedReason,
            decision.Detail,
            workers,
            claimsBlocked);
    }

    private async Task<LoopMaintenanceDecision> ClassifyAsync(
        ProjectLoop loop,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        // Running and paused loops have a fixed disposition; the availability reading is not used
        // and the board reads this on every render, so do not pay for the claim/review queries.
        if (loop.Status is LoopStatus.Running or LoopStatus.Paused)
        {
            return LoopMaintenancePolicy.Classify(loop.Status, loop.StopReason, false, false, null);
        }

        // The post-restart tick can progress only with claimable builder work or an actionable
        // review. Counting every Ready/Review row would restart a loop on work the claimant skips
        // (dependency, scope, backoff, hire, full worker) and reset StartedAt/DeadlineAt for no
        // progress. An archived project never qualifies.
        var hasProgressableWork = await ProjectWorkAvailability.HasProgressableWorkAsync(
            factory,
            _queue,
            projectId,
            time.GetUtcNow(),
            cancellationToken);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var lastTerminalRunsAreInfrastructure =
            await LastTerminalRunsAreInfrastructureAsync(db, projectId, cancellationToken);
        var blockedReviewAttentionReason =
            await LoadBlockedReviewAttentionReasonAsync(db, projectId, cancellationToken);

        var decision = LoopMaintenancePolicy.Classify(
            loop.Status,
            loop.StopReason,
            hasProgressableWork,
            lastTerminalRunsAreInfrastructure,
            blockedReviewAttentionReason);

        // The infrastructure disposition restarts on run evidence alone. With no claimable work
        // and no actionable review there is nothing for the restarted tick to do, so keep the loop
        // idle instead of resetting its safety clocks.
        if (decision.Disposition == LoopMaintenanceDisposition.RestartInfrastructure &&
            !hasProgressableWork)
        {
            return new LoopMaintenanceDecision(
                LoopMaintenanceDisposition.AwaitingWork,
                loop.StopReason?.ToString(),
                "The loop stopped on an infrastructure reason, but no claimable work or actionable review exists yet; it will restart when work appears.");
        }

        return decision;
    }

    private async Task<IReadOnlyList<Guid>> LoadActiveWorkerProjectIdsAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        return await db.Projects
            .AsNoTracking()
            .Where(project =>
                project.ArchivedAt == null &&
                (project.DefaultWorkerId != null ||
                 db.Agents.Any(agent =>
                     agent.ProjectId == project.Id &&
                     agent.WorkerId != null &&
                     (agent.TemporaryUntil == null || agent.TemporaryUntil > now))))
            .OrderBy(project => project.CreatedAt)
            .ThenBy(project => project.Id)
            .Select(project => project.Id)
            .ToListAsync(cancellationToken);
    }

    private async Task<bool> LastTerminalRunsAreInfrastructureAsync(
        AtriumDbContext db,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        var take = Math.Max(1, supervisorOptions.Value.MaxConsecutiveFailures);
        var rows = await db.Runs
            .AsNoTracking()
            .Where(run => run.Task.ProjectId == projectId && TerminalRunStatuses.Contains(run.Status))
            .OrderByDescending(run => run.EndedAt ?? run.StartedAt)
            .ThenByDescending(run => run.Id)
            .Take(take)
            .Select(run => new { run.Status, run.FailureReason, run.Feedback })
            .ToListAsync(cancellationToken);

        if (rows.Count == 0)
        {
            return false;
        }

        return rows.All(row =>
            row.Status is RunStatus.Failed or RunStatus.TimedOut &&
            RunFailureClassifier.IsInfrastructure(row.FailureReason, row.Feedback));
    }

    /// <summary>
    /// The typed stop of one blocked review task that needs a human, when a loop stopped with no
    /// other claimable work. A reviewer configuration failure is surfaced with its own reason so
    /// the board and the maintenance audit do not report it as an attempt-budget or merge failure.
    /// </summary>
    private static Task<TaskStopReason?> LoadBlockedReviewAttentionReasonAsync(
        AtriumDbContext db,
        Guid projectId,
        CancellationToken cancellationToken) =>
        db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == projectId &&
                task.Status == WorkItemStatus.Blocked &&
                (task.StopReason == TaskStopReason.ReviewMergeFailed ||
                 task.StopReason == TaskStopReason.ReviewerConfigFailed))
            .OrderByDescending(task => task.CreatedAt)
            .ThenByDescending(task => task.Id)
            .Select(task => task.StopReason)
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<IReadOnlyList<ProjectWorkerHealthView>> LoadProjectWorkersAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var project = await db.Projects
            .AsNoTracking()
            .Where(row => row.Id == projectId)
            .Select(row => new { row.DefaultWorkerId })
            .FirstOrDefaultAsync(cancellationToken);
        if (project is null)
        {
            return [];
        }

        var agentWorkerIds = await db.Agents
            .AsNoTracking()
            .Where(agent => agent.ProjectId == projectId &&
                agent.WorkerId != null &&
                (agent.TemporaryUntil == null || agent.TemporaryUntil > now))
            .Select(agent => agent.WorkerId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken);

        var assignments = new Dictionary<Guid, HashSet<string>>();
        if (project.DefaultWorkerId is { } defaultWorkerId)
        {
            assignments[defaultWorkerId] = [ProjectWorkerAssignment.Default];
        }

        foreach (var workerId in agentWorkerIds)
        {
            if (!assignments.TryGetValue(workerId, out var labels))
            {
                labels = [];
                assignments[workerId] = labels;
            }

            labels.Add(ProjectWorkerAssignment.AgentOverride);
        }

        if (assignments.Count == 0)
        {
            return [];
        }

        var ids = assignments.Keys.ToArray();
        var workers = await db.Workers
            .AsNoTracking()
            .Where(worker => ids.Contains(worker.Id))
            .ToDictionaryAsync(worker => worker.Id, cancellationToken);

        var expectedBuildCommit = (buildIdentity ?? PlatformBuildIdentity.Instance).Commit;

        return assignments
            .Where(pair => workers.ContainsKey(pair.Key))
            .Select(pair =>
            {
                var worker = workers[pair.Key];
                var health = WorkerHealthPolicy.Classify(
                    worker.LastSeenAt,
                    now,
                    worker.RevokedAt is not null,
                    worker.HeartbeatSeconds);
                var buildState = WorkerBuildDrift.Classify(
                    expectedBuildCommit,
                    worker.BuildCommit,
                    out var buildReason);
                return new ProjectWorkerHealthView(
                    worker.Id,
                    worker.Name,
                    health.ToString(),
                    string.Join(" + ", pair.Value.OrderBy(value => value, StringComparer.Ordinal)),
                    worker.BuildCommit,
                    worker.LastSeenAt,
                    WorkerHealthPolicy.Age(worker.LastSeenAt, now),
                    expectedBuildCommit,
                    buildState.ToString(),
                    buildReason.ToString());
            })
            .OrderBy(view => view.Assignment, StringComparer.Ordinal)
            .ThenBy(view => view.Name, StringComparer.Ordinal)
            .ToArray();
    }
}

/// <summary>The stable assignment labels shown next to a project worker.</summary>
public static class ProjectWorkerAssignment
{
    public const string Default = "default";
    public const string AgentOverride = "agent override";
}
