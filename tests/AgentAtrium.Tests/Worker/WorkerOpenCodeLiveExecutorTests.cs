using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Workers;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Worker.Core;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// The worker executes <c>opencode.live</c> against its own local OpenCode server and returns the
/// live shape the board renders. The app container never needs to reach the worker's loopback.
/// </summary>
public sealed class WorkerOpenCodeLiveExecutorTests
{
    [Fact]
    public async Task LiveCommand_ReadsTheWorkerOpenCodeSessionAndReturnsTheLiveShape()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var directory = new TemporaryDirectory();

        using var executor = NewExecutor(server.BaseAddress);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var createdJson = await executor.ExecuteAsync(
            WorkerCommandKinds.OpenCodeCreateSession,
            JsonSerializer.Serialize(
                new { directory = directory.Path, title = "Worker live task" },
                JsonOptions),
            timeout.Token);
        var created = JsonSerializer.Deserialize<OpenCodeCreatedSession>(createdJson, JsonOptions)!;

        await executor.ExecuteAsync(
            WorkerCommandKinds.OpenCodePrompt,
            JsonSerializer.Serialize(new { sessionId = created.Id, text = "Do the work" }, JsonOptions),
            timeout.Token);

        var liveJson = await executor.ExecuteAsync(
            WorkerCommandKinds.OpenCodeLive,
            "{}",
            timeout.Token);
        var live = JsonSerializer.Deserialize<WorkerOpenCodeLive>(liveJson, JsonOptions)!;

        Assert.True(live.IsOnline);
        var session = Assert.Single(live.Sessions);
        Assert.Equal(created.Id, session.SessionId);
        Assert.Equal("Worker live task", session.Title);
        Assert.Equal("running", session.Status);
        Assert.Equal(directory.Path, session.Directory);
        Assert.False(session.Connected);
    }

    [Fact]
    public async Task Dispatcher_RoutesTheLiveCommandToTheWorkerOpenCodeNotGit()
    {
        await using var server = await FakeOpenCodeServer.StartAsync();
        using var directory = new TemporaryDirectory();
        using var dispatcher = new WorkerCommandDispatcher(new WorkerConfig
        {
            OpenCodeUrl = server.BaseAddress.ToString().TrimEnd('/'),
            RepoRoot = directory.Path,
            PathMappings = []
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var liveJson = await dispatcher.ExecuteAsync(
            WorkerCommandKinds.OpenCodeLive,
            "{}",
            timeout.Token);
        var live = JsonSerializer.Deserialize<WorkerOpenCodeLive>(liveJson, JsonOptions)!;

        Assert.True(live.IsOnline);
    }

    [Fact]
    public async Task LiveCommand_WhenTheWorkerOpenCodeIsDown_ReturnsAnHonestOfflineProbe()
    {
        using var directory = new TemporaryDirectory();
        using var executor = NewExecutor(new Uri("http://127.0.0.1:1/"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var liveJson = await executor.ExecuteAsync(
            WorkerCommandKinds.OpenCodeLive,
            "{}",
            timeout.Token);
        var live = JsonSerializer.Deserialize<WorkerOpenCodeLive>(liveJson, JsonOptions)!;

        Assert.False(live.IsOnline);
        Assert.Empty(live.Sessions);
        Assert.False(string.IsNullOrWhiteSpace(live.Message));
    }

    private static WorkerOpenCodeExecutor NewExecutor(Uri openCodeUrl) =>
        new(new WorkerConfig
        {
            OpenCodeUrl = openCodeUrl.ToString().TrimEnd('/'),
            PathMappings = []
        });

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "atrium-worker-live-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort cleanup.
            }
        }
    }
}
