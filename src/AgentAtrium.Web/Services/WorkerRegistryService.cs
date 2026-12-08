using System.Text.Json;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Localization;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>Result of creating a worker. The raw token is returned once and never stored.</summary>
public sealed record WorkerCreateResult(WorkerView? Worker, string? Token, string? Error)
{
    public bool Succeeded => Worker is not null && !string.IsNullOrWhiteSpace(Token) && Error is null;
}

/// <summary>Result of a registry mutation such as revoke.</summary>
public sealed record WorkerMutationResult(WorkerView? Worker, string? Error)
{
    public bool Succeeded => Worker is not null && Error is null;
}

/// <summary>
/// Server-side worker registry and heartbeat. The token is hashed at rest; a worker only reports
/// identity, machine details and the repositories it can see. Task claims are a later slice.
/// </summary>
public sealed class WorkerRegistryService(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time)
{
    private const int MaxNameLength = 120;
    private const int MaxRepositoryCount = 50;
    private const int MaxRepositoryKeyLength = 200;
    private const int MaxRepositoryNameLength = 200;
    private const int MaxRepositoryPathLength = 1024;

    public async Task<IReadOnlyList<WorkerView>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        var workers = await db.Workers
            .AsNoTracking()
            .OrderBy(worker => worker.CreatedAt)
            .ThenBy(worker => worker.Id)
            .ToListAsync(cancellationToken);

