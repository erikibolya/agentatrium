using System.Security.Cryptography;
using System.Text;

namespace AgentAtrium.Core.Workers;

/// <summary>A repository the worker can see. The path is local to that worker.</summary>
public sealed record WorkerRepositoryInfo(
    string Key,
    string Name,
    string Path);

/// <summary>One heartbeat from a worker. The token identifies the worker; the body is state only.</summary>
public sealed record WorkerHeartbeatRequest(
    string? MachineName,
    string? OperatingSystem,
    string? AppVersion,
    IReadOnlyList<WorkerRepositoryInfo> Repositories);

/// <summary>The authoritative worker identity returned after a heartbeat.</summary>
public sealed record WorkerHeartbeatResponse(
    Guid WorkerId,
    string Name,
    DateTimeOffset ServerTime,
    int OnlineSeconds,
    IReadOnlyList<string> Capabilities);

/// <summary>The registry row rendered on the workers page.</summary>
public sealed record WorkerView(
    Guid Id,
    string Name,
    string? MachineName,
    string? OperatingSystem,
    string? AppVersion,
    IReadOnlyList<WorkerRepositoryInfo> Repositories,
    IReadOnlyList<string> Capabilities,
    bool Online,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? RevokedAt)
{
    public string Status => RevokedAt is not null ? "Revoked" : Online ? "Online" : "Offline";
}

/// <summary>Request to create a worker and its one-time token.</summary>
public sealed record WorkerCreateRequest(string? Name);

/// <summary>The token is returned exactly once; only its SHA-256 hash is stored.</summary>
public sealed record WorkerCreateResponse(WorkerView Worker, string Token);

/// <summary>Token creation and hashing shared by the server and the tray app tests.</summary>
public static class WorkerTokens
{
    public const int OnlineSeconds = 180;

    /// <summary>Creates a URL-safe random token with 256 bits of entropy.</summary>
    public static string Create()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    /// <summary>Stable SHA-256 hex; never store or log the raw token.</summary>
    public static string Hash(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
    }
}
