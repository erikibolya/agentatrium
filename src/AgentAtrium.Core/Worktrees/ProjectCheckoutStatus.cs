namespace AgentAtrium.Core.Worktrees;

/// <summary>
/// Whether the project's shared main checkout is a safe merge target. It is deliberately separate
/// from a run worktree: this is the checkout the review gate merges reviewed work into.
/// </summary>
public enum ProjectCheckoutState
{
    /// <summary>The checkout is on the default branch, clean and not behind its remote.</summary>
    Ready,

    /// <summary>The repository directory is missing or is not a git checkout.</summary>
    RepositoryMissing,

    /// <summary>The checkout is on another branch or a detached HEAD.</summary>
    WrongBranch,

    /// <summary>The checkout has uncommitted changes.</summary>
    DirtyCheckout,

    /// <summary>The default branch is behind its remote-tracking ref.</summary>
    BehindRemote,

    /// <summary>The default branch and its remote-tracking ref have both moved.</summary>
    DivergedFromRemote
}

/// <summary>One local commit ahead of the remote-tracking default branch.</summary>
public sealed record UnpublishedCommitInfo(string Sha, DateTimeOffset CommittedAt);

/// <summary>
/// One read-only inspection of the project checkout. The values are evidence for a typed review
/// preflight or a synchronization report; nothing here mutates the repository.
/// </summary>
public sealed record ProjectCheckoutStatus(
    ProjectCheckoutState State,
    string DefaultBranch,
    string CurrentBranch,
    string? HeadSha,
    string? UpstreamRef,
    string? UpstreamSha,
    int Ahead,
    int Behind,
    string? Detail,
    DateTimeOffset? OldestUnpublishedCommitAt = null,
    IReadOnlyList<UnpublishedCommitInfo>? UnpublishedCommits = null)
{
    /// <summary>True only for <see cref="ProjectCheckoutState.Ready"/>.</summary>
    public bool IsReady => State == ProjectCheckoutState.Ready;

    /// <summary>The durable, human-readable reason used in task details and events.</summary>
    public string ReasonCode => State.ToString();

    public bool HasUncommittedChanges => State == ProjectCheckoutState.DirtyCheckout;

    public bool IsBehindOrDiverged =>
        State is ProjectCheckoutState.BehindRemote or ProjectCheckoutState.DivergedFromRemote;
}

/// <summary>What a synchronization attempt did to the project checkout.</summary>
public enum ProjectSyncOutcome
{
    /// <summary>The checkout was already current and no stale auto-sync branch existed.</summary>
    UpToDate,

    /// <summary>The default branch was merged with its remote-tracking ref.</summary>
    Synchronized,

    /// <summary>A stale auto-sync branch was backed up and replaced from the current local default.</summary>
    AutoSyncBranchReplaced,

    /// <summary>
    /// The local default was repaired and the stale local branch was backed up, but the matching
    /// remote auto-sync branch still exists, so its pull request must be closed or superseded by a
    /// human before a fresh branch is created.
    /// </summary>
    AutoSyncPullRequestOpen,

    /// <summary>The checkout cannot be synchronized without a human decision.</summary>
    Blocked,

    /// <summary>No remote-tracking ref exists, so there is nothing to synchronize against.</summary>
    NoRemote
}

/// <summary>The concrete reason synchronization stopped.</summary>
public enum ProjectSyncBlocker
{
    None,
    RepositoryMissing,
    WrongBranch,
    DirtyCheckout,
    RemoteUnavailable,
    MergeConflict,

    /// <summary>The default-branch merge was killed by its command timeout; the checkout was restored.</summary>
    MergeTimeout,

    /// <summary>The default-branch merge failed for a non-conflict reason; the checkout was restored.</summary>
    MergeFailed,

    AutoSyncBranchReplacementFailed,

    /// <summary>
    /// A stale auto-sync branch still exists on the remote, so its pull request may still be open.
    /// The local checkout was repaired; the named remote branch must be closed or superseded.
    /// </summary>
    AutoSyncPullRequestOpen
}

/// <summary>
/// The result of one project synchronization. <see cref="Before"/> and <see cref="After"/> are real
/// inspections, never a prediction. A stale auto-sync branch is always backed up before it is
/// deleted; the names are reported so the action is reversible. When a matching remote
/// auto-sync branch still exists, it is listed in <see cref="OpenPullRequestBranches"/> so the
/// operator can close or supersede its pull request instead of silently leaving the forge dirty.
/// </summary>
public sealed record ProjectSyncResult(
    ProjectSyncOutcome Outcome,
    ProjectSyncBlocker Blocker,
    string? Message,
    ProjectCheckoutStatus Before,
    ProjectCheckoutStatus After,
    IReadOnlyList<string> ReplacedBranches,
    IReadOnlyList<string> CreatedBranches,
    IReadOnlyList<string> BackupBranches,
    IReadOnlyList<string> OpenPullRequestBranches,
    IReadOnlyList<string> Conflicts,
    IReadOnlyList<string>? ActiveBranches = null,
    IReadOnlyList<string>? ActiveRemoteBranches = null)
{
    public bool Succeeded => Blocker == ProjectSyncBlocker.None;

    /// <summary>
    /// Local <c>chore/auto-sync-*</c> branches whose tip is the current default head. The platform
    /// sync reuses one of these instead of creating a second branch (and a second pull request) on
    /// every tick. Empty when the local default is not ahead of its remote.
    /// </summary>
    public IReadOnlyList<string> ActiveLocalBranches => ActiveBranches ?? [];

    /// <summary>Remote-tracking auto-sync branches already at the current default head.</summary>
    public IReadOnlyList<string> ActiveRemoteBranchesList => ActiveRemoteBranches ?? [];
}
