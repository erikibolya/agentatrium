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
/// <param name="WorkerInstanceId">
/// A stable id generated when the worker runtime starts. It is the ownership epoch for
/// <paramref name="ActiveCommandIds"/>: a heartbeat from a new instance is what fails the commands
/// the previous instance left <c>Running</c>. A null value means an older worker that does not
/// track ownership; the server keeps extending every running command for it.
/// </param>
/// <param name="ActiveCommandIds">
/// Exactly the command ids this worker instance has claimed and not yet finished. Null from an
/// older worker; an empty list from a worker that sends <paramref name="WorkerInstanceId"/> means
/// no command is active, so any other <c>Running</c> row for the worker is abandoned.
/// </param>
/// <param name="TestSuiteCapacity">
/// The worker's configured full-test-suite default (recommended 2-4). It is not the current,
/// possibly server-throttled lane width: reporting that would feed an operator override back as
/// the fallback and stop a cleared override from restoring the worker default. Zero means an older
/// worker that does not report one.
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
    IReadOnlyList<string>? Capabilities = null,
    Guid? WorkerInstanceId = null,
    IReadOnlyList<Guid>? ActiveCommandIds = null,
    int TestSuiteCapacity = 0);

/// <summary>The authoritative worker identity returned after a heartbeat.</summary>
/// <param name="AgentCapacity">
/// The number of sessions the worker should be willing to run. It is the server's roster total
/// capped by the worker's effective session capacity, so a hire never widens a worker past what its
/// hardware can serve. It is not the supervisor limit itself: the queue still enforces the per-role,
/// per-agent and per-worker capacity.
/// </param>
/// <param name="RecommendedSessionCapacity">The hardware formula's result, before an override.</param>
/// <param name="EffectiveSessionCapacity">The cap the scheduler uses for this worker.</param>
/// <param name="MaxHeartbeatSeconds">
/// The longest heartbeat interval the server accepts. A worker that reports a larger interval is
/// clamped to this value, so the response always states the enforced maximum.
/// </param>
public sealed record WorkerHeartbeatResponse(
    Guid WorkerId,
    string Name,
    DateTimeOffset ServerTime,
    int OnlineSeconds,
    IReadOnlyList<string> Capabilities,
    int AgentCapacity = 1,
    int? RecommendedSessionCapacity = null,
    int? EffectiveSessionCapacity = null,
    string? ExpectedBuildCommit = null,
    int MaxHeartbeatSeconds = WorkerTokens.MaxHeartbeatSeconds,
    int? EffectiveTestSuiteCapacity = null);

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
    string? BuildDriftReason = null,
    int? ReportedTestSuiteCapacity = null,
    int? TestSuiteCapacityOverride = null,
    int? EffectiveTestSuiteCapacity = null)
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

    /// <summary>
    /// The separate cap for concurrent full test/verify suites. It is never derived from
    /// <see cref="SessionCapacity"/>: a worker can run many coding sessions while its verify lane
    /// runs only a few suites. The page shows both values beside each other.
    /// </summary>
    public int TestSuiteCapacity =>
        WorkerTestSuiteCapacity.EffectiveOrDefault(
            TestSuiteCapacityOverride,
            EffectiveTestSuiteCapacity ?? ReportedTestSuiteCapacity);
}

/// <summary>One command returned to a worker. The payload is a JSON object owned by its kind.</summary>
/// <param name="ExpiresAt">
/// The absolute deadline the server waiter enforces. The worker must derive its execution timeout
/// from it (minus a safety margin) so it cancels and posts a result before the server gives up.
/// Null for a legacy command that was persisted without a deadline; the worker then falls back to
/// the command kind's own deadline.
/// </param>
public sealed record WorkerCommandView(
    Guid Id,
    string Kind,
    string PayloadJson,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LeaseUntil,
    DateTimeOffset? ExpiresAt = null);

/// <summary>
/// One claim request. <paramref name="Lanes"/> is the set of lane families whose bounded queue has
/// a free slot right now; the server claims only a Pending command that resolves to one of them.
/// A null or omitted value is an older worker that cannot report lane pressure, so the server keeps
/// the unconditional claim for it. An empty list means no lane has room, so nothing is claimed and
/// the command rows stay Pending.
/// </summary>
public sealed record WorkerCommandClaimRequest(IReadOnlyList<string>? Lanes = null);

/// <summary>
/// A command platform maintenance failed because its worker went silent, was revoked, or its
/// running lease expired. The result is also the audit evidence the coordinator records.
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

/// <summary>
/// How the server settled a posted command result. The server answers every terminal state with a
/// result instead of a bare 404, so a worker that lost the first response can tell "already
/// recorded" from "the row is gone".
/// </summary>
public enum WorkerCommandCompletionOutcome
{
    /// <summary>The command was live and the result was recorded.</summary>
    Applied,

    /// <summary>The command was already Completed with the same result; this is a success ack.</summary>
    AlreadyCompleted,

    /// <summary>
    /// The command was already Completed with a different result. The stored result was kept, so a
    /// duplicate that raced or followed the first completion cannot rewrite history.
    /// </summary>
    CompletedMismatch,

    /// <summary>
    /// The command was already Failed, expired or abandoned. The stored terminal failure was kept.
    /// </summary>
    AlreadyFailed,

    /// <summary>The command is still Pending, so no live execution owns the result.</summary>
    NotRunning,

