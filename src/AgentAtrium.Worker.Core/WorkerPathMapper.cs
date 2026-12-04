using AgentAtrium.Core.Workers;

namespace AgentAtrium.Worker.Core;

/// <summary>Maps a server worktree path to the same directory as seen on this worker.</summary>
public sealed class WorkerPathMapper(IReadOnlyList<WorkerPathMapping> mappings)
{
    public string Map(string serverPath)
    {
        if (string.IsNullOrWhiteSpace(serverPath) || mappings.Count == 0)
        {
            return serverPath;
        }

        var match = mappings
            .Select(mapping => new
            {
                Mapping = mapping,
                Prefix = mapping.ServerPrefix.TrimEnd('/', '\\')
            })
            .Where(candidate =>
                serverPath.StartsWith(candidate.Prefix, StringComparison.Ordinal) &&
                (serverPath.Length == candidate.Prefix.Length ||
                 serverPath[candidate.Prefix.Length] is '/' or '\\'))
            .OrderByDescending(candidate => candidate.Prefix.Length)
            .FirstOrDefault();

        if (match is null)
        {
            return serverPath;
        }

        var local = match.Mapping.LocalPrefix.TrimEnd('/', '\\');
        if (local.Length == 0)
        {
            // A root mapping ("/" or "\") trims to empty; keep the root separator.
            local = match.Mapping.LocalPrefix.Length > 0
                ? match.Mapping.LocalPrefix[..1]
                : string.Empty;
        }

        // The local prefix decides the separator. The server may run on another OS, so using
        // Path.DirectorySeparatorChar here would turn a Windows mapping into "Y:\dev/repos/app"
        // on Linux and a Unix mapping into "backslash" paths on Windows.
        var separator = LocalSeparator(local);
        var remainder = serverPath[match.Prefix.Length..]
            .TrimStart('/', '\\')
            .Replace('/', separator)
            .Replace('\\', separator);

        if (remainder.Length == 0)
        {
            return local;
        }

        var prefix = local.EndsWith(separator) ? local : local + separator;
        return prefix + remainder;
    }

    private static char LocalSeparator(string local) =>
        local.Contains('\\') || (local.Length >= 2 && local[1] == ':')
            ? '\\'
            : local.StartsWith('/')
                ? '/'
                : Path.DirectorySeparatorChar;
}
