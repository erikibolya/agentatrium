using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Worktrees;

/// <summary>
/// Creates and manages the one git worktree that belongs to a task run. Implementations never
/// reuse an existing branch or path: a collision is a <see cref="WorktreeException"/> with a typed
/// reason, and git's stderr is preserved whenever a command ran, so the supervisor can record why a
/// run could not start.
/// </summary>
/// <remarks>
/// <see cref="CreateAsync"/> is a first-attempt operation. A failed run keeps its worktree and
/// branch; a retry of the same task must reuse them by building a <see cref="WorktreeHandle"/> from
/// the persisted run evidence (<c>Run.WorktreePath</c>/<c>Run.BranchName</c>) and calling the
/// operations below. It must not call <see cref="CreateAsync"/> again for a task that still has a
/// worktree; the duplicate failure is intentional.
/// </remarks>
public interface IWorktreeService
{
    /// <summary>
    /// Resolves the deterministic path, branch and base ref for a task without creating a
    /// worktree or branch. The supervisor persists this evidence before <see cref="EnsureAsync"/>
    /// so a crash between git and the database leaves a recoverable handle.
    /// </summary>
    /// <exception cref="WorktreeException">The repository, base ref, branch or path is unusable.</exception>
    Task<WorktreeHandle> ResolveHandleAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates the <c>atrium/&lt;task-id&gt;</c> branch in a new worktree under the project's
    /// worktree root. The base is <c>origin/&lt;DefaultBranch&gt;</c> when that ref exists and the
    /// local default branch otherwise. This is the first-attempt operation; use
    /// <see cref="EnsureAsync"/> when a previous attempt may have left state behind.
    /// </summary>
    /// <exception cref="WorktreeException">The repository, base ref, branch or path is unusable.</exception>
    Task<WorktreeHandle> CreateAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a usable worktree for the task, adopting state left by an interrupted attempt:
    /// an existing linked worktree on the task branch is used as-is; a kept branch whose
    /// worktree is gone is checked out again; otherwise a new branch and worktree are created.
    /// It never returns a path that belongs to another branch.
    /// </summary>
    /// <exception cref="WorktreeException">The repository, base ref, branch or path is unusable.</exception>
    Task<WorktreeHandle> EnsureAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Same as <see cref="EnsureAsync"/> but also reports whether the checkout was created,
    /// adopted as-is, or recreated from a kept branch. The executor uses this to emit accurate
    /// <c>worktree.created</c>, <c>worktree.reused</c> and <c>worktree.recreated</c> events.
    /// </summary>
    /// <exception cref="WorktreeException">The repository, base ref, branch or path is unusable.</exception>
    Task<WorktreeEnsureResult> EnsureWithResultAsync(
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

    /// <summary>
    /// Stages every change with <c>git add -A</c> and returns <c>git diff --cached --stat</c>, so
    /// untracked and staged files are included. Call this <b>before</b>
    /// <see cref="CommitAllAsync"/>; after a commit the index matches <c>HEAD</c> and the result is
    /// empty. This method stages the worktree as a side effect.
    /// </summary>
    /// <exception cref="WorktreeException">The worktree is missing or git failed.</exception>
    Task<string> DiffStatAsync(
        WorktreeHandle handle,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns <c>git diff --stat &lt;BaseRef&gt;...HEAD</c>: the work committed on the branch since
    /// its merge base with the base ref. Use it after <see cref="DiffStatAsync"/> returns empty,
    /// so work the agent committed itself is still evidence for the run.
    /// </summary>
    /// <exception cref="WorktreeException">The worktree or base ref is unusable, or git failed.</exception>
    Task<string> DiffStatAgainstBaseAsync(
        WorktreeHandle handle,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the full commit sha at <c>HEAD</c>.</summary>
    /// <exception cref="WorktreeException">The worktree is missing, has no commit or git failed.</exception>
    Task<string> ResolveHeadAsync(
        WorktreeHandle handle,
        CancellationToken cancellationToken = default);
}
