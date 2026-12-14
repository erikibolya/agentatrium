using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Sweeps every non-archived project for rows that can never be claimed because their normal
/// agent attempt budget is spent, and moves them to <c>Blocked</c> with
/// <see cref="AgentAtrium.Core.Domain.TaskStopReason.MaxAttempts"/>.
/// </summary>
/// <remarks>
/// <para>
/// The lifecycle already blocks a task when its own failure spends the last attempt, and the claim
/// predicate already refuses an exhausted Ready row. This watchdog closes the remaining window:
/// legacy or hand-repaired data, a writer that requeued without checking the budget, or a stale
/// Running row whose run and lease are gone. Leaving such a row Ready is the worst state because
/// the queue silently skips it: the board looks idle, the loop can stop <c>QueueEmpty</c>, and the
/// human sees no Needs Attention card and no Retry.
/// </para>
/// <para>
/// It runs independently of the project loop status (like lease recovery), once before the first
/// claim through <see cref="SupervisorWorker.RunStartupAsync"/> and then from the hosted
/// <see cref="SupervisorRecoveryTimer"/> and every pool pass. It never changes a live <c>Running</c>
/// row: the final allowed attempt is allowed to finish, and its failure is what applies the block.
/// It also never rewrites <c>Attempts</c>; that monotonic claim sequence may be above
/// <c>MaxAttempts</c> after infrastructure retries and is not the agent budget.
/// </para>
/// </remarks>
public sealed class AttemptBudgetWatchdog(
    IDbContextFactory<AtriumDbContext> factory,
    ITaskQueue queue,
    TimeProvider time,
    ILogger<AttemptBudgetWatchdog> logger)
{
    /// <summary>
    /// Blocks every exhausted task in every non-archived project and returns how many rows changed.
    /// A queue failure is logged and rethrown; the worker keeps running and retries on the next
    /// pass, exactly like lease recovery.
    /// </summary>
    public async Task<int> EnforceAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var projectIds = await SupervisorProjectSelector.FindProjectIdsAsync(factory, cancellationToken);

        var blocked = 0;
        foreach (var projectId in projectIds)
        {
            blocked += await queue.EnforceAttemptBudgetAsync(projectId, now, cancellationToken);
        }

        if (blocked > 0)
        {
            logger.LogWarning(
                "The attempt-budget watchdog blocked {BlockedCount} task(s) across {ProjectCount} project(s) because their agent attempt budget was exhausted. They are visible in Needs Attention with a Retry action.",
                blocked,
                projectIds.Count);
        }
        else
        {
            logger.LogDebug(
                "The attempt-budget watchdog found no exhausted task across {ProjectCount} project(s).",
                projectIds.Count);
        }

        return blocked;
    }
}
