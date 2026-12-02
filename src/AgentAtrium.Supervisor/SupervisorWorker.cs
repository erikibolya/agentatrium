using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Hosts the supervisor loop: it ticks <see cref="SupervisorLoop.ExecuteOnceAsync"/> when the
/// poll interval elapses or when <see cref="SupervisorSignal"/> is raised by a loop control action,
/// and projects each outcome into <see cref="SupervisorState"/>. There is no heartbeat-only path;
/// a tick is a real loop decision.
/// </summary>
/// <remarks>
/// <para>
/// A tick that ran a task is followed immediately by another tick, so a queue with several ready
/// tasks drains without waiting a poll interval per task. The burst is bounded by
/// <see cref="MaxTicksPerWake"/> and yields between ticks: the queue claim is finite, but a broken
/// or fake work source that keeps reporting work must not spin the host. The periodic timer and
/// the control signal stay armed across the burst, so their normal behaviour resumes afterwards.
/// </para>
/// <para>
/// Lease recovery is independent of the loop. It runs once before the first claim and then on the
/// <see cref="SupervisorOptions.RecoveryIntervalSeconds"/> timer, even while the durable loop is
/// Paused or Stopped, so an expired lease from a crashed worker is reclaimed without a human
/// restarting the loop. Its failure is isolated from the tick path: the worker logs it, reports it
/// in <see cref="SupervisorState"/> and retries on the next interval.
/// </para>
/// </remarks>
public sealed class SupervisorWorker(
    SupervisorLoop loop,
    SupervisorRecovery recovery,
    SupervisorKeepAlive keepAlive,
    SupervisorState state,
    SupervisorSignal signal,
    SupervisorEvents events,
    IDbContextFactory<AtriumDbContext> factory,
    IOptions<SupervisorOptions> options,
    TimeProvider time,
    ILogger<SupervisorWorker> logger) : BackgroundService
{
    /// <summary>
    /// Maximum consecutive ticks after one poll or signal. Each tick claims at most one finite
    /// queue item; the bound is a safety net against a work source that never reports empty.
    /// </summary>
    public const int MaxTicksPerWake = 32;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workerId = options.Value.WorkerId;
        state.MarkAlive(workerId);
        logger.LogInformation(
            "Supervisor {WorkerId} started; polling every {PollIntervalSeconds}s, recovering leases every {RecoveryIntervalSeconds}s and waking on control signals.",
            workerId,
            options.Value.PollIntervalSeconds,
            options.Value.RecoveryIntervalSeconds);

        // Validation rejects a non-positive value, but a direct Options.Create (tests, host-only
        // wiring) can bypass it. A PeriodicTimer needs a positive period, so clamp the same way
        // the poll interval already is.
        var pollInterval = TimeSpan.FromSeconds(Math.Max(1, options.Value.PollIntervalSeconds));
        var recoveryInterval = TimeSpan.FromSeconds(Math.Max(1, options.Value.RecoveryIntervalSeconds));

        try
        {
            // Startup recovery happens before the first claim. A transient database failure is
            // logged and left to the periodic recovery timer instead of failing host startup.
            await RunRecoveryAsync(stoppingToken);

            // Both periodic timers stay armed across signal wake-ups. Re-arming a one-shot
            // timeout after every tick would let a manual clock advance between the tick and the
            // next wait, which makes the worker miss a poll for a whole interval.
            using var timer = new PeriodicTimer(pollInterval, time);
            using var recoveryTimer = new PeriodicTimer(recoveryInterval, time);
            var pollTask = timer.WaitForNextTickAsync(stoppingToken).AsTask();
            var recoveryTask = recoveryTimer.WaitForNextTickAsync(stoppingToken).AsTask();

            while (!stoppingToken.IsCancellationRequested)
            {
                using var wakeCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var wakeTask = signal.WaitAsync(wakeCts.Token);
                var completed = await Task.WhenAny(pollTask, recoveryTask, wakeTask);

                if (completed == pollTask)
                {
                    // The poll fired; release the signal waiter so the next iteration can register
                    // a fresh one instead of consuming a later signal through a stale wait.
                    wakeCts.Cancel();
                    await SupervisorSignal.ObserveCancellationAsync(wakeTask);
                    await pollTask;
                    pollTask = timer.WaitForNextTickAsync(stoppingToken).AsTask();
                    await RunTickBurstAsync(stoppingToken);
                }
                else if (completed == recoveryTask)
                {
                    // Lease recovery does not depend on the loop status. The signal waiter is
                    // released exactly as on a poll, and the recovery timer is re-armed before the
                    // attempt so a slow database call does not shorten the next interval.
                    wakeCts.Cancel();
                    await SupervisorSignal.ObserveCancellationAsync(wakeTask);
                    await recoveryTask;
                    recoveryTask = recoveryTimer.WaitForNextTickAsync(stoppingToken).AsTask();
                    await RunRecoveryAsync(stoppingToken);
                }
                else
                {
                    // A control action woke us; both timers remain armed for the next interval.
                    await wakeTask;
                    await RunTickBurstAsync(stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown while waiting for the next tick or recovery.
        }
        finally
        {
            state.MarkStopped();
            events.NotifyChanged();
            logger.LogInformation("Supervisor {WorkerId} stopped.", workerId);
        }
    }

    /// <summary>
    /// Ticks until the loop stops producing <see cref="LoopOutcomeKind.RanTask"/> ticks, with the
    /// burst bound. The first tick always runs; only a RanTask result queues another one.
    /// </summary>
    private async Task TickBurstAsync(CancellationToken stoppingToken)
    {
        var outcome = await TickAsync(stoppingToken);

        for (var tick = 1; tick < MaxTicksPerWake; tick++)
        {
            if (outcome.Kind != LoopOutcomeKind.RanTask || stoppingToken.IsCancellationRequested)
            {
                return;
            }

            // Yield so a long burst cannot monopolize the thread and control signals still get a
            // chance to be observed by the host.
            await Task.Yield();
            outcome = await TickAsync(stoppingToken);
        }

        if (outcome.Kind == LoopOutcomeKind.RanTask)
        {
            logger.LogInformation(
                "Supervisor {WorkerId} ran {MaxTicksPerWake} consecutive tasks; waiting for the next poll or signal before claiming again.",
                options.Value.WorkerId,
                MaxTicksPerWake);
        }
    }

    /// <summary>
    /// Runs one tick burst and converts a transient failure into an error report. Cancellation is
    /// the shutdown path and ends <see cref="ExecuteAsync"/>; any other exception is logged and
    /// retried on the next poll or signal so a database outage cannot kill the host.
    /// </summary>
    private async Task RunTickBurstAsync(CancellationToken stoppingToken)
    {
        try
        {
            await TickBurstAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Supervisor tick failed; retrying on the next poll or signal.");
            state.Tick();
            state.SetStatus("error");
            events.NotifyChanged();
        }
    }

    /// <summary>
    /// Runs one lease-recovery attempt. A queue or database failure has already been logged and
    /// recorded by <see cref="SupervisorRecovery"/>; the worker stays alive and retries on the next
    /// recovery interval. Cancellation is the shutdown path.
    /// </summary>
    private async Task RunRecoveryAsync(CancellationToken stoppingToken)
    {
        try
        {
            await recovery.RecoverAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            logger.LogWarning(
                "Supervisor lease recovery failed; the worker stays alive and retries on the next recovery interval.");
        }
    }

    /// <summary>
    /// Runs exactly one loop tick and updates <see cref="SupervisorState"/>. Public so tests can
    /// drive a tick without sleeping and a future admin action can request one.
    /// </summary>
    public async Task<LoopOutcome> TickAsync(CancellationToken cancellationToken = default)
    {
        state.MarkAlive(options.Value.WorkerId);
        state.Tick();

        // A loop that stopped only because its queue was empty is restarted as soon as work
        // appears. Human stops and budget/deadline/failure gates are never overridden.
        var restarted = await keepAlive.RestartAsync(cancellationToken);
        if (restarted > 0)
        {
            logger.LogInformation(
                "Supervisor {WorkerId} restarted {Count} stopped loop(s) because work appeared.",
                options.Value.WorkerId,
                restarted);
        }

        // Every project whose loop is Running is scheduled, oldest project first.
        var projectIds = await SupervisorProjectSelector.FindRunningProjectIdsAsync(
            factory,
            cancellationToken);
        var outcome = LoopOutcome.Idle;

        foreach (var projectId in projectIds)
        {
            var next = await loop.ExecuteOnceAsync(projectId, cancellationToken);
            outcome = Prefer(outcome, next);

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        // The loop clears the active task when the pipeline returns. A tick that ran a task is
        // reported as running, but no task is executing between ticks.
        state.SetStatus(StatusFor(outcome));
        events.NotifyChanged();
        return outcome;
    }

    /// <summary>
    /// Keeps the most informative outcome of a multi-project tick. A task that ran wins; otherwise
    /// a project that is waiting is a better global hint than one that just stopped its empty loop.
    /// </summary>
    private static LoopOutcome Prefer(LoopOutcome current, LoopOutcome next) =>
        Rank(next) > Rank(current) ? next : current;

    private static int Rank(LoopOutcome outcome) => outcome.Kind switch
    {
        LoopOutcomeKind.RanTask => 3,
        LoopOutcomeKind.NoWork => 2,
        LoopOutcomeKind.Stopped => 1,
        _ => 0
    };

    private static string StatusFor(LoopOutcome outcome) => outcome.Kind switch
    {
        LoopOutcomeKind.RanTask => "running",
        LoopOutcomeKind.NoWork when outcome.NoWorkDetail is not null => "waiting for retry",
        LoopOutcomeKind.NoWork => "waiting",
        LoopOutcomeKind.Stopped => $"stopped ({outcome.StopReason})",
        _ => "idle"
    };
}
