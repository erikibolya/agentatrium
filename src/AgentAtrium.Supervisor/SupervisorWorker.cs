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
public sealed class SupervisorWorker(
    SupervisorLoop loop,
    SupervisorState state,
    SupervisorSignal signal,
    SupervisorEvents events,
    IOptions<SupervisorOptions> options,
    TimeProvider time,
    ILogger<SupervisorWorker> logger) : BackgroundService
{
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
                    await TickAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    // Normal shutdown in the middle of a tick.
                    break;
                }
                catch (Exception ex)
                {
                    // A transient database or work-source failure must not kill the host. The next
                    // poll retries; M2.12b turns repeated failures into a project-loop stop.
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
    /// Runs exactly one loop tick and updates <see cref="SupervisorState"/>. Public so tests can
    /// drive a tick without sleeping and a future admin action can request one.
    /// </summary>
    public async Task<LoopOutcome> TickAsync(CancellationToken cancellationToken = default)
    {
        state.MarkAlive(options.Value.WorkerId);
        state.Tick();

        var outcome = await loop.ExecuteOnceAsync(cancellationToken);

        state.SetStatus(StatusFor(outcome), outcome.Work?.TaskId);
        events.NotifyChanged();
        return outcome;
    }

    private static string StatusFor(LoopOutcome outcome) => outcome.Kind switch
    {
        LoopOutcomeKind.RanTask => "running",
        LoopOutcomeKind.NoWork => "waiting",
        LoopOutcomeKind.Stopped => $"stopped ({outcome.StopReason})",
        _ => "idle"
    };
}
