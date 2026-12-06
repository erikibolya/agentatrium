using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Polls <see cref="AutonomySessionRunner"/> on the autonomy interval. The worker is only a clock:
/// every decision is made by the runner from durable rows and the injected <see cref="TimeProvider"/>.
/// </summary>
public sealed class AutonomySessionWorker(
    AutonomySessionRunner runner,
    IOptions<AutonomyOptions> options,
    TimeProvider time,
    ILogger<AutonomySessionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, options.Value.TickSeconds));
        logger.LogInformation(
            "Autonomy scheduler started; resolving occurrences and sessions every {IntervalSeconds}s.",
            interval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await runner.TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Autonomy scheduler tick failed; retrying on the next interval.");
            }

            try
            {
                await Task.Delay(interval, time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        logger.LogInformation("Autonomy scheduler stopped.");
    }
}
