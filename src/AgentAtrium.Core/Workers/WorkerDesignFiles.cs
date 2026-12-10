using AgentAtrium.Core.Design;

namespace AgentAtrium.Core.Workers;

/// <summary>
/// Writes the materialized approved-design reference folder into a worker-owned worktree. The
/// server never mounts a worker checkout, so this is the worker transport seam. Local runs write
/// the files directly and never call it.
/// </summary>
public interface IWorkerDesignFiles
{
    Task WriteAsync(
        Guid workerId,
        string approvedPath,
        IReadOnlyList<ApprovedDesignFile> files,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// No worker transport is configured. A worker-owned implementation run cannot receive the
/// approved reference copy; the materializer fails with an actionable message instead of silently
/// dropping the design contract.
/// </summary>
public sealed class NullWorkerDesignFiles : IWorkerDesignFiles
{
    public Task WriteAsync(
        Guid workerId,
        string approvedPath,
        IReadOnlyList<ApprovedDesignFile> files,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException(
            "No worker design-file transport is configured, so the approved design reference cannot be written to the worker worktree.");
}
