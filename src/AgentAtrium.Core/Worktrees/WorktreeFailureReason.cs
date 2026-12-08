namespace AgentAtrium.Core.Worktrees;

/// <summary>Why a worktree operation failed. Callers persist this instead of parsing messages.</summary>
public enum WorktreeFailureReason
{
    /// <summary>The project's repository path is missing or is not a git repository.</summary>
    InvalidRepository,

    /// <summary>Neither <c>origin/&lt;DefaultBranch&gt;</c> nor the local default branch resolves.</summary>
    BaseRefNotFound,

    /// <summary>The configured worktree root is invalid or points inside the repository's git directory.</summary>
    InvalidWorktreeRoot,

    /// <summary>The worktree path already exists; it is never reused.</summary>
    DuplicatePath,

    /// <summary>The branch already exists; it is never reused.</summary>
    DuplicateBranch,

    /// <summary>The worktree has uncommitted changes and removal was not forced.</summary>
    DirtyWorktree,

    /// <summary>A commit was requested on a worktree with no changes.</summary>
    NothingToCommit,

    /// <summary>The worktree path does not exist.</summary>
    WorktreeNotFound,

    /// <summary>Git ran but exited with a non-zero code for another reason.</summary>
    CommandFailed,

    /// <summary>Git did not finish within the command timeout.</summary>
    Timeout,

    /// <summary>The assigned worker could not be reached for a git command; infrastructure, not a repository failure.</summary>
    WorkerUnavailable,

    /// <summary>
    /// A stale worktree registration is locked and git cannot prune it. A human must unlock or
    /// remove it with <c>git worktree unlock</c>/<c>git worktree remove</c> before retrying.
    /// </summary>
    LockedWorktree,

    /// <summary>The project default branch is <c>main</c>/<c>master</c>; AgentAtrium never auto-merges there.</summary>
    ProtectedBranch,

    /// <summary>The repository's main checkout is not on the project default branch.</summary>
    WrongBranch,

    /// <summary>The repository's main checkout has uncommitted changes; merging would mix them in.</summary>
    DirtyRepository,

    /// <summary>The run branch does not exist in the project repository.</summary>
    BranchNotFound,

    /// <summary>The run branch tip no longer matches the commit the human approved.</summary>
    StaleCommit,

    /// <summary>
    /// The project checkout is behind the remote-tracking ref of its default branch. Merging would
    /// integrate reviewed work into a stale base, so it is refused until the checkout is synced.
    /// </summary>
    BehindRemote,

    /// <summary>
    /// The project checkout and its remote-tracking default branch have both moved (ahead and
    /// behind). A human must reconcile them before a reviewed branch can be merged.
    /// </summary>
    DivergedFromRemote,

    /// <summary>Git reported a merge conflict. The merge was aborted and the checkout kept clean.</summary>
    MergeConflict,

    /// <summary>Git failed to merge for a reason other than a conflict.</summary>
    MergeFailed
}
