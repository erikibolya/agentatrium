using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentAtrium.Core.Workers;

/// <summary>A repository the worker can see. The path is local to that worker.</summary>
public sealed record WorkerRepositoryInfo(
    string Key,
    string Name,
    string Path);

/// <summary>Maps a server path prefix to the same directory as seen on the worker.</summary>
public sealed record WorkerPathMapping(
    string ServerPrefix,
    string LocalPrefix);

/// <summary>One heartbeat from a worker. The token identifies the worker; the body is state only.</summary>
/// <param name="OpenCodeLaneCapacity">
/// The worker's physical OpenCode capacity as run + review + live sessions. Zero from an older
/// worker means "not reported"; the server then keeps the last value or uses a conservative default.
/// </param>
/// <param name="Hardware">
/// The worker's latest hardware probe. A null value means an older worker that does not probe yet;
/// the server keeps any profile it already knows instead of inventing one.
/// </param>
public sealed record WorkerHeartbeatRequest(
    string? MachineName,
    string? OperatingSystem,
    string? AppVersion,
    IReadOnlyList<WorkerRepositoryInfo> Repositories,
    IReadOnlyList<WorkerPathMapping>? PathMappings = null,
    WorkerHardwareProfile? Hardware = null,
    string? BuildCommit = null,
    int? HeartbeatSeconds = null,
    int OpenCodeLaneCapacity = 0,
    IReadOnlyList<string>? Capabilities = null);

/// <summary>The authoritative worker identity returned after a heartbeat.</summary>
/// <param name="AgentCapacity">
/// The number of sessions the worker should be willing to run. It is the server's roster total
/// capped by the worker's effective session capacity, so a hire never widens a worker past what its
/// hardware can serve. It is not the supervisor limit itself: the queue still enforces the per-role,
/// per-agent and per-worker capacity.
/// </param>
/// <param name="RecommendedSessionCapacity">The hardware formula's result, before an override.</param>
/// <param name="EffectiveSessionCapacity">The cap the scheduler uses for this worker.</param>
public sealed record WorkerHeartbeatResponse(
    Guid WorkerId,
    string Name,
    DateTimeOffset ServerTime,
    int OnlineSeconds,
    IReadOnlyList<string> Capabilities,
    int AgentCapacity = 1,
    int? RecommendedSessionCapacity = null,
    int? EffectiveSessionCapacity = null,
    string? ExpectedBuildCommit = null);

/// <summary>
/// The features a worker can serve. A worker only advertises <see cref="WorkerUpdate"/> when it
/// can resolve its own AgentAtrium source checkout, so the platform can refuse an update with a
/// typed reason instead of queuing a command the worker cannot run.
/// </summary>
public static class WorkerCapabilities
{
    public const string Worker = "worker";

    /// <summary>The worker can publish its own source and restart itself through <c>worker.update</c>.</summary>
    public const string WorkerUpdate = "worker.update";

    private const int MaxCapabilityLength = 80;
    private const int MaxCapabilityCount = 32;

