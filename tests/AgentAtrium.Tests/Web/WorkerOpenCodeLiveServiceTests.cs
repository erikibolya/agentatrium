using System.Diagnostics;
using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Workers;
using AgentAtrium.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The board's worker live read sends one bridge command per worker, keeps the answer briefly,
/// serves a stale answer while refreshing in the background, and reports an unreachable worker
/// honestly instead of substituting another OpenCode server or stalling the render.
/// </summary>
public sealed class WorkerOpenCodeLiveServiceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Guid WorkerId = Guid.Parse("99999999-9999-4999-8999-999999999999");

    [Fact]
    public async Task GetAsync_QueriesTheWorkerLiveCommandAndCachesTheResult()
    {
        var at = DateTimeOffset.UtcNow;
        var bridge = new RecordingBridge(_ => Task.FromResult(Payload("ses_worker", at)));
        var clock = new MutableClock(at);
        var service = CreateService(bridge, clock);

        var first = await service.GetAsync([new WorkerLiveRequest(WorkerId, "erik-pc")]);
        var second = await service.GetAsync([new WorkerLiveRequest(WorkerId, "erik-pc")]);

        var result = Assert.Single(first);
        Assert.True(result.Reachable);
        Assert.True(result.Live.IsOnline);
        Assert.Equal("erik-pc", result.WorkerName);
        var liveSession = Assert.Single(result.Live.Sessions);
        Assert.Equal("ses_worker", liveSession.SessionId);
        Assert.Equal("bash", liveSession.CurrentTool);

        // The second read inside the cache window reuses the first answer. A manual clock makes
        // the window deterministic instead of depending on how fast the test machine runs.
        Assert.Equal(1, bridge.Calls);
        Assert.Single(second);
        Assert.Equal(WorkerCommandKinds.OpenCodeLive, bridge.Kind);
        Assert.NotNull(bridge.Payload);

        // Once the cache window has passed, the board asks the worker again.
        clock.Advance(TimeSpan.FromSeconds(5));
        await service.GetAsync([new WorkerLiveRequest(WorkerId, "erik-pc")]);
        Assert.Equal(2, bridge.Calls);
    }

    [Fact]
    public async Task GetAsync_WhenTheCacheIsStale_ServesItImmediatelyAndRefreshesInTheBackground()
    {
        var at = DateTimeOffset.UtcNow;
        var refresh = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new RecordingBridge(call => call == 1
            ? Task.FromResult(Payload("ses_first", at))
            : refresh.Task);
        var clock = new MutableClock(at);
        var service = CreateService(bridge, clock);

        var first = await service.GetAsync([new WorkerLiveRequest(WorkerId, "erik-pc")]);
        var fresh = Assert.Single(first);
        Assert.Equal("ses_first", Assert.Single(fresh.Live.Sessions).SessionId);
        Assert.False(fresh.Stale);

        // The cached read is old but still within the stale window: it must be served without
        // waiting for the bridge, while a refresh starts in the background.
        clock.Advance(TimeSpan.FromSeconds(5));
        var stale = await service.GetAsync([new WorkerLiveRequest(WorkerId, "erik-pc")]);
        var staleResult = Assert.Single(stale);

        Assert.Equal(2, bridge.Calls);
        Assert.Equal("ses_first", Assert.Single(staleResult.Live.Sessions).SessionId);
        Assert.True(staleResult.Stale);
        Assert.Equal(at, staleResult.Live.FetchedAt);
        Assert.False(refresh.Task.IsCompleted);

        // When the refresh answers it replaces the stale read for the next render.
        refresh.SetResult(Payload("ses_second", at.AddSeconds(3)));
        var live = await WaitForSessionAsync(service, "ses_second");
        Assert.True(live.Reachable);
        Assert.True(live.Live.IsOnline);
        Assert.False(live.Stale);
        Assert.Equal(at.AddSeconds(3), live.Live.FetchedAt);
    }

    [Fact]
    public async Task GetAsync_WhenTheFirstReadOutlastsTheRenderBound_ReturnsHonestlyAndKeepsReading()
    {
        var at = DateTimeOffset.UtcNow;
        var answer = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new RecordingBridge(_ => answer.Task);
        var service = CreateService(
            bridge,
            new MutableClock(at),
            new WorkerOpenCodeLiveOptions { FirstReadBound = TimeSpan.FromMilliseconds(50) });

        var stopwatch = Stopwatch.StartNew();
        var pending = await service.GetAsync([new WorkerLiveRequest(WorkerId, "erik-pc")]);
        stopwatch.Stop();

        // A wedged worker must never hold the board's render for the bridge timeout.
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"The live read took {stopwatch.Elapsed}, which is too long for a board render.");
        var pendingResult = Assert.Single(pending);
        Assert.False(pendingResult.Reachable);
        Assert.False(pendingResult.Live.IsOnline);
        Assert.Empty(pendingResult.Live.Sessions);
        Assert.Contains("has not answered the live probe", pendingResult.Live.Message);

        // The background read still finishes and becomes the next render's live state.
        answer.SetResult(Payload("ses_late", at));
        var live = await WaitForSessionAsync(service, "ses_late");
        Assert.True(live.Reachable);
        Assert.True(live.Live.IsOnline);
        Assert.Equal(1, bridge.Calls);
    }

    [Fact]
    public async Task GetAsync_ConcurrentFirstReadsShareOneBridgeCommand()
    {
        var at = DateTimeOffset.UtcNow;
        var answer = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new RecordingBridge(_ => answer.Task);
        var service = CreateService(bridge, new MutableClock(at));

        var first = service.GetAsync([new WorkerLiveRequest(WorkerId, "erik-pc")]);
        var second = service.GetAsync([new WorkerLiveRequest(WorkerId, "erik-pc")]);
        answer.SetResult(Payload("ses_shared", at));

        var results = await Task.WhenAll(first, second);

        Assert.Equal(1, bridge.Calls);
        foreach (var result in results)
        {
            Assert.Equal("ses_shared", Assert.Single(Assert.Single(result).Live.Sessions).SessionId);
        }
    }

    [Fact]
    public async Task GetAsync_WhenTheWorkerDoesNotAnswer_ReportsItUnreachableAndDoesNotInventSessions()
    {
        var bridge = new RecordingBridge(
            _ => Task.FromException<string>(new WorkerUnavailableException("worker offline")));
        var service = CreateService(bridge, TimeProvider.System);

        var results = await service.GetAsync([new WorkerLiveRequest(WorkerId, "erik-pc")]);

        var result = Assert.Single(results);
        Assert.False(result.Reachable);
        Assert.False(result.Delayed);
        Assert.False(result.Live.IsOnline);
        Assert.Empty(result.Live.Sessions);
        Assert.Contains("erik-pc", result.Live.Message);
        Assert.Contains("unreachable", result.Live.Message);
    }

    [Fact]
    public async Task GetAsync_WhenTheProbeTimesOut_ReportsDelayedNotUnreachable()
    {
        var bridge = new RecordingBridge(
            _ => Task.FromException<string>(
                new WorkerCommandFailedException(
                    "The worker command 'opencode.live' timed out after 20 seconds.")));
        var service = CreateService(bridge, TimeProvider.System);

        var results = await service.GetAsync([new WorkerLiveRequest(WorkerId, "erik-pc")]);

        var result = Assert.Single(results);
        Assert.True(result.Reachable);
        Assert.True(result.Delayed);
        Assert.False(result.Live.IsOnline);
        Assert.Empty(result.Live.Sessions);
        Assert.Contains("erik-pc", result.Live.Message);
        Assert.Contains("has not answered the live probe", result.Live.Message);
        Assert.False(result.Live.Message.Contains("unreachable", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetAsync_WhenAProbeTimesOutAfterAGoodRead_KeepsTheSessionsAndMarksDelayed()
    {
        var at = DateTimeOffset.UtcNow;
        var bridge = new RecordingBridge(call => call == 1
            ? Task.FromResult(Payload("ses_alive", at))
            : Task.FromException<string>(
                new WorkerCommandFailedException(
                    "The worker command 'opencode.live' timed out after 20 seconds.")));
        var clock = new MutableClock(at);
        var service = CreateService(
            bridge,
            clock,
            new WorkerOpenCodeLiveOptions
            {
                CacheLifetime = TimeSpan.Zero,
                StaleLifetime = TimeSpan.Zero
            });

        var first = Assert.Single(await service.GetAsync([new WorkerLiveRequest(WorkerId, "erik-pc")]));
        Assert.True(first.Live.IsOnline);
        Assert.Equal("ses_alive", Assert.Single(first.Live.Sessions).SessionId);

        var delayed = Assert.Single(await service.GetAsync([new WorkerLiveRequest(WorkerId, "erik-pc")]));
        Assert.True(delayed.Reachable);
        Assert.True(delayed.Delayed);
        Assert.True(delayed.Stale);
        Assert.True(delayed.Live.IsOnline);
        Assert.Equal("ses_alive", Assert.Single(delayed.Live.Sessions).SessionId);
    }

    private static WorkerOpenCodeLiveService CreateService(
        IWorkerCommandBridge bridge,
        TimeProvider time,
        WorkerOpenCodeLiveOptions? options = null) =>
        new(bridge, time, NullLogger<WorkerOpenCodeLiveService>.Instance, options);

    private static string Payload(string sessionId, DateTimeOffset at)
    {
        var session = new OpenCodeLiveSession(
            sessionId,
            "Fix the stream",
            @"D:\dev\AgentAtrium",
            "running",
            "bash",
            "running",
            WaitingForApproval: false,
            IsReasoning: false,
            LastEventAt: at,
            Connected: false,
            CostUsd: 0.1m,
            InputTokens: 10,
            OutputTokens: 5,
            Tools: [new OpenCodeLiveTool("bash", "running", "call_bash", at)],
            EventCount: 2);
        return JsonSerializer.Serialize(
            new WorkerOpenCodeLive(true, "1.4.2", "OpenCode API reachable", [session], at),
            JsonOptions);
    }

    /// <summary>
    /// Polls the service until the background read has replaced the cached state. The wait is
    /// bounded so a regression fails the test instead of hanging the suite.
    /// </summary>
    private static async Task<WorkerLiveResult> WaitForSessionAsync(
        IWorkerOpenCodeLiveService service,
        string sessionId)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            var result = Assert.Single(
                await service.GetAsync([new WorkerLiveRequest(WorkerId, "erik-pc")]));
            if (result.Live.Sessions?.Any(session => session.SessionId == sessionId) == true)
            {
                return result;
            }

            await Task.Delay(10);
        }

        throw new Xunit.Sdk.XunitException(
            $"The worker live read never produced session '{sessionId}'.");
    }

    /// <summary>Clock the test moves explicitly so the cache window never depends on wall time.</summary>
    private sealed class MutableClock(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan by) => _utcNow += by;
    }

    private sealed class RecordingBridge : IWorkerCommandBridge
    {
        private readonly Func<int, Task<string>> _respond;

        public RecordingBridge(Func<int, Task<string>> respond) => _respond = respond;

        public int Calls { get; private set; }

        public string? Kind { get; private set; }

        public object? Payload { get; private set; }

        public Task<string> EnqueueAndWaitAsync(
            Guid workerId,
            string kind,
            object payload,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            Kind = kind;
            Payload = payload;
            return _respond(Calls);
        }
    }
}
