using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The bounded live-preview TTL sweep. It stops preview instances whose expiry has passed even if
/// nobody opens the studio again; a start or stop call also enforces the TTL, so this job is a
/// safety net rather than the only fence. It never touches a session inside its TTL.
/// </summary>
public sealed class DesignPreviewReaper(
    IServiceScopeFactory scopes,
    ILogger<DesignPreviewReaper>? logger = null) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var previews = scope.ServiceProvider.GetRequiredService<IDesignPreviewService>();
                await previews.ExpireAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning(ex, "The design preview TTL sweep failed; the next pass retries.");
            }
        }
    }
}