    /// <summary>
    /// Normalizes a reported capability list. Every worker is at least <see cref="Worker"/>, the
    /// order is stable, unknown oversized or duplicated values are dropped and the list is bounded.
    /// </summary>
    public static IReadOnlyList<string> Normalize(IReadOnlyList<string>? reported)
    {
        var result = new List<string> { Worker };
        if (reported is null)
        {
            return result;
        }

        foreach (var raw in reported)
        {
            var value = raw?.Trim();
            if (string.IsNullOrWhiteSpace(value) || value.Length > MaxCapabilityLength)
            {
                continue;
            }

            if (!result.Contains(value, StringComparer.Ordinal))
            {
                result.Add(value);
            }

            if (result.Count >= MaxCapabilityCount)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>Reads a persisted capability list; malformed JSON degrades to the base capability.</summary>
    public static IReadOnlyList<string> Parse(string? capabilitiesJson)
    {
        if (string.IsNullOrWhiteSpace(capabilitiesJson))
        {
            return [Worker];
        }

        try
        {
            return Normalize(JsonSerializer.Deserialize<List<string>>(capabilitiesJson));
        }
        catch (JsonException)
        {
            return [Worker];
        }
    }

    public static bool SupportsUpdate(IReadOnlyList<string>? capabilities) =>
        capabilities?.Contains(WorkerUpdate, StringComparer.Ordinal) == true;
}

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
    DateTimeOffset? RevokedAt,
    IReadOnlyList<WorkerPathMapping>? PathMappings = null,
    WorkerHardwareProfile? Hardware = null,
    int? RecommendedSessionCapacity = null,
    int? SessionCapacityOverride = null,
    int? EffectiveSessionCapacity = null,
    string? BuildCommit = null,
    TimeSpan? HeartbeatAge = null,
    string Health = nameof(WorkerHealthState.NeverSeen),
    string? ExpectedBuildCommit = null,
    string BuildState = nameof(WorkerBuildState.Unknown),
    string? BuildDriftReason = null)
{
    public string Status => RevokedAt is not null ? "Revoked" : Online ? "Online" : "Offline";

    public bool Stale => Health == nameof(WorkerHealthState.Stale);

    /// <summary>
    /// True when both commits are known and differ. This is the typed StaleWorker state the board
    /// raises: an older worker that cannot report a commit stays Unknown, never a false alarm.
    /// </summary>
    public bool IsStaleWorker => BuildState == nameof(WorkerBuildState.Stale);

    /// <summary>
    /// True when this worker advertised the platform-triggered update capability. A worker that
    /// cannot resolve its own source checkout or predates the command stays false.
    /// </summary>
    public bool CanUpdate => WorkerCapabilities.SupportsUpdate(Capabilities);

    public bool Offline =>
        Health is nameof(WorkerHealthState.Offline) or nameof(WorkerHealthState.NeverSeen);

    /// <summary>
    /// The capacity the scheduler uses. It is the persisted effective value when present, otherwise
    /// the recommendation, otherwise the conservative no-profile default. The cluster pool and the
    /// claim predicate use the same fallback, so the displayed value is what is enforced.
    /// </summary>
    public int SessionCapacity =>
        WorkerHardwareCapacity.EffectiveOrDefault(
            EffectiveSessionCapacity,
            RecommendedSessionCapacity);
}

/// <summary>One command returned to a worker. The payload is a JSON object owned by its kind.</summary>
public sealed record WorkerCommandView(
    Guid Id,
    string Kind,
    string PayloadJson,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LeaseUntil);

/// <summary>
/// A command platform maintenance failed because its worker went silent or its running lease
/// expired. The result is also the audit evidence the coordinator records.
/// </summary>
public sealed record StaleWorkerCommand(
    Guid CommandId,
    Guid WorkerId,
    string Kind,
    AgentAtrium.Core.Domain.WorkerCommandFailureReason Reason,
    DateTimeOffset FailedAt);

/// <summary>The worker's result for one command.</summary>
public sealed record WorkerCommandResultRequest(
    bool Success,
    string? ResultJson,
    string? Error);

/// <summary>Stable command kinds exchanged with a worker.</summary>
public static class WorkerCommandKinds
{
    public const string OpenCodeCreateSession = "opencode.createSession";
    public const string OpenCodeSetAgent = "opencode.setAgent";
    public const string OpenCodePrompt = "opencode.prompt";
    public const string OpenCodeWait = "opencode.wait";
    public const string OpenCodeMessages = "opencode.messages";
    public const string OpenCodeStats = "opencode.stats";
    public const string OpenCodeDiff = "opencode.diff";
    public const string OpenCodeInterrupt = "opencode.interrupt";

    /// <summary>
    /// Reads the worker's live OpenCode state (health, active sessions and current tools) so the
    /// board can show the worker's sessions instead of the app container's idle server.
    /// </summary>
    public const string OpenCodeLive = "opencode.live";

    public const string GitResolveHandle = "git.resolveHandle";
    public const string GitCreate = "git.create";
    public const string GitEnsure = "git.ensure";
    public const string GitIsDirty = "git.isDirty";
    public const string GitCommitAll = "git.commitAll";
    public const string GitDiffStat = "git.diffStat";
    public const string GitDiffStatAgainstBase = "git.diffStatAgainstBase";
    public const string GitResolveHead = "git.resolveHead";
    public const string GitMerge = "git.merge";
    public const string GitIntegrateDefaultBranch = "git.integrateDefaultBranch";
    public const string GitResetToCommit = "git.resetToCommit";
    public const string GitRemove = "git.remove";
    public const string GitDeleteBranch = "git.deleteBranch";

    /// <summary>Reads the project's shared checkout on the worker (branch, dirtiness, ahead/behind).</summary>
    public const string GitInspectCheckout = "git.inspectCheckout";

    /// <summary>Merges the remote default into the worker-local default and repairs auto-sync branches.</summary>
    public const string GitSyncCheckout = "git.syncCheckout";

    /// <summary>Pushes a fresh auto-sync branch and opens (or reuses) its pull request with gh.</summary>
    public const string ForgePublishAutoSync = "forge.publishAutoSync";

    /// <summary>Backs up, closes and deletes stale auto-sync branches and their pull requests.</summary>
    public const string ForgeSupersedeAutoSync = "forge.supersedeAutoSync";

    public const string CommandRun = "command.run";
    public const string FileWrite = "files.write";

    /// <summary>
    /// Rebuilds and restarts the worker from the platform's current source. The worker must be idle;
    /// the server refuses the command while a run or reviewer session is active.
    /// </summary>
    public const string WorkerUpdate = "worker.update";

    /// <summary>Creates the builder's ignored evidence folder on the worker and returns its path.</summary>
    public const string FilePrepareEvidence = "files.prepareEvidence";

    /// <summary>Reads the run's evidence folder on the worker and uploads it to the server.</summary>
    public const string FileCaptureEvidence = "files.captureEvidence";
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
