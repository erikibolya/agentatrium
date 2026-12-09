using AgentAtrium.Core.Workers;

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
    TimeSpan? HeartbeatAge)
{
    public bool Stale => Health == nameof(WorkerHealthState.Stale);

    public bool Offline =>
        Health is nameof(WorkerHealthState.Offline) or nameof(WorkerHealthState.NeverSeen);

    public bool Revoked => Health == nameof(WorkerHealthState.Revoked);

    public bool Healthy => Health == nameof(WorkerHealthState.Online);

    /// <summary>A short human-readable age; the exact timestamp stays on the row.</summary>
    public string HeartbeatAgeLabel => HeartbeatAge switch
    {
        null => "never",
        { TotalSeconds: < 1 } => "just now",
        { TotalSeconds: < 60 } age => $"{age.TotalSeconds:0}s ago",
        { TotalMinutes: < 60 } age => $"{age.TotalMinutes:0}m ago",
        { TotalHours: < 24 } age => $"{age.TotalHours:0}h ago",
        { } age => $"{age.TotalDays:0}d ago"
    };
}

/// <summary>
/// Platform maintenance's read-only view of one project loop: whether the loop is running, waiting
/// or needs a human, the typed attention reason, and the health of every worker assigned to it.
/// </summary>
public sealed record ProjectPlatformHealthView(
    string State,
    string? AttentionReason,
    string? Detail,
    IReadOnlyList<ProjectWorkerHealthView> Workers)
{
    public bool NeedsAttention => AttentionReason is not null;

    public bool HasWorkers => Workers.Count > 0;

    public bool HasUnhealthyWorker => Workers.Any(worker => worker.Stale || worker.Offline || worker.Revoked);
}
