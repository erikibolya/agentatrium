using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Restarts loops that stopped only because their queue was empty once new work appears. A human
/// Stop, a budget, a deadline or a repeated-failure stop is never overridden; those are deliberate
/// safety gates. This is what makes a project's loop effectively continuous without a human
/// pressing Start after every task.
/// </summary>
public sealed class SupervisorKeepAlive(
    IDbContextFactory<AtriumDbContext> factory,
    ProjectLoopStore loops,
    TimeProvider time,
    ILogger<SupervisorKeepAlive> logger,
    ITaskQueue? queue = null,
    SupervisorScheduleStore? schedules = null)
{
    private readonly ITaskQueue _queue = queue ?? new DapperTaskQueue(factory, time);

    /// <summary>Restarts eligible empty loops and returns how many transitioned to Running.</summary>
    public async Task<int> RestartAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();

        var projectIds = await db.Projects
            .AsNoTracking()
            .Where(project =>
                project.ArchivedAt == null &&
                db.TaskItems.Any(task =>
                    task.ProjectId == project.Id &&
                    ((task.Status == WorkItemStatus.Ready && task.AgentAttempts < task.MaxAttempts) ||
                     task.Status == WorkItemStatus.Review)))
            .OrderBy(project => project.CreatedAt)
            .ThenBy(project => project.Id)
            .Select(project => project.Id)
            .ToListAsync(cancellationToken);

        var restarted = 0;
        foreach (var projectId in projectIds)
        {
            var loop = await loops.GetOrCreateAsync(projectId, cancellationToken);
            if (loop.Status == LoopStatus.Running)
            {
                continue;
            }

            // Only a system empty-queue stop (or a fresh project) is eligible. A human stop,
            // budget/deadline gate and repeated failure remain stopped until a human acts.
            if (loop.StopReason is not (null or LoopStopReason.QueueEmpty))
            {
                continue;
            }

            // Working hours are a start gate, not only a periodic pause. Without this check a
            // stopped/QueueEmpty loop is restarted when a task arrives outside the window, starts
            // work, and is paused again by the schedule's next 45-second tick.
            if (schedules is not null &&
                !await schedules.IsWithinEffectiveWindowAsync(projectId, now, cancellationToken))
            {
                logger.LogDebug(
                    "Kept project {ProjectId} stopped because the current instant is outside its working hours.",
                    projectId);
                continue;
            }

            // A restart resets StartedAt/DeadlineAt, so it is allowed only when the very next tick
            // has a branch that can progress: claimable Ready work under the exact claim predicate,
            // or a Review task the policy can advance. A dependency, scope, backoff, hire or full
            // worker lane is a wait, not a reason to reset the loop's safety clocks; an archived
            // project is never started.
            if (!await ProjectWorkAvailability.HasProgressableWorkAsync(
                    factory,
                    _queue,
                    projectId,
                    now,
                    cancellationToken))
            {
                continue;
            }

            var result = await loops.StartAsync(
                projectId,
                ProjectLoopActors.Supervisor,
                now,
                cancellationToken);
            if (result.Outcome == ProjectLoopTransitionOutcome.Changed)
            {
                restarted++;
                logger.LogInformation(
                    "Restarted project {ProjectId} loop because progressable work appeared while it was stopped with {StopReason}.",
                    projectId,
                    loop.StopReason?.ToString() ?? "no stop reason");
            }
        }

        return restarted;
    }
}
