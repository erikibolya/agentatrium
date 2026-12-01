using AgentAtrium.Core.Queue;

namespace AgentAtrium.Supervisor;

/// <summary>One unit of work the supervisor may act on, already resolved to its project.</summary>
/// <param name="TaskId">The claimed task.</param>
/// <param name="ProjectId">The project the claim belongs to.</param>
/// <param name="Title">The task title, for logs and the supervisor state.</param>
/// <param name="Claim">
/// The durable claim the work source took. The loop executes exactly this claim; an item without
/// one is a work-source contract violation and is never executed.
/// </param>
public sealed record WorkItem(Guid TaskId, Guid ProjectId, string Title, TaskClaim? Claim = null);

/// <summary>
/// Seam between the loop policy and the durable queue. The production registration is
/// <see cref="QueueWorkSource"/>, which claims through <see cref="ITaskQueue"/>; tests and
/// host-only setups can replace it with <see cref="EmptyWorkSource"/> or a double.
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

/// <summary>Work source with nothing to take; used by tests and host-only DI setups.</summary>
public sealed class EmptyWorkSource : IWorkSource
{
    public Task<WorkItem?> TryGetNextAsync(
        Guid projectId,
        string workerId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<WorkItem?>(null);
}
