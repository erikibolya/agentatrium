namespace AgentAtrium.Core.Worktrees;

/// <summary>How <see cref="IWorktreeService.EnsureWithResultAsync"/> obtained the checkout.</summary>
public enum WorktreeEnsureKind
{
    /// <summary>A new branch and worktree were created.</summary>
    Created,

    /// <summary>An existing worktree on the task branch was adopted as-is.</summary>
    Adopted,

    /// <summary>A kept branch was checked out again at the deterministic path.</summary>
    Recreated
}

/// <summary>The ensured worktree and how it was obtained, for accurate run events.</summary>
public sealed record WorktreeEnsureResult(WorktreeHandle Handle, WorktreeEnsureKind Kind);
