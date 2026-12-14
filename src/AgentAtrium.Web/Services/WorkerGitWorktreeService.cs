using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Git;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Routes every git/worktree operation to the assigned worker, with a local fallback when the
/// project has no worker. The server never touches the worker's checkout.
/// </summary>
public sealed class WorkerGitWorktreeService(
    GitWorktreeService local,
    WorkerCommandService commands) : IWorktreeService
{
    private static readonly TimeSpan GitTimeout = WorkerCommandTimeouts.Git;

    public Task<WorktreeHandle> ResolveHandleAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default,
        Guid? workerId = null)
    {
        var target = ResolveWorker(project, workerId);
        return target is null
            ? local.ResolveHandleAsync(project, task, cancellationToken)
            : RemoteAsync<WorktreeHandle>(
                target.Value,
                WorkerCommandKinds.GitResolveHandle,
                new WorkerWorktreeRequest(ToRef(project), ToRef(task)),
                GitTimeout,
                cancellationToken,
                handle => handle with { WorkerId = target.Value });
    }

    public Task<WorktreeHandle> CreateAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default)
    {
        var target = ResolveWorker(project, null);
        return target is null
            ? local.CreateAsync(project, task, cancellationToken)
            : RemoteAsync<WorktreeHandle>(
                target.Value,
                WorkerCommandKinds.GitCreate,
                new WorkerWorktreeRequest(ToRef(project), ToRef(task)),
                GitTimeout,
                cancellationToken,
                handle => handle with { WorkerId = target.Value });
    }

    public async Task<WorktreeHandle> EnsureAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default,
        Guid? workerId = null,
        string? expectedCommitSha = null)
    {
        var target = ResolveWorker(project, workerId);
        return target is null
            ? await local.EnsureAsync(
                project,
                task,
                cancellationToken,
                expectedCommitSha: expectedCommitSha)
            : (await RemoteEnsureAsync(
                project,
                task,
                target.Value,
                cancellationToken,
                expectedCommitSha)).Handle;
    }

    public async Task<WorktreeEnsureResult> EnsureWithResultAsync(
        Project project,
        TaskItem task,
        CancellationToken cancellationToken = default,
        Guid? workerId = null,
        string? expectedCommitSha = null)
    {
        var target = ResolveWorker(project, workerId);
        return target is null
            ? await local.EnsureWithResultAsync(
                project,
                task,
                cancellationToken,
                expectedCommitSha: expectedCommitSha)
            : await RemoteEnsureAsync(project, task, target.Value, cancellationToken, expectedCommitSha);
    }

    public Task<bool> IsDirtyAsync(
        WorktreeHandle handle,
        CancellationToken cancellationToken = default) =>
        handle.WorkerId is { } workerId
            ? RemoteAsync<bool>(
                workerId,
                WorkerCommandKinds.GitIsDirty,
                new { handle },
                GitTimeout,
                cancellationToken)
            : local.IsDirtyAsync(handle, cancellationToken);

    public Task<string> CommitAllAsync(
        WorktreeHandle handle,
        string message,
        CancellationToken cancellationToken = default) =>
        handle.WorkerId is { } workerId
            ? RemoteAsync<string>(
                workerId,
                WorkerCommandKinds.GitCommitAll,
                new WorkerCommitRequest(handle, message),
                GitTimeout,
                cancellationToken)
            : local.CommitAllAsync(handle, message, cancellationToken);

    public Task<string> DiffStatAsync(
        WorktreeHandle handle,
        CancellationToken cancellationToken = default) =>
        handle.WorkerId is { } workerId
            ? RemoteAsync<string>(
                workerId,
                WorkerCommandKinds.GitDiffStat,
                new { handle },
                GitTimeout,
                cancellationToken)
            : local.DiffStatAsync(handle, cancellationToken);

    public Task<string> DiffStatAgainstBaseAsync(
        WorktreeHandle handle,
        CancellationToken cancellationToken = default) =>
        handle.WorkerId is { } workerId
            ? RemoteAsync<string>(
                workerId,
                WorkerCommandKinds.GitDiffStatAgainstBase,
                new { handle },
                GitTimeout,
                cancellationToken)
            : local.DiffStatAgainstBaseAsync(handle, cancellationToken);

    public Task<string> ResolveHeadAsync(
        WorktreeHandle handle,
        CancellationToken cancellationToken = default) =>
        handle.WorkerId is { } workerId
            ? RemoteAsync<string>(
                workerId,
                WorkerCommandKinds.GitResolveHead,
                new { handle },
                GitTimeout,
                cancellationToken)
            : local.ResolveHeadAsync(handle, cancellationToken);

    public Task<bool> HeadContainsPathAsync(
        WorktreeHandle handle,
        string repositoryRelativePath,
        CancellationToken cancellationToken = default) =>
        handle.WorkerId is { } workerId
            ? RemoteAsync<bool>(
                workerId,
                WorkerCommandKinds.GitHeadContainsPath,
                new { handle, path = repositoryRelativePath },
                GitTimeout,
                cancellationToken)
            : local.HeadContainsPathAsync(handle, repositoryRelativePath, cancellationToken);

    public Task RemoveAsync(
        WorktreeHandle handle,
        bool force,
        CancellationToken cancellationToken = default) =>
        handle.WorkerId is { } workerId
            ? RemoteVoidAsync(
                workerId,
                WorkerCommandKinds.GitRemove,
                new { handle, force },
                GitTimeout,
                cancellationToken)
            : local.RemoveAsync(handle, force, cancellationToken);

    public Task<WorktreeMergeResult> MergeIntoDefaultBranchAsync(
        Project project,
        string sourceBranch,
        string expectedCommitSha,
        string? message = null,
        CancellationToken cancellationToken = default,
        Guid? workerId = null,
        string? integrationCommitSha = null)
    {
        var target = ResolveWorker(project, workerId);
        return target is null
            ? local.MergeIntoDefaultBranchAsync(
                project,
                sourceBranch,
                expectedCommitSha,
                message,
                cancellationToken,
                integrationCommitSha: integrationCommitSha)
            : RemoteAsync<WorktreeMergeResult>(
                target.Value,
                WorkerCommandKinds.GitMerge,
                new WorkerMergeRequest(ToRef(project), sourceBranch, expectedCommitSha, message, integrationCommitSha),
                GitTimeout,
                cancellationToken);
    }

    public Task<WorktreeIntegrationResult> IntegrateDefaultBranchAsync(
        Project project,
        WorktreeHandle handle,
        string expectedCommitSha,
        WorktreeIntegrationStrategy strategy,
        CancellationToken cancellationToken = default) =>
        handle.WorkerId is { } workerId
            ? RemoteAsync<WorktreeIntegrationResult>(
                workerId,
                WorkerCommandKinds.GitIntegrateDefaultBranch,
                new WorkerIntegrationRequest(ToRef(project), handle, expectedCommitSha, strategy),
                GitTimeout,
                cancellationToken)
            : local.IntegrateDefaultBranchAsync(
                project,
                handle,
                expectedCommitSha,
                strategy,
                cancellationToken);

    public Task ResetToCommitAsync(
        WorktreeHandle handle,
        string commitSha,
        CancellationToken cancellationToken = default) =>
        handle.WorkerId is { } workerId
            ? RemoteVoidAsync(
                workerId,
                WorkerCommandKinds.GitResetToCommit,
                new WorkerResetRequest(handle, commitSha),
                GitTimeout,
                cancellationToken)
            : local.ResetToCommitAsync(handle, commitSha, cancellationToken);

    public Task<bool> DeleteBranchAsync(
        Project project,
        string branch,
        bool force = false,
        CancellationToken cancellationToken = default,
        Guid? workerId = null)
    {
        var target = ResolveWorker(project, workerId);
        return target is null
            ? local.DeleteBranchAsync(project, branch, force, cancellationToken)
            : RemoteAsync<bool>(
                target.Value,
                WorkerCommandKinds.GitDeleteBranch,
                new WorkerDeleteBranchRequest(ToRef(project), branch, force),
                GitTimeout,
                cancellationToken);
    }

    public async Task<string?> ResolveBranchHeadAsync(
        Project project,
        string branch,
        CancellationToken cancellationToken = default,
        Guid? workerId = null)
    {
        var target = ResolveWorker(project, workerId);
        if (target is null)
        {
            return await local.ResolveBranchHeadAsync(project, branch, cancellationToken);
        }

        var result = await RemoteAsync<WorkerBranchHeadResult>(
            target.Value,
            WorkerCommandKinds.GitResolveBranchHead,
            new WorkerBranchHeadRequest(ToRef(project), branch),
            GitTimeout,
            cancellationToken);

        return string.IsNullOrWhiteSpace(result.Sha) ? null : result.Sha.Trim();
    }

    public Task<bool> IsCommitAncestorOfDefaultBranchAsync(
        Project project,
        string commitSha,
        CancellationToken cancellationToken = default,
        Guid? workerId = null)
    {
        var target = ResolveWorker(project, workerId);
        return target is null
            ? local.IsCommitAncestorOfDefaultBranchAsync(project, commitSha, cancellationToken)
            : RemoteAsync<bool>(
                target.Value,
                WorkerCommandKinds.GitIsAncestor,
                new WorkerAncestryRequest(ToRef(project), commitSha),
                GitTimeout,
                cancellationToken);
    }

    private async Task<WorktreeEnsureResult> RemoteEnsureAsync(
        Project project,
        TaskItem task,
        Guid workerId,
        CancellationToken cancellationToken,
        string? expectedCommitSha = null)
    {
        var result = await RemoteAsync<WorkerWorktreeEnsure>(
            workerId,
            WorkerCommandKinds.GitEnsure,
            new WorkerWorktreeRequest(ToRef(project), ToRef(task), expectedCommitSha),
            GitTimeout,
            cancellationToken);
        return new WorktreeEnsureResult(
            result.Handle with { WorkerId = workerId },
            result.Kind);
    }

    private static Guid? ResolveWorker(Project project, Guid? workerId) =>
        workerId ?? project.DefaultWorkerId;

    private async Task<T> RemoteAsync<T>(
        Guid workerId,
        string kind,
        object payload,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Func<T, T>? transform = null)
    {
        try
        {
            var json = await commands.EnqueueAndWaitAsync(
                workerId,
                kind,
                payload,
                timeout,
                cancellationToken);
            var value = System.Text.Json.JsonSerializer.Deserialize<T>(
                json,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            if (value is null)
            {
                throw new WorktreeException(
                    WorktreeFailureReason.CommandFailed,
                    $"The worker returned an empty '{kind}' result.");
            }

            return transform is null ? value : transform(value);
        }
        catch (WorkerUnavailableException ex)
        {
            throw new WorktreeException(WorktreeFailureReason.WorkerUnavailable, ex.Message);
        }
        catch (WorkerCommandFailedException ex)
        {
            throw WorkerCommandErrors.ToWorktreeException(ex.Message);
        }
        catch (WorkerCommandTimeoutException ex)
        {
            throw new WorktreeException(WorktreeFailureReason.Timeout, ex.Message);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new WorktreeException(
                WorktreeFailureReason.CommandFailed,
                $"The worker returned malformed '{kind}' JSON: {ex.Message}",
                innerException: ex);
        }
    }

    private async Task RemoteVoidAsync(
        Guid workerId,
        string kind,
        object payload,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            await commands.EnqueueAndWaitAsync(workerId, kind, payload, timeout, cancellationToken);
        }
        catch (WorkerUnavailableException ex)
        {
            throw new WorktreeException(WorktreeFailureReason.WorkerUnavailable, ex.Message);
        }
        catch (WorkerCommandFailedException ex)
        {
            throw WorkerCommandErrors.ToWorktreeException(ex.Message);
        }
        catch (WorkerCommandTimeoutException ex)
        {
            throw new WorktreeException(WorktreeFailureReason.Timeout, ex.Message);
        }
    }

    private static WorkerProjectRef ToRef(Project project) =>
        new(
            project.Name,
            project.RepoPath,
            project.DefaultBranch,
            project.SetupCommand,
            project.VerifyCommand,
            project.WorktreeRoot);

    private static WorkerTaskRef ToRef(TaskItem task) =>
        new(
            task.Id,
            task.Title,
            task.Description,
            task.AcceptanceCriteria,
            task.Attempts,
            task.MaxAttempts,
            task.BaseBranch,
            task.BaseCommit);
}
