using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Workers;
using AgentAtrium.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The board's worker live read sends one bridge command per worker, keeps the answer briefly and
/// reports an unreachable worker honestly instead of substituting another OpenCode server.
/// </summary>
public sealed class WorkerOpenCodeLiveServiceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Guid WorkerId = Guid.Parse("99999999-9999-4999-8999-999999999999");

    [Fact]
    public async Task GetAsync_QueriesTheWorkerLiveCommandAndCachesTheResult()
    {
        var at = DateTimeOffset.UtcNow;
        var session = new OpenCodeLiveSession(
            "ses_worker",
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
        var payload = JsonSerializer.Serialize(
            new WorkerOpenCodeLive(true, "1.4.2", "OpenCode API reachable", [session], at),
            JsonOptions);
        var bridge = new RecordingBridge(payload);
        var service = new WorkerOpenCodeLiveService(
            bridge,
            TimeProvider.System,
            NullLogger<WorkerOpenCodeLiveService>.Instance);

        var first = await service.GetAsync([new WorkerLiveRequest(WorkerId, "erik-pc")]);
        var second = await service.GetAsync([new WorkerLiveRequest(WorkerId, "erik-pc")]);

        var result = Assert.Single(first);
        Assert.True(result.Reachable);
        Assert.True(result.Live.IsOnline);
        Assert.Equal("erik-pc", result.WorkerName);
        var liveSession = Assert.Single(result.Live.Sessions);
        Assert.Equal("ses_worker", liveSession.SessionId);
        Assert.Equal("bash", liveSession.CurrentTool);

        // The second read inside the cache window reuses the first answer.
        Assert.Equal(1, bridge.Calls);
        Assert.Single(second);
        Assert.Equal(WorkerCommandKinds.OpenCodeLive, bridge.Kind);
        Assert.NotNull(bridge.Payload);
    }

    [Fact]
    public async Task GetAsync_WhenTheWorkerDoesNotAnswer_ReportsItUnreachableAndDoesNotInventSessions()
    {
        var bridge = new RecordingBridge(new WorkerUnavailableException("worker offline"));
        var service = new WorkerOpenCodeLiveService(
            bridge,
            TimeProvider.System,
            NullLogger<WorkerOpenCodeLiveService>.Instance);

        var results = await service.GetAsync([new WorkerLiveRequest(WorkerId, "erik-pc")]);

        var result = Assert.Single(results);
        Assert.False(result.Reachable);
        Assert.False(result.Live.IsOnline);
        Assert.Empty(result.Live.Sessions);
        Assert.Contains("erik-pc", result.Live.Message);
        Assert.Contains("unreachable", result.Live.Message);
    }

    private sealed class RecordingBridge : IWorkerCommandBridge
    {
        private readonly string? _json;
        private readonly Exception? _failure;

        public RecordingBridge(string json) => _json = json;

        public RecordingBridge(Exception failure) => _failure = failure;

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
            return _failure is null
                ? Task.FromResult(_json!)
                : Task.FromException<string>(_failure);
        }
    }
}
