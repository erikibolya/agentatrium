using AgentAtrium.Core.Domain;
using AgentAtrium.Supervisor;

namespace AgentAtrium.Web.Models;

/// <summary>How the board labels a persisted autonomy session. It is derived, never stored.</summary>
public enum AutonomyBannerState
{
    Scheduled,
    Active,
    Ending,
    ReportReady,
    Stopped,
    Refused
}

/// <summary>Wording shared by the dialog and the service so the UI and server refuse identically.</summary>
public static class AutonomyMessages
{
    /// <summary>
    /// The refusal shown when a project already runs a session. It is a display string, so it
    /// follows the selected language; callers that need a stable code use the field name.
    /// </summary>
    public static string ActiveSession => AgentAtrium.Web.Localization.UiText.Messages.AutonomyAlreadyActive;
}

/// <summary>One field-level error rendered in the dialog's accessible error summary.</summary>
public sealed record AutonomyFieldError(string Field, string Message);

/// <summary>The dialog's draft. Missing values stay null so server validation can report them.</summary>
public sealed record AutonomyStartInput(
    Guid? ProjectId,
    DateTime? Start,
    DateTime? End,
    string? Cadence,
    string? TimeZoneId,
    decimal? BudgetCapUsd,
    int? MaxProposals,
    string? Objective);

/// <summary>The result of starting or stopping autonomy. A refusal is explicit and never optimistic.</summary>
public sealed record AutonomyActionResult(
    bool Succeeded,
    string? Message,
    IReadOnlyList<AutonomyFieldError> Errors,
    AutonomyBoardView? Board,
    Guid? SessionId)
{
    public static AutonomyActionResult Success(AutonomyBoardView board, Guid? sessionId, string? message = null) =>
        new(true, message, [], board, sessionId);

    public static AutonomyActionResult Failure(string message, IReadOnlyList<AutonomyFieldError> errors,
        AutonomyBoardView? board = null) =>
        new(false, message, errors, board, null);
}

/// <summary>The project-level autonomy read model for the banner and dialog.</summary>
public sealed record AutonomyBoardView(
    Guid ProjectId,
    string ProjectName,
    ReviewMode ReviewMode,
    LoopStatus LoopStatus,
    bool CanStart,
    string? BlockingMessage,
    AutonomySessionCard? Session,
    IReadOnlyList<AutonomySessionCard> RecentSessions,
    int HumanQueueCount,
    DateTimeOffset Now);

/// <summary>One persisted session projected for the banner. The report URL is always the real id.</summary>
public sealed record AutonomySessionCard(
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
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    int MaxProposals,
    int ProposalCount,
    decimal BudgetCapUsd,
    decimal SpendUsd,
    string? CurrentTaskTitle,
    Guid? CurrentTaskId,
    WorkItemStatus? CurrentTaskStatus,
    int ReportCount,
    string TimeZoneId = "UTC")
{
    /// <summary>
    /// The session review page is the persisted report and the only human decision surface, so the
    /// banner's Report action lands there. The raw report stays reachable from that page.
    /// </summary>
    public string ReportUrl => $"/autonomy/sessions/{Id}";
}

/// <summary>The persisted report page for one session.</summary>
public sealed record AutonomySessionDetail(
    Guid Id,
    Guid ProjectId,
    string ProjectName,
    string Objective,
    AutonomySessionStatus Status,
    AutonomyStopReason? StopReason,
    string? StopDetail,
    string? Summary,
    DateTimeOffset ScheduledFor,
    DateTimeOffset? EndsAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    int MaxProposals,
    int ProposalCount,
    decimal BudgetCapUsd,
    decimal SpendUsd,
    IReadOnlyList<AutonomyTaskView> Tasks,
    IReadOnlyList<AutonomyProposalView> Proposals,
    IReadOnlyList<AutonomyReportView> Reports,
    string TimeZoneId = "UTC");

public sealed record AutonomyTaskView(
    Guid Id,
    string Title,
    WorkItemStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt);

public sealed record AutonomyProposalView(
    Guid Id,
    int Ordinal,
    string Title,
    string Summary,
    string Rationale,
    AutonomyProposalStatus Status,
    DateTimeOffset CreatedAt);

public sealed record AutonomyReportView(
    Guid Id,
    AutonomyReportKind Kind,
    string Title,
    string Body,
    DateTimeOffset CreatedAt);
