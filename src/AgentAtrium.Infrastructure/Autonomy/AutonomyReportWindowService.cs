using AgentAtrium.Core.Autonomy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Infrastructure.Autonomy;

/// <summary>
/// Hosted safety net for end-of-window autonomy reports. It periodically finds sessions whose
/// window has ended and that still have no <c>window_end</c> report, then generates one, so a
/// session nobody reads is still reported. The sweep calls the same idempotent service a future
/// autonomy runner uses when it ends a session.
/// </summary>
public sealed class AutonomyReportWindowService(
    IServiceScopeFactory scopeFactory,
    ILogger<AutonomyReportWindowService> logger) : BackgroundService
{
    /// <summary>How often the host looks for sessions whose window has ended.</summary>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SweepInterval);
        try
        {
            do
            {
                await SweepAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }

    private async Task SweepAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var reports = scope.ServiceProvider.GetRequiredService<IAutonomyReportService>();
            var generated = await reports.GenerateDueWindowEndReportsAsync(cancellationToken);
            if (generated > 0)
            {
                logger.LogInformation(
                    "Generated {Count} end-of-window autonomy report(s).",
                    generated);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "The autonomy report window sweep failed; the next tick retries.");
        }
    }
}
