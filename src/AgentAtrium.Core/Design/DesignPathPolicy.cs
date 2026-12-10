namespace AgentAtrium.Core.Design;

/// <summary>
/// The artifact-store path boundary. Every path that reaches the filesystem is first proven
/// relative, traversal-free and free of symlink/reparse points, so a stored or requested name
/// cannot escape the variant folder or serve a link outside it.
/// </summary>
public static class DesignPathPolicy
{
    /// <summary>
    /// True when <paramref name="path"/> is a plain relative path with no rooted prefix, no
    /// traversal segment, no drive/UNC marker and no invalid file-name character.
    /// </summary>
    public static bool IsSafeRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = path.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains("://", StringComparison.Ordinal))
        {
            return false;
        }

        if (Path.IsPathRooted(path) || normalized.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        foreach (var segment in segments)
        {
            if (segment is "." or ".." || segment.Trim().Length == 0)
            {
                return false;
            }

            if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Resolves <paramref name="relativePath"/> under <paramref name="root"/> and proves the
    /// result is still inside the root after normalization. Returns false for a traversal, a
    /// rooted path, an invalid name or a path that normalizes outside the root.
    /// </summary>
    public static bool TryResolveUnderRoot(string root, string? relativePath, out string fullPath)
    {
        fullPath = string.Empty;
        if (!IsSafeRelativePath(relativePath))
        {
            return false;
        }

        var rootFull = Path.GetFullPath(root);
        var combined = Path.GetFullPath(Path.Combine(rootFull, relativePath!.Replace('/', Path.DirectorySeparatorChar)));
        var rootPrefix = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!combined.StartsWith(rootPrefix, comparison))
        {
            return false;
        }

        fullPath = combined;
        return true;
    }

    /// <summary>
    /// True when the file or directory is a symlink/reparse point. A reparse point below a served
    /// root is rejected even when its target happens to be inside the root, so a link can never be
    /// used to change what a stored path means later.
    /// </summary>
    public static bool IsReparsePoint(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    /// <summary>True when the path or any directory between the root and the file is a link.</summary>
    public static bool HasReparsePointOnPath(string root, string fullPath)
    {
        var rootFull = Path.GetFullPath(root);
        var current = Path.GetFullPath(fullPath);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        while (current.Length >= rootFull.Length)
        {
            // The configured root itself may legitimately be a mount or a link; only entries
            // below it are part of the untrusted stored path.
            if (string.Equals(current, rootFull, comparison))
            {
                return false;
            }

            if (IsReparsePoint(current))
            {
                return true;
            }

            var parent = Path.GetDirectoryName(current);
            if (parent is null)
            {
                return false;
            }

            current = parent;
        }

        return false;
    }
}
