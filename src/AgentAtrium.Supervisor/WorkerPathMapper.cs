using System.Text.Json;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Converts a server path to the same directory as the assigned worker sees it. A worker reports
/// prefix mappings on heartbeat; the longest matching server prefix wins. Without a mapping the
/// server path is returned, which is correct when the worker sees the same filesystem.
/// </summary>
public interface IWorkerPathMapper
{
    Task<string> MapAsync(
        Guid? workerId,
        string serverPath,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class WorkerPathMapper(IDbContextFactory<AtriumDbContext> factory) : IWorkerPathMapper
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<string> MapAsync(
        Guid? workerId,
        string serverPath,
        CancellationToken cancellationToken = default)
    {
        if (workerId is not { } id || string.IsNullOrWhiteSpace(serverPath))
        {
            return serverPath;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var json = await db.Workers
            .AsNoTracking()
            .Where(worker => worker.Id == id)
            .Select(worker => worker.PathMappingsJson)
            .SingleOrDefaultAsync(cancellationToken);
        var mappings = Parse(json);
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

    private static IReadOnlyList<WorkerPathMapping> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<WorkerPathMapping[]>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
