using AgentAtrium.Core.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Periodically settles temporary boosts. The durable row is the source of truth, so a restart
/// starts with the same active boosts and the first pass expires/completes exactly those whose
/// boundary or task-set snapshot is already terminal. Nothing here claims work; the supervisor
/// queue sees the status/expiry and stops new claims itself.
/// </summary>
public sealed class TemporaryBoostReaper(
    IServiceScopeFactory scopeFactory,
    TemporaryBoostAutoScheduler autoScheduler,
    TimeProvider time,
    ILogger<TemporaryBoostReaper> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Recover immediately after a restart instead of waiting one interval.
        await ReapAsync(stoppingToken);

        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await ReapAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task ReapAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<TemporaryBoostService>();
            var settled = await service.EvaluateAllAsync(
                TemporaryBoostActors.Reaper,
                cancellationToken);
            var ended = settled.Count(boost => !boost.IsActive);
            if (ended > 0)
            {
                logger.LogInformation(
                    "Temporary boost reaper settled {BoostCount} boost(s); their agents no longer contribute capacity.",
                    ended);
            }

            // The reaper is the bounded interval for auto boosts as well as the expiry path: settle
            // first (so an expired/stopped boost cannot gain agents), then staff the roles that still
            // have waiting work without an available agent.
            await autoScheduler.ReconcileAsync(TemporaryBoostActors.Reaper, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // A boost reaper failure must not stop the application; the next pass retries and the
            // durable row still carries the boundary.
            logger.LogWarning(ex, "Temporary boost reaper pass failed; retrying on the next interval.");
        }
    }
}
