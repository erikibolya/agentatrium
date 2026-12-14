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
/// One completed run the reviewer gate has not closed. The latest run succeeded, has neither a
/// reviewer verdict nor a decision, and the review can still be advanced: its project loop is
/// Running or a reviewer holds a live durable attempt. A Review row in a stopped or paused loop
/// is resumed by the next app process and does not hold this deploy; a reviewer-approved run
/// waiting for a human decision is durable and does not hold a deploy either.
/// </summary>
public sealed record MaintenanceReviewSession(
    Guid TaskId,
    string TaskTitle,
    Guid ProjectId,
    string ProjectName,
    Guid RunId);

/// <summary>
/// One task holding a live review-decision claim: an approve, reject, integration or post-merge
/// prune is in flight. The claim is written before the merge and, for an approve, cleared only
/// after the worktree prune, so a restart cannot interrupt the shared checkout mid-decision.
/// </summary>
public sealed record MaintenanceDecisionClaim(
    Guid TaskId,
    string TaskTitle,
    Guid ProjectId,
    string ProjectName,
    WorkItemStatus TaskStatus,
    DateTimeOffset ClaimUntil);

/// <summary>
/// One non-terminal worker command that a worker can still claim or execute (a live pending
/// expiry or a live running lease). The deploy drain is app-wide, so every live command counts:
/// a restart can make a worker duplicate a non-idempotent merge, reset or remove.
/// </summary>
public sealed record MaintenanceWorkerCommand(
    Guid CommandId,
    string Kind,
    WorkerCommandStatus Status,
    string WorkerName,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? LeaseUntil);

