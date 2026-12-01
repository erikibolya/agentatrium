namespace AgentAtrium.Supervisor;

/// <summary>One unit of work the supervisor may act on, already resolved to its project.</summary>
public sealed record WorkItem(Guid TaskId, Guid ProjectId, string Title);

/// <summary>
/// Seam between the loop policy and the durable queue. The M2.4 skeleton registers
/// <see cref="EmptyWorkSource"/>; the queue claim in M2.5 replaces it with a Postgres
/// <c>FOR UPDATE SKIP LOCKED</c> implementation without touching the loop.
/// </summary>
public interface IWorkSource
{
    /// <summary>
    /// Returns the next claimable item for <paramref name="workerId"/>, or <see langword="null"/>
    /// when the queue has nothing this worker may take. The call must not block indefinitely.
    /// </summary>
    Task<WorkItem?> TryGetNextAsync(string workerId, CancellationToken cancellationToken = default);
}

/// <summary>Work source for the loop skeleton: there is never any work to take.</summary>
public sealed class EmptyWorkSource : IWorkSource
{
    public Task<WorkItem?> TryGetNextAsync(string workerId, CancellationToken cancellationToken = default) =>
        Task.FromResult<WorkItem?>(null);
}
