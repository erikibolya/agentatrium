using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Worktrees;

/// <summary>
/// Creates and manages the one git worktree that belongs to a task run. Implementations never
/// reuse an existing branch or path: a collision is a <see cref="WorktreeException"/> that keeps
/// git's stderr, so the supervisor can record why a run could not start.
/// </summary>
public interface IWorktreeService
{
    /// <summary>
    /// Creates the <c>atrium/&lt;task-id&gt;</c> branch in a new worktree under the project's
    /// worktree root. The base is <c>origin/&lt;DefaultBranch&gt;</c> when that ref exists and the
    /// local default branch otherwise.
    /// </summary>
    /// <exception cref="WorktreeException">The repository, base ref, branch or path is unusable.</exception>
    Task<WorktreeHandle> CreateAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default);

    /// <summary>Returns <c>true</c> when <c>git status --porcelain</c> reports any change.</summary>
    /// <exception cref="WorktreeException">The worktree is missing or git failed.</exception>
    Task<bool> IsDirtyAsync(
        WorktreeHandle handle,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stages every change with <c>git add -A</c> and commits it. Returns the full commit sha.
    /// </summary>
    /// <exception cref="WorktreeException">
    /// <see cref="WorktreeFailureReason.NothingToCommit"/> when the worktree is clean, or a git
    /// failure with its stderr.
    /// </exception>
    Task<string> CommitAllAsync(
        WorktreeHandle handle,
        string message,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the worktree. A dirty worktree is refused unless <paramref name="force"/> is set.
    /// The branch is always kept for review and retry.
    /// </summary>
    /// <exception cref="WorktreeException">The worktree is dirty, missing or git failed.</exception>
    Task RemoveAsync(
        WorktreeHandle handle,
        bool force,
        CancellationToken cancellationToken = default);

    /// <summary>Returns <c>git diff --stat</c> for the working tree, or an empty string when clean.</summary>
    /// <exception cref="WorktreeException">The worktree is missing or git failed.</exception>
    Task<string> DiffStatAsync(
        WorktreeHandle handle,
        CancellationToken cancellationToken = default);
}
