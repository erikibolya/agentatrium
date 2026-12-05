using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.Evidence;

/// <summary>
/// Filesystem implementation of the visual review evidence store.
/// </summary>
/// <remarks>
/// The Builder writes screenshots into <c>&lt;worktree&gt;/.agentatrium/evidence</c>. For a
/// worker-owned run the worker prepares that folder and later uploads its bytes over the command
/// bridge; the server never mounts or reaches the worker's checkout. Every capture is normalized
/// and written to a server-managed <c>&lt;root&gt;/&lt;run&gt;</c> folder, which is what the review
/// page and API read. Only flat, non-symlinked image files are accepted.
/// </remarks>
public sealed class ReviewEvidenceStore : IReviewEvidenceStore
{
    public const string SourceDirectoryName = ".agentatrium";
    public const string EvidenceDirectoryName = "evidence";
    public const string ManifestFileName = ReviewEvidenceLimits.ManifestFileName;
    public const int MaxFiles = ReviewEvidenceLimits.MaxFiles;
    public const long MaxFileBytes = ReviewEvidenceLimits.MaxFileBytes;
    public const long MaxTotalBytes = ReviewEvidenceLimits.MaxTotalBytes;
    public const int MaxTitleLength = 300;
    public const int MaxCaptionLength = 1000;

    private readonly ILogger<ReviewEvidenceStore> _logger;
    private readonly string _root;
    private readonly IWorkerEvidenceFiles _workerFiles;

    public ReviewEvidenceStore(
        ILogger<ReviewEvidenceStore> logger,
        IOptions<ReviewEvidenceOptions>? options = null,
        IWorkerEvidenceFiles? workerFiles = null)
    {
        _logger = logger;
        _root = (options?.Value ?? new ReviewEvidenceOptions()).ResolveRootPath();
        _workerFiles = workerFiles ?? new NullWorkerEvidenceFiles();
    }

    public async Task<string> PrepareAsync(
        string worktreePath,
        Guid? workerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreePath);
        cancellationToken.ThrowIfCancellationRequested();

        var evidence = ReviewEvidenceLimits.EvidencePathUnder(worktreePath);

        if (workerId is { } id)
        {
            // The worktree is on the worker. Ask it to create the folder; never create the
            // worker's host path on the app container.
            try
            {
                await _workerFiles.PrepareAsync(id, evidence, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    ex,
                    "The worker could not prepare the visual evidence folder {Evidence} in {Worktree}. The run continues.",
                    evidence,
                    worktreePath);
            }

            return evidence;
        }

        var atrium = Path.Combine(worktreePath, SourceDirectoryName);
        try
        {
            Directory.CreateDirectory(evidence);

            // A file inside the untracked directory ignores the whole directory, including itself,
            // so the builder's screenshots never appear as worktree changes.
            var ignore = Path.Combine(atrium, ".gitignore");
            if (!File.Exists(ignore))
            {
                File.WriteAllText(ignore, "*\n");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.LogWarning(ex, "Could not prepare the review evidence directory in {Worktree}.", worktreePath);
        }

        return evidence;
    }

    public async Task<ReviewEvidenceCapture> CaptureAsync(
        Run run,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);

        if (string.IsNullOrWhiteSpace(run.WorktreePath))
        {
            return await PreviousAsync(run.Id, null, cancellationToken);
        }

        var source = ReviewEvidenceLimits.EvidencePathUnder(run.WorktreePath);

        if (run.WorkerId is { } workerId)
        {
            return await CaptureFromWorkerAsync(run, workerId, source, cancellationToken);
        }

        if (!Directory.Exists(source))
        {
            // A repeated capture should not erase a good previous copy.
            return await PreviousAsync(run.Id, null, cancellationToken);
        }

        IReadOnlyList<SourceImage> images;
        try
        {
            images = ReadLocalSourceImages(source, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var warning = "The run's visual evidence could not be read: " + ex.Message;
            _logger.LogWarning(ex, "Could not read visual evidence from {Source}.", source);
            return await PreviousAsync(run.Id, warning, cancellationToken);
        }

        return await StoreAsync(run.Id, images, ReadManifestText(source), null, cancellationToken);
    }

    public Task<IReadOnlyList<ReviewScreenshot>> ListAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var directory = GetRunDirectory(runId);
        if (!Directory.Exists(directory))
        {
            return Task.FromResult<IReadOnlyList<ReviewScreenshot>>([]);
        }

        var manifest = ReadManifest(directory);
        if (manifest is null)
        {
            return Task.FromResult(ReadUnmanifested(directory));
        }

        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ReviewScreenshot>();
        foreach (var item in manifest.Items)
        {
            var fileName = Path.GetFileName(item.File ?? string.Empty);
            if (fileName.Length == 0 || !known.Add(fileName))
            {
                continue;
            }

            var path = Path.Combine(directory, fileName);
            if (!IsAllowedFile(path))
            {
                continue;
            }

            var info = new FileInfo(path);
            result.Add(new ReviewScreenshot(
                fileName,
                CleanTitle(item.Title, fileName),
                CleanCaption(item.Caption),
                ContentTypeFor(fileName),
                info.Length));
        }

