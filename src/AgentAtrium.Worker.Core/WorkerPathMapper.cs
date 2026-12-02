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

        var remainder = serverPath[match.Prefix.Length..]
            .TrimStart('/', '\\')
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);
        var local = match.Mapping.LocalPrefix.TrimEnd('/', '\\');
        return remainder.Length == 0
            ? local
            : local + Path.DirectorySeparatorChar + remainder;
    }
}
