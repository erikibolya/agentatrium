using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>
/// One deterministic supervisor tick. The loop reads durable state, asks the work source for one
/// claim, executes it through the run executor and applies the lifecycle; it never asks a model to
/// keep going and never makes an external call of its own.
/// </summary>
/// <remarks>
/// <para>
/// The work source is the only seam that can produce work. The production registration is
/// <see cref="QueueWorkSource"/>, which claims one ready task through the durable queue; a test or
/// host-only setup can replace it with <see cref="EmptyWorkSource"/>. A claimed item without a
/// <see cref="WorkItem.Claim"/> is a contract violation: the loop logs it and claims nothing,
/// because the executor and lifecycle must run against the exact durable attempt.
/// </para>
/// <para>
/// The pipeline is <see cref="IRunExecutor.ExecuteAsync"/> followed by
/// <see cref="IRunLifecycle.ApplyAsync"/>. The executor persists the run and the
/// <see cref="WorkItemStatus.Running"/> -> <see cref="WorkItemStatus.Review"/> success transition;
/// the lifecycle applies the temporary M2 review completion, retry, blocking and the agent state
/// and cost. The loop only reports the resulting value.
/// </para>
/// <para>
/// Budget, wall-clock and repeated-failure gates are intentionally absent; M2.12b owns them. All
/// time comes from <see cref="TimeProvider"/>, so tests drive the loop with a manual clock.
/// </para>
/// <para>
/// M2.12b limitation: a task returned to <see cref="WorkItemStatus.Ready"/> with a retry backoff
/// (<c>AvailableAt</c> in the future) is not claimable, so a queue with only such tasks looks empty
/// and the loop stops with <see cref="LoopStopReason.QueueEmpty"/>. Until the budget/stop work
/// lands, restart the loop after the backoff if that task should still run.
/// </para>
/// </remarks>
public sealed class SupervisorLoop(
    IDbContextFactory<AtriumDbContext> factory,
    ProjectLoopStore loops,
    IWorkSource workSource,
    IRunExecutor executor,
    IRunLifecycle lifecycle,
    SupervisorState state,
    IOptions<SupervisorOptions> options,
    TimeProvider time,
    ILogger<SupervisorLoop> logger)
{
    /// <summary>
    /// Runs one tick of the project loop and returns what happened. The method is safe to call
    /// repeatedly: a paused or stopped loop stays untouched, and stopping an already stopped loop
    /// changes nothing.
    /// </summary>
    public async Task<LoopOutcome> ExecuteOnceAsync(CancellationToken cancellationToken = default)
    {
        var projectId = await FindProjectIdAsync(cancellationToken);
        if (projectId is null)
        {
            logger.LogDebug("No project exists yet; the supervisor has nothing to run.");
            return LoopOutcome.Idle;
        }

        // GetOrCreate also repairs a project that has no loop row: the insert is Stopped, so a
        // fresh project is idle until a human starts its loop (M2.12 owns start and pause).
        var loop = await loops.GetOrCreateAsync(projectId.Value, cancellationToken);
        if (loop.Status is LoopStatus.Paused or LoopStatus.Stopped)
        {
            logger.LogDebug(
                "Project {ProjectId} loop is {Status}; the supervisor will not claim work.",
                projectId,
                loop.Status);
            return LoopOutcome.Idle;
        }

        var workerId = options.Value.WorkerId;

        // M2.12 adds the budget, wall-clock and repeated-failure gates here, before any work is
        // claimed; they read ProjectLoop.DeadlineAt and the project/task budgets.
        //
        // The work source is consulted even when a run is active: the durable invariant is at most
        // one active run per task (ux_runs_active_task), not per project, so a project may execute
        // several tasks at once. The active-run check below only decides between "wait" and
        // "stop" when nothing is claimable, and is not a claim gate.
        var work = await workSource.TryGetNextAsync(projectId.Value, workerId, cancellationToken);
        if (work is not null)
        {
            if (work.ProjectId != projectId.Value)
            {
                // A work source may never hand the loop a task from another project. Claiming it
                // would run against the wrong repository; treating it as an empty queue would stop
                // the loop for a reason that has nothing to do with the project. Do neither.
                logger.LogError(
                    "Work source returned task {TaskId} for project {WorkProjectId}, but the loop is running project {ProjectId}; ignoring it.",
                    work.TaskId,
                    work.ProjectId,
                    projectId);
                return LoopOutcome.Idle;
            }

            if (work.Claim is not { } claim)
            {
                // The executor and lifecycle are guarded by the exact lease owner and attempt. An
                // item without a claim cannot be executed safely, and inventing one would run an
                // attempt the queue never granted.
                logger.LogError(
                    "Work source returned task {TaskId} for project {ProjectId} without a claim; nothing was executed.",
                    work.TaskId,
                    work.ProjectId);
                return LoopOutcome.Idle;
            }

            return await RunClaimedTaskAsync(work, claim, cancellationToken);
        }

        if (await HasActiveRunAsync(projectId.Value, cancellationToken))
        {
            logger.LogDebug(
                "The queue is empty but a run is still active for project {ProjectId}; polling again.",
                projectId);
            return LoopOutcome.NoWork;
        }

        var detail = $"No ready task and no active run (worker '{workerId}').";
        var stopped = await loops.TryStopAsync(
            projectId.Value,
            LoopStopReason.QueueEmpty,
            detail,
            time.GetUtcNow(),
            cancellationToken);

        if (!stopped)
        {
            // A human paused or stopped the loop between the read and the update. Their state
            // wins; the next tick returns Idle.
            logger.LogInformation(
                "Project {ProjectId} loop changed before the queue-empty stop; leaving it untouched.",
                projectId);
            return LoopOutcome.Idle;
        }

        logger.LogInformation(
            "Project {ProjectId} loop stopped: {Reason}. {Detail}",
            projectId,
            LoopStopReason.QueueEmpty,
            detail);
        return LoopOutcome.Stopped(LoopStopReason.QueueEmpty, detail);
    }

    private async Task<LoopOutcome> RunClaimedTaskAsync(
        WorkItem work,
        TaskClaim claim,
        CancellationToken cancellationToken)
    {
        var workerId = options.Value.WorkerId;
        logger.LogInformation(
            "Supervisor {WorkerId} claimed task {TaskId} ({Title}), attempt {Attempt}; starting the run pipeline.",
            workerId,
            work.TaskId,
            work.Title,
            claim.Attempt);

        // The dashboard shows the task while it executes; the durable run and task rows remain the
        // source of truth after the tick.
        state.SetStatus("running", work.TaskId);

        try
        {
            var runOutcome = await executor.ExecuteAsync(claim, cancellationToken);
            var lifecycleResult = await lifecycle.ApplyAsync(runOutcome, claim, cancellationToken);

            logger.LogInformation(
                "Task {TaskId} attempt {Attempt} finished the pipeline: run {RunId} is {RunStatus} ({FailureReason}), lifecycle {Action}.",
                work.TaskId,
                claim.Attempt,
                runOutcome.RunId?.ToString() ?? "none",
                runOutcome.Status?.ToString() ?? "not started",
                runOutcome.FailureReason,
                lifecycleResult.Action);

            return LoopOutcome.RanTask(work, runOutcome, lifecycleResult);
        }
        finally
        {
            // The task is no longer executing in this tick. The next tick either claims another
            // task (setting the id again) or stops.
            state.SetStatus("idle");
        }
    }

    /// <summary>
    /// The supervisor runs the project the dashboard shows: the oldest project. Until a project
    /// selector exists, additional projects are not scheduled.
    /// </summary>
    private async Task<Guid?> FindProjectIdAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Projects
            .AsNoTracking()
            .OrderBy(p => p.CreatedAt)
            .ThenBy(p => p.Id)
            .Select(p => (Guid?)p.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Whether any run of <paramref name="projectId"/> is still active. This only distinguishes
    /// <see cref="LoopOutcome.NoWork"/> from a queue-empty stop; it is not a claim gate, because
    /// concurrency is limited per task by the database, not per project.
    /// </summary>
    private async Task<bool> HasActiveRunAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Runs
            .AsNoTracking()
            .AnyAsync(
                run => run.Task.ProjectId == projectId
                    && (run.Status == RunStatus.Starting
                        || run.Status == RunStatus.Running
                        || run.Status == RunStatus.WaitingForApproval),
                cancellationToken);
    }
}
