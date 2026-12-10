using System.Collections.Concurrent;
using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Workers;
using AgentAtrium.Web.Localization;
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
    bool Reachable,
    bool Stale = false,
    bool Delayed = false);

/// <summary>Tuning for <see cref="WorkerOpenCodeLiveService"/>; the defaults are production values.</summary>
public sealed record WorkerOpenCodeLiveOptions
{
    /// <summary>How long a completed read is reused before the board asks the worker again.</summary>
    public TimeSpan CacheLifetime { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The longest a render waits for a worker that has no cached answer. The board refreshes
    /// every three seconds, so a longer wait would stall the page behind a wedged worker.
    /// </summary>
    public TimeSpan FirstReadBound { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a cached answer may be served while a fresh read runs in the background. After
    /// this the card reports the worker honestly instead of showing an unbounded stale session.
    /// </summary>
    public TimeSpan StaleLifetime { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The worker-side timeout for the live probe itself. A busy OpenCode server can spend several
    /// seconds on <c>/api/info</c> and on the per-session transcript reads; 8 s produced false
    /// "offline" cards while the worker was healthy and its runs were still executing.
    /// </summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>The server-side ceiling for the bridge command, including queueing and polling.</summary>
    public TimeSpan ServerTimeout { get; init; } = TimeSpan.FromSeconds(25);
}

/// <summary>Reads live OpenCode state from the workers that own the project's active runs.</summary>
public interface IWorkerOpenCodeLiveService
{
    Task<IReadOnlyList<WorkerLiveResult>> GetAsync(
        IReadOnlyList<WorkerLiveRequest> workers,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Queries each worker's own OpenCode server through the durable command bridge. A completed read
/// is cached briefly, and a stale read is served immediately while the next read runs in the
/// background: a wedged worker must not stall the board's three-second refresh for the full bridge
/// timeout. A worker that does not answer is reported as unreachable; it is never replaced by the
/// app container's OpenCode state.
/// </summary>
public sealed class WorkerOpenCodeLiveService : IWorkerOpenCodeLiveService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IWorkerCommandBridge _bridge;
    private readonly TimeProvider _time;
    private readonly ILogger<WorkerOpenCodeLiveService> _logger;
    private readonly WorkerOpenCodeLiveOptions _options;
    private readonly ConcurrentDictionary<Guid, CacheEntry> _cache = new();
    private readonly ConcurrentDictionary<Guid, Lazy<Task<WorkerLiveResult>>> _inflight = new();

    public WorkerOpenCodeLiveService(
        IWorkerCommandBridge bridge,
        TimeProvider time,
        ILogger<WorkerOpenCodeLiveService> logger,
        WorkerOpenCodeLiveOptions? options = null)
    {
        _bridge = bridge;
        _time = time;
        _logger = logger;
        _options = options ?? new WorkerOpenCodeLiveOptions();
    }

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
        var now = _time.GetUtcNow();
        if (_cache.TryGetValue(worker.WorkerId, out var cached))
        {
            var age = now - cached.StoreAt;
            if (age < _options.CacheLifetime)
            {
                return cached.Result;
            }

            if (age < _options.StaleLifetime)
            {
                // Serve the last good read now and let the bridge answer on its own schedule, so a
                // slow or wedged worker does not hold this render for the full server timeout.
                // Mark it stale so the card shows "last seen" instead of reading as freshly live.
                StartBackgroundRefresh(worker);
                return cached.Result with { Stale = true };
            }
        }

        var query = GetOrStartQuery(worker);
        try
        {
            return await query.WaitAsync(_options.FirstReadBound, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The bridge keeps running in the background and caches its answer; the card shows an
            // honest "not answered yet" state for this render instead of blocking the page.
            return Pending(worker, _time.GetUtcNow());
        }
    }

    private Task<WorkerLiveResult> GetOrStartQuery(WorkerLiveRequest worker)
    {
        // The lazy is inserted before the bridge call starts. A bridge that answers synchronously
        // would otherwise finish (and remove its own key) before GetOrAdd stored the task,
        // leaving a completed task that would suppress every later refresh.
        var lazy = _inflight.GetOrAdd(
            worker.WorkerId,
            _ => new Lazy<Task<WorkerLiveResult>>(() => RunQueryAsync(worker)));
        return lazy.Value;
    }

    private void StartBackgroundRefresh(WorkerLiveRequest worker)
    {
        if (_inflight.ContainsKey(worker.WorkerId))
        {
            return;
        }

        // RunQueryAsync observes every failure and caches an honest unreachable result, so the
        // discarded task never leaks an unobserved exception.
        _ = GetOrStartQuery(worker);
    }

    private async Task<WorkerLiveResult> RunQueryAsync(WorkerLiveRequest worker)
    {
        var at = _time.GetUtcNow();
        try
        {
            var result = await QueryAsync(worker, CancellationToken.None).ConfigureAwait(false);
            _cache[worker.WorkerId] = new CacheEntry(result, _time.GetUtcNow());
            return result;
        }
        catch (Exception ex) when (IsProbeTimeout(ex))
        {
            // The worker is reachable enough to answer its heartbeat and post the probe failure;
            // a busy OpenCode server is a delayed live view, not an offline worker.
            _logger.LogDebug(
                ex,
                "Worker {WorkerName} did not answer the live probe before its deadline",
                worker.WorkerName);
            var delayed = Delayed(worker, at);
            _cache[worker.WorkerId] = new CacheEntry(delayed, _time.GetUtcNow());
            return delayed;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "Worker {WorkerName} did not return a live OpenCode state",
                worker.WorkerName);
            var result = Unreachable(worker, ex.Message, at);
            _cache[worker.WorkerId] = new CacheEntry(result, _time.GetUtcNow());
            return result;
        }
        finally
        {
            _inflight.TryRemove(worker.WorkerId, out _);
        }
    }

    private async Task<WorkerLiveResult> QueryAsync(
        WorkerLiveRequest worker,
        CancellationToken cancellationToken)
    {
        var json = await _bridge.EnqueueAndWaitAsync(
                worker.WorkerId,
                WorkerCommandKinds.OpenCodeLive,
                new { timeoutMilliseconds = (int)_options.CommandTimeout.TotalMilliseconds },
                _options.ServerTimeout,
                cancellationToken)
            .ConfigureAwait(false);

        var live = JsonSerializer.Deserialize<WorkerOpenCodeLive>(json, JsonOptions);
        if (live is null)
        {
            return Unreachable(worker, UiText.ProjectPanel.WorkerEmptyState, _time.GetUtcNow());
        }

        return new WorkerLiveResult(worker.WorkerId, worker.WorkerName, live, Reachable: true);
    }

    private WorkerLiveResult Unreachable(
        WorkerLiveRequest worker,
        string message,
        DateTimeOffset at) =>
        new(
            worker.WorkerId,
            worker.WorkerName,
            WorkerOpenCodeLive.Offline(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.ProjectPanel.WorkerUnreachable, worker.WorkerName, message),
                at),
            Reachable: false);

    private WorkerLiveResult Delayed(WorkerLiveRequest worker, DateTimeOffset at)
    {
        // A previous good read is still useful: keep its sessions and mark the card delayed rather
        // than replacing it with an empty "offline" projection.
        if (_cache.TryGetValue(worker.WorkerId, out var cached) &&
            cached.Result.Reachable &&
            cached.Result.Live.IsOnline &&
            !cached.Result.Delayed)
        {
            return cached.Result with { Stale = true, Delayed = true };
        }

        return new WorkerLiveResult(
            worker.WorkerId,
            worker.WorkerName,
            WorkerOpenCodeLive.Offline(
                string.Format(
                    System.Globalization.CultureInfo.CurrentCulture,
                    UiText.ProjectPanel.WorkerProbeLate,
                    worker.WorkerName,
                    _options.CommandTimeout.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.CurrentCulture)),
                at),
            Reachable: true,
            Delayed: true);
    }

    private static bool IsProbeTimeout(Exception ex) =>
        ex is WorkerCommandTimeoutException ||
        (ex is WorkerCommandFailedException failed &&
         failed.Message.Contains("timed out after", StringComparison.OrdinalIgnoreCase));

    private WorkerLiveResult Pending(WorkerLiveRequest worker, DateTimeOffset at) =>
        new(
            worker.WorkerId,
            worker.WorkerName,
            WorkerOpenCodeLive.Offline(
                string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                UiText.ProjectPanel.WorkerProbeLate,
                worker.WorkerName,
                _options.FirstReadBound.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.CurrentCulture)),
                at),
            Reachable: false);

    private sealed record CacheEntry(WorkerLiveResult Result, DateTimeOffset StoreAt);
}
