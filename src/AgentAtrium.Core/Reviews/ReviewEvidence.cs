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

/// <summary>
/// The outcome of one evidence capture. <see cref="Warning"/> is a human-readable notice when the
/// worker could not provide evidence; the review itself still runs.
/// </summary>
public sealed record ReviewEvidenceCapture(
    IReadOnlyList<ReviewScreenshot> Screenshots,
    string? Warning)
{
    public static ReviewEvidenceCapture Empty(string? warning = null) => new([], warning);
}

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

/// <summary>Shared limits for the evidence a builder may capture.</summary>
public static class ReviewEvidenceLimits
{
    public const int MaxFiles = 20;
    public const long MaxFileBytes = 5 * 1024 * 1024;
    public const long MaxTotalBytes = 25 * 1024 * 1024;
    public const string ManifestFileName = "manifest.json";

    /// <summary>
    /// The largest base64 text one maximum capture needs (three bytes become four characters),
    /// plus 1 MiB for the manifest and the JSON envelope. The worker completion transport must
    /// stay above this; <see cref="Workers.WorkerCommandLimits.CompletionBodyBytes"/> reserves a
    /// wide margin. A manifest larger than that margin is rejected as a typed oversize result
    /// instead of being silently dropped.
    /// </summary>
    public const long MaxBase64TransportBytes = ((MaxTotalBytes + 2) / 3 * 4) + (1024 * 1024);

    public static readonly string[] AllowedExtensions = [".png", ".jpg", ".jpeg", ".webp"];

    public static bool IsAllowedExtension(string path) =>
        AllowedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Builds the evidence folder path below a worktree, using the separator that belongs to the
    /// worktree path. The path may belong to another machine, so it must not use the host's <see
    /// cref="Path.DirectorySeparatorChar"/>.
    /// </summary>
    public static string EvidencePathUnder(string worktreePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreePath);

        var separator = worktreePath.Contains('\\')
            ? '\\'
            : worktreePath.Contains('/')
                ? '/'
                : Path.DirectorySeparatorChar;

        return worktreePath.TrimEnd('/', '\\')
            + separator
            + ".agentatrium"
            + separator
            + "evidence";
    }
}

/// <summary>Options for the server-managed evidence store.</summary>
public sealed class ReviewEvidenceOptions
{
    public const string SectionName = "Evidence";

    /// <summary>
    /// Root of the durable per-run evidence folders. When empty, the store uses a writable
    /// <c>AgentAtrium/evidence</c> folder in the user profile. Set this to a mounted volume in a
    /// container deployment so captured screenshots survive a container recreate.
    /// </summary>
    public string? RootPath { get; set; }

    public string ResolveRootPath()
    {
        if (!string.IsNullOrWhiteSpace(RootPath))
        {
            return Path.GetFullPath(RootPath);
        }

        // The application directory is not guaranteed writable in a container. The user profile
        // is writable on every supported host; a container deployment should point RootPath at a
        // mounted volume so evidence survives a container recreate.
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
        {
            local = Path.GetTempPath();
        }

        return Path.GetFullPath(Path.Combine(local, "AgentAtrium", "evidence"));
    }
}

/// <summary>
/// Prepares the per-run evidence folder and captures screenshots into the server-managed evidence
/// store. The source lives inside the run worktree on the worker; the durable copy lives below
/// <see cref="ReviewEvidenceOptions.RootPath"/> on the server.
/// </summary>
public sealed class NullReviewEvidenceStore : IReviewEvidenceStore
{
    public Task<string> PrepareAsync(
        string worktreePath,
        Guid? workerId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(ReviewEvidenceLimits.EvidencePathUnder(worktreePath));

    public Task<ReviewEvidenceCapture> CaptureAsync(
        Run run,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(ReviewEvidenceCapture.Empty());

    public Task<IReadOnlyList<ReviewScreenshot>> ListAsync(
        Guid runId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ReviewScreenshot>>([]);

    public Task<ReviewScreenshotFile?> OpenAsync(
        Guid runId,
        string fileName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<ReviewScreenshotFile?>(null);
}

public interface IReviewEvidenceStore
{
    /// <summary>
    /// Makes sure the ignored <c>.agentatrium/evidence</c> folder exists in the builder's worktree
    /// and returns its path. For a worker-owned run the worker creates it; the server only returns
    /// the worker-local path for the prompt and never touches that path itself.
    /// </summary>
    Task<string> PrepareAsync(
        string worktreePath,
        Guid? workerId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Copies the builder's screenshots and normalized captions into the server-managed evidence
    /// store. For a worker-owned run the worker uploads the bytes. Missing or unreadable evidence
    /// yields empty screenshots plus a warning, never an error.
    /// </summary>
    Task<ReviewEvidenceCapture> CaptureAsync(
        Run run,
        CancellationToken cancellationToken = default);

    /// <summary>Reads the durable screenshots of a run, newest capture first in manifest order.</summary>
    Task<IReadOnlyList<ReviewScreenshot>> ListAsync(
        Guid runId,
        CancellationToken cancellationToken = default);

    /// <summary>Opens one captured screenshot after validating that it stays inside the store.</summary>
    Task<ReviewScreenshotFile?> OpenAsync(
        Guid runId,
        string fileName,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The transport that reaches the worker-owned evidence folder. The server implementation sends
/// worker commands; hosts without workers use <see cref="NullWorkerEvidenceFiles"/>.
/// </summary>
public interface IWorkerEvidenceFiles
{
    Task PrepareAsync(
        Guid workerId,
        string evidencePath,
        CancellationToken cancellationToken = default);

    Task<AgentAtrium.Core.Workers.WorkerEvidenceSnapshot?> CaptureAsync(
        Guid workerId,
        string evidencePath,
        CancellationToken cancellationToken = default);
}

/// <summary>No worker transport is configured; worker-owned evidence cannot be captured.</summary>
public sealed class NullWorkerEvidenceFiles : IWorkerEvidenceFiles
{
    public Task PrepareAsync(
        Guid workerId,
        string evidencePath,
        CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<AgentAtrium.Core.Workers.WorkerEvidenceSnapshot?> CaptureAsync(
        Guid workerId,
        string evidencePath,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<AgentAtrium.Core.Workers.WorkerEvidenceSnapshot?>(null);
}
