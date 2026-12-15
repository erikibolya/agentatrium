using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Worktrees;

/// <summary>
/// The typed state of the platform-owned project synchronization. It is deliberately separate from
/// <see cref="ProjectSyncOutcome"/>: the outcome describes one checkout repair, while this state also
/// covers work a hosted service skipped (no worker, busy project, maintenance drain) and the forge
/// result after a repair.
/// </summary>
public enum ProjectSyncState
{
    /// <summary>The project has not been synchronized yet in this process.</summary>
    Idle,

    /// <summary>The project has no assigned worker, so the platform cannot inspect its checkout.</summary>
    NoWorker,

    /// <summary>The host is draining or synchronization is disabled; no checkout was touched.</summary>
    Disabled,

    /// <summary>A run is in flight; synchronization waited instead of mutating the checkout.</summary>
    Busy,

    /// <summary>The checkout is already current and no auto-sync pull request is needed.</summary>
    UpToDate,

    /// <summary>The local default was merged with its remote and was already level afterwards.</summary>
    Synchronized,

    /// <summary>
    /// Rapid mode is holding reviewed local commits until a batch trigger fires. No PR was
    /// created, replaced or closed on this pass.
    /// </summary>
    Batching,

    /// <summary>A fresh auto-sync branch was pushed and its pull request is open.</summary>
    Published,

    /// <summary>A stale auto-sync pull request was backed up and closed before the fresh branch.</summary>
    Superseded,

    /// <summary>No remote-tracking default branch exists; there is nothing to synchronize.</summary>
    NoRemote,

    /// <summary>The checkout cannot be synchronized without a human decision.</summary>
    Blocked,

    /// <summary>A checkout, push or pull-request operation failed; the message names the step.</summary>
    Failed
}

/// <summary>
/// One typed observation of the platform sync. It is the last result for a project, suitable for the
/// board and the HTTP surface without re-running git. The checkout snapshot and every branch name are
/// real evidence; a skipped tick never pretends a checkout was repaired.
/// </summary>
public sealed record ProjectSyncReport(
    Guid ProjectId,
    Guid? WorkerId,
    ProjectSyncState State,
    string Message,
    DateTimeOffset OccurredAt,
    ProjectCheckoutStatus? Checkout = null,
    string? Branch = null,
    string? CommitSha = null,
    string? PullRequestUrl = null,
    IReadOnlyList<string>? SupersededBranches = null,
    IReadOnlyList<string>? BackupBranches = null,
    IReadOnlyList<string>? SupersededPullRequests = null,
    string? Error = null,
    PublishPolicy PublishPolicy = PublishPolicy.Stable,
    int PendingCommitCount = 0,
    DateTimeOffset? OldestPendingCommitAt = null,
    string? WaitingReason = null,
    DateTimeOffset? NextTriggerAt = null,
    PublishBatchTrigger? LastTrigger = null,
    DateTimeOffset? LastPublishAt = null,
    DateTimeOffset? ManualPublishRequestedAt = null,
    string? ManualPublishRequestedBy = null,
    DateTimeOffset? ManualPublishCompletedAt = null);

/// <summary>The result of one hosted sync pass over every eligible project.</summary>
public sealed record ProjectSyncTickResult(
    DateTimeOffset OccurredAt,
    IReadOnlyList<ProjectSyncReport> Reports)
{
    public int Processed => Reports.Count;
}

/// <summary>
/// The checkout operations the platform sync needs. The production implementation routes to the
/// project's worker for every call, so the server never opens a worker-local repository path.
/// </summary>
public interface IProjectCheckoutSyncService
{
    Task<ProjectCheckoutStatus> InspectAsync(
        Project project,
        Guid? workerId,
        CancellationToken cancellationToken = default);

    Task<ProjectSyncResult> SynchronizeAsync(
        Project project,
        bool replaceStaleAutoSyncBranches,
        Guid? workerId,
        CancellationToken cancellationToken = default);
}

/// <summary>The worker could not complete a checkout command; the message is safe to surface.</summary>
public sealed class ProjectSyncException(string message, Exception? innerException = null)
    : Exception(message, innerException);
