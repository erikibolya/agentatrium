using AgentAtrium.Core.Domain;

namespace AgentAtrium.Supervisor;

/// <summary>Typed failure an autonomy control action can return.</summary>
public enum AutonomyControlError
{
    None,
    ProjectNotFound,
    ReviewModeAutonomous,
    SupervisorPaused,
    SupervisorStopped,
    InvalidState
}

/// <summary>One persisted session, projected for the board and API.</summary>
public sealed record AutonomySessionView(
    Guid Id,
    Guid ProjectId,
    Guid? ScheduleId,
    string Objective,
    AutonomySessionStatus Status,
    AutonomyStopReason? StopReason,
    string? StopDetail,
    string? Summary,
    DateTimeOffset ScheduledFor,
    DateTimeOffset? EndsAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    int MaxProposals,
    int ProposalCount,
    decimal BudgetCapUsd,
    decimal SpendUsd);

/// <summary>The project-level autonomy state: the active session, recent history and the gates.</summary>
public sealed record AutonomyProjectStatus(
    Guid ProjectId,
    string ProjectName,
    ReviewMode ReviewMode,
    LoopStatus LoopStatus,
    AutonomySessionView? ActiveSession,
    IReadOnlyList<AutonomySessionView> RecentSessions,
    int HumanQueueCount,
    bool CanStart,
    string? BlockingMessage);

/// <summary>The result of a start, stop or status read. A failed action never returns an optimistic state.</summary>
public sealed record AutonomyControlResult(
    AutonomyProjectStatus? Status,
    AutonomySessionView? Session,
    AutonomyControlError Error,
    string? Message,
    IReadOnlyList<AutonomyValidationIssue>? Issues = null)
{
    public bool Succeeded => Error == AutonomyControlError.None && Status is not null;

    public static AutonomyControlResult Success(AutonomyProjectStatus status, AutonomySessionView? session) =>
        new(status, session, AutonomyControlError.None, null);

    public static AutonomyControlResult Failure(
        AutonomyControlError error,
        string message,
        AutonomyProjectStatus? status = null,
        AutonomySessionView? session = null,
        IReadOnlyList<AutonomyValidationIssue>? issues = null) =>
        new(status, session, error, message, issues);
}

/// <summary>One field-level validation problem, addressed by a stable field name.</summary>
public sealed record AutonomyValidationIssue(string Field, string Message);

/// <summary>Optional manual-start parameters. Missing values fall back to the host defaults.</summary>
public sealed record StartAutonomySessionRequest(
    string Objective,
    int? DurationMinutes = null,
    int? MaxProposals = null,
    decimal? BudgetCapUsd = null);

/// <summary>
/// The validated shape of a one-off or recurring autonomy schedule. The dialog resolves wall-clock
/// input to instants in <see cref="TimeZoneId"/> before calling the runner.
/// </summary>
public sealed record StartAutonomyScheduleRequest(
    string Name,
    string Objective,
    AutonomyRecurrence Recurrence,
    string TimeZoneId,
    DateTimeOffset StartAt,
    DateTimeOffset? EndAt,
    int DurationMinutes,
    int MaxProposals,
    decimal BudgetCapUsd,
    int? IntervalMinutes = null,
    AutonomyWeekday DaysOfWeek = AutonomyWeekday.None);
