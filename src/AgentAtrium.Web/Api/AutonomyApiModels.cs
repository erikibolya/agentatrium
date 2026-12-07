using AgentAtrium.Core.Domain;
using AgentAtrium.Supervisor;

namespace AgentAtrium.Web.Api;

/// <summary>One session in the autonomy API. Enums are strings so the payload is stable.</summary>
public sealed record AutonomySessionResponse(
    Guid Id,
    Guid ProjectId,
    Guid? ScheduleId,
    string Objective,
    string Status,
    string? StopReason,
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
    decimal SpendUsd)
{
    public static AutonomySessionResponse From(AutonomySessionView session) => new(
        session.Id,
        session.ProjectId,
        session.ScheduleId,
        session.Objective,
        session.Status.ToString(),
        session.StopReason?.ToString(),
        session.StopDetail,
        session.Summary,
        session.ScheduledFor,
        session.EndsAt,
        session.CreatedAt,
        session.StartedAt,
        session.EndedAt,
        session.MaxProposals,
        session.ProposalCount,
        session.BudgetCapUsd,
        session.SpendUsd);
}

/// <summary>The project-level autonomy state returned by the status and action endpoints.</summary>
public sealed record AutonomyStatusResponse(
    Guid ProjectId,
    string ProjectName,
    string ReviewMode,
    string LoopStatus,
    AutonomySessionResponse? ActiveSession,
    IReadOnlyList<AutonomySessionResponse> RecentSessions,
    int HumanQueueCount,
    bool CanStart,
    string? BlockingMessage)
{
    public static AutonomyStatusResponse From(AutonomyProjectStatus status) => new(
        status.ProjectId,
        status.ProjectName,
        status.ReviewMode.ToString(),
        status.LoopStatus.ToString(),
        status.ActiveSession is { } active ? AutonomySessionResponse.From(active) : null,
        status.RecentSessions.Select(AutonomySessionResponse.From).ToArray(),
        status.HumanQueueCount,
        status.CanStart,
        status.BlockingMessage);
}

/// <summary>Optional body for <c>POST /api/autonomy/{projectId}/start</c>.</summary>
public sealed record AutonomyStartRequest(
    string? Objective,
    int? DurationMinutes,
    int? MaxProposals,
    decimal? BudgetCapUsd)
{
    public StartAutonomySessionRequest ToRequest() => new(
        Objective ?? string.Empty,
        DurationMinutes,
        MaxProposals,
        BudgetCapUsd);
}

/// <summary>A typed autonomy API error. It never carries an optimistic session state.</summary>
public sealed record AutonomyErrorResponse(
    string Error,
    string? Message,
    Guid? SessionId = null,
    IReadOnlyList<AutonomyValidationIssue>? Issues = null);

/// <summary>
/// One-off or recurring schedule request for
/// <c>POST /api/autonomy/{projectId}/schedule</c>. Instants are UTC; the timezone id is the IANA
/// zone used to resolve recurring wall-clock occurrences.
/// </summary>
public sealed record AutonomyScheduleRequest(
    string? Name,
    string? Objective,
    string? Recurrence,
    DateTimeOffset? StartAt,
    DateTimeOffset? EndAt,
    string? TimeZoneId,
    int? DurationMinutes,
    int? MaxProposals,
    decimal? BudgetCapUsd,
    int? IntervalMinutes = null,
    int? DaysOfWeek = null)
{
    public bool TryToRequest(out StartAutonomyScheduleRequest? request, out string? error)
    {
        request = null;
        error = null;

        if (StartAt is null)
        {
            error = "startAt is required.";
            return false;
        }

        var recurrence = Recurrence?.Trim().ToLowerInvariant() switch
        {
            "oneoff" or "one-off" => AutonomyRecurrence.OneOff,
            "daily" => AutonomyRecurrence.Daily,
            "weekly" => AutonomyRecurrence.Weekly,
            "interval" => AutonomyRecurrence.Interval,
            _ => (AutonomyRecurrence?)null
        };

        if (recurrence is null)
        {
            error = "recurrence must be one of OneOff, Daily, Weekly or Interval.";
            return false;
        }

        var duration = DurationMinutes ?? 60;
        var start = StartAt.Value;
        request = new StartAutonomyScheduleRequest(
            string.IsNullOrWhiteSpace(Name)
                ? $"Autonomy {start:yyyy-MM-dd HH:mm}"
                : Name,
            Objective ?? string.Empty,
            recurrence.Value,
            TimeZoneId ?? "UTC",
            start,
            EndAt,
            duration,
            MaxProposals ?? 1,
            BudgetCapUsd ?? 25m,
            recurrence == AutonomyRecurrence.Interval ? IntervalMinutes ?? duration : null,
            recurrence == AutonomyRecurrence.Weekly
                ? (AutonomyWeekday)(DaysOfWeek ?? 0)
                : AutonomyWeekday.None);
        return true;
    }
}
