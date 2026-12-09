using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Hosted timer for the two safety sweeps that must not wait for a pool pass: expired-lease
/// recovery and the attempt-budget watchdog.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="SupervisorWorker"/> runs one bounded pool pass at a time and stays inside it until
/// every started pipeline finishes. A long run therefore used to delay every recovery sweep for its
/// whole duration, exactly when another worker's orphaned lease is waiting to be reclaimed. This
/// service owns the periodic timer instead, so the sweep runs every
/// <see cref="SupervisorOptions.RecoveryIntervalSeconds"/> regardless of an active pool pass.
/// </para>
/// <para>
/// The worker still performs one recovery and watchdog pass before its first claim at startup; this
/// timer only owns the periodic path, so there is no second periodic loop to race. Recovery is
/// idempotent and the queue transaction guards each lease, but the single periodic owner keeps the
/// board readable.
/// </para>
/// </remarks>
public sealed class SupervisorRecoveryTimer(
    SupervisorRecovery recovery,
    IOptions<SupervisorOptions> options,
    TimeProvider time,
    ILogger<SupervisorRecoveryTimer> logger,
    AttemptBudgetWatchdog? attemptWatchdog = null,
    SupervisorLeaseService? lease = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Validation rejects a non-positive value, but a direct Options.Create (tests, host-only
        // wiring) can bypass it. A PeriodicTimer needs a positive period, so clamp the same way the
        // worker clamps the poll interval.
        var interval = TimeSpan.FromSeconds(Math.Max(1, options.Value.RecoveryIntervalSeconds));
        logger.LogInformation(
            "Supervisor recovery timer started; reclaiming expired leases and sweeping the attempt budget every {RecoveryIntervalSeconds}s independently of the pool pass.",
            interval.TotalSeconds);

        using var timer = new PeriodicTimer(interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunOnceAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown while waiting for the next tick or inside a sweep.
        }
    }

    /// <summary>
    /// Runs one lease-recovery attempt and then the attempt-budget watchdog. Public so a test can
    /// drive the exact interval pass without waiting on the timer. Neither failure stops the host;
    /// both are logged and retried on the next interval.
    /// </summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        // Recovery and the attempt-budget sweep are scheduling work. Only the process that owns the
        // durable supervisor lease may run them; a passive instance waits for the lease timer.
        if (lease is { IsOwner: false })
        {
            logger.LogDebug(
                "Supervisor recovery timer skipped because this app instance is passive.");
            return;
        }

        try
        {
            await recovery.RecoverAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // SupervisorRecovery already logged and recorded the error; the watchdog still gets a
            // chance to make an unclaimable row visible.
            logger.LogWarning(
                ex,
                "Supervisor lease recovery failed on the recovery timer; the next interval retries.");
        }

        await RunAttemptBudgetWatchdogAsync(cancellationToken);
    }

    private async Task RunAttemptBudgetWatchdogAsync(CancellationToken cancellationToken)
    {
        if (attemptWatchdog is null)
        {
            return;
        }

        try
        {
            await attemptWatchdog.EnforceAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Attempt-budget enforcement failed on the recovery timer; the next interval retries.");
        }
    }
}
