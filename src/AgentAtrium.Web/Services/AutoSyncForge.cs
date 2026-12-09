using System.Text.Json;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The platform-side forge port. A worker executes the operation with its own git credentials and
/// its authenticated <c>gh</c>; the server only sends the typed request and keeps the evidence.
/// Tests replace this seam with an in-memory fake.
/// </summary>
public interface IAutoSyncForge
{
    Task<WorkerAutoSyncPublishResult> PublishAsync(
        Guid workerId,
        WorkerAutoSyncPublishRequest request,
        CancellationToken cancellationToken = default);

    Task<WorkerAutoSyncSupersedeResult> SupersedeAsync(
        Guid workerId,
        WorkerAutoSyncSupersedeRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>Durable reverse-RPC implementation of <see cref="IAutoSyncForge"/>.</summary>
public sealed class WorkerAutoSyncForge(IWorkerCommandBridge commands) : IAutoSyncForge
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan Timeout = WorkerCommandTimeouts.Forge;

    public Task<WorkerAutoSyncPublishResult> PublishAsync(
        Guid workerId,
        WorkerAutoSyncPublishRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RemoteAsync<WorkerAutoSyncPublishResult>(
            workerId,
            WorkerCommandKinds.ForgePublishAutoSync,
            request,
            cancellationToken);
    }

    public Task<WorkerAutoSyncSupersedeResult> SupersedeAsync(
        Guid workerId,
        WorkerAutoSyncSupersedeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RemoteAsync<WorkerAutoSyncSupersedeResult>(
            workerId,
            WorkerCommandKinds.ForgeSupersedeAutoSync,
            request,
            cancellationToken);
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
                Timeout,
                cancellationToken);
            var value = JsonSerializer.Deserialize<T>(json, JsonOptions);
            if (value is null)
            {
                throw new ProjectSyncException($"The worker returned an empty '{kind}' result.");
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
}
