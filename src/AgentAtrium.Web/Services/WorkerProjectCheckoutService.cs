using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Git;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The platform's checkout port. A project with an assigned worker is inspected and repaired by
/// that worker through the durable command bridge; a project without one keeps the server-local
/// service for the explicit API path. The server never opens a worker-local repository path.
/// </summary>
public sealed class WorkerProjectCheckoutService(
    GitWorktreeService local,
    IWorkerCommandBridge commands) : IProjectCheckoutSyncService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan GitTimeout = WorkerCommandTimeouts.Git;

    public Task<ProjectCheckoutStatus> InspectAsync(
        Project project,
        Guid? workerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);

        var target = workerId ?? project.DefaultWorkerId;
        return target is { } id
            ? RemoteAsync<ProjectCheckoutStatus>(
                id,
                WorkerCommandKinds.GitInspectCheckout,
                new WorkerCheckoutRequest(ToRef(project), false),
                cancellationToken)
            : local.InspectCheckoutAsync(project, cancellationToken);
    }

    public Task<ProjectSyncResult> SynchronizeAsync(
        Project project,
        bool replaceStaleAutoSyncBranches,
        Guid? workerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);

        var target = workerId ?? project.DefaultWorkerId;
        return target is { } id
            ? RemoteAsync<ProjectSyncResult>(
                id,
                WorkerCommandKinds.GitSyncCheckout,
                new WorkerCheckoutRequest(ToRef(project), replaceStaleAutoSyncBranches),
                cancellationToken)
            : local.SyncCheckoutAsync(project, replaceStaleAutoSyncBranches, cancellationToken);
    }

    private async Task<T> RemoteAsync<T>(
        Guid workerId,
        string kind,
        object payload,
        CancellationToken cancellationToken)
    {
        try
        {
            var json = await commands.EnqueueAndWaitAsync(
                workerId,
                kind,
                payload,
                GitTimeout,
                cancellationToken);
            var value = JsonSerializer.Deserialize<T>(json, JsonOptions);
            if (value is null)
            {
                throw new ProjectSyncException(
                    $"The worker returned an empty '{kind}' result.");
            }

            return value;
        }
        catch (WorkerUnavailableException ex)
        {
            throw new ProjectSyncException(ex.Message, ex);
        }
        catch (WorkerCommandFailedException ex)
        {
            throw new ProjectSyncException(ex.Message, ex);
        }
        catch (WorkerCommandTimeoutException ex)
        {
            throw new ProjectSyncException(ex.Message, ex);
        }
        catch (JsonException ex)
        {
            throw new ProjectSyncException(
                $"The worker returned malformed '{kind}' JSON: {ex.Message}",
                ex);
        }
    }

    internal static WorkerProjectRef ToRef(Project project) => new(
        project.Name,
        project.RepoPath,
        project.DefaultBranch,
        project.SetupCommand,
        project.VerifyCommand,
        project.WorktreeRoot);
}
