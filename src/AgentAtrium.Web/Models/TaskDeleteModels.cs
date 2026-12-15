namespace AgentAtrium.Web.Models;

/// <summary>
/// The actors allowed to permanently delete a task. Deletion is a human-only board action; agents,
/// the supervisor, the orchestrator and the machine/MCP surface have no delete entry point.
/// </summary>
public static class TaskDeleteActors
{
    public const string Human = "human";
}

/// <summary>Typed outcome of a permanent task deletion. Refusals never report optimistic success.</summary>
public enum TaskDeleteError
{
    None,
    HumanOnly,
    AdminOnly,
    TaskNotFound,
    TitleMismatch,
    ActiveRun,
    LiveLease,
    ActiveDecisionClaim,
    TaskRunning,
    TaskInReview,
    GoalHasChildren,
    UnsupportedTaskKind,
    DesignPreviewActive,
    InvalidWorktreePath,
    CleanupFailed,
    Conflict
}

/// <summary>
/// The persisted inventory removed by a confirmed task delete. Worktrees, branches, evidence and
/// intake folders are counted from what the task records and what exists on disk.
/// </summary>
public sealed record TaskDeleteRemoved(
    int Runs,
    int RunEvents,
    int ReviewAttempts,
    int ReviewCosts,
    int Approvals,
    int RetryGuidanceAudits,
    int TaskRecoveries,
    int RemediationChats,
    int RemediationChatMessages,
    int DesignStudies,
    int ProjectAudits,
    int BudgetReservations,
    int Worktrees,
    int Branches,
    int EvidenceDirectories,
    int IntakeDirectories);

/// <summary>
/// Result of a permanent task delete. <see cref="Error"/> is
/// <see cref="TaskDeleteError.CleanupFailed"/> when the row transaction committed but one or more
/// workspace artifacts could not be removed; <see cref="FailedArtifacts"/> then names them.
/// </summary>
public sealed record TaskDeleteResult(
    TaskDeleteError Error,
    string? Message,
    Guid TaskId,
    TaskDeleteRemoved? Removed = null,
    IReadOnlyList<string>? FailedArtifacts = null)
{
    public bool Succeeded => Error == TaskDeleteError.None;

    public bool PartialFailure => Error == TaskDeleteError.CleanupFailed;

    public static TaskDeleteResult Success(Guid taskId, TaskDeleteRemoved removed) =>
        new(TaskDeleteError.None, null, taskId, removed);

    public static TaskDeleteResult Failure(TaskDeleteError error, string message, Guid taskId = default) =>
        new(error, message, taskId);

    public static TaskDeleteResult PartialCleanup(
        Guid taskId,
        TaskDeleteRemoved removed,
        IReadOnlyList<string> failedArtifacts,
        string message) =>
        new(TaskDeleteError.CleanupFailed, message, taskId, removed, failedArtifacts);
}
