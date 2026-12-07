using System.Globalization;
using AgentAtrium.Core.Domain;

namespace AgentAtrium.Supervisor;

/// <summary>Deployment-drain settings bound from the <c>Maintenance</c> configuration section.</summary>
public sealed class MaintenanceOptions
{
    public const string SectionName = "Maintenance";

    /// <summary>Default wait for active runs and reviewer sessions. Default 300 seconds.</summary>
    public int DrainTimeoutSeconds { get; set; } = 300;

    /// <summary>Upper bound a caller may request for one drain wait. Default 3600 seconds.</summary>
    public int MaxDrainTimeoutSeconds { get; set; } = 3600;

    /// <summary>How often the drain wait re-reads active work. Default 500 ms.</summary>
    public int PollMilliseconds { get; set; } = 500;
}

/// <summary>One run that still holds a live OpenCode turn.</summary>
public sealed record MaintenanceActiveRun(
    Guid RunId,
    Guid TaskId,
    string TaskTitle,
    Guid ProjectId,
    string ProjectName,
    RunStatus Status,
    DateTimeOffset StartedAt);

/// <summary>
/// One completed run the reviewer gate has not closed. The latest run succeeded and has neither a
/// reviewer verdict nor a decision, so a reviewer OpenCode session is still owed (in flight or
/// interrupted by a crash). A reviewer-approved run waiting for a human decision is durable and
/// does not hold a deploy; the supervisor resumes that path after the restart.
/// </summary>
public sealed record MaintenanceReviewSession(
    Guid TaskId,
    string TaskTitle,
    Guid ProjectId,
    string ProjectName,
    Guid RunId);

/// <summary>The live drain report returned by the status and drain endpoints.</summary>
public sealed record MaintenanceStatusView(
    string State,
    Guid? DrainId,
    string? Actor,
    string? InstanceId,
    DateTimeOffset? StartedAt,
    DateTimeOffset? DeadlineAt,
    DateTimeOffset? UpdatedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? ResumedAt,
    string? ResumedBy,
    string? Message,
    bool ClaimsBlocked,
    int ActiveRunCount,
    int ReviewerSessionCount,
    int InitialActiveRunCount,
    int InitialReviewerSessionCount,
    IReadOnlyList<MaintenanceActiveRun> ActiveRuns,
    IReadOnlyList<MaintenanceReviewSession> ReviewerSessions,
    IReadOnlyList<Guid> PausedProjectIds,
    IReadOnlyList<string> RemainingWork)
{
    public bool IsIdle => State == "Idle";

    public bool IsReady => State == nameof(MaintenanceDrainState.Ready);

    public bool IsDenied => State == nameof(MaintenanceDrainState.TimedOut);

    public bool IsResumed => State == nameof(MaintenanceDrainState.Resumed);

    /// <summary>No live run or review session remains, regardless of the durable row state.</summary>
    public bool HasDrainedWork => ActiveRunCount == 0 && ReviewerSessionCount == 0;

    public static MaintenanceStatusView Idle(
        bool claimsBlocked,
        int activeRunCount,
        int reviewerSessionCount,
        IReadOnlyList<MaintenanceActiveRun> activeRuns,
        IReadOnlyList<MaintenanceReviewSession> reviewerSessions) =>
        new(
            nameof(MaintenanceStatusState.Idle),
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            claimsBlocked,
            activeRunCount,
            reviewerSessionCount,
            0,
            0,
            activeRuns,
            reviewerSessions,
            [],
            BuildRemainingWork(activeRuns, reviewerSessions));

    internal static IReadOnlyList<string> BuildRemainingWork(
        IReadOnlyList<MaintenanceActiveRun> activeRuns,
        IReadOnlyList<MaintenanceReviewSession> reviewerSessions)
    {
        var remaining = new List<string>(activeRuns.Count + reviewerSessions.Count);

        foreach (var run in activeRuns)
        {
            // A synthetic entry (empty run id) is a claim registered before its Run row exists.
            var label = run.RunId == Guid.Empty
                ? "pending claim"
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"run {run.RunId} ({run.Status})");

            remaining.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{label} for task '{run.TaskTitle}' in project '{run.ProjectName}'"));
        }

        foreach (var review in reviewerSessions)
        {
            remaining.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"review session for task '{review.TaskTitle}' in project '{review.ProjectName}' (run {review.RunId})"));
        }

        return remaining;
    }
}

/// <summary>The API-facing state names. The durable row uses <see cref="MaintenanceDrainState"/>.</summary>
public static class MaintenanceStatusState
{
    public const string Idle = "Idle";
}