    /// <summary>The server no longer has a row for this command (404/410).</summary>
    NotFound,

    /// <summary>
    /// The completion body was rejected by the server's size limit (413). The command is not
    /// retried because a smaller retry cannot succeed; the local result stays visible in the
    /// worker's last error so the loss is not silent.
    /// </summary>
    TooLarge
}

/// <summary>
/// The server's answer to a completion post. <see cref="Status"/> is null only for a client-side
/// <see cref="WorkerCommandCompletionOutcome.NotFound"/> mapping; the API itself returns 404.
/// </summary>
public sealed record WorkerCommandCompletionResult(
    Guid CommandId,
    WorkerCommandCompletionOutcome Outcome,
    AgentAtrium.Core.Domain.WorkerCommandStatus? Status,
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
    public const string GitHeadContainsPath = "git.headContainsPath";

    /// <summary>
    /// Reads one local branch tip from the worker's shared project checkout. The server uses it
    /// for the review merge guard, which must see the same default-branch head the worker will
    /// merge into; a server-local read of a worker path is not trustworthy.
    /// </summary>
    public const string GitResolveBranchHead = "git.resolveBranchHead";

    /// <summary>
    /// Answers whether a commit is already an ancestor of the worker's default branch. The
    /// superseded-task reconciliation only closes a blocked task after this proof.
    /// </summary>
    public const string GitIsAncestor = "git.isAncestor";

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
    /// Validates and renders a worker-owned design run against the worker's local worktree. The
    /// app must not read the server path for this run; the worker maps the path and returns the
    /// rendered variants, which the app stores in its own artifact store.
    /// </summary>
    public const string DesignRender = "design.render";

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

/// <summary>
/// Transport and retention bounds shared by the worker completion endpoint, the worker client and
/// platform maintenance. They do not change what evidence may contain; they only size the base64
/// transport for the existing 25 MiB capture cap and bound the retained command receipts.
/// </summary>
public static class WorkerCommandLimits
{
    /// <summary>
    /// Kestrel's default request-body limit is 30,000,000 bytes, below the roughly 33.3 MiB base64
    /// JSON of a maximum 25 MiB evidence capture. 64 MiB keeps a margin of almost two times the
    /// largest capture (<see cref="Reviews.ReviewEvidenceLimits.MaxBase64TransportBytes"/>) so a
    /// normal capture, its manifest and the JSON envelope cannot reach the limit.
    /// </summary>
    public const long CompletionBodyBytes = 64L * 1024 * 1024;

    /// <summary>
    /// The largest result string the completion endpoint stores. It is below the request-body
    /// limit so a body that fits the transport but carries an absurd manifest is rejected with a
    /// typed outcome before a huge JSONB value is written.
    /// </summary>
    public const int CompletionResultChars = 56 * 1024 * 1024;

    /// <summary>The client budget for posting one completion, including a maximum evidence payload.</summary>
    public static readonly TimeSpan CompletionPostTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a terminal non-live command row is kept as a diagnostic receipt. Live polls keep
    /// their own five-minute retain window; pending and running rows are never aged out here.
    /// </summary>
    public static readonly TimeSpan TerminalRetention = TimeSpan.FromDays(7);

    /// <summary>True when a result string must be rejected instead of stored.</summary>
    public static bool IsResultTooLarge(string? resultJson) =>
        resultJson is { Length: > CompletionResultChars };
}

/// <summary>Request to create a worker and its one-time token.</summary>
public sealed record WorkerCreateRequest(string? Name);

/// <summary>The token is returned exactly once; only its SHA-256 hash is stored.</summary>
public sealed record WorkerCreateResponse(WorkerView Worker, string Token);

/// <summary>Token creation and hashing shared by the server and the tray app tests.</summary>
public static class WorkerTokens
{
    /// <summary>The default and minimum presence window for a worker.</summary>
    public const int OnlineSeconds = 180;

    /// <summary>
    /// The longest heartbeat interval the server accepts. A longer reported interval is clamped to
    /// this value so a buggy or hostile worker cannot stretch its own presence window forever.
    /// </summary>
    public const int MaxHeartbeatSeconds = 3600;

    /// <summary>
    /// How many heartbeat intervals a worker may miss before the server treats it as offline.
    /// Three intervals keeps one slow beat from declaring a healthy worker offline while still
    /// failing a worker that has truly stopped.
    /// </summary>
    public const int HeartbeatWindowMultiplier = 3;

    /// <summary>
    /// The heartbeat interval the server actually uses. A missing, zero or negative value (an older
    /// worker that does not report one) keeps the default presence window; a reported value is
    /// bounded by <see cref="MaxHeartbeatSeconds"/>.
    /// </summary>
    public static int? EffectiveHeartbeatSeconds(int? heartbeatSeconds) =>
        heartbeatSeconds is { } seconds && seconds > 0
            ? Math.Clamp(seconds, 1, MaxHeartbeatSeconds)
            : null;

    /// <summary>
    /// The presence window derived from a worker's reported heartbeat: the larger of the default
    /// 180 seconds and three heartbeat intervals. A worker without a reported interval keeps 180.
    /// </summary>
    public static int OnlineSecondsFor(int? heartbeatSeconds) =>
        EffectiveHeartbeatSeconds(heartbeatSeconds) is { } seconds
            ? Math.Max(OnlineSeconds, seconds * HeartbeatWindowMultiplier)
            : OnlineSeconds;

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
