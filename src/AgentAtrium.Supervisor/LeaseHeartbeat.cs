using AgentAtrium.Core.Queue;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Renews a task lease every <c>LeaseSeconds / 2</c> while a run is in flight.
/// </summary>
/// <remarks>
/// The loop is driven by <see cref="TimeProvider"/> through <c>Task.Delay</c>, so a test with a
/// manual clock can advance the interval without sleeping. <see cref="Token"/> is cancelled when
/// the caller cancels or a renewal fails; the executor passes it to every external call so a
/// lease that another worker may have recovered cannot keep running the agent. This class is not
/// disposable across threads beyond the executor's own await-using scope, and it is never shared
/// between runs.
/// </remarks>
public sealed class LeaseHeartbeat : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop;
    private readonly CancellationTokenSource _abort;
    private readonly Task _loop;
    private volatile bool _leaseLost;
    private Exception? _failure;

    public LeaseHeartbeat(
        TaskClaim claim,
        ITaskQueue queue,
        SupervisorOptions options,
        TimeProvider time,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _abort = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _loop = RunAsync(claim, queue, options, time, logger, _stop.Token);
    }

    /// <summary>True when a renewal returned false; the run must fail with <c>LeaseLost</c>.</summary>
    public bool LeaseLost => _leaseLost;

    /// <summary>An unexpected renewal error, if the loop faulted.</summary>
    public Exception? Failure => _failure;

    /// <summary>Cancelled when the caller stops the heartbeat or the lease is lost or faulted.</summary>
    public CancellationToken Token => _abort.Token;

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();

        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal disposal while the delay or a renewal was in flight.
        }

        _abort.Dispose();
        _stop.Dispose();
    }

    private async Task RunAsync(
        TaskClaim claim,
        ITaskQueue queue,
        SupervisorOptions options,
        TimeProvider time,
        ILogger logger,
        CancellationToken stop)
    {
        var lease = TimeSpan.FromSeconds(options.LeaseSeconds);
        var interval = TimeSpan.FromTicks(Math.Max(1, lease.Ticks / 2));

        try
        {
            while (true)
            {
                await Task.Delay(interval, time, stop).ConfigureAwait(false);

                if (!await queue.RenewAsync(claim, time.GetUtcNow() + lease, stop).ConfigureAwait(false))
                {
                    _leaseLost = true;
                    logger.LogWarning(
                        "Lease for task {TaskId} attempt {Attempt} was lost; aborting the run.",
                        claim.TaskId,
                        claim.Attempt);
                    _abort.Cancel();
                    return;
                }

                logger.LogDebug(
                    "Renewed lease for task {TaskId} attempt {Attempt} until {LeaseUntil}.",
                    claim.TaskId,
                    claim.Attempt,
                    time.GetUtcNow() + lease);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The executor finished or the caller cancelled.
        }
        catch (Exception ex)
        {
            _failure = ex;
            logger.LogError(ex, "Lease heartbeat failed for task {TaskId}.", claim.TaskId);
            _abort.Cancel();
        }
    }
}
