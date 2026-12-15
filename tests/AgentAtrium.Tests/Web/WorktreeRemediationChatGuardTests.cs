using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The remediation chat's read-only guard must inspect the exact checkout the session runs in.
/// A worker id travels on the <see cref="WorktreeHandle"/> so the worktree adapter routes both
/// reads to the worker that owns the path; a worker that cannot be inspected is a typed failure,
/// never a silent "no violation".
/// </summary>
public sealed class WorktreeRemediationChatGuardTests
{
    [Fact]
    public async Task CaptureState_WithAWorkerId_RoutesTheHandleToThatWorker()
    {
        var workerId = Guid.NewGuid();
        var worktrees = new RecordingWorktreeService
        {
            Head = "0123abc",
            Dirty = false
        };
        var guard = new WorktreeRemediationChatGuard(
            worktrees,
            NullLogger<WorktreeRemediationChatGuard>.Instance);

        var snapshot = await guard.CaptureStateAsync(
            @"C:\Workers\atrium\worktrees\blocked-parser",
            workerId);

        Assert.True(snapshot.Inspected);
        Assert.Equal("0123abc|clean", snapshot.State);
        Assert.Null(snapshot.FailureReason);
        var head = Assert.Single(worktrees.HeadHandles);
        var dirty = Assert.Single(worktrees.DirtyHandles);
        Assert.Equal(workerId, head.WorkerId);
        Assert.Equal(workerId, dirty.WorkerId);
        Assert.Equal(@"C:\Workers\atrium\worktrees\blocked-parser", head.Path);
        Assert.Equal(head.Path, dirty.Path);
    }

    [Fact]
    public async Task CaptureState_WithALocalPath_LeavesTheWorkerIdNull()
    {
        var worktrees = new RecordingWorktreeService
        {
            Head = "4567def",
            Dirty = true
        };
        var guard = new WorktreeRemediationChatGuard(
            worktrees,
            NullLogger<WorktreeRemediationChatGuard>.Instance);

        var snapshot = await guard.CaptureStateAsync("/tmp/worktrees/blocked-parser", workerId: null);

        Assert.True(snapshot.Inspected);
        Assert.Equal("4567def|dirty", snapshot.State);
        Assert.All(worktrees.HeadHandles, handle => Assert.Null(handle.WorkerId));
        Assert.All(worktrees.DirtyHandles, handle => Assert.Null(handle.WorkerId));
    }

    [Fact]
    public async Task CaptureState_WhenTheWorkerCommandFails_ReturnsATypedFailureInsteadOfNull()
    {
        var workerId = Guid.NewGuid();
        var worktrees = new RecordingWorktreeService
        {
            Failure = new WorktreeException(
                WorktreeFailureReason.WorkerUnavailable,
                "The worker is offline.")
        };
        var guard = new WorktreeRemediationChatGuard(
            worktrees,
            NullLogger<WorktreeRemediationChatGuard>.Instance);

        var snapshot = await guard.CaptureStateAsync(
            @"C:\Workers\atrium\worktrees\blocked-parser",
            workerId);

        Assert.False(snapshot.Inspected);
        Assert.Null(snapshot.State);
        Assert.Equal(WorktreeFailureReason.WorkerUnavailable, snapshot.FailureReason);
        Assert.Equal(workerId, Assert.Single(worktrees.HeadHandles).WorkerId);
    }

    [Fact]
    public async Task CaptureState_WithNoCheckoutPath_ReturnsATypedFailure()
    {
        var guard = new WorktreeRemediationChatGuard(
            new RecordingWorktreeService(),
            NullLogger<WorktreeRemediationChatGuard>.Instance);

        var snapshot = await guard.CaptureStateAsync(worktreePath: null, workerId: null);

        Assert.False(snapshot.Inspected);
        Assert.Null(snapshot.State);
        Assert.Equal(WorktreeFailureReason.WorktreeNotFound, snapshot.FailureReason);
    }

    /// <summary>A worktree-service double that records the handle it receives for each read.</summary>
    private sealed class RecordingWorktreeService : IWorktreeService
    {
        public List<WorktreeHandle> HeadHandles { get; } = [];

        public List<WorktreeHandle> DirtyHandles { get; } = [];

        public string Head { get; init; } = string.Empty;

        public bool Dirty { get; init; }

        public WorktreeException? Failure { get; init; }

        public Task<string> ResolveHeadAsync(
            WorktreeHandle handle,
            CancellationToken cancellationToken = default)
        {
            HeadHandles.Add(handle);
            return Failure is null ? Task.FromResult(Head) : Task.FromException<string>(Failure);
        }

        public Task<bool> IsDirtyAsync(
            WorktreeHandle handle,
            CancellationToken cancellationToken = default)
        {
            DirtyHandles.Add(handle);
            return Failure is null ? Task.FromResult(Dirty) : Task.FromException<bool>(Failure);
        }

        public Task<bool> HeadContainsPathAsync(
            WorktreeHandle handle,
            string repositoryRelativePath,
            CancellationToken cancellationToken = default) =>
            Failure is null ? Task.FromResult(false) : Task.FromException<bool>(Failure);

        public Task<string?> ResolveBranchHeadAsync(
            Project project,
            string branch,
            CancellationToken cancellationToken = default,
            Guid? workerId = null) =>
            throw new NotSupportedException();

        public Task<bool> IsCommitAncestorOfDefaultBranchAsync(
            Project project,
            string commitSha,
            CancellationToken cancellationToken = default,
            Guid? workerId = null) =>
            throw new NotSupportedException();

        public Task<WorktreeHandle> ResolveHandleAsync(
            Project project,
            TaskItem task,
            CancellationToken cancellationToken = default,
            Guid? workerId = null) =>
            throw new NotSupportedException();

        public Task<WorktreeHandle> CreateAsync(
            Project project,
            TaskItem task,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorktreeHandle> EnsureAsync(
            Project project,
            TaskItem task,
            CancellationToken cancellationToken = default,
            Guid? workerId = null,
            string? expectedCommitSha = null) =>
            throw new NotSupportedException();

        public Task<WorktreeEnsureResult> EnsureWithResultAsync(
            Project project,
            TaskItem task,
            CancellationToken cancellationToken = default,
            Guid? workerId = null,
            string? expectedCommitSha = null) =>
            throw new NotSupportedException();

        public Task<string> CommitAllAsync(
            WorktreeHandle handle,
            string message,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RemoveAsync(
            WorktreeHandle handle,
            bool force,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string> DiffStatAsync(
            WorktreeHandle handle,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string> DiffStatAgainstBaseAsync(
            WorktreeHandle handle,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorktreeMergeResult> MergeIntoDefaultBranchAsync(
            Project project,
            string sourceBranch,
            string expectedCommitSha,
            string? message = null,
            CancellationToken cancellationToken = default,
            Guid? workerId = null,
            string? integrationCommitSha = null) =>
            throw new NotSupportedException();

        public Task<WorktreeIntegrationResult> IntegrateDefaultBranchAsync(
            Project project,
            WorktreeHandle handle,
            string expectedCommitSha,
            WorktreeIntegrationStrategy strategy,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task ResetToCommitAsync(
            WorktreeHandle handle,
            string commitSha,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> DeleteBranchAsync(
            Project project,
            string branch,
            bool force = false,
            CancellationToken cancellationToken = default,
            Guid? workerId = null) =>
            throw new NotSupportedException();
    }
}
