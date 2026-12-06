using System.Collections.Concurrent;
using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Workers;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Web.Services;

/// <summary>One worker whose live OpenCode state the board needs.</summary>
public sealed record WorkerLiveRequest(Guid WorkerId, string WorkerName);

/// <summary>
/// One worker's live read result. <see cref="Reachable"/> is false when the worker did not answer
/// the bridge at all; <see cref="WorkerOpenCodeLive.IsOnline"/> is false when the worker answered
/// but its own OpenCode server is offline.
/// </summary>
public sealed record WorkerLiveResult(
    Guid WorkerId,
    string WorkerName,
    WorkerOpenCodeLive Live,
    bool Reachable);

/// <summary>Reads live OpenCode state from the workers that own the project's active runs.</summary>
public interface IWorkerOpenCodeLiveService
{
    Task<IReadOnlyList<WorkerLiveResult>> GetAsync(
        IReadOnlyList<WorkerLiveRequest> workers,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Queries each worker's own OpenCode server through the durable command bridge and caches the
/// result briefly so the board's refresh loop does not queue a command on every render. A worker
/// that does not answer is reported as unreachable; it is never replaced by the app container's
/// OpenCode state.
/// </summary>
public sealed class WorkerOpenCodeLiveService(
    IWorkerCommandBridge bridge,
    TimeProvider time,
    ILogger<WorkerOpenCodeLiveService> logger) : IWorkerOpenCodeLiveService
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ServerTimeout = TimeSpan.FromSeconds(15);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<Guid, CacheEntry> _cache = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    public async Task<IReadOnlyList<WorkerLiveResult>> GetAsync(
        IReadOnlyList<WorkerLiveRequest> workers,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workers);
        if (workers.Count == 0)
        {
            return [];
        }

        var reads = workers
            .Select(worker => ReadWorkerAsync(worker, cancellationToken))
            .ToArray();

        return await Task.WhenAll(reads).ConfigureAwait(false);
    }

    private async Task<WorkerLiveResult> ReadWorkerAsync(
        WorkerLiveRequest worker,
        CancellationToken cancellationToken)
    {
        if (TryGetFresh(worker.WorkerId, out var fresh))
        {
            return fresh;
        }

        var gate = _gates.GetOrAdd(worker.WorkerId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGetFresh(worker.WorkerId, out fresh))
            {
                return fresh;
            }

            var result = await QueryAsync(worker, cancellationToken).ConfigureAwait(false);
            _cache[worker.WorkerId] = new CacheEntry(result, time.GetUtcNow());
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<WorkerLiveResult> QueryAsync(
        WorkerLiveRequest worker,
        CancellationToken cancellationToken)
    {
        var at = time.GetUtcNow();
        try
        {
            var json = await bridge.EnqueueAndWaitAsync(
                    worker.WorkerId,
                    WorkerCommandKinds.OpenCodeLive,
                    new { timeoutMilliseconds = (int)CommandTimeout.TotalMilliseconds },
                    ServerTimeout,
                    cancellationToken)
                .ConfigureAwait(false);

            var live = JsonSerializer.Deserialize<WorkerOpenCodeLive>(json, JsonOptions);
            if (live is null)
            {
                return Unreachable(worker, "The worker returned an empty live state.", at);
            }

            return new WorkerLiveResult(worker.WorkerId, worker.WorkerName, live, Reachable: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is WorkerUnavailableException
                                   or WorkerCommandTimeoutException
                                   or WorkerCommandFailedException
                                   or JsonException)
        {
            logger.LogDebug(
                ex,
                "Worker {WorkerName} did not return a live OpenCode state",
                worker.WorkerName);
            return Unreachable(worker, ex.Message, at);
        }
    }

    private WorkerLiveResult Unreachable(
        WorkerLiveRequest worker,
        string message,
        DateTimeOffset at) =>
        new(
            worker.WorkerId,
            worker.WorkerName,
            WorkerOpenCodeLive.Offline(
                $"Worker '{worker.WorkerName}' OpenCode is unreachable: {message}",
                at),
            Reachable: false);

    private bool TryGetFresh(Guid workerId, out WorkerLiveResult result)
    {
        if (_cache.TryGetValue(workerId, out var entry) &&
            time.GetUtcNow() - entry.StoreAt < CacheLifetime)
        {
            result = entry.Result;
            return true;
        }

        result = null!;
        return false;
    }

    private sealed record CacheEntry(WorkerLiveResult Result, DateTimeOffset StoreAt);
}
