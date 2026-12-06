using System.Runtime.CompilerServices;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.OpenCode;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.OpenCode;

/// <summary>
/// End-to-end contract of the live projection: a session and its current tool appear, a dropped
/// stream followed by an authoritative resync neither duplicates nor retains a stale session, and
/// replayed usage is never counted twice. The stream is a deterministic fake so a drop is an
/// ordinary completed enumeration, exactly like a closed connection.
/// </summary>
public sealed class OpenCodeLiveProjectionTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    private static OpenCodeEvent Event(string type, string payload) =>
        new(type, payload, DateTimeOffset.UtcNow);

    private static OpenCodeEvent SessionEvent(string sessionId, string title) =>
        Event(
            "session.updated",
            System.Text.Json.JsonSerializer.Serialize(new
            {
                type = "session.updated",
                properties = new
                {
                    info = new { id = sessionId, title, directory = "/srv/repo" }
                }
            }));

    private static OpenCodeEvent ToolEvent(string sessionId, string tool, string status) =>
        Event(
            "message.part.updated",
            System.Text.Json.JsonSerializer.Serialize(new
            {
                type = "message.part.updated",
                properties = new
                {
                    part = new
                    {
                        id = $"prt_{tool}",
                        sessionID = sessionId,
                        messageID = "msg_1",
                        type = "tool",
                        tool,
                        callID = $"call_{tool}",
                        state = new { status }
                    }
                }
            }));

    private static OpenCodeEvent UsageEvent(string sessionId, decimal cost, long input, long output) =>
        Event(
            "message.updated",
            System.Text.Json.JsonSerializer.Serialize(new
            {
                type = "message.updated",
                properties = new
                {
                    info = new
                    {
                        id = "msg_1",
                        sessionID = sessionId,
                        cost,
                        tokens = new { input, output }
                    }
                }
            }));

    private static OpenCodeLiveProjection CreateProjection(
        IOpenCodeEventStream stream,
        IOpenCodeClient client,
        IOpenCodeLiveState state) =>
        new(
            stream,
            client,
            state,
            TimeProvider.System,
            Options.Create(new OpenCodeLiveProjectionOptions
            {
                ReconcileInterval = TimeSpan.FromMilliseconds(40),
                StreamRetryDelay = TimeSpan.FromMilliseconds(20)
            }),
            NullLogger<OpenCodeLiveProjection>.Instance);

    private static async Task<OpenCodeLiveSnapshot> RunUntilAsync(
        OpenCodeLiveProjection projection,
        Func<OpenCodeLiveSnapshot> snapshot,
        Func<OpenCodeLiveSnapshot, bool> condition,
        string what)
    {
        using var cancellation = new CancellationTokenSource(WaitTimeout);
        var run = projection.RunAsync(cancellation.Token);
        var deadline = DateTime.UtcNow + WaitTimeout;

        while (DateTime.UtcNow < deadline)
        {
            var current = snapshot();
            if (condition(current))
            {
                await cancellation.CancelAsync();
                await run.WaitAsync(WaitTimeout);
                return current;
            }

            await Task.Delay(25);
        }

        await cancellation.CancelAsync();
        await run.WaitAsync(WaitTimeout);
        Assert.Fail($"Timed out waiting for {what}. Last snapshot: {snapshot()}");
        return snapshot();
    }

    [Fact]
    public async Task Projection_RealSseConnection_StreamsTheSessionAndToolIntoLiveState()
    {
        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            if (!string.Equals(context.Request.Path.Value, "/event", StringComparison.Ordinal))
            {
                context.Response.StatusCode = 404;
                return;
            }

            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync(
                "event: session.updated\n" +
                "data: {\"type\":\"session.updated\",\"properties\":{\"info\":{\"id\":\"ses_sse\",\"title\":\"SSE session\",\"directory\":\"/srv/sse\"}}}\n\n");
            await context.Response.WriteAsync(
                "event: message.part.updated\n" +
                "data: {\"type\":\"message.part.updated\",\"properties\":{\"part\":{\"id\":\"prt_sse\",\"sessionID\":\"ses_sse\",\"messageID\":\"msg_sse\",\"type\":\"tool\",\"tool\":\"bash\",\"callID\":\"call_sse\",\"state\":{\"status\":\"running\"}}}}\n\n");
            await context.Response.Body.FlushAsync();

            try
            {
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                // The projection stopped and closed its connection.
            }
        });

        using var http = new HttpClient { BaseAddress = server.BaseAddress };
        var streamClient = new OpenCodeEventStreamClient(
            http,
            Options.Create(new OpenCodeOptions
            {
                EventPath = "/event",
                ReconnectBaseDelayMs = 20,
                ReconnectMaxDelayMs = 100
            }),
            NullLogger<OpenCodeEventStreamClient>.Instance);
        var state = new OpenCodeLiveState();
        var client = new FakeOpenCodeClient
        {
            ActiveSessions = [new OpenCodeSessionInfo("ses_sse", "SSE session", "/srv/sse", "running")]
        };

        await RunUntilAsync(
            CreateProjection(streamClient, client, state),
            state.Snapshot,
            snapshot => snapshot.Sessions.Any(session =>
                session.SessionId == "ses_sse" && session.CurrentTool == "bash"),
            "the session and tool delivered over real SSE");

        var session = Assert.Single(state.Snapshot().Sessions);
        Assert.Equal("SSE session", session.Title);
        Assert.Equal("bash", session.CurrentTool);
        Assert.Equal("running", session.CurrentToolStatus);
    }

    [Fact]
    public async Task Projection_AnActiveSessionAndItsCurrentToolAppearInLiveState()
    {
        var state = new OpenCodeLiveState();
        var stream = new ScriptedEventStream(
            null,
            Batch(
                SessionEvent("ses_1", "Fix the build"),
                ToolEvent("ses_1", "bash", "running")));
        var client = new FakeOpenCodeClient
        {
            ActiveSessions = [new OpenCodeSessionInfo("ses_1", "Fix the build", "/srv/repo", "running")]
        };

        await RunUntilAsync(
            CreateProjection(stream, client, state),
            state.Snapshot,
            snapshot => snapshot.Sessions.Any(session =>
                session.SessionId == "ses_1" && session.CurrentTool == "bash" && session.CurrentToolStatus == "running"),
            "the active session and its current tool");

        var session = Assert.Single(state.Snapshot().Sessions);
        Assert.Equal("Fix the build", session.Title);
        Assert.Equal("/srv/repo", session.Directory);
        Assert.Equal("bash", Assert.Single(session.Tools).Name);
    }

    [Fact]
    public async Task Projection_ADroppedStreamFollowedByResyncNeitherDuplicatesNorKeepsTheStaleSession()
    {
        var state = new OpenCodeLiveState();
        var drop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new ScriptedEventStream(
            drop.Task,
            // The first connection delivers the old session and its tool, then drops.
            Batch(
                SessionEvent("ses_old", "Old session"),
                ToolEvent("ses_old", "bash", "running")),
            // After the drop the next connection delivers the new session.
            Batch(ToolEvent("ses_new", "read", "running")),
            Blocking());
        var client = new FakeOpenCodeClient
        {
            ActiveSessions = [new OpenCodeSessionInfo("ses_old", "Old session", "/srv/repo", "running")]
        };

        using var cancellation = new CancellationTokenSource(WaitTimeout);
        var run = CreateProjection(stream, client, state).RunAsync(cancellation.Token);

        await WaitUntilAsync(
            () => state.Snapshot().Sessions.Any(session => session.SessionId == "ses_old"),
            "the first streamed session");

        // The authoritative API says the old session vanished; the new one is the only survivor.
        client.ActiveSessions = [new OpenCodeSessionInfo("ses_new", "New session", "/srv/other", "running")];
        drop.SetResult();

        await WaitUntilAsync(
            () =>
            {
                var sessions = state.Snapshot().Sessions;
                return sessions.Count == 1 &&
                    sessions[0].SessionId == "ses_new" &&
                    sessions[0].CurrentTool == "read";
            },
            "the resynced live state without the stale session");

        await cancellation.CancelAsync();
        await run.WaitAsync(WaitTimeout);

        var final = state.Snapshot().Sessions;
        Assert.Single(final);
        Assert.Equal("ses_new", final[0].SessionId);
        Assert.Equal("New session", final[0].Title);
    }

    [Fact]
    public async Task Projection_ReplayedUsageEvents_DoNotDoubleCount()
    {
        var state = new OpenCodeLiveState();
        var stream = new ScriptedEventStream(
            null,
            Batch(
                SessionEvent("ses_1", "Fix the build"),
                UsageEvent("ses_1", 0.25m, 100, 20),
                UsageEvent("ses_1", 0.25m, 100, 20)),
            Blocking());
        var client = new FakeOpenCodeClient
        {
            ActiveSessions = [new OpenCodeSessionInfo("ses_1", "Fix the build", "/srv/repo", "running")]
        };

        await RunUntilAsync(
            CreateProjection(stream, client, state),
            state.Snapshot,
            snapshot => snapshot.Sessions.Any(session => session.CostUsd == 0.25m),
            "the replayed usage");

        var session = Assert.Single(state.Snapshot().Sessions);
        Assert.Equal(0.25m, session.CostUsd);
        Assert.Equal(100, session.InputTokens);
        Assert.Equal(20, session.OutputTokens);
    }

    [Fact]
    public async Task Projection_MalformedEventIsLoggedAndDoesNotStopTheLoop()
    {
        var state = new OpenCodeLiveState();
        var stream = new ScriptedEventStream(
            null,
            Batch(
                Event("message", "{not json"),
                SessionEvent("ses_1", "Still alive"),
                ToolEvent("ses_1", "bash", "running")),
            Blocking());
        var client = new FakeOpenCodeClient
        {
            ActiveSessions = [new OpenCodeSessionInfo("ses_1", "Still alive", "/srv/repo", "running")]
        };

        await RunUntilAsync(
            CreateProjection(stream, client, state),
            state.Snapshot,
            snapshot => snapshot.Sessions.Any(session => session.CurrentTool == "bash"),
            "the event after the malformed payload");
    }

    private static OpenCodeEvent[] Batch(params OpenCodeEvent[] events) => events;

    private static OpenCodeEvent[] Blocking() => [];

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + WaitTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail($"Timed out waiting for {what}.");
    }

    /// <summary>
    /// A scripted stream. Each enumeration plays one script, then the next; the final step waits
    /// forever, which is what a healthy long-lived connection looks like.
    /// </summary>
    private sealed class ScriptedEventStream(Task? dropAfterFirst, params OpenCodeEvent[][] scripts) : IOpenCodeEventStream
    {
        private int _calls;

        public async IAsyncEnumerable<OpenCodeEvent> ReadAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls) - 1;
            if (call >= scripts.Length)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                yield break;
            }

            foreach (var item in scripts[call])
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
                await Task.Yield();
            }

            if (call == 0 && dropAfterFirst is not null)
            {
                // A real connection stays open; the test releases this to model a drop.
                await dropAfterFirst.WaitAsync(cancellationToken);
            }
        }
    }

    private sealed class FakeOpenCodeClient : IOpenCodeClient
    {
        public IReadOnlyList<OpenCodeSessionInfo> ActiveSessions { get; set; } = [];

        public bool Online { get; set; } = true;

        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Online
                ? new OpenCodeHealth(true, "1.4.2", "OpenCode API reachable")
                : new OpenCodeHealth(false, null, "offline"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ActiveSessions);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeSessionTranscript>(new OpenCodeSessionNotFoundException(sessionId));
    }
}
