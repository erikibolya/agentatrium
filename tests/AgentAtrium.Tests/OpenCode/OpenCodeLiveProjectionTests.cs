using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.OpenCode;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.OpenCode;

/// <summary>
/// End-to-end contract of the live projection. The connection, drop/resync and usage-replay tests
/// drive the real <see cref="OpenCodeEventStreamClient"/> against an in-process SSE server, so the
/// production reconnect path, its connection transitions and the authoritative API resync are
/// exercised together.
/// </summary>
public sealed class OpenCodeLiveProjectionTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);

    private static OpenCodeEvent Event(string type, string payload) =>
        new(type, payload, DateTimeOffset.UtcNow);

    private static string SessionPayload(string sessionId, string title, string directory = "/srv/repo") =>
        JsonSerializer.Serialize(new
        {
            type = "session.updated",
            properties = new
            {
                info = new { id = sessionId, title, directory }
            }
        });

    private static string ToolPayload(string sessionId, string tool, string status) =>
        JsonSerializer.Serialize(new
        {
            type = "message.part.updated",
            properties = new
            {
                part = new
                {
                    id = $"prt_{sessionId}_{tool}",
                    sessionID = sessionId,
                    messageID = $"msg_{sessionId}",
                    type = "tool",
                    tool,
                    callID = $"call_{sessionId}_{tool}",
                    state = new { status }
                }
            }
        });

    private static string UsagePayload(string sessionId, decimal cost, long input, long output) =>
        JsonSerializer.Serialize(new
        {
            type = "message.updated",
            properties = new
            {
                info = new
                {
                    id = $"msg_{sessionId}",
                    sessionID = sessionId,
                    cost,
                    tokens = new { input, output }
                }
            }
        });

    private static string Sse(string type, string payload) =>
        $"event: {type}\ndata: {payload}\n\n";

    private static OpenCodeEvent SessionEvent(string sessionId, string title) =>
        Event("session.updated", SessionPayload(sessionId, title));

    private static OpenCodeEvent ToolEvent(string sessionId, string tool, string status) =>
        Event("message.part.updated", ToolPayload(sessionId, tool, status));

    private static OpenCodeEvent UsageEvent(string sessionId, decimal cost, long input, long output) =>
        Event("message.updated", UsagePayload(sessionId, cost, input, output));

    private static OpenCodeLiveProjection CreateProjection(
        IOpenCodeEventStream stream,
        IOpenCodeClient client,
        IOpenCodeLiveState state,
        TimeSpan? reconcileInterval = null) =>
        new(
            stream,
            client,
            state,
            TimeProvider.System,
            Options.Create(new OpenCodeLiveProjectionOptions
            {
                ReconcileInterval = reconcileInterval ?? TimeSpan.FromMilliseconds(40),
                StreamRetryDelay = TimeSpan.FromMilliseconds(20)
            }),
            NullLogger<OpenCodeLiveProjection>.Instance);

    private static HttpClient CreateStreamHttpClient(FakeSseServer server) => new()
    {
        BaseAddress = server.BaseAddress,
        Timeout = Timeout.InfiniteTimeSpan
    };

    private static OpenCodeEventStreamClient CreateStreamClient(
        HttpClient http,
        int baseDelayMs = 50,
        int maxDelayMs = 200)
    {
        return new OpenCodeEventStreamClient(
            http,
            Options.Create(new OpenCodeOptions
            {
                EventPath = "/event",
                ReconnectBaseDelayMs = baseDelayMs,
                ReconnectMaxDelayMs = maxDelayMs
            }),
            NullLogger<OpenCodeEventStreamClient>.Instance);
    }

    private static async Task WriteSseAsync(HttpContext context, string type, string payload)
    {
        if (!context.Response.HasStarted)
        {
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
        }

        await context.Response.WriteAsync(Sse(type, payload));
        await context.Response.Body.FlushAsync();
    }

    private static async Task HoldUntilAbortedAsync(HttpContext context)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, context.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            // The projection stopped and closed its connection.
        }
    }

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

            await WriteSseAsync(context, "session.updated", SessionPayload("ses_sse", "SSE session", "/srv/sse"));
            await WriteSseAsync(
                context,
                "message.part.updated",
                ToolPayload("ses_sse", "bash", "running"));
            await HoldUntilAbortedAsync(context);
        });

        using var http = CreateStreamHttpClient(server);
        var streamClient = CreateStreamClient(http);
        var state = new OpenCodeLiveState();
        var client = new FakeOpenCodeClient
        {
            ActiveSessions = [new OpenCodeSessionInfo("ses_sse", "SSE session", "/srv/sse", "running")]
        };

        await RunUntilAsync(
            CreateProjection(streamClient, client, state),
            state.Snapshot,
            snapshot => snapshot.IsConnected &&
                snapshot.Sessions.Any(session =>
                    session.SessionId == "ses_sse" && session.CurrentTool == "bash"),
            "the session and tool delivered over real SSE");

        var session = Assert.Single(state.Snapshot().Sessions);
        Assert.Equal("SSE session", session.Title);
        Assert.Equal("bash", session.CurrentTool);
        Assert.Equal("running", session.CurrentToolStatus);
    }

    [Fact]
    public async Task Projection_ConnectedIdleSseStream_ReportsLiveBeforeAnyEvent()
    {
        // The server accepts the subscription and sends headers but no event yet. "Live" must not
        // wait for the first event; a connected-but-idle stream is live.
        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.StartAsync(context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await HoldUntilAbortedAsync(context);
        });

        using var http = CreateStreamHttpClient(server);
        var streamClient = CreateStreamClient(http);
        var state = new OpenCodeLiveState();
        var client = new FakeOpenCodeClient();

        var snapshot = await RunUntilAsync(
            CreateProjection(streamClient, client, state),
            state.Snapshot,
            current => current.IsConnected,
            "the open SSE subscription to be reported live");

        Assert.True(snapshot.IsConnected);
        Assert.Empty(snapshot.Sessions);
    }

    [Fact]
    public async Task Projection_RealSseDrop_ReportsOfflineResyncsAndDropsTheVanishedSession()
    {
        var firstConnectionSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDrop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondConnection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;

        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            var request = Interlocked.Increment(ref requests);
            if (request == 1)
            {
                await WriteSseAsync(context, "session.updated", SessionPayload("ses_old", "Old session"));
                await WriteSseAsync(context, "message.part.updated", ToolPayload("ses_old", "bash", "running"));
                firstConnectionSent.TrySetResult();

                // Wait for the test to change the authoritative API, then close the connection.
                await releaseDrop.Task.WaitAsync(context.RequestAborted);
                return;
            }

            secondConnection.TrySetResult();
            await WriteSseAsync(context, "session.updated", SessionPayload("ses_new", "New session", "/srv/other"));
            await WriteSseAsync(context, "message.part.updated", ToolPayload("ses_new", "read", "running"));
            await HoldUntilAbortedAsync(context);
        });

        // A long backoff leaves the test room to observe the disconnected state, while still
        // exercising the production reconnect path in the same test.
        using var http = CreateStreamHttpClient(server);
        var streamClient = CreateStreamClient(http, baseDelayMs: 1500, maxDelayMs: 1500);
        var state = new OpenCodeLiveState();
        var client = new FakeOpenCodeClient
        {
            ActiveSessions = [new OpenCodeSessionInfo("ses_old", "Old session", "/srv/repo", "running")]
        };

        using var cancellation = new CancellationTokenSource(WaitTimeout);
        var run = CreateProjection(
                streamClient,
                client,
                state,
                reconcileInterval: TimeSpan.FromMinutes(5))
            .RunAsync(cancellation.Token);

        await firstConnectionSent.Task.WaitAsync(WaitTimeout);
        await WaitUntilAsync(
            () => state.Snapshot().Sessions.Any(session =>
                session.SessionId == "ses_old" && session.CurrentTool == "bash"),
            "the first streamed session and its tool");

        // The authoritative API says the old session vanished while the stream is down.
        client.ActiveSessions = [new OpenCodeSessionInfo("ses_new", "New session", "/srv/other", "running")];
        releaseDrop.TrySetResult();

        OpenCodeLiveSnapshot? resynced = null;
        await WaitUntilAsync(
            () =>
            {
                var current = state.Snapshot();
                if (current.Sessions.Count == 1 && current.Sessions[0].SessionId == "ses_new")
                {
                    resynced = current;
                    return true;
                }

                return false;
            },
            "the disconnected resync to remove the stale session");

        Assert.NotNull(resynced);
        Assert.False(resynced!.IsConnected);
        Assert.DoesNotContain(resynced.Sessions, session => session.SessionId == "ses_old");

        await WaitUntilAsync(
            () =>
            {
                var current = state.Snapshot();
                return current.IsConnected &&
                    current.Sessions.Count == 1 &&
                    current.Sessions[0].SessionId == "ses_new" &&
                    current.Sessions[0].CurrentTool == "read";
            },
            "the reconnected stream to deliver the surviving session");

        await secondConnection.Task.WaitAsync(WaitTimeout);
        await cancellation.CancelAsync();
        await run.WaitAsync(WaitTimeout);

        var final = state.Snapshot();
        var session = Assert.Single(final.Sessions);
        Assert.Equal("ses_new", session.SessionId);
        Assert.Equal("New session", session.Title);
        Assert.Equal("read", session.CurrentTool);
        Assert.Equal(0, final.Sessions.Sum(candidate => candidate.Tools.Count(tool => tool.Name == "bash")));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task Projection_ReplayedUsageOverSse_DoesNotDoubleCount()
    {
        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            await WriteSseAsync(context, "session.updated", SessionPayload("ses_usage", "Usage session"));
            await WriteSseAsync(context, "message.updated", UsagePayload("ses_usage", 0.25m, 100, 20));
            // A reconnect or a server replay re-sends the same last-value usage event.
            await WriteSseAsync(context, "message.updated", UsagePayload("ses_usage", 0.25m, 100, 20));
            await WriteSseAsync(context, "message.part.updated", ToolPayload("ses_usage", "bash", "running"));
            await HoldUntilAbortedAsync(context);
        });

        using var http = CreateStreamHttpClient(server);
        var streamClient = CreateStreamClient(http);
        var state = new OpenCodeLiveState();
        var client = new FakeOpenCodeClient
        {
            ActiveSessions = [new OpenCodeSessionInfo("ses_usage", "Usage session", "/srv/repo", "running")]
        };

        await RunUntilAsync(
            CreateProjection(streamClient, client, state),
            state.Snapshot,
            snapshot => snapshot.Sessions.Any(session =>
                session.SessionId == "ses_usage" && session.CurrentTool == "bash"),
            "the replayed usage and the following tool");

        var session = Assert.Single(state.Snapshot().Sessions);
        Assert.Equal(0.25m, session.CostUsd);
        Assert.Equal(100, session.InputTokens);
        Assert.Equal(20, session.OutputTokens);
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
    /// A scripted stream. Each enumeration plays one subscription: it opens with a connection
    /// signal, plays one script, and closes with a disconnection signal. The final step waits
    /// forever, which is what a healthy long-lived connection looks like.
    /// </summary>
    private sealed class ScriptedEventStream(Task? dropAfterFirst, params OpenCodeEvent[][] scripts) : IOpenCodeEventStream
    {
        private int _calls;

        public async IAsyncEnumerable<OpenCodeStreamSignal> ReadSignalsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls) - 1;
            yield return OpenCodeStreamSignal.Connected();

            if (call >= scripts.Length)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                yield break;
            }

            foreach (var item in scripts[call])
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return OpenCodeStreamSignal.FromEvent(item);
                await Task.Yield();
            }

            if (call == 0 && dropAfterFirst is not null)
            {
                // A real connection stays open; the test releases this to model a drop.
                await dropAfterFirst.WaitAsync(cancellationToken);
            }

            yield return OpenCodeStreamSignal.Disconnected();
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