        return workers.Select(worker => ToView(worker, now)).ToArray();
    }

    public async Task<WorkerView?> GetAsync(Guid workerId, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var worker = await db.Workers
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == workerId, cancellationToken);
        return worker is null ? null : ToView(worker, time.GetUtcNow());
    }

    public async Task<WorkerCreateResult> CreateAsync(
        string? name,
        CancellationToken cancellationToken = default)
    {
        var cleaned = name?.Trim() ?? string.Empty;
        if (cleaned.Length == 0 || cleaned.Length > MaxNameLength)
        {
            return new WorkerCreateResult(
                null,
                null,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Workers.NameInvalid, MaxNameLength));
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (await db.Workers.AnyAsync(
                row => row.Name.ToLower() == cleaned.ToLower(),
                cancellationToken))
        {
            return new WorkerCreateResult(
                null,
                null,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Workers.NameTaken, cleaned));
        }

        var token = WorkerTokens.Create();
        var worker = new Core.Domain.WorkerNode
        {
            Name = cleaned,
            TokenHash = WorkerTokens.Hash(token),
            RepositoriesJson = "[]",
            CapabilitiesJson = """["worker"]""",
            PathMappingsJson = "[]",
            CreatedAt = time.GetUtcNow()
        };

        db.Workers.Add(worker);
        await db.SaveChangesAsync(cancellationToken);

        return new WorkerCreateResult(ToView(worker, time.GetUtcNow()), token, null);
    }

    public async Task<WorkerMutationResult> RevokeAsync(
        Guid workerId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var worker = await db.Workers.SingleOrDefaultAsync(row => row.Id == workerId, cancellationToken);
        if (worker is null)
        {
            return new WorkerMutationResult(null, UiText.Workers.Gone);
        }

        worker.RevokedAt ??= time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return new WorkerMutationResult(ToView(worker, time.GetUtcNow()), null);
    }

    /// <summary>Reads the worker identified by a bearer token without touching presence.</summary>
    public async Task<WorkerView?> GetByTokenAsync(
        string? token,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var hash = WorkerTokens.Hash(token);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var worker = await db.Workers
            .AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.TokenHash == hash && row.RevokedAt == null,
                cancellationToken);
        return worker is null ? null : ToView(worker, time.GetUtcNow());
    }

    /// <summary>
    /// Authenticates a worker by bearer token and updates its presence. The token is never stored
    /// in plain text; an unknown or revoked token returns <see langword="null"/>.
    /// </summary>
    public async Task<WorkerHeartbeatResponse?> HeartbeatAsync(
        string? token,
        WorkerHeartbeatRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var hash = WorkerTokens.Hash(token);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var worker = await db.Workers.SingleOrDefaultAsync(
            row => row.TokenHash == hash && row.RevokedAt == null,
            cancellationToken);
        if (worker is null)
        {
            return null;
        }

        var now = time.GetUtcNow();
        worker.MachineName = Cap(request.MachineName, 200);
        worker.OperatingSystem = Cap(request.OperatingSystem, 100);
        worker.AppVersion = Cap(request.AppVersion, 40);
        worker.RepositoriesJson = JsonSerializer.Serialize(NormalizeRepositories(request.Repositories));
        worker.PathMappingsJson = JsonSerializer.Serialize(NormalizePathMappings(request.PathMappings));
        worker.CapabilitiesJson = """["worker"]""";

        // The worker reports its physical run + review + live lane width. A temporary boost uses it
        // so a human cannot ask for more sessions than this worker can actually serve.
        if (request.OpenCodeLaneCapacity > 0)
        {
            worker.OpenCodeLaneCapacity = Math.Clamp(request.OpenCodeLaneCapacity, 1, 256);
        }

        worker.LastSeenAt = now;
        await db.SaveChangesAsync(cancellationToken);

        // The active roster total is the supervisor's pool width. Sending it lets the worker size
        // its OpenCode lane to the floor instead of a fixed local default, so a hire immediately
        // removes the last place where two same-role runs could serialize. Expired temporary agents
        // are history and must not widen the live lane.
        var agentCapacity = Math.Max(
            1,
            await db.Agents.CountAsync(
                agent => agent.Project.ArchivedAt == null
                    && (agent.TemporaryUntil == null || agent.TemporaryUntil > now)
                    && (agent.TemporaryBoostId == null
                        || agent.TemporaryBoost!.Status == AgentAtrium.Core.Domain.TemporaryBoostStatus.Active),
                cancellationToken));

        return new WorkerHeartbeatResponse(
            worker.Id,
            worker.Name,
            now,
            WorkerTokens.OnlineSeconds,
            ParseCapabilities(worker.CapabilitiesJson),
            agentCapacity);
    }

    private static WorkerView ToView(Core.Domain.WorkerNode worker, DateTimeOffset now) =>
        new(
            worker.Id,
            worker.Name,
            worker.MachineName,
            worker.OperatingSystem,
            worker.AppVersion,
            ParseRepositories(worker.RepositoriesJson),
            ParseCapabilities(worker.CapabilitiesJson),
            worker.RevokedAt is null &&
            worker.LastSeenAt is { } lastSeen &&
            now - lastSeen <= TimeSpan.FromSeconds(WorkerTokens.OnlineSeconds),
            worker.LastSeenAt,
            worker.CreatedAt,
            worker.RevokedAt,
            ParsePathMappings(worker.PathMappingsJson));

    private static IReadOnlyList<WorkerRepositoryInfo> NormalizeRepositories(
        IReadOnlyList<WorkerRepositoryInfo>? repositories)
    {
        if (repositories is null || repositories.Count == 0)
        {
            return [];
        }

        var result = new List<WorkerRepositoryInfo>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var repository in repositories.Take(MaxRepositoryCount))
        {
            var key = repository.Key?.Trim() ?? string.Empty;
            var name = repository.Name?.Trim() ?? string.Empty;
            var path = repository.Path?.Trim() ?? string.Empty;
            if (key.Length == 0 ||
                key.Length > MaxRepositoryKeyLength ||
                key.Contains("..", StringComparison.Ordinal) ||
                name.Length == 0 ||
                name.Length > MaxRepositoryNameLength ||
                path.Length == 0 ||
                path.Length > MaxRepositoryPathLength ||
                !keys.Add(key))
            {
                continue;
            }

            result.Add(new WorkerRepositoryInfo(key, name, path));
        }

        return result;
    }

    private static IReadOnlyList<WorkerPathMapping> NormalizePathMappings(
        IReadOnlyList<WorkerPathMapping>? mappings)
    {
        if (mappings is null || mappings.Count == 0)
        {
            return [];
        }

        var result = new List<WorkerPathMapping>();
        foreach (var mapping in mappings.Take(10))
        {
            var server = mapping.ServerPrefix?.Trim();
            var local = mapping.LocalPrefix?.Trim();
            if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(local) ||
                server.Length > 1024 || local.Length > 1024)
            {
                continue;
            }

            result.Add(new WorkerPathMapping(server, local));
        }

        return result;
    }

    private static IReadOnlyList<WorkerPathMapping> ParsePathMappings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<WorkerPathMapping[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<WorkerRepositoryInfo> ParseRepositories(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<WorkerRepositoryInfo[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> ParseCapabilities(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? Cap(string? value, int maxLength)
    {
        var cleaned = value?.Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return null;
        }

        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
    }
}
