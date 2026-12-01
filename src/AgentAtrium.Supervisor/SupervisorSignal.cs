namespace AgentAtrium.Supervisor;

/// <summary>
/// Wakes the supervisor worker between poll intervals. A signal is coalesced: at most one wake-up
/// is held, so a burst of Start/Pause/Resume/Stop actions still causes one extra tick.
/// </summary>
/// <remarks>
/// The worker keeps a <see cref="PeriodicTimer"/> armed for the poll interval and races it against
/// <see cref="WaitAsync(CancellationToken)"/>, so a signal takes effect before the next poll. The
/// timeout overload exists for callers that want a single bounded wait; its delay uses the
/// injected <see cref="TimeProvider"/>, so tests run on a manual clock without sleeping.
/// </remarks>
public sealed class SupervisorSignal(TimeProvider time) : IDisposable
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _signal = new(0, 1);

    /// <summary>Requests one immediate tick. Calling this while a signal is already pending does nothing.</summary>
    public void Signal()
    {
        lock (_gate)
        {
            if (_signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
    }

    /// <summary>
    /// Waits for a signal or for <paramref name="timeout"/> to elapse, whichever comes first.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when a signal woke the caller; <see langword="false"/> on timeout.
    /// </returns>
    /// <exception cref="OperationCanceledException">The caller cancelled the wait.</exception>
    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The timeout must be positive.");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var signalled = _signal.WaitAsync(linked.Token);
        var delay = Task.Delay(timeout, time, linked.Token);

        var completed = await Task.WhenAny(signalled, delay).ConfigureAwait(false);

        if (completed == signalled)
        {
            linked.Cancel();
            await signalled.ConfigureAwait(false);
            await ObserveCancellationAsync(delay).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }

        linked.Cancel();
        await ObserveCancellationAsync(signalled).ConfigureAwait(false);
        await delay.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return false;
    }

    /// <summary>Waits until <see cref="Signal"/> is called; cancellation ends the wait.</summary>
    public Task WaitAsync(CancellationToken cancellationToken = default) =>
        _signal.WaitAsync(cancellationToken);

    public void Dispose() => _signal.Dispose();

    internal static async Task ObserveCancellationAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The linked token cancels the losing wait; that is the expected path.
        }
    }
}
