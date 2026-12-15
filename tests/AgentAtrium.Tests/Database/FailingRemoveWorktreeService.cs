using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Worktrees;

namespace AgentAtrium.Tests.Database;

/// <summary>Wraps the real git service so only worktree removal fails after the commit.</summary>
internal sealed class FailingRemoveWorktreeService(IWorktreeService inner, string message) : IWorktreeService
{
    public Task<WorktreeHandle> ResolveHandleAsync(Project project, TaskItem task, CancellationToken cancellationToken = default, Guid? workerId = null) =>
        inner.ResolveHandleAsync(project, task, cancellationToken, workerId);

    public Task<WorktreeHandle> CreateAsync(Project project, TaskItem task, CancellationToken cancellationToken = default) =>
        inner.CreateAsync(project, task, cancellationToken);

    public Task<WorktreeHandle> EnsureAsync(Project project, TaskItem task, CancellationToken cancellationToken = default, Guid? workerId = null, string? expectedCommitSha = null) =>
        inner.EnsureAsync(project, task, cancellationToken, workerId, expectedCommitSha);

    public Task<WorktreeEnsureResult> EnsureWithResultAsync(Project project, TaskItem task, CancellationToken cancellationToken = default, Guid? workerId = null, string? expectedCommitSha = null) =>
        inner.EnsureWithResultAsync(project, task, cancellationToken, workerId, expectedCommitSha);

    public Task<bool> IsDirtyAsync(WorktreeHandle handle, CancellationToken cancellationToken = default) =>
        inner.IsDirtyAsync(handle, cancellationToken);

    public Task<string> CommitAllAsync(WorktreeHandle handle, string message, CancellationToken cancellationToken = default) =>
        inner.CommitAllAsync(handle, message, cancellationToken);

    public Task RemoveAsync(WorktreeHandle handle, bool force, CancellationToken cancellationToken = default) =>
        Task.FromException(new InvalidOperationException(message));

    public Task<string> DiffStatAsync(WorktreeHandle handle, CancellationToken cancellationToken = default) =>
        inner.DiffStatAsync(handle, cancellationToken);

    public Task<string> DiffStatAgainstBaseAsync(WorktreeHandle handle, CancellationToken cancellationToken = default) =>
        inner.DiffStatAgainstBaseAsync(handle, cancellationToken);

    public Task<string> ResolveHeadAsync(WorktreeHandle handle, CancellationToken cancellationToken = default) =>
        inner.ResolveHeadAsync(handle, cancellationToken);

    public Task<bool> HeadContainsPathAsync(WorktreeHandle handle, string repositoryRelativePath, CancellationToken cancellationToken = default) =>
        inner.HeadContainsPathAsync(handle, repositoryRelativePath, cancellationToken);

    public Task<WorktreeMergeResult> MergeIntoDefaultBranchAsync(Project project, string sourceBranch, string expectedCommitSha, string? message = null, CancellationToken cancellationToken = default, Guid? workerId = null, string? integrationCommitSha = null) =>
        inner.MergeIntoDefaultBranchAsync(project, sourceBranch, expectedCommitSha, message, cancellationToken, workerId, integrationCommitSha);

    public Task<WorktreeIntegrationResult> IntegrateDefaultBranchAsync(Project project, WorktreeHandle handle, string expectedCommitSha, WorktreeIntegrationStrategy strategy, CancellationToken cancellationToken = default) =>
        inner.IntegrateDefaultBranchAsync(project, handle, expectedCommitSha, strategy, cancellationToken);

    public Task ResetToCommitAsync(WorktreeHandle handle, string commitSha, CancellationToken cancellationToken = default) =>
        inner.ResetToCommitAsync(handle, commitSha, cancellationToken);

    public Task<bool> DeleteBranchAsync(Project project, string branch, bool force = false, CancellationToken cancellationToken = default, Guid? workerId = null) =>
        inner.DeleteBranchAsync(project, branch, force, cancellationToken, workerId);

    public Task<string?> ResolveBranchHeadAsync(Project project, string branch, CancellationToken cancellationToken = default, Guid? workerId = null) =>
        inner.ResolveBranchHeadAsync(project, branch, cancellationToken, workerId);

    public Task<bool> IsCommitAncestorOfDefaultBranchAsync(Project project, string commitSha, CancellationToken cancellationToken = default, Guid? workerId = null) =>
        inner.IsCommitAncestorOfDefaultBranchAsync(project, commitSha, cancellationToken, workerId);
}
