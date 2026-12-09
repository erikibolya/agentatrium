using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Services;

/// <summary>Bounded timer settings for the in-process platform maintenance loop.</summary>
public sealed class PlatformMaintenanceOptions
{
    public const string SectionName = "PlatformMaintenance";

    /// <summary>How often the maintenance pass runs. Default 60 seconds.</summary>
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>
    /// Delay before the first pass so database initialization and startup recovery settle first.
    /// Default 10 seconds; zero starts immediately.
    /// </summary>
    public int InitialDelaySeconds { get; set; } = 10;
}

/// <summary>
/// The in-process replacement for a local watchdog script. It runs the platform maintenance
/// coordinator on a bounded timer: loop recovery and stale worker-command cleanup for every active
/// worker project. The coordinator also owns the worker health read, which the board and API use
/// directly; this hosted service does not perform that read itself. Every duty is idempotent, so a
/// missed or repeated tick cannot duplicate a transition or an audit row.
/// </summary>
public sealed class PlatformMaintenanceService(
    PlatformMaintenanceCoordinator coordinator,
    IOptions<PlatformMaintenanceOptions> options,
    TimeProvider time,
    ILogger<PlatformMaintenanceService> logger) : BackgroundService
{
    /// <summary>Runs one pass without the timer. Public so a test or an operator action can drive it.</summary>
    public Task<PlatformMaintenanceTickResult> RunOnceAsync(
        CancellationToken cancellationToken = default) =>
        coordinator.RunTickAsync(cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (settings.InitialDelaySeconds > 0)
        {
            await Task.Delay(
                TimeSpan.FromSeconds(settings.InitialDelaySeconds),
                time,
                stoppingToken);
        }

        using var timer = new PeriodicTimer(
            TimeSpan.FromSeconds(Math.Max(1, settings.IntervalSeconds)),
            time);

        do
        {
            await TryRunTickAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task TryRunTickAsync(CancellationToken stoppingToken)
    {
        try
        {
            var result = await coordinator.RunTickAsync(stoppingToken);
            if (result.LoopsRecovered > 0 ||
                result.LoopsNeedingAttention > 0 ||
                result.StaleCommandsFailed > 0)
            {
                logger.LogInformation(
                    "Platform maintenance checked {Projects} project(s), recovered {Recovered} loop(s), flagged {Attention} for attention and failed {Commands} stale worker command(s).",
                    result.ProjectsChecked,
                    result.LoopsRecovered,
                    result.LoopsNeedingAttention,
                    result.StaleCommandsFailed);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A database outage must not kill the host. The next tick retries; every action is
            // guarded by durable state and an idempotency key.
            logger.LogError(
                ex,
                "Platform maintenance failed; the host stays alive and retries on the next timer tick.");
        }
    }
}
