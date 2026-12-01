namespace AgentAtrium.Core.Worktrees;

/// <summary>How a run branch became part of the default branch.</summary>
public enum WorktreeMergeKind
{
    /// <summary>A new merge commit was created on the default branch.</summary>
    Merged,

    /// <summary>The run branch tip was already an ancestor of the default branch; nothing moved.</summary>
    AlreadyMerged
}

/// <summary>The persisted merge evidence for a review approval.</summary>
/// <param name="Kind">Whether a merge commit was created or the work was already merged.</param>
/// <param name="CommitSha">The default branch tip after the operation.</param>
/// <param name="DefaultBranch">The branch that received the work.</param>
public sealed record WorktreeMergeResult(
    WorktreeMergeKind Kind,
    string CommitSha,
    string DefaultBranch);
