using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Runs the design-branch retention job on a bounded timer. The durable study row is the source of
/// truth, so a restart starts with the same retained branches and the first pass releases exactly
/// the ones whose implementation is terminal or whose window has expired.
/// </summary>
public sealed class DesignBranchCleanupWorker(
    IDesignBranchCleanupService cleanup,
    TimeProvider time,
    ILogger<DesignBranchCleanupWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RunAsync(stoppingToken);

        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            var cleaned = await cleanup.CleanupAsync(cancellationToken);
            if (cleaned > 0)
            {
                logger.LogInformation(
                    "Design branch retention released {Count} branch(es).",
                    cleaned);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // A cleanup failure must not stop the application; the durable rows still carry the
            // retention state and the next pass retries.
            logger.LogWarning(ex, "Design branch retention pass failed; retrying on the next interval.");
        }
    }
}
