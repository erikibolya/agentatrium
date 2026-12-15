using AgentAtrium.Core.Workers;

namespace AgentAtrium.Worker.Core;

/// <summary>Maps a server worktree path to the same directory as seen on this worker.</summary>
public sealed class WorkerPathMapper(IReadOnlyList<WorkerPathMapping> mappings)
{
    /// <summary>
    /// The local roots a server-supplied path may resolve under: the configured repository root
    /// plus every local prefix of an explicit path mapping. A mapped path outside all of these is
    /// rejected before any file or process operation runs.
    /// </summary>
    public static IReadOnlyList<string> AllowedLocalRoots(WorkerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(config.RepoRoot))
        {
            roots.Add(config.RepoRoot);
        }

        foreach (var mapping in config.PathMappings)
        {
            if (!string.IsNullOrWhiteSpace(mapping.LocalPrefix))
            {
                roots.Add(mapping.LocalPrefix);
            }
        }

        return roots;
    }

    /// <summary>
    /// Maps a server path and verifies that the local result stays under one of the configured
    /// local roots. Use this for every filesystem or working-directory path received from the
    /// server; <see cref="Map"/> alone is only for display/comparison paths.
    /// </summary>
    public string MapInsideRoots(string serverPath, IReadOnlyList<string> allowedRoots)
    {
        var mapped = Map(serverPath);
        return EnsureInsideRoots(mapped, allowedRoots);
    }

    /// <summary>Full path inside one of the roots or throws; blocks traversal and sibling prefixes.</summary>
    public static string EnsureInsideRoots(string localPath, IReadOnlyList<string> allowedRoots)
    {
        ArgumentNullException.ThrowIfNull(allowedRoots);
        if (string.IsNullOrWhiteSpace(localPath))
        {
            throw new UnauthorizedAccessException("The worker path is empty.");
        }

        var full = Path.GetFullPath(localPath);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var hasRoot = false;
        foreach (var rawRoot in allowedRoots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot))
            {
                continue;
            }

            hasRoot = true;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawRoot));
            if (full.Equals(root, comparison))
            {
                return full;
            }

            var prefix = root.EndsWith(Path.DirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;
            if (full.StartsWith(prefix, comparison))
            {
                return full;
            }
        }

        if (!hasRoot)
        {
            // A host constructed without RepoRoot/mappings is a unit-test or embedded simulation
            // seam. The real WorkerRuntime refuses to start without a configured RepoRoot, so no
            // production command ever reaches this fallback.
            return full;
        }

        throw new UnauthorizedAccessException(
            $"Worker path '{full}' is outside the configured repository roots.");
    }

    public string Map(string serverPath)
    {
        if (string.IsNullOrWhiteSpace(serverPath) || mappings.Count == 0)
        {
            return serverPath;
        }

        var match = mappings
            .Select(mapping => new
            {
                Prefix = Normalize(mapping.ServerPrefix),
                LocalRoot = LocalRoot(mapping.LocalPrefix),
                Separator = LocalSeparator(mapping.LocalPrefix),
                Comparison = IsWindowsStyle(mapping.LocalPrefix)
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal
            })
            .Where(candidate => IsMatch(serverPath, candidate.Prefix, candidate.Comparison))
            .OrderByDescending(candidate => candidate.Prefix.Length)
            .FirstOrDefault();

        if (match is null)
        {
            return serverPath;
        }

        var remainder = serverPath[match.Prefix.Length..].TrimStart('/', '\\');
        if (remainder.Length == 0)
        {
            return match.LocalRoot;
        }

        // The local prefix decides the separator. The server may run on another OS, so using
        // Path.DirectorySeparatorChar here would turn a Windows mapping into "Y:\dev/repos/app"
        // on Linux and a Unix mapping into "backslash" paths on Windows.
        var separator = match.Separator;
        var relative = remainder.Replace('/', separator).Replace('\\', separator);
        var prefix = match.LocalRoot.EndsWith(separator)
            ? match.LocalRoot
            : match.LocalRoot + separator;
        return prefix + relative;
    }

    private static bool IsMatch(string serverPath, string prefix, StringComparison comparison) =>
        serverPath.StartsWith(prefix, comparison) &&
        (serverPath.Length == prefix.Length || serverPath[prefix.Length] is '/' or '\\');

    private static string Normalize(string prefix) => prefix.TrimEnd('/', '\\');

    /// <summary>
    /// The local directory with trailing separators removed, except for filesystem roots: a drive
    /// root keeps its separator (<c>Z:\</c>, never the drive-relative <c>Z:</c>), a UNC share root
    /// keeps the separator it was configured with, and a Unix root keeps one separator too.
    /// </summary>
    private static string LocalRoot(string localPrefix)
    {
        var separator = LocalSeparator(localPrefix);
        var trimmed = localPrefix.TrimEnd('/', '\\');
        if (trimmed.Length == 0)
        {
            return localPrefix.Length == 0 ? string.Empty : separator.ToString();
        }

        if (IsDriveRoot(trimmed))
        {
            return trimmed + separator;
        }

        return IsUncShareRoot(trimmed, separator) && trimmed.Length < localPrefix.Length
            ? trimmed + separator
            : trimmed;
    }

    private static bool IsDriveRoot(string path) =>
        path.Length == 2 && char.IsLetter(path[0]) && path[1] == ':';

    private static bool IsUncShareRoot(string path, char separator) =>
        path.Length > 2 &&
        path[0] == separator &&
        path[1] == separator &&
        path[2..].Split(separator, StringSplitOptions.RemoveEmptyEntries).Length == 2;

    private static bool IsWindowsStyle(string localPrefix) =>
        localPrefix.Contains('\\') || (localPrefix.Length >= 2 && localPrefix[1] == ':');

    private static char LocalSeparator(string localPrefix) =>
        IsWindowsStyle(localPrefix)
            ? '\\'
            : localPrefix.StartsWith('/')
                ? '/'
                : Path.DirectorySeparatorChar;
}
