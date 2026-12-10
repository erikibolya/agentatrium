using AgentAtrium.Core.Workers;
using AgentAtrium.Supervisor;

namespace AgentAtrium.Web.Models;

/// <summary>
/// One worker that can run a project's work, with the reported build commit and heartbeat age. The
/// assignment says whether the worker comes from the project default or an agent override, so a
/// stale override cannot be hidden behind a healthy default.
/// </summary>
public sealed record ProjectWorkerHealthView(
    Guid WorkerId,
    string Name,
    string Health,
    string Assignment,
    string? BuildCommit,
    DateTimeOffset? LastSeenAt,
    TimeSpan? HeartbeatAge,
    string? ExpectedBuildCommit = null,
    string BuildState = nameof(WorkerBuildState.Unknown),
    string? BuildDriftReason = null)
{
    public bool Stale => Health == nameof(WorkerHealthState.Stale);

    public bool Offline =>
        Health is nameof(WorkerHealthState.Offline) or nameof(WorkerHealthState.NeverSeen);

    public bool Revoked => Health == nameof(WorkerHealthState.Revoked);

    public bool Healthy => Health == nameof(WorkerHealthState.Online);

    /// <summary>The typed StaleWorker flag: a known worker commit differs from the platform build.</summary>
    public bool IsStaleWorker => BuildState == nameof(WorkerBuildState.Stale);
}

/// <summary>
/// Platform maintenance's read-only view of one project loop: whether the loop is running, waiting
/// or needs a human, the typed reason, and the health of every worker assigned to it.
/// </summary>
public sealed record ProjectPlatformHealthView(
    string State,
    string? Reason,
    string? Detail,
    IReadOnlyList<ProjectWorkerHealthView> Workers,
    bool ClaimsBlocked = false)
{
    /// <summary>
    /// Only <see cref="LoopMaintenanceDisposition.NeedsAttention"/> is an attention state. A
    /// deliberate pause, a human stop and an idle queue-empty wait carry a typed reason too, but
    /// they are normal states and must not raise the amber attention banner.
    /// </summary>
    public bool NeedsAttention =>
        State == nameof(LoopMaintenanceDisposition.NeedsAttention);

    /// <summary>The typed reason only when this really is an attention state.</summary>
    public string? AttentionReason => NeedsAttention ? Reason : null;

    /// <summary>The value the board and API surface; never a reason for a normal state.</summary>
    public string? EffectiveAttentionReason => AttentionReason;

    public bool HasWorkers => Workers.Count > 0;

    public bool HasUnhealthyWorker => Workers.Any(worker => worker.Stale || worker.Offline || worker.Revoked);
}
