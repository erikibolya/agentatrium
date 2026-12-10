namespace AgentAtrium.DesignRenderer;

/// <summary>
/// Copies the read-only source mount into the writable build root. The sandbox never builds in
/// the source tree, so an untrusted Razor component cannot modify the checkout it came from.
/// Build outputs, VCS metadata and caches are not copied; the build recreates them.
/// </summary>
internal static class SourceTreeCopier
{
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".atrium",
        "bin",
        "obj",
        "node_modules",
        "test-results",
        "TestResults"
    };

    public static void Copy(string sourceRoot, string targetRoot)
    {
        var source = Path.GetFullPath(sourceRoot);
        var target = Path.GetFullPath(targetRoot);

        if (string.Equals(source.TrimEnd(Path.DirectorySeparatorChar), target.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal))
        {
            return;
        }

        if (target.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The writable work root must not be inside the read-only source root.");
        }

        if (Directory.Exists(target))
        {
            Directory.Delete(target, recursive: true);
        }

        Directory.CreateDirectory(target);
        CopyDirectory(source, target);
    }

    private static void CopyDirectory(string source, string target)
    {
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            if (IsSecretFile(name))
            {
                continue;
            }

            var destination = Path.Combine(target, name);
            CopyFile(file, destination);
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
            CopyDirectory(directory, destination);
        }
    }

    private static void CopyFile(string source, string destination)
    {
        if (IsReparsePoint(source))
        {
            return;
        }

        File.Copy(source, destination, overwrite: true);
    }

    private static bool IsSecretFile(string name) =>
        name.Equals(".git", StringComparison.OrdinalIgnoreCase)
        || name.Equals(".env", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".pem", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".key", StringComparison.OrdinalIgnoreCase);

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
}
