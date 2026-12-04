using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Reviews;

/// <summary>A local screenshot captured from a run worktree for visual review.</summary>
public sealed record ReviewScreenshot(
    string FileName,
    string Title,
    string Caption,
    string ContentType,
    long ByteLength);

/// <summary>A resolved screenshot file ready to be streamed by the review evidence endpoint.</summary>
public sealed record ReviewScreenshotFile(
    string Path,
    string ContentType,
    long ByteLength);

/// <summary>The optional manifest a Builder writes next to its screenshots.</summary>
public sealed record ReviewEvidenceManifest
{
    public IReadOnlyList<ReviewEvidenceManifestItem> Items { get; init; } = [];
}

/// <summary>One screenshot entry in <c>.agentatrium/evidence/manifest.json</c>.</summary>
public sealed record ReviewEvidenceManifestItem
{
    public string File { get; init; } = string.Empty;
    public string? Title { get; init; }
    public string? Caption { get; init; }
}

/// <summary>
/// Prepares the per-run evidence folder, captures screenshots before the worktree is pruned and
/// serves them to the review UI. The source lives inside the run worktree; the durable copy lives
/// under the project's ignored <c>.atrium/evidence</c> directory.
/// </summary>
public sealed class NullReviewEvidenceStore : IReviewEvidenceStore
{
    public Task<string> PrepareAsync(string worktreePath, CancellationToken cancellationToken = default) =>
        Task.FromResult(Path.Combine(worktreePath, ".agentatrium", "evidence"));

    public Task<IReadOnlyList<ReviewScreenshot>> CaptureAsync(
        Run run,
        Project project,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ReviewScreenshot>>([]);

    public Task<IReadOnlyList<ReviewScreenshot>> ListAsync(
        string repoPath,
        Guid runId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ReviewScreenshot>>([]);

    public Task<ReviewScreenshotFile?> OpenAsync(
        string repoPath,
        Guid runId,
        string fileName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<ReviewScreenshotFile?>(null);
}

public interface IReviewEvidenceStore
{
    /// <summary>
    /// Creates the ignored <c>.agentatrium/evidence</c> folder in a worktree and returns its path.
    /// The folder is self-ignoring, so screenshots never make the worktree dirty.
    /// </summary>
    Task<string> PrepareAsync(string worktreePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Copies the builder's screenshots and normalized captions into the project's durable
    /// evidence store. Missing or unreadable source evidence yields an empty list, never an error.
    /// </summary>
    Task<IReadOnlyList<ReviewScreenshot>> CaptureAsync(
        Run run,
        Project project,
        CancellationToken cancellationToken = default);

    /// <summary>Reads the durable screenshots of a run, newest capture first in manifest order.</summary>
    Task<IReadOnlyList<ReviewScreenshot>> ListAsync(
        string repoPath,
        Guid runId,
        CancellationToken cancellationToken = default);

    /// <summary>Opens one captured screenshot after validating that it stays inside the store.</summary>
    Task<ReviewScreenshotFile?> OpenAsync(
        string repoPath,
        Guid runId,
        string fileName,
        CancellationToken cancellationToken = default);
}
