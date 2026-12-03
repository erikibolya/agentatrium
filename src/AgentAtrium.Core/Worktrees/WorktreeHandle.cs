namespace AgentAtrium.Core.Worktrees;

/// <summary>Identifies the linked git worktree created for one task run.</summary>
/// <param name="Path">Absolute path of the linked worktree.</param>
/// <param name="Branch">Branch checked out in the worktree, <c>atrium/&lt;task-id&gt;</c>.</param>
/// <param name="BaseRef">Ref the branch was created from, for example <c>origin/dev</c>.</param>
public sealed record WorktreeHandle(
    string Path,
    string Branch,
    string BaseRef,
    Guid? WorkerId = null);
