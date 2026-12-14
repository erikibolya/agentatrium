namespace AgentAtrium.Core.Worktrees;

/// <summary>
/// Process-wide serialization for mutations of a project's shared checkout. The review merge, the
/// explicit sync/repair action and any other writer of the same checkout take this gate, so there is
/// exactly one writer at a time. In a multi-instance deployment the gate is constructed with the
/// durable supervisor lease authority, so a passive app process cannot mutate a checkout either.
/// </summary>
public sealed class ProjectCheckoutMutationGate
{
    /// <summary>The unrestricted gate used by direct test wiring and standalone services.</summary>
    public static ProjectCheckoutMutationGate Shared { get; } = new();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IWorktreeMutationAuthority? _authority;

    /// <summary>
    /// Creates a gate. Without an authority the gate serializes callers but does not restrict them;
    /// production DI supplies the supervisor lease as the authority.
    /// </summary>
    public ProjectCheckoutMutationGate(IWorktreeMutationAuthority? authority = null)
    {
        _authority = authority;
    }

    /// <summary>
    /// Whether this process may mutate a shared checkout. A passive app instance still serves the
    /// web UI and API, but it must not race the active supervisor's merge or sync.
    /// </summary>
    public bool CanMutate => _authority?.CanMutateProjectCheckout ?? true;

    /// <summary>
    /// Waits for the checkout gate and returns a lease that releases it. Dispose the lease in a
    /// <c>using</c> block; a second dispose is a no-op. Throws
    /// <see cref="WorktreeMutationNotPermittedException"/> when this process is passive.
    /// </summary>
    public async Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default)
    {
        if (!CanMutate)
        {
            throw new WorktreeMutationNotPermittedException();
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!CanMutate)
        {
            _gate.Release();
            throw new WorktreeMutationNotPermittedException();
        }

        return new Lease(_gate);
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                gate.Release();
            }
        }
    }
}

/// <summary>
/// The authority that decides whether this process may mutate a shared checkout. The supervisor
/// lease implements it; a process that does not currently own the scheduling lease is passive.
/// </summary>
public interface IWorktreeMutationAuthority
{
    bool CanMutateProjectCheckout { get; }
}

/// <summary>
/// Raised when a passive app instance tries to take the checkout mutation gate. Callers return a
/// typed conflict instead of starting a merge or sync that another process may also be running.
/// </summary>
public sealed class WorktreeMutationNotPermittedException()
    : InvalidOperationException(
        "This app instance is not the active supervisor; the shared project checkout was not mutated.");
