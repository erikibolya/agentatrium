namespace AgentAtrium.Core.Domain;

/// <summary>How a temporary boost decides when it ends.</summary>
public enum TemporaryBoostMode
{
    /// <summary>Ends at a chosen instant (15/30/60/120 minutes by default).</summary>
    Duration = 0,

    /// <summary>Ends when every task in the immutable snapshot is terminal, or a human stops it.</summary>
    TaskSet = 1,

    /// <summary>
    /// Ends at a chosen instant like <see cref="Duration"/>, but the human chooses only a ceiling:
    /// the auto scheduler adds an externalist for a role only while that role has claimable work
    /// without an available agent.
    /// </summary>
    Auto = 2
}

/// <summary>The durable lifecycle of one temporary boost.</summary>
public enum TemporaryBoostStatus
{
    /// <summary>The boost is contributing temporary agents and may claim work.</summary>
    Active = 0,

    /// <summary>The duration boundary passed; the boost no longer claims new work.</summary>
    Expired = 1,

    /// <summary>Every task in the snapshot reached Done, Blocked or Cancelled.</summary>
    Completed = 2,

    /// <summary>A human stopped the boost.</summary>
    Stopped = 3
}

/// <summary>
/// One project-scoped temporary capacity boost. The row is the durable source of truth for the
/// mode, the snapshot and the end state; the temporary <see cref="AgentInstance"/> rows point back
/// through <see cref="AgentInstance.TemporaryBoostId"/> and never join the permanent roster.
/// </summary>
/// <remarks>
/// A boost is additive: it can only add temporary agents, never remove or edit a permanent agent.
/// A TaskSet boost stores an immutable task-id snapshot. The queue will not let one of its temporary
/// agents claim any task outside that snapshot, so work created after the snapshot can neither
/// extend the boost nor consume its capacity. Duration boosts stop claiming at
/// <see cref="ExpiresAt"/> even before the reaper writes <see cref="TemporaryBoostStatus.Expired"/>.
/// In-flight runs are allowed to finish; cleanup only stops new claims and hides/releases the
/// temporary agents.
/// </remarks>
public sealed class TemporaryBoost
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;

    /// <summary>
    /// The team the boost staffs. Every externalist it creates inherits this value, so a temporary
    /// agent is grouped and counted exactly like a permanent member of that team. The
    /// AddTemporaryBoostTeam backfill and a fresh boost both persist it; it is nullable only for a
    /// hand-built project that predates teams.
    /// </summary>
    public Guid? TeamId { get; set; }
    public Team? Team { get; set; }

    public TemporaryBoostMode Mode { get; set; } = TemporaryBoostMode.Duration;
    public TemporaryBoostStatus Status { get; set; } = TemporaryBoostStatus.Active;

    /// <summary>How many externalists the human asked for across all roles.</summary>
    public int RequestedAgents { get; set; }

    /// <summary>How many externalists were actually created after the worker/fairness caps.</summary>
    public int GrantedAgents { get; set; }

    /// <summary>
    /// The hard ceiling for an <see cref="TemporaryBoostMode.Auto"/> boost: the scheduler may never
    /// hold more live externalists for this boost than this number. Null for the explicit modes,
    /// whose request already fixes the count.
    /// </summary>
    public int? Ceiling { get; set; }

    /// <summary>The requested role mix. The created agents follow the granted distribution.</summary>
    public List<TemporaryBoostRoleAllocation> Roles { get; set; } = [];

    /// <summary>
    /// The immutable task-id snapshot for <see cref="TemporaryBoostMode.TaskSet"/>. It is empty for
    /// a duration boost. New tasks are never inserted here after the boost starts.
    /// </summary>
    public List<Guid> TaskSetTaskIds { get; set; } = [];

    /// <summary>A visible explanation when the request was capped below what the human asked for.</summary>
    public string? Warning { get; set; }

    public string CreatedBy { get; set; } = TemporaryBoostActors.Human;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Duration boundary. Null for a task-set boost.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? StoppedAt { get; set; }
    public DateTimeOffset StatusChangedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>The last time the reaper evaluated the boost; useful to explain a delayed end.</summary>
    public DateTimeOffset? LastEvaluatedAt { get; set; }

    public List<AgentInstance> Agents { get; set; } = [];
    public List<TemporaryBoostEvent> Events { get; set; } = [];

    public bool IsActive(DateTimeOffset now) =>
        Status == TemporaryBoostStatus.Active
        && (ExpiresAt is null || ExpiresAt > now);
}

/// <summary>One role's share of a temporary boost. Serialized as jsonb on the boost row.</summary>
public sealed record TemporaryBoostRoleAllocation(Guid RoleId, string RoleName, int Agents);

/// <summary>
/// Labels for trusted server-side boost actors. An interactive boost records the authenticated
/// account id instead, so these constants are written only by internal code (the scheduler, the
/// reaper and unattributed legacy callers) and are never accepted from a request body.
/// </summary>
public static class TemporaryBoostActors
{
    /// <summary>Legacy label for a human action that could not resolve an account id.</summary>
    public const string Human = "human";

    /// <summary>Written by the periodic reaper when it expires or completes a boost.</summary>
    public const string Reaper = "temporary-boost-reaper";

    /// <summary>Written by the supervisor/auto scheduler when it expands a boost.</summary>
    public const string Supervisor = "supervisor";
}

/// <summary>Stable audit event names for the temporary-boost ledger.</summary>
public static class TemporaryBoostEventTypes
{
    public const string Created = "boost.created";
    public const string Capped = "boost.capped";
    public const string Started = "boost.started";
    public const string Expanded = "boost.expanded";
    public const string Stopped = "boost.stopped";
    public const string Expired = "boost.expired";
    public const string Completed = "boost.completed";
    public const string Cleaned = "boost.cleaned";
}

/// <summary>One append-only audit row for a temporary boost.</summary>
public sealed class TemporaryBoostEvent
{
    /// <summary>Time-ordered UUIDv7 so audit ids sort with their creation time.</summary>
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid BoostId { get; set; }
    public TemporaryBoost Boost { get; set; } = null!;
    public string Type { get; set; } = string.Empty;
    public string Actor { get; set; } = TemporaryBoostActors.Human;
    public string? Detail { get; set; }
    public string PayloadJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
