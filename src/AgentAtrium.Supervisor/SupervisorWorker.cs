using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Hosts the supervisor loop: it ticks <see cref="SupervisorLoop.ExecuteOnceAsync"/> on the
/// configured poll interval and projects each outcome into <see cref="SupervisorState"/>.
/// There is no heartbeat-only path; a tick is a real loop decision.
/// </summary>
public sealed class SupervisorWorker(
    SupervisorLoop loop,
    SupervisorState state,
    IOptions<SupervisorOptions> options,
    TimeProvider time,
    ILogger<SupervisorWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workerId = options.Value.WorkerId;
        state.MarkAlive(workerId);
        logger.LogInformation(
            "Supervisor {WorkerId} started; polling every {PollIntervalSeconds}s.",
            workerId,
            options.Value.PollIntervalSeconds);

        using var timer = new PeriodicTimer(
            TimeSpan.FromSeconds(Math.Max(1, options.Value.PollIntervalSeconds)),
            time);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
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
                    // poll retries; M2.12 turns repeated failures into a project-loop stop.
                    logger.LogError(ex, "Supervisor tick failed; retrying on the next poll.");
                    state.Tick();
                    state.SetStatus("error");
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
