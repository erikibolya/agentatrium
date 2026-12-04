using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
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
    ILogger<SupervisorKeepAlive> logger)
{
    /// <summary>Restarts eligible empty loops and returns how many transitioned to Running.</summary>
    public async Task<int> RestartAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var projectIds = await db.Projects
            .AsNoTracking()
            .Where(project => db.TaskItems.Any(task =>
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

            var result = await loops.StartAsync(
                projectId,
                ProjectLoopActors.Supervisor,
                time.GetUtcNow(),
                cancellationToken);
            if (result.Outcome == ProjectLoopTransitionOutcome.Changed)
            {
                restarted++;
                logger.LogInformation(
                    "Restarted project {ProjectId} loop because claimable work appeared while it was stopped with {StopReason}.",
                    projectId,
                    loop.StopReason?.ToString() ?? "no stop reason");
            }
        }

        return restarted;
    }
}
