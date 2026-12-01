using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>
/// One deterministic supervisor tick. The loop reads durable state, asks the work source for one
/// item and persists a project-loop transition; it never asks a model to keep going and never
/// makes an external call of its own.
/// </summary>
/// <remarks>
/// <para>
/// The work source is the only seam that can produce work. In M2.4 the registered
/// <see cref="EmptyWorkSource"/> always returns <see langword="null"/>, so a running loop stops
/// with <see cref="LoopStopReason.QueueEmpty"/> on its first tick. M2.5 replaces the source with
/// the Postgres claim; the decisions below stay the same.
/// </para>
/// <para>
/// Budget, wall-clock, retry and repeated-failure gates are intentionally absent; M2.12 owns
/// them. All time comes from <see cref="TimeProvider"/>, so tests drive the loop with a manual
/// clock.
/// </para>
/// </remarks>
public sealed class SupervisorLoop(
    IDbContextFactory<AtriumDbContext> factory,
    ProjectLoopStore loops,
    IWorkSource workSource,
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
        var work = await workSource.TryGetNextAsync(workerId, cancellationToken);
        if (work is not null)
        {
            // M2.5-M2.10 fill in claim -> worktree -> run -> verify -> review. Until then the
            // loop only reports the decision, so a real work source must not be registered yet.
            logger.LogInformation(
                "Supervisor {WorkerId} selected task {TaskId} ({Title}); the run pipeline is not wired yet.",
                workerId,
                work.TaskId,
                work.Title);
            return LoopOutcome.RanTask(work);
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
