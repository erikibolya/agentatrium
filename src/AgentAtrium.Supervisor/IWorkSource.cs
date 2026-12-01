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
    /// Returns the next claimable item of <paramref name="projectId"/> for
    /// <paramref name="workerId"/>, or <see langword="null"/> when the queue has nothing this
    /// worker may take. The call must not block indefinitely.
    /// </summary>
    /// <remarks>
    /// The project scope is part of the contract. A real implementation filters by project in SQL;
    /// the loop additionally rejects an item whose <see cref="WorkItem.ProjectId"/> differs from
    /// the project it asked for, logs the violation and neither claims nor stops anything. This
    /// keeps a bug in a future work source from running a task against the wrong repository, or
    /// from stopping a project because another project's queue was empty.
    /// </remarks>
    Task<WorkItem?> TryGetNextAsync(
        Guid projectId,
        string workerId,
        CancellationToken cancellationToken = default);
}

/// <summary>Work source for the loop skeleton: there is never any work to take.</summary>
public sealed class EmptyWorkSource : IWorkSource
{
    public Task<WorkItem?> TryGetNextAsync(
        Guid projectId,
        string workerId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<WorkItem?>(null);
}
