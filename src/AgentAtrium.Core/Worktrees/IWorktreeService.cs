using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Worktrees;

/// <summary>
/// Creates and manages the one git worktree that belongs to a task run. <see cref="CreateAsync"/>
/// is strict and refuses an unrelated existing branch or path; <see cref="EnsureAsync"/> /
/// <see cref="EnsureWithResultAsync"/> adopt only worktrees that belong to this project repository
/// and its task branch. Git's stderr is preserved in a <see cref="WorktreeException"/> so the
/// supervisor can record why a run could not start.
/// </summary>
/// <remarks>
/// <para>
/// A run worktree is retained after success and failure; it is the review artifact until M3 prunes
/// it after review/merge. The executor does not call <see cref="RemoveAsync"/>.
/// </para>
/// <para>
/// <see cref="EnsureWithResultAsync"/> looks up the project repository's registered worktrees first,
/// including a worktree under an old <c>WorktreeRoot</c>, and prunes stale registrations. It never
/// adopts the main checkout, even when the main checkout is on the task branch, and it never adopts
/// a worktree whose <c>--git-common-dir</c> is a different repository. It adopts a matching linked
/// worktree, recreates a kept branch, or creates a new branch/worktree and reports which happened.
/// An existing directory at the deterministic path that is not a usable git worktree is moved
/// aside and the kept task branch is checked out fresh without losing its commits.
/// A locked stale registration is a typed <see cref="WorktreeFailureReason.LockedWorktree"/>
/// failure with an actionable message.
/// </para>
/// </remarks>
public interface IWorktreeService
{
    /// <summary>
    /// Resolves the deterministic path, branch and base ref for a task without creating a
    /// worktree or branch. The supervisor persists this evidence before
    /// <see cref="EnsureWithResultAsync"/> so a crash between git and the database leaves a
    /// recoverable handle.
    /// </summary>
    /// <exception cref="WorktreeException">The repository, base ref, branch or path is unusable.</exception>
    Task<WorktreeHandle> ResolveHandleAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default,
        Guid? workerId = null);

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
    /// <param name="expectedCommitSha">
    /// Optional reviewed commit the retained task branch must still contain. When it is gone, the
    /// old tip is kept on an audit branch and the task branch is recreated from the current base.
    /// </param>
    /// <exception cref="WorktreeException">The repository, base ref, branch or path is unusable.</exception>
    Task<WorktreeHandle> EnsureAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default,
        Guid? workerId = null,
        string? expectedCommitSha = null);

    /// <summary>
    /// Same as <see cref="EnsureAsync"/> but also reports whether the checkout was created,
    /// adopted as-is, or recreated from a kept branch. The executor uses this to emit accurate
    /// <c>worktree.created</c>, <c>worktree.reused</c> and <c>worktree.recreated</c> events.
    /// </summary>
    /// <param name="expectedCommitSha">
    /// The reviewed commit the retained task branch must still contain. When the checkout is on
    /// the task branch but its history no longer contains this commit, the old branch is preserved
    /// under an audit ref and a fresh task branch is created from the current base. A null value
    /// keeps the older adopt-as-is behaviour.
    /// </param>
    /// <exception cref="WorktreeException">The repository, base ref, branch or path is unusable.</exception>
    Task<WorktreeEnsureResult> EnsureWithResultAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default,
        Guid? workerId = null,
        string? expectedCommitSha = null);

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

    /// <summary>
    /// True when the worktree's committed tree still contains at least one file below
    /// <paramref name="repositoryRelativePath"/>. The approved-design review uses it to prove the
    /// Design Lab files were removed from the final tree even though they exist in the run base.
    /// </summary>
    /// <exception cref="WorktreeException">The worktree is missing or git failed.</exception>
    Task<bool> HeadContainsPathAsync(
        WorktreeHandle handle,
        string repositoryRelativePath,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Merges <paramref name="sourceBranch"/> into the project's default branch with a merge
    /// commit (<c>--no-ff</c>) in the project's main checkout. It refuses <c>main</c>/<c>master</c>,
    /// a checkout on another branch, a dirty checkout, a missing branch and a branch tip that no
    /// longer equals <paramref name="expectedCommitSha"/>. A conflict is aborted so the main
    /// checkout stays usable, and is reported as a typed <see cref="WorktreeException"/>.
    /// </summary>
    /// <remarks>
    /// A recovered automatic integration can leave the run branch on the verified integration
    /// commit instead of the reviewed commit. When <paramref name="integrationCommitSha"/> names
    /// that exact recorded tip and <paramref name="expectedCommitSha"/> is an ancestor of it, the
    /// verified integration tip is merged instead. Any other moved tip is still
    /// <see cref="WorktreeFailureReason.StaleCommit"/>.
    /// </remarks>
    /// <exception cref="WorktreeException">
    /// <see cref="WorktreeFailureReason.ProtectedBranch"/>,
    /// <see cref="WorktreeFailureReason.WrongBranch"/>,
    /// <see cref="WorktreeFailureReason.DirtyRepository"/>,
    /// <see cref="WorktreeFailureReason.BranchNotFound"/>,
    /// <see cref="WorktreeFailureReason.StaleCommit"/>,
    /// <see cref="WorktreeFailureReason.MergeConflict"/> or
    /// <see cref="WorktreeFailureReason.MergeFailed"/>.
    /// </exception>
    Task<WorktreeMergeResult> MergeIntoDefaultBranchAsync(
        Project project,
        string sourceBranch,
        string expectedCommitSha,
        string? message = null,
        CancellationToken cancellationToken = default,
        Guid? workerId = null,
        string? integrationCommitSha = null);

    /// <summary>
    /// Merges the project default branch into the run branch inside the run worktree, so a reviewed
    /// branch that conflicts with the default branch can be integrated and verified before the
    /// merge is retried. Content conflicts are resolved with
    /// <paramref name="strategy"/>; conflict types the resolver refuses (for example modify/delete)
    /// leave the attempt unresolved and the merge is aborted. The run worktree is left on
    /// <paramref name="expectedCommitSha"/> when the attempt does not succeed.
    /// </summary>
    /// <exception cref="WorktreeException">
    /// <see cref="WorktreeFailureReason.WorktreeNotFound"/>,
    /// <see cref="WorktreeFailureReason.InvalidRepository"/>,
    /// <see cref="WorktreeFailureReason.StaleCommit"/> or
    /// <see cref="WorktreeFailureReason.Timeout"/>.
    /// </exception>
    Task<WorktreeIntegrationResult> IntegrateDefaultBranchAsync(
        Project project,
        WorktreeHandle handle,
        string expectedCommitSha,
        WorktreeIntegrationStrategy strategy,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resets the run worktree and branch to <paramref name="commitSha"/> with
    /// <c>git reset --hard</c>. The review coordinator uses it only to undo an integration commit
    /// whose verify failed; it is never used to discard agent work.
    /// </summary>
    /// <exception cref="WorktreeException">
    /// <see cref="WorktreeFailureReason.WorktreeNotFound"/>,
    /// <see cref="WorktreeFailureReason.InvalidRepository"/>,
    /// <see cref="WorktreeFailureReason.CommandFailed"/> or
    /// <see cref="WorktreeFailureReason.Timeout"/>.
    /// </exception>
    Task ResetToCommitAsync(
        WorktreeHandle handle,
        string commitSha,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the run branch after a successful merge. Returns <c>true</c> when it was deleted and
    /// <c>false</c> when it was already gone. It uses <c>git branch -d</c>, so unmerged work is
    /// never discarded.
    /// </summary>
    /// <exception cref="WorktreeException">The branch is checked out or git refused the deletion.</exception>
    /// <summary>
    /// Deletes a run branch. <paramref name="force"/> uses <c>git branch -D</c> and is only for a
    /// caller that has already merged and verified the branch tip; the default <c>-d</c> keeps
    /// git's unmerged-branch safety net. An already-missing branch is the desired end state and
    /// returns <see langword="true"/>.
    /// </summary>
    Task<bool> DeleteBranchAsync(
        Project project,
        string branch,
        bool force = false,
        CancellationToken cancellationToken = default,
        Guid? workerId = null);

    /// <summary>
    /// Reads the tip of a local branch in the project's shared checkout (the review merge target)
    /// without changing it. The production implementation routes the read to the worker that owns
    /// the checkout, so the server never reads a worker-local path or a different local clone.
    /// Returns <see langword="null"/> only when the branch does not exist.
    /// </summary>
    /// <exception cref="WorktreeException">
    /// <see cref="WorktreeFailureReason.InvalidRepository"/> when the checkout is missing and
    /// <see cref="WorktreeFailureReason.CommandFailed"/> when git cannot resolve the ref.
    /// </exception>
    Task<string?> ResolveBranchHeadAsync(
        Project project,
        string branch,
        CancellationToken cancellationToken = default,
        Guid? workerId = null);

    /// <summary>
    /// True when <paramref name="commitSha"/> is already an ancestor of the project's default
    /// branch. The superseded-task reconciliation uses it to prove that a blocked task's work is
    /// on the default branch before closing the task. An unknown commit or a git failure is a
    /// typed failure, never a silent "false".
    /// </summary>
    /// <exception cref="WorktreeException">
    /// <see cref="WorktreeFailureReason.InvalidRepository"/> when the checkout is missing and
    /// <see cref="WorktreeFailureReason.CommandFailed"/> when git cannot resolve the commit.
    /// </exception>
    Task<bool> IsCommitAncestorOfDefaultBranchAsync(
        Project project,
        string commitSha,
        CancellationToken cancellationToken = default,
        Guid? workerId = null);
}