        // A manifest can be older than a hand-dropped image. Show the extra images too.
        foreach (var extra in ReadUnmanifested(directory))
        {
            if (known.Add(extra.FileName))
            {
                result.Add(extra);
            }
        }

        return Task.FromResult<IReadOnlyList<ReviewScreenshot>>(result);
    }

    public Task<ReviewScreenshotFile?> OpenAsync(
        Guid runId,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(fileName) ||
            !string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal) ||
            !IsAllowedExtension(fileName))
        {
            return Task.FromResult<ReviewScreenshotFile?>(null);
        }

        var directory = GetRunDirectory(runId);
        var path = Path.GetFullPath(Path.Combine(directory, fileName));
        if (!IsInside(directory, path) || !IsAllowedFile(path))
        {
            return Task.FromResult<ReviewScreenshotFile?>(null);
        }

        var info = new FileInfo(path);
        return Task.FromResult<ReviewScreenshotFile?>(
            new ReviewScreenshotFile(path, ContentTypeFor(fileName), info.Length));
    }

    private async Task<ReviewEvidenceCapture> CaptureFromWorkerAsync(
        Run run,
        Guid workerId,
        string source,
        CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await _workerFiles.CaptureAsync(workerId, source, cancellationToken);
            if (snapshot is null || snapshot.Files.Count == 0)
            {
                return await PreviousAsync(run.Id, null, cancellationToken);
            }

            var images = ReadSnapshotImages(snapshot, out var readWarning);
            return await StoreAsync(run.Id, images, snapshot.ManifestJson, readWarning, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var warning =
                "The worker could not provide visual evidence for this run: " + ex.Message;
            _logger.LogWarning(
                ex,
                "The worker could not provide visual evidence for run {RunId} from {Source}. The review continues without a new capture.",
                run.Id,
                source);
            return await PreviousAsync(run.Id, warning, cancellationToken);
        }
    }

    private async Task<ReviewEvidenceCapture> PreviousAsync(
        Guid runId,
        string? warning,
        CancellationToken cancellationToken) =>
        new(await ListAsync(runId, cancellationToken), warning);

    private async Task<ReviewEvidenceCapture> StoreAsync(
        Guid runId,
        IReadOnlyList<SourceImage> images,
        string? manifestJson,
        string? warning,
        CancellationToken cancellationToken)
    {
        if (images.Count == 0)
        {
            return await PreviousAsync(runId, warning, cancellationToken);
        }

        var manifest = ParseManifest(manifestJson);
        var captions = new Dictionary<string, ReviewEvidenceManifestItem>(StringComparer.OrdinalIgnoreCase);
        var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in manifest?.Items ?? [])
        {
            var file = Path.GetFileName(item.File ?? string.Empty);
            if (file.Length == 0 || captions.ContainsKey(file))
            {
                continue;
            }

            order[file] = order.Count;
            captions[file] = item;
        }

        // Follow the builder's manifest order; unlisted images come last in stable name order.
        images = images
            .OrderBy(image => order.TryGetValue(image.Name, out var position) ? position : int.MaxValue)
            .ThenBy(image => image.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var target = GetRunDirectory(runId);
        try
        {
            EnsureRoot();
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }

            Directory.CreateDirectory(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.LogWarning(ex, "Could not prepare the durable evidence directory {Target}.", target);
            return await PreviousAsync(
                runId,
                "The server could not store the run's visual evidence: " + ex.Message,
                cancellationToken);
        }

        var captured = new List<ReviewScreenshot>(images.Count);
        for (var index = 0; index < images.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var image = images[index];
            captions.TryGetValue(image.Name, out var caption);
            var title = CleanTitle(caption?.Title, image.Name);
            var body = CleanCaption(caption?.Caption);
            var storedName = StoredFileName(index, image.Name);
            var destination = Path.Combine(target, storedName);

            try
            {
                await File.WriteAllBytesAsync(destination, image.Bytes, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not store review evidence {Name} in {Target}.", image.Name, target);
                continue;
            }

            captured.Add(new ReviewScreenshot(
                storedName,
                title,
                body,
                ContentTypeFor(storedName),
                image.Bytes.Length));
        }

        var normalized = new ReviewEvidenceManifest
        {
            Items = captured
                .Select(item => new ReviewEvidenceManifestItem
                {
                    File = item.FileName,
                    Title = item.Title,
                    Caption = item.Caption.Length == 0 ? null : item.Caption
                })
                .ToArray()
        };

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(target, ManifestFileName),
                ReviewJson.Serialize(normalized),
                cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not write the normalized evidence manifest to {Target}.", target);
        }

        _logger.LogInformation(
            "Captured {Count} review screenshot(s) for run {RunId} into {Target}.",
            captured.Count,
            runId,
            target);

        return new ReviewEvidenceCapture(captured, warning);
    }

    private string GetRunDirectory(Guid runId) =>
        Path.Combine(_root, runId.ToString("N"));

    private void EnsureRoot()
    {
        Directory.CreateDirectory(_root);
        var ignore = Path.Combine(_root, ".gitignore");
        if (!File.Exists(ignore))
        {
            File.WriteAllText(ignore, "*\n");
        }
    }

    private static IReadOnlyList<SourceImage> ReadLocalSourceImages(
        string source,
        CancellationToken cancellationToken)
    {
        var result = new List<SourceImage>();
        long total = 0;

        foreach (var path in Directory.EnumerateFiles(source)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Count >= MaxFiles)
            {
                break;
            }

            if (!IsAllowedFile(path))
            {
                continue;
            }

            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxFileBytes || total + info.Length > MaxTotalBytes)
            {
                continue;
            }

            try
            {
                var bytes = File.ReadAllBytes(path);
                total += bytes.Length;
                result.Add(new SourceImage(info.Name, bytes));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // One unreadable image must not hide the rest.
            }
        }

        return result;
    }

    private static IReadOnlyList<SourceImage> ReadSnapshotImages(
        AgentAtrium.Core.Workers.WorkerEvidenceSnapshot snapshot,
        out string? warning)
    {
        warning = null;
        var result = new List<SourceImage>();
        long total = 0;

        foreach (var file in snapshot.Files)
        {
            if (result.Count >= MaxFiles)
            {
                warning = $"Only the first {MaxFiles} visual evidence files were stored.";
                break;
            }

            var name = Path.GetFileName(file.FileName);
            if (name.Length == 0 ||
                !string.Equals(name, file.FileName, StringComparison.Ordinal) ||
                !IsAllowedExtension(name) ||
                file.ByteLength <= 0 ||
                file.ByteLength > MaxFileBytes ||
                total + file.ByteLength > MaxTotalBytes)
            {
                continue;
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(file.Base64);
            }
            catch (FormatException)
            {
                continue;
            }

            if (bytes.Length == 0 || bytes.Length > MaxFileBytes || total + bytes.Length > MaxTotalBytes)
            {
                continue;
            }

            total += bytes.Length;
            result.Add(new SourceImage(name, bytes));
        }

        return result;
    }

    private static IReadOnlyList<ReviewScreenshot> ReadUnmanifested(string directory)
    {
        var result = new List<ReviewScreenshot>();
        foreach (var path in Directory.EnumerateFiles(directory)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                     .Take(MaxFiles))
        {
            if (!IsAllowedFile(path))
            {
                continue;
            }

            var info = new FileInfo(path);
            result.Add(new ReviewScreenshot(
                info.Name,
                CleanTitle(null, info.Name),
                string.Empty,
                ContentTypeFor(info.Name),
                info.Length));
        }

        return result;
    }

    private static ReviewEvidenceManifest? ReadManifest(string directory)
    {
        var path = Path.Combine(directory, ManifestFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return ParseManifest(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ReadManifestText(string directory)
    {
        var path = Path.Combine(directory, ManifestFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static ReviewEvidenceManifest? ParseManifest(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? null
            : ReviewJson.Deserialize<ReviewEvidenceManifest>(json);

    private static bool IsAllowedFile(string path)
    {
        if (!IsAllowedExtension(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsAllowedExtension(string path) => ReviewEvidenceLimits.IsAllowedExtension(path);

    private static bool IsInside(string directory, string path)
    {
        var root = Path.GetFullPath(directory);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        return path.StartsWith(prefix, comparison);
    }

    private static string StoredFileName(int index, string original)
    {
        var extension = Path.GetExtension(original).ToLowerInvariant();
        var stem = Path.GetFileNameWithoutExtension(original);
        var safe = new string(stem
            .Select(character => char.IsLetterOrDigit(character) || character is '-' or '_' or '.'
                ? character
                : '-')
            .ToArray());
        safe = safe.Trim('-', '.');
        if (safe.Length == 0)
        {
            safe = "screenshot";
        }

        if (safe.Length > 80)
        {
            safe = safe[..80];
        }

        return $"{index + 1:00}-{safe}{extension}";
    }

    private static string CleanTitle(string? title, string fileName)
    {
        var cleaned = (title ?? string.Empty).Trim();
        if (cleaned.Length == 0)
        {
            cleaned = Path.GetFileNameWithoutExtension(fileName).Replace('-', ' ').Replace('_', ' ');
        }

        return cleaned.Length <= MaxTitleLength ? cleaned : cleaned[..MaxTitleLength] + "…";
    }

    private static string CleanCaption(string? caption)
    {
        var cleaned = (caption ?? string.Empty).Trim();
        return cleaned.Length <= MaxCaptionLength ? cleaned : cleaned[..MaxCaptionLength] + "…";
    }

    public static string ContentTypeFor(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => "application/octet-stream"
        };

    private sealed record SourceImage(string Name, byte[] Bytes);
}
