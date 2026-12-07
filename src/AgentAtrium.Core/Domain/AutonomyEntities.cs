namespace AgentAtrium.Core.Domain;

/// <summary>
/// A recurring or one-off instruction for an autonomy session. The schedule stores instants in UTC
/// and a separate IANA timezone id; recurrence is resolved in that timezone so a wall-clock "09:00
/// every weekday" keeps its local meaning across daylight-saving changes.
/// </summary>
public sealed class AutonomySchedule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;

    public string Name { get; set; } = string.Empty;

    /// <summary>The instruction an autonomy session created by this schedule must pursue.</summary>
    public string Objective { get; set; } = string.Empty;

    public AutonomyRecurrence Recurrence { get; set; } = AutonomyRecurrence.OneOff;

    /// <summary>IANA timezone id (for example <c>Europe/Prague</c>) used to resolve local occurrences.</summary>
    public string TimeZoneId { get; set; } = "UTC";

    /// <summary>The first occurrence. For recurring schedules its local time of day is the anchor.</summary>
    public DateTimeOffset StartAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Exclusive upper bound of the schedule's window. Null leaves the schedule open-ended, in
    /// which case the caller supplies the resolution window. When set it must be after
    /// <see cref="StartAt"/>.
    /// </summary>
    public DateTimeOffset? EndAt { get; set; }

    /// <summary>Required for <see cref="AutonomyRecurrence.Interval"/>; the gap in elapsed minutes.</summary>
    public int? IntervalMinutes { get; set; }

    /// <summary>Required for <see cref="AutonomyRecurrence.Weekly"/>; the selected local weekdays.</summary>
    public AutonomyWeekday DaysOfWeek { get; set; } = AutonomyWeekday.None;

    /// <summary>
    /// How long one occurrence may run. The session window is
    /// <c>[ScheduledFor, ScheduledFor + DurationMinutes]</c>; a late start never extends it.
    /// </summary>
    public int DurationMinutes { get; set; } = 60;

    /// <summary>
    /// The maximum number of proposals a session from this schedule may submit. Zero disables the
    /// proposal pass while still allowing the session to run human work.
    /// </summary>
    public int MaxProposals { get; set; } = 1;

    /// <summary>The hard session spend cap in USD. Zero allows no model spend; negative is invalid.</summary>
    public decimal BudgetCapUsd { get; set; } = 25m;

    /// <summary>
    /// A disabled schedule keeps its history but produces no new occurrences. The calculator is
    /// pure and does not read this flag; the caller decides whether to resolve a disabled schedule.
    /// </summary>
    public bool Enabled { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<AutonomySession> Sessions { get; set; } = [];
}

/// <summary>
/// One occurrence of an autonomy schedule. The pair (schedule, occurrence key) is unique, so
/// replaying a schedule tick creates at most one session per occurrence.
/// </summary>
public sealed class AutonomySession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;

    /// <summary>Null for a manually started session; set for a session created from a schedule.</summary>
    public Guid? ScheduleId { get; set; }
    public AutonomySchedule? Schedule { get; set; }

    /// <summary>
    /// The idempotent key from <see cref="AutonomyScheduleCalculator.OccurrenceKey"/>. A manual
    /// session uses a key that is unique to it. Unique together with <see cref="ScheduleId"/>.
    /// </summary>
    public string OccurrenceKey { get; set; } = string.Empty;

    /// <summary>The instant the occurrence was scheduled for (UTC).</summary>
    public DateTimeOffset ScheduledFor { get; set; }

    public AutonomySessionStatus Status { get; set; } = AutonomySessionStatus.Planned;
    public string Objective { get; set; } = string.Empty;

    /// <summary>The typed reason a session reached a terminal state, or null while it is active.</summary>
    public AutonomyStopReason? StopReason { get; set; }

    /// <summary>
    /// Exclusive end of the session window. It is derived from the occurrence and the schedule
    /// duration, never from a late start, so a late tick shortens the window.
    /// </summary>
    public DateTimeOffset? EndsAt { get; set; }

    /// <summary>Snapshot of the effective proposal cap for this session.</summary>
    public int MaxProposals { get; set; } = 1;

    /// <summary>Snapshot of the effective session budget cap in USD.</summary>
    public decimal BudgetCapUsd { get; set; } = 25m;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }

    public string? Summary { get; set; }
    public string? Error { get; set; }

    public List<AutonomyProposal> Proposals { get; set; } = [];
    public List<AutonomyReport> Reports { get; set; } = [];
    public List<AutonomyDecision> Decisions { get; set; } = [];
    public List<TaskItem> Tasks { get; set; } = [];
}

/// <summary>
/// One proposal an autonomy session submits for a decision. <see cref="Ordinal"/> is 1-based and
/// unique inside the session, so a retried submit at the same ordinal is rejected while a session
/// may still submit up to its <see cref="AutonomySession.MaxProposals"/>.
/// </summary>
public sealed class AutonomyProposal
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SessionId { get; set; }
    public AutonomySession Session { get; set; } = null!;

    /// <summary>1-based order inside the session; the session id plus ordinal is unique.</summary>
    public int Ordinal { get; set; } = 1;

    public string Title { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;

    /// <summary>Why the session proposes this work and what it expects to change.</summary>
    public string Rationale { get; set; } = string.Empty;

    public AutonomyProposalStatus Status { get; set; } = AutonomyProposalStatus.Draft;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DecidedAt { get; set; }

    public List<AutonomyDecision> Decisions { get; set; } = [];
    public List<TaskItem> Tasks { get; set; } = [];
}

/// <summary>An append-only report written by an autonomy session.</summary>
public sealed class AutonomyReport
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SessionId { get; set; }
    public AutonomySession Session { get; set; } = null!;

    public AutonomyReportKind Kind { get; set; } = AutonomyReportKind.Progress;
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;

    /// <summary>The stable schema marker, currently <c>autonomy-report/v1</c>.</summary>
    public string SchemaVersion { get; set; } = "autonomy-report/v1";

    /// <summary>Monotonic version within the session; the first generated report is version 1.</summary>
    public int Version { get; set; } = 1;

    /// <summary>SHA-256 of the canonical payload without the generated time.</summary>
    public string ContentHash { get; set; } = string.Empty;

    /// <summary><c>window_end</c> or <c>on_demand</c>.</summary>
    public string Trigger { get; set; } = "on_demand";

    public DateTimeOffset? WindowStart { get; set; }
    public DateTimeOffset? WindowEnd { get; set; }
    public DateTimeOffset GeneratedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>The complete <c>autonomy-report/v1</c> payload as JSON.</summary>
    public string PayloadJson { get; set; } = "{}";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// A durable decision on an autonomy proposal. The proposal id is unique when set, so a decision
/// cannot be applied twice or replaced by a racing writer.
/// </summary>
public sealed class AutonomyDecision
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SessionId { get; set; }
    public AutonomySession Session { get; set; } = null!;

    public Guid? ProposalId { get; set; }
    public AutonomyProposal? Proposal { get; set; }

    public AutonomyDecisionKind Kind { get; set; }
    public string Actor { get; set; } = string.Empty;
    public string? Rationale { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
