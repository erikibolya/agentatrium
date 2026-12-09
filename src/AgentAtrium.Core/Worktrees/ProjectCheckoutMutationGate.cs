namespace AgentAtrium.Core.Worktrees;

/// <summary>
/// Process-wide serialization for mutations of a project's shared checkout. The review merge and
/// the explicit sync/repair action are both writers of the same checkout; if they overlap, one can
/// leave the other with a partially applied merge. Every mutation of the shared checkout must take
/// this gate, so there is exactly one writer at a time in the process.
/// </summary>
public static class ProjectCheckoutMutationGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>
    /// Waits for the checkout gate and returns a lease that releases it. Dispose the lease in a
    /// <c>using</c> block; a second dispose is a no-op.
    /// </summary>
    public static async Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Lease();
    }

    private sealed class Lease : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Gate.Release();
            }
        }
    }
}
