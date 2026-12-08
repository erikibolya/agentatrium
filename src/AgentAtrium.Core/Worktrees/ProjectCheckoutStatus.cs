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
    string? Detail)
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
    AutoSyncBranchReplacementFailed
}

/// <summary>
/// The result of one project synchronization. <see cref="Before"/> and <see cref="After"/> are real
/// inspections, never a prediction. A stale auto-sync branch is always backed up before it is
/// deleted; the names are reported so the action is reversible.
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
    IReadOnlyList<string> Conflicts)
{
    public bool Succeeded => Blocker == ProjectSyncBlocker.None;
}
