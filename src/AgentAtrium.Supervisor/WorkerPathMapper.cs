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
                Mapping = mapping,
                Prefix = Normalize(mapping.ServerPrefix)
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

        var remainder = serverPath[match.Prefix.Length..].TrimStart('/', '\\');
        var local = match.Mapping.LocalPrefix.TrimEnd('/', '\\');
        return remainder.Length == 0 ? local : local + Path.DirectorySeparatorChar + remainder;
    }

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

    private static string Normalize(string prefix) => prefix.TrimEnd('/', '\\');
}