/// <summary>
/// The live drain report returned by the status and drain endpoints. <see cref="PausedProjectIds"/>
/// is a fresh read of the loops that are paused for a deploy right now, so it no longer lists a
/// project after a resume/abort resumed it. <see cref="InitialPausedProjectIds"/> keeps what the
/// drain row recorded when it paused the loops, for the deploy history.
/// </summary>
/// <remarks>
/// <see cref="State"/> and <see cref="ClaimsBlocked"/> are derived from the same read: a closed
/// claim gate without an active drain row is reported as
/// <see cref="MaintenanceStatusState.Blocked"/>, never as Idle or as a finished drain state. Only
/// an open gate reports Idle.
/// </remarks>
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
    int DecisionClaimCount,
    int WorkerCommandCount,
    int InitialActiveRunCount,
    int InitialReviewerSessionCount,
    IReadOnlyList<MaintenanceActiveRun> ActiveRuns,
    IReadOnlyList<MaintenanceReviewSession> ReviewerSessions,
    IReadOnlyList<MaintenanceDecisionClaim> DecisionClaims,
    IReadOnlyList<MaintenanceWorkerCommand> WorkerCommands,
    IReadOnlyList<Guid> PausedProjectIds,
    IReadOnlyList<string> RemainingWork,
    IReadOnlyList<Guid> InitialPausedProjectIds)
{
    /// <summary>No active drain and the claim gate is open; work can be claimed.</summary>
    public bool IsIdle => State == nameof(MaintenanceStatusState.Idle);

    /// <summary>
    /// The claim gate is closed without an active drain row: no work can be claimed. This is a
    /// stranded gate, not an idle app.
    /// </summary>
    public bool IsBlocked => State == nameof(MaintenanceStatusState.Blocked);

    public bool IsReady => State == nameof(MaintenanceDrainState.Ready);

    public bool IsDenied => State == nameof(MaintenanceDrainState.TimedOut);

    public bool IsResumed => State == nameof(MaintenanceDrainState.Resumed);

    /// <summary>
    /// No live run, reviewer session, decision claim or worker command remains, regardless of the
    /// durable row state. Ready is only honest when this is true.
    /// </summary>
    public bool HasDrainedWork =>
        ActiveRunCount == 0 &&
        ReviewerSessionCount == 0 &&
        DecisionClaimCount == 0 &&
        WorkerCommandCount == 0;

    /// <summary>
    /// The no-drain report while the claim gate is open. Idle is only ever built with
    /// <see cref="ClaimsBlocked"/> false; a closed gate with no active drain row is
    /// <see cref="Blocked"/>.
    /// </summary>
    public static MaintenanceStatusView Idle(
        int activeRunCount,
        int reviewerSessionCount,
        int decisionClaimCount,
        int workerCommandCount,
        IReadOnlyList<MaintenanceActiveRun> activeRuns,
        IReadOnlyList<MaintenanceReviewSession> reviewerSessions,
        IReadOnlyList<MaintenanceDecisionClaim> decisionClaims,
        IReadOnlyList<MaintenanceWorkerCommand> workerCommands) =>
        WithoutDrain(
            nameof(MaintenanceStatusState.Idle),
            message: null,
            claimsBlocked: false,
            activeRunCount,
            reviewerSessionCount,
            decisionClaimCount,
            workerCommandCount,
            activeRuns,
            reviewerSessions,
            decisionClaims,
            workerCommands);

    /// <summary>
    /// The no-drain report while the in-process claim gate is closed but no active drain row
    /// exists. The gate was closed before a drain was recorded or was left closed after the
    /// drain ended elsewhere; either way no work can be claimed, so Idle would be a lie.
    /// </summary>
    public static MaintenanceStatusView Blocked(
        string message,
        int activeRunCount,
        int reviewerSessionCount,
        int decisionClaimCount,
        int workerCommandCount,
        IReadOnlyList<MaintenanceActiveRun> activeRuns,
        IReadOnlyList<MaintenanceReviewSession> reviewerSessions,
        IReadOnlyList<MaintenanceDecisionClaim> decisionClaims,
        IReadOnlyList<MaintenanceWorkerCommand> workerCommands) =>
        WithoutDrain(
            nameof(MaintenanceStatusState.Blocked),
            message,
            claimsBlocked: true,
            activeRunCount,
            reviewerSessionCount,
            decisionClaimCount,
            workerCommandCount,
            activeRuns,
            reviewerSessions,
            decisionClaims,
            workerCommands);

    private static MaintenanceStatusView WithoutDrain(
        string state,
        string? message,
        bool claimsBlocked,
        int activeRunCount,
        int reviewerSessionCount,
        int decisionClaimCount,
        int workerCommandCount,
        IReadOnlyList<MaintenanceActiveRun> activeRuns,
        IReadOnlyList<MaintenanceReviewSession> reviewerSessions,
        IReadOnlyList<MaintenanceDecisionClaim> decisionClaims,
        IReadOnlyList<MaintenanceWorkerCommand> workerCommands) =>
        new(
            state,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            message,
            claimsBlocked,
            activeRunCount,
            reviewerSessionCount,
            decisionClaimCount,
            workerCommandCount,
            0,
            0,
            activeRuns,
            reviewerSessions,
            decisionClaims,
            workerCommands,
            [],
            BuildRemainingWork(activeRuns, reviewerSessions, decisionClaims, workerCommands),
            []);

    internal static IReadOnlyList<string> BuildRemainingWork(
        IReadOnlyList<MaintenanceActiveRun> activeRuns,
        IReadOnlyList<MaintenanceReviewSession> reviewerSessions,
        IReadOnlyList<MaintenanceDecisionClaim> decisionClaims,
        IReadOnlyList<MaintenanceWorkerCommand> workerCommands)
    {
        var remaining = new List<string>(
            activeRuns.Count + reviewerSessions.Count + decisionClaims.Count + workerCommands.Count);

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

        foreach (var claim in decisionClaims)
        {
            remaining.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"review decision for task '{claim.TaskTitle}' in project '{claim.ProjectName}' (task {claim.TaskStatus}, claim {claim.TaskId} expires {claim.ClaimUntil:O})"));
        }

        foreach (var command in workerCommands)
        {
            var deadline = command.Status == WorkerCommandStatus.Running
                ? command.LeaseUntil is { } lease
                    ? string.Create(CultureInfo.InvariantCulture, $"lease expires {lease:O}")
                    : "no lease deadline (legacy row)"
                : command.ExpiresAt is { } expires
                    ? string.Create(CultureInfo.InvariantCulture, $"expires {expires:O}")
                    : "no expiry (legacy row)";

            remaining.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"worker command {command.CommandId} ({command.Kind}, {command.Status}) for worker '{command.WorkerName}' {deadline}"));
        }

        return remaining;
    }
}

/// <summary>The API-facing state names. The durable row uses <see cref="MaintenanceDrainState"/>.</summary>
public static class MaintenanceStatusState
{
    /// <summary>No active drain and the claim gate is open.</summary>
    public const string Idle = "Idle";

    /// <summary>
    /// The in-process claim gate is closed but no active drain row exists. This is a stranded
    /// gate: no work can be claimed, so the report must not say Idle or a finished drain state.
    /// A resume/abort or the next app process reopens the gate.
    /// </summary>
    public const string Blocked = "Blocked";
}
