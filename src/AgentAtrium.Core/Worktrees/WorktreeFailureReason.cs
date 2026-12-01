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

    /// <summary>
    /// A stale worktree registration is locked and git cannot prune it. A human must unlock or
    /// remove it with <c>git worktree unlock</c>/<c>git worktree remove</c> before retrying.
    /// </summary>
    LockedWorktree
}
