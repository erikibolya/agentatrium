using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Infrastructure.Evidence;

/// <summary>
/// Filesystem implementation of the visual review evidence store.
/// </summary>
/// <remarks>
/// The Builder writes screenshots into <c>&lt;worktree&gt;/.agentatrium/evidence</c>. A self-ignoring
/// <c>.agentatrium/.gitignore</c> keeps that folder out of <c>git status</c> and out of the run
/// commit. Before a worktree is pruned, <see cref="CaptureAsync"/> copies the images and the
/// normalized manifest to <c>&lt;project repo&gt;/.atrium/evidence/&lt;run&gt;</c>; that copy is
/// what the review page and API read. Only flat, non-symlinked image files are accepted.
/// </remarks>
public sealed class ReviewEvidenceStore(ILogger<ReviewEvidenceStore> logger) : IReviewEvidenceStore
{
    public const string SourceDirectoryName = ".agentatrium";
    public const string EvidenceDirectoryName = "evidence";
    public const string ManifestFileName = "manifest.json";
    public const int MaxFiles = 20;
    public const long MaxFileBytes = 5 * 1024 * 1024;
    public const long MaxTotalBytes = 25 * 1024 * 1024;
    public const int MaxTitleLength = 300;
    public const int MaxCaptionLength = 1000;

    private static readonly string[] AllowedExtensions = [".png", ".jpg", ".jpeg", ".webp"];

    public Task<string> PrepareAsync(string worktreePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreePath);
        cancellationToken.ThrowIfCancellationRequested();

        var atrium = Path.Combine(worktreePath, SourceDirectoryName);
        var evidence = Path.Combine(atrium, EvidenceDirectoryName);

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

            return Task.FromResult(evidence);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            logger.LogWarning(ex, "Could not prepare the review evidence directory in {Worktree}.", worktreePath);
            return Task.FromResult(evidence);
        }
    }

    public async Task<IReadOnlyList<ReviewScreenshot>> CaptureAsync(
        Run run,
        Project project,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(project);

        if (string.IsNullOrWhiteSpace(run.WorktreePath) || string.IsNullOrWhiteSpace(project.RepoPath))
        {
            return [];
        }

        var source = Path.Combine(run.WorktreePath, SourceDirectoryName, EvidenceDirectoryName);
        if (!Directory.Exists(source))
        {
            // A repeated capture should not erase a good previous copy.
            return await ListAsync(project.RepoPath, run.Id, cancellationToken);
        }

        var target = GetRunDirectory(project.RepoPath, run.Id);
        IReadOnlyList<SourceImage> images;
        try
        {
            images = ReadSourceImages(source, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not read visual evidence from {Source}.", source);
            return await ListAsync(project.RepoPath, run.Id, cancellationToken);
        }

        if (images.Count == 0)
        {
            return await ListAsync(project.RepoPath, run.Id, cancellationToken);
        }

        var manifest = ReadManifest(source);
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

        var captured = new List<ReviewScreenshot>(images.Count);
        try
        {
            EnsureAtriumIgnored(project.RepoPath);
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }

            Directory.CreateDirectory(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            logger.LogWarning(ex, "Could not prepare the durable evidence directory {Target}.", target);
            return await ListAsync(project.RepoPath, run.Id, cancellationToken);
        }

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
                File.Copy(image.Path, destination, overwrite: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not copy review evidence {Source} to {Target}.", image.Path, destination);
                continue;
            }

            captured.Add(new ReviewScreenshot(
                storedName,
                title,
                body,
                ContentTypeFor(storedName),
                image.Length));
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
            logger.LogWarning(ex, "Could not write the normalized evidence manifest to {Target}.", target);
        }

        logger.LogInformation(
            "Captured {Count} review screenshot(s) for run {RunId} into {Target}.",
            captured.Count,
            run.Id,
            target);

        return captured;
    }

    public Task<IReadOnlyList<ReviewScreenshot>> ListAsync(
        string repoPath,
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoPath);
        cancellationToken.ThrowIfCancellationRequested();

        var directory = GetRunDirectory(repoPath, runId);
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
        string repoPath,
        Guid runId,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoPath);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(fileName) ||
            !string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal) ||
            !IsAllowedExtension(fileName))
        {
            return Task.FromResult<ReviewScreenshotFile?>(null);
        }

        var directory = GetRunDirectory(repoPath, runId);
        var path = Path.GetFullPath(Path.Combine(directory, fileName));
        if (!IsInside(directory, path) || !IsAllowedFile(path))
        {
            return Task.FromResult<ReviewScreenshotFile?>(null);
        }

        var info = new FileInfo(path);
        return Task.FromResult<ReviewScreenshotFile?>(
            new ReviewScreenshotFile(path, ContentTypeFor(fileName), info.Length));
    }

    private static string GetRunDirectory(string repoPath, Guid runId) =>
        Path.Combine(repoPath, ".atrium", EvidenceDirectoryName, runId.ToString("N"));

    private static void EnsureAtriumIgnored(string repoPath)
    {
        var atrium = Path.Combine(repoPath, ".atrium");
        Directory.CreateDirectory(atrium);
        var ignore = Path.Combine(atrium, ".gitignore");
        if (!File.Exists(ignore))
        {
            File.WriteAllText(ignore, "*\n");
        }
    }

    private static IReadOnlyList<SourceImage> ReadSourceImages(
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

            total += info.Length;
            result.Add(new SourceImage(info.Name, info.FullName, info.Length));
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
            return ReviewJson.Deserialize<ReviewEvidenceManifest>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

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

    private static bool IsAllowedExtension(string path)
    {
        var extension = Path.GetExtension(path);
        return AllowedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }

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

    private sealed record SourceImage(string Name, string Path, long Length);
}
