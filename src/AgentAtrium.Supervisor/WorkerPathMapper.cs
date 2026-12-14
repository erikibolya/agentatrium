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

    /// <summary>
    /// True when <paramref name="workerDirectory"/> is the same checkout as
    /// <paramref name="serverPath"/> on the worker. The matched mapping supplies the separator and
    /// case rule, so a Windows local root matches case-insensitively even when the server host is
    /// not Windows. Without a mapping both sides are the same filesystem, so the server path's own
    /// style decides. This is the comparison behind the run and review directory guard; it never
    /// echoes the requested path back as evidence.
    /// </summary>
    Task<bool> IsSameWorkerDirectoryAsync(
        Guid? workerId,
        string serverPath,
        string workerDirectory,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reverse-maps a worker-local directory to the server path using the same mapping. It does not
    /// change <see cref="MapAsync"/>'s server-to-worker direction; it only translates the directory
    /// the worker reports so a session created in the wrong checkout is recorded and rejected in
    /// server terms. A directory outside every mapped local root is returned unchanged, which the
    /// caller treats as not the requested checkout, so the guard fails closed.
    /// </summary>
    Task<string> UnmapAsync(
        Guid? workerId,
        string workerDirectory,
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

        var match = MatchServerPath(await LoadAsync(id, cancellationToken), serverPath);
        return match is null ? serverPath : MapToWorker(match, serverPath);
    }

    public async Task<bool> IsSameWorkerDirectoryAsync(
        Guid? workerId,
        string serverPath,
        string workerDirectory,
        CancellationToken cancellationToken = default)
    {
        if (workerId is not { } id ||
            string.IsNullOrWhiteSpace(serverPath) ||
            string.IsNullOrWhiteSpace(workerDirectory))
        {
            return false;
        }

        var match = MatchServerPath(await LoadAsync(id, cancellationToken), serverPath);
        var expected = match is null ? serverPath : MapToWorker(match, serverPath);
        var comparison = match?.Comparison ??
            (IsWindowsStyle(serverPath)
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);
        return AreEquivalent(expected, workerDirectory, comparison);
    }

    public async Task<string> UnmapAsync(
        Guid? workerId,
        string workerDirectory,
        CancellationToken cancellationToken = default)
    {
        if (workerId is not { } id || string.IsNullOrWhiteSpace(workerDirectory))
        {
            return workerDirectory;
        }

        var match = (await LoadAsync(id, cancellationToken))
            .Where(candidate => IsMatch(workerDirectory, candidate.LocalPrefix, candidate.Comparison))
            .OrderByDescending(candidate => candidate.LocalPrefix.Length)
            .FirstOrDefault();
        return match is null ? workerDirectory : UnmapToServer(match, workerDirectory);
    }

    private async Task<IReadOnlyList<PathCandidate>> LoadAsync(
        Guid workerId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var json = await db.Workers
            .AsNoTracking()
            .Where(worker => worker.Id == workerId)
            .Select(worker => worker.PathMappingsJson)
            .SingleOrDefaultAsync(cancellationToken);
        return Parse(json)
            .Select(mapping => new PathCandidate(
                Normalize(mapping.ServerPrefix),
                Normalize(mapping.LocalPrefix),
                LocalRoot(mapping.LocalPrefix),
                LocalSeparator(mapping.LocalPrefix),
                IsWindowsStyle(mapping.LocalPrefix)
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal))
            .ToArray();
    }

    private static PathCandidate? MatchServerPath(
        IReadOnlyList<PathCandidate> candidates,
        string serverPath) =>
        candidates
            .Where(candidate => IsMatch(serverPath, candidate.ServerPrefix, candidate.Comparison))
            .OrderByDescending(candidate => candidate.ServerPrefix.Length)
            .FirstOrDefault();

    private static string MapToWorker(PathCandidate match, string serverPath) =>
        Join(
            match.LocalRoot,
            match.LocalSeparator,
            serverPath[match.ServerPrefix.Length..].TrimStart('/', '\\'));

    private static string UnmapToServer(PathCandidate match, string workerDirectory) =>
        Join(
            LocalRoot(match.ServerPrefix),
            LocalSeparator(match.ServerPrefix),
            workerDirectory[match.LocalPrefix.Length..].Trim('/', '\\'));

    /// <summary>
    /// Joins a root and a relative remainder with the root's own separator. Both sides are handled
    /// independently because the server and a worker may run on different operating systems.
    /// </summary>
    private static string Join(string root, char separator, string remainder)
    {
        if (remainder.Length == 0)
        {
            return root;
        }

        var relative = remainder.Replace('/', separator).Replace('\\', separator);
        var prefix = root.EndsWith(separator) ? root : root + separator;
        return prefix + relative;
    }

    /// <summary>
    /// Compares worker-local paths without using the server host's path rules: separators are
    /// canonicalized and the caller's comparison (from the matched local prefix) decides case.
    /// </summary>
    private static bool AreEquivalent(string left, string right, StringComparison comparison) =>
        string.Equals(Canonical(left), Canonical(right), comparison);

    private static string Canonical(string path) =>
        path.Trim().Replace('\\', '/').TrimEnd('/');

    private static bool IsMatch(string path, string prefix, StringComparison comparison) =>
        path.StartsWith(prefix, comparison) &&
        (path.Length == prefix.Length || path[prefix.Length] is '/' or '\\');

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

    /// <summary>
    /// One parsed mapping with both prefixes normalized, so the server-to-worker and worker-to-server
    /// directions share the same longest-prefix and case rules.
    /// </summary>
    private sealed record PathCandidate(
        string ServerPrefix,
        string LocalPrefix,
        string LocalRoot,
        char LocalSeparator,
        StringComparison Comparison);
}
