using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Reclaims expired task leases for every project. It is the supervisor's only caller of
/// <see cref="ITaskQueue.RecoverExpiredAsync"/>: the queue owns the transaction that fails the
/// orphan run, expires its pending approvals and requeues or blocks the task.
/// </summary>
/// <remarks>
/// <para>
/// The worker runs this once before its first claim. The periodic pass on
/// <see cref="SupervisorOptions.RecoveryIntervalSeconds"/> belongs to
/// <see cref="SupervisorRecoveryTimer"/>, a separate hosted timer, so a long pool pass cannot delay
/// it. The timer is independent of the project loop status, so a crash or restart cannot leave a
/// task Running forever even when a human stopped the loop. A failure is recorded in
/// <see cref="SupervisorState"/>, logged and rethrown; the caller keeps running and the next
/// interval retries.
/// </para>
/// <para>
/// The project is resolved through <see cref="SupervisorProjectSelector"/>, the same selection the
/// loop uses. Recovery never touches another project's leases.
/// </para>
/// </remarks>
public sealed class SupervisorRecovery(
    IDbContextFactory<AtriumDbContext> factory,
    ITaskQueue queue,
    SupervisorState state,
    SupervisorEvents events,
    TimeProvider time,
    ILogger<SupervisorRecovery> logger)
{
    /// <summary>
    /// Reclaims expired leases in the supervised project and records the attempt in the in-memory
    /// worker state. The method throws on a queue or database failure; the caller decides whether
    /// that is fatal (it never is for the worker).
    /// </summary>
    /// <returns>The number of expired leases recovered; zero when no project exists or none expired.</returns>
    public async Task<int> RecoverAsync(CancellationToken cancellationToken = default)
    {
        // The cutoff is the tick time, not the completion time: a lease that expires while this
        // transaction runs stays for the next interval instead of being taken with a moving target.
        var now = time.GetUtcNow();
        IReadOnlyList<Guid> projectIds = [];

        state.BeginRecovery();
        events.NotifyChanged();

        try
        {
            projectIds = await SupervisorProjectSelector.FindProjectIdsAsync(factory, cancellationToken);

            if (projectIds.Count == 0)
            {
                state.CompleteRecovery(now, 0);
                logger.LogDebug("Lease recovery found no project; nothing to recover.");
                return 0;
            }

            // Recovery is per project and independent of its loop status. A stopped or paused
            // project can still hold an expired lease from a crashed run.
            var recovered = 0;
            foreach (var projectId in projectIds)
            {
                recovered += await queue.RecoverExpiredAsync(projectId, now, cancellationToken);
            }

            state.CompleteRecovery(now, recovered);

            if (recovered > 0)
            {
                logger.LogInformation(
                    "Lease recovery reclaimed {RecoveredCount} expired task lease(s) across {ProjectCount} project(s) at {Now}.",
                    recovered,
                    projectIds.Count,
                    now);
            }
            else
            {
                logger.LogDebug(
                    "Lease recovery found no expired lease across {ProjectCount} project(s) at {Now}.",
                    projectIds.Count,
                    now);
            }

            return recovered;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown is not a recovery failure: restore the previous worker status without
            // recording an error the board would have to explain.
            state.CancelRecovery();
            throw;
        }
        catch (Exception ex)
        {
            // The state must not stay at "recovering" when the queue fails. Keep the last count
            // and time and expose the error; the worker stays alive and retries on its timer.
            state.FailRecovery(now, ex.Message);
            logger.LogError(
                ex,
                "Lease recovery for {ProjectCount} project(s) failed at {Now}; the supervisor stays alive and retries on the next recovery interval.",
                projectIds.Count,
                now);
            throw;
        }
        finally
        {
            events.NotifyChanged();
        }
    }
}
