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
/// A tick that ran a task is followed immediately by another tick, so a queue with several ready
/// tasks drains without waiting a poll interval per task. The burst is bounded by
/// <see cref="MaxTicksPerWake"/> and yields between ticks: the queue claim is finite, but a broken
/// or fake work source that keeps reporting work must not spin the host. The periodic timer and
/// the control signal stay armed across the burst, so their normal behaviour resumes afterwards.
/// </remarks>
public sealed class SupervisorWorker(
    SupervisorLoop loop,
    SupervisorState state,
    SupervisorSignal signal,
    SupervisorEvents events,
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
            "Supervisor {WorkerId} started; polling every {PollIntervalSeconds}s and waking on control signals.",
            workerId,
            options.Value.PollIntervalSeconds);

        var pollInterval = TimeSpan.FromSeconds(Math.Max(1, options.Value.PollIntervalSeconds));

        // The periodic timer stays armed across signal wake-ups. Re-arming a one-shot timeout after
        // every tick would let a manual clock advance between the tick and the next wait, which
        // makes the worker miss a poll for a whole interval.
        using var timer = new PeriodicTimer(pollInterval, time);
        var pollTask = timer.WaitForNextTickAsync(stoppingToken).AsTask();

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                using var wakeCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var wakeTask = signal.WaitAsync(wakeCts.Token);
                var completed = await Task.WhenAny(pollTask, wakeTask);

                if (completed == pollTask)
                {
                    // The poll fired; release the signal waiter so the next iteration can register
                    // a fresh one instead of consuming a later signal through a stale wait.
                    wakeCts.Cancel();
                    await SupervisorSignal.ObserveCancellationAsync(wakeTask);
                    await pollTask;
                    pollTask = timer.WaitForNextTickAsync(stoppingToken).AsTask();
                }
                else
                {
                    // A control action woke us; the poll timer remains armed for the next interval.
                    await wakeTask;
                }

                try
                {
                    await TickBurstAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    // Normal shutdown in the middle of a tick.
                    break;
                }
                catch (Exception ex)
                {
                    // A transient database or work-source failure must not kill the host. The next
                    // poll retries; the stop gates on that tick still turn a persistent failure
                    // condition into a durable project-loop stop.
                    logger.LogError(ex, "Supervisor tick failed; retrying on the next poll or signal.");
                    state.Tick();
                    state.SetStatus("error");
                    events.NotifyChanged();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown while waiting for the next tick.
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
    /// Runs exactly one loop tick and updates <see cref="SupervisorState"/>. Public so tests can
    /// drive a tick without sleeping and a future admin action can request one.
    /// </summary>
    public async Task<LoopOutcome> TickAsync(CancellationToken cancellationToken = default)
    {
        state.MarkAlive(options.Value.WorkerId);
        state.Tick();

        var outcome = await loop.ExecuteOnceAsync(cancellationToken);

        // The loop clears the active task when the pipeline returns. A tick that ran a task is
        // reported as running, but no task is executing between ticks.
        state.SetStatus(StatusFor(outcome));
        events.NotifyChanged();
        return outcome;
    }

    private static string StatusFor(LoopOutcome outcome) => outcome.Kind switch
    {
        LoopOutcomeKind.RanTask => "running",
        LoopOutcomeKind.NoWork when outcome.NoWorkDetail is not null => "waiting for retry",
        LoopOutcomeKind.NoWork => "waiting",
        LoopOutcomeKind.Stopped => $"stopped ({outcome.StopReason})",
        _ => "idle"
    };
}
