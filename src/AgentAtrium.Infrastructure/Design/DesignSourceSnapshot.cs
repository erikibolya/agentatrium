namespace AgentAtrium.Infrastructure.Design;

/// <summary>
/// Builds the read-only source mount for the design renderer. The renderer never sees the run
/// worktree itself: a sanitized copy is made first so an untrusted Razor component cannot read
/// git metadata, environment files, application settings or signing material at render time.
/// </summary>
internal static class DesignSourceSnapshot
{
    private const long MaxBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxFiles = 50_000;

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".atrium",
        ".vs",
        ".idea",
        "bin",
        "obj",
        "node_modules",
        "packages",
        "artifacts",
        "test-results",
        "TestResults"
    };

    public static SourceSnapshotResult Create(string worktreePath)
    {
        var source = Path.GetFullPath(worktreePath);
        var target = Path.Combine(
            Path.GetTempPath(),
            "atrium-design-source",
            Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(target);
            var budget = new CopyBudget();
            CopyDirectory(source, target, budget);
            return new SourceSnapshotResult(target, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(target);
            return new SourceSnapshotResult(null, ex.Message);
        }
    }

    public static void Delete(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            TryDelete(path);
        }
    }

    private static void CopyDirectory(string source, string target, CopyBudget budget)
    {
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            if (ShouldSkipFile(name) || IsReparsePoint(file))
            {
                continue;
            }

            var info = new FileInfo(file);
            budget.Add(info.Length);
            File.Copy(file, Path.Combine(target, name), overwrite: true);
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            var name = Path.GetFileName(directory);
            if (SkippedDirectories.Contains(name) || IsReparsePoint(directory))
            {
                continue;
            }

            var destination = Path.Combine(target, name);
            Directory.CreateDirectory(destination);
            CopyDirectory(directory, destination, budget);
        }
    }

    private static bool ShouldSkipFile(string name) =>
        name.Equals(".env", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        || name.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".p12", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".pem", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".key", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".user", StringComparison.OrdinalIgnoreCase)
        || name.Equals("secrets.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leaked temporary snapshot is not worth failing the run over.
        }
    }

    private sealed class CopyBudget
    {
        private long _bytes;
        private int _files;

        public void Add(long bytes)
        {
            _files++;
            _bytes += bytes;
            if (_files > MaxFiles)
            {
                throw new IOException(
                    $"The design source snapshot has more than {MaxFiles} files; the renderer refuses an unbounded source tree.");
            }

            if (_bytes > MaxBytes)
            {
                throw new IOException(
                    $"The design source snapshot is larger than {MaxBytes} bytes; the renderer refuses an unbounded source tree.");
            }
        }
    }
}

internal sealed record SourceSnapshotResult(string? Path, string? Error);
