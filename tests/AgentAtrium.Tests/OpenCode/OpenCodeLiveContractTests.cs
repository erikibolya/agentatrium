using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Tests.Fixtures;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.OpenCode;

/// <summary>
/// Independent end-to-end contract for the live projection. Unlike the unit-level projection
/// tests, this suite wires the real <see cref="OpenCodeEventStreamClient"/> to
/// <see cref="FakeSseServer"/> and the real <see cref="OpenCodeClient"/> to
/// <see cref="FakeOpenCodeServer"/>, so the SSE wire shape, the active-session resync over HTTP
/// and the in-memory projection are exercised together.
/// </summary>
public sealed class OpenCodeLiveContractTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Projection_RealSseVocabulary_DrivesTitleTextReasoningToolsPermissionAndIdle()
    {
        await using var api = await FakeOpenCodeServer.StartAsync();
        var sessionId = await CreateRunningSessionAsync(api, "Fix the build");

        var reasoningSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var permissionSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var sse = await FakeSseServer.StartAsync(async context =>
        {
            if (!string.Equals(context.Request.Path.Value, "/event", StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            context.Response.ContentType = "text/event-stream";
            await WriteAsync(
                context,
                SessionCreated(sessionId, "Fix the build", "/srv/repo"),
                MessageTextPart(sessionId, "I will read the failing test."),
                ReasoningPart(sessionId, "private chain of thought"));

            await AwaitGateAsync(reasoningSeen.Task, context.RequestAborted);

            await WriteAsync(
                context,
                ToolPart(sessionId, "bash", "running", "call_bash"),
                ToolPart(sessionId, "bash", "completed", "call_bash"),
                ToolPart(sessionId, "read", "error", "call_read"),
                PermissionRequested(sessionId, type: "bash", title: "Run the verify command"));

            await AwaitGateAsync(permissionSeen.Task, context.RequestAborted);

            await WriteAsync(context, SessionIdle(sessionId));
            await HoldUntilAbortedAsync(context);
        });

        var state = new OpenCodeLiveState();
        using var cancellation = new CancellationTokenSource(WaitTimeout);
        var run = CreateProjection(api, sse, state).RunAsync(cancellation.Token);

        try
        {
            await WaitUntilAsync(
                () => state.Snapshot().Sessions.Any(session =>
                    session.Title == "Fix the build" && session.IsReasoning),
                "the session title and the reasoning indicator");

            var reasoning = Assert.Single(state.Snapshot().Sessions);
            Assert.Equal(sessionId, reasoning.SessionId);
            Assert.Equal("/srv/repo", reasoning.Directory);
            Assert.Equal("running", reasoning.Status);
            Assert.Null(reasoning.CurrentTool);
            Assert.DoesNotContain("chain of thought", reasoning.ToString(), StringComparison.Ordinal);

            reasoningSeen.TrySetResult();

            await WaitUntilAsync(
                () => state.Snapshot().Sessions.Any(session => session.WaitingForApproval),
                "the permission request");

            var waiting = Assert.Single(state.Snapshot().Sessions);
            Assert.Equal("waiting", waiting.Status);
            Assert.Equal("Run the verify command", waiting.CurrentTool);
            Assert.Equal("waiting", waiting.CurrentToolStatus);
            Assert.Equal(
                ["bash:completed", "read:error"],
                waiting.Tools.Select(tool => $"{tool.Name}:{tool.Status}").ToArray());

            permissionSeen.TrySetResult();

            await WaitUntilAsync(
                () => state.Snapshot().Sessions.Any(session =>
                    session.Status == "idle" && session.CurrentTool is null),
                "the idle event to clear the current tool");

            var idle = Assert.Single(state.Snapshot().Sessions);
            Assert.Equal("idle", idle.Status);
            Assert.Null(idle.CurrentTool);
            Assert.Null(idle.CurrentToolStatus);
            Assert.False(idle.IsReasoning);
            Assert.False(idle.WaitingForApproval);
            Assert.True(idle.Connected);
            Assert.True(state.Snapshot().IsConnected);
        }
        finally
        {
            reasoningSeen.TrySetResult();
            permissionSeen.TrySetResult();
            await cancellation.CancelAsync();
            await run.WaitAsync(WaitTimeout);
        }
    }

    [Fact]
    public async Task Projection_Reconnect_ResyncsMissedSessionRemovesVanishedOneAndNeverDuplicates()
    {
        await using var api = await FakeOpenCodeServer.StartAsync();
        var alpha = await CreateRunningSessionAsync(api, "Alpha");
        string? beta = null;

        var dropNow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondConnectionArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSecondConnection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliverReconnectEvents = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connections = 0;

        await using var sse = await FakeSseServer.StartAsync(async context =>
        {
            if (!string.Equals(context.Request.Path.Value, "/event", StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var connection = Interlocked.Increment(ref connections);

            if (connection == 1)
            {
                context.Response.ContentType = "text/event-stream";
                await WriteAsync(
                    context,
                    SessionCreated(alpha, "Alpha", "/srv/alpha"),
                    ToolPart(alpha, "bash", "running", "call_alpha"));

                // The first connection stays open until the test has dropped the session from
                // the active API and created a replacement that this stream will never see.
                await AwaitGateAsync(dropNow.Task, context.RequestAborted);
                return;
            }

            // Hold the reconnect before the response headers so the client cannot report
            // "connected" while the test is asserting the honest offline gap.
            secondConnectionArrived.TrySetResult();
            await AwaitGateAsync(allowSecondConnection.Task, context.RequestAborted);

            context.Response.ContentType = "text/event-stream";

            // The reconnect must not deliver the missed session: the resync has to restore it.
            await AwaitGateAsync(deliverReconnectEvents.Task, context.RequestAborted);
            await WriteAsync(
                context,
                SessionCreated(beta!, "Beta", "/srv/beta"),
                ToolPart(beta!, "read", "running", "call_beta"));
            await HoldUntilAbortedAsync(context);
        });

        var state = new OpenCodeLiveState();
        using var cancellation = new CancellationTokenSource(WaitTimeout);
        var run = CreateProjection(api, sse, state).RunAsync(cancellation.Token);

        try
        {
            await WaitUntilAsync(
                () => state.Snapshot().Sessions.Any(session =>
                    session.SessionId == alpha && session.CurrentTool == "bash"),
                "the first live session and its tool");

            // Mid-session: the old session finishes (vanishes from the active list) and a new
            // session starts while the stream is down, so its session.created event is missed.
            await CompleteSessionAsync(api, alpha);
            beta = await CreateRunningSessionAsync(api, "Beta");

            dropNow.TrySetResult();

            // The drop is reconciled against the active-session API before the reconnect events
            // arrive: the vanished session is removed, the missed one is restored, no duplicate.
            await WaitUntilAsync(
                () =>
                {
                    var sessions = state.Snapshot().Sessions;
                    return sessions.Count == 1 &&
                        sessions[0].SessionId == beta &&
                        sessions[0].Title == "OpenCode session";
                },
                "the authoritative resync to drop Alpha and restore Beta");
            await secondConnectionArrived.Task.WaitAsync(WaitTimeout);

            var restored = Assert.Single(state.Snapshot().Sessions);
            Assert.Equal(beta, restored.SessionId);
            Assert.Equal("OpenCode session", restored.Title);
            Assert.False(restored.Connected);
            Assert.False(state.Snapshot().IsConnected);

            allowSecondConnection.TrySetResult();
            deliverReconnectEvents.TrySetResult();

            await WaitUntilAsync(
                () => state.Snapshot().Sessions.Any(session =>
                    session.SessionId == beta &&
                    session.Title == "Beta" &&
                    session.CurrentTool == "read" &&
                    session.Connected),
                "the reconnected stream to enrich the restored session");

            var final = state.Snapshot().Sessions;
            Assert.Single(final);
            Assert.Equal(beta, final[0].SessionId);
            Assert.Equal("Beta", final[0].Title);
            Assert.Equal("/srv/beta", final[0].Directory);
            Assert.Equal("read", final[0].CurrentTool);
            Assert.Equal(["read:running"], final[0].Tools.Select(tool => $"{tool.Name}:{tool.Status}").ToArray());
            Assert.DoesNotContain(final, session => session.SessionId == alpha);
            Assert.True(final[0].Connected);
        }
        finally
        {
            dropNow.TrySetResult();
            allowSecondConnection.TrySetResult();
            deliverReconnectEvents.TrySetResult();
            await cancellation.CancelAsync();
            await run.WaitAsync(WaitTimeout);
        }
    }

    [Fact]
    public async Task Projection_MalformedAndUnknownEvents_AreIgnoredWithoutClearingValidState()
    {
        await using var api = await FakeOpenCodeServer.StartAsync();
        var sessionId = await CreateRunningSessionAsync(api, "Keep the state");

        var junkWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var junkSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var sse = await FakeSseServer.StartAsync(async context =>
        {
            if (!string.Equals(context.Request.Path.Value, "/event", StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            context.Response.ContentType = "text/event-stream";
            await WriteAsync(
                context,
                SessionCreated(sessionId, "Keep the state", "/srv/repo"),
                ToolPart(sessionId, "bash", "running", "call_bash"));

            await AwaitGateAsync(junkWritten.Task, context.RequestAborted);

            // Every one of these is either malformed or a type the projection does not know.
            await WriteAsync(
                context,
                Raw("message", "{not json"),
                Raw("message", "null"),
                Raw("message", "[1,2,3]"),
                RawJson(
                    "future.event",
                    new
                    {
                        type = "future.event",
                        properties = new { sessionID = sessionId, status = "dead" }
                    }),
                RawJson(
                    "message.part.updated",
                    new
                    {
                        type = "message.part.updated",
                        properties = new
                        {
                            part = new
                            {
                                type = "step-start",
                                sessionID = sessionId,
                                messageID = "msg_1"
                            }
                        }
                    }),
                MessageTextPart(sessionId, "Still applying events after the junk."));

            junkSent.TrySetResult();
            await HoldUntilAbortedAsync(context);
        });

        var state = new OpenCodeLiveState();
        using var cancellation = new CancellationTokenSource(WaitTimeout);
        var run = CreateProjection(api, sse, state).RunAsync(cancellation.Token);

        try
        {
            await WaitUntilAsync(
                () => state.Snapshot().Sessions.Any(session =>
                    session.Title == "Keep the state" && session.CurrentTool == "bash"),
                "the valid state before the malformed events");

            var before = Assert.Single(state.Snapshot().Sessions);
            var eventCountBefore = before.EventCount;

            junkWritten.TrySetResult();
            await junkSent.Task.WaitAsync(WaitTimeout);

            // The only applied event after the junk is the final text part. If a malformed or
            // unknown payload were applied, the count would grow by more than one.
            await WaitUntilAsync(
                () => state.Snapshot().Sessions.Any(session => session.EventCount == eventCountBefore + 1),
                "the valid event after the junk to be applied");

            var after = Assert.Single(state.Snapshot().Sessions);
            Assert.Equal(sessionId, after.SessionId);
            Assert.Equal("Keep the state", after.Title);
            Assert.Equal("running", after.Status);
            Assert.Equal("bash", after.CurrentTool);
            Assert.Equal("running", after.CurrentToolStatus);
            Assert.Equal(["bash:running"], after.Tools.Select(tool => $"{tool.Name}:{tool.Status}").ToArray());
            Assert.True(after.Connected);
        }
        finally
        {
            junkWritten.TrySetResult();
            await cancellation.CancelAsync();
            await run.WaitAsync(WaitTimeout);
        }
    }

    [Fact]
    public async Task Projection_FlappingEventEndpoint_DoesNotBusyLoop()
    {
        await using var api = await FakeOpenCodeServer.StartAsync();
        var requests = 0;
        var firstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var sse = await FakeSseServer.StartAsync(context =>
        {
            Interlocked.Increment(ref requests);
            firstRequest.TrySetResult();

            // Accept the subscription and close it immediately: the worst case for a reconnect
            // storm, because the adapter could treat every attempt as a fresh healthy stream.
            context.Response.ContentType = "text/event-stream";
            return Task.CompletedTask;
        });

        var state = new OpenCodeLiveState();
        using var cancellation = new CancellationTokenSource(WaitTimeout);
        var run = CreateProjection(
                api,
                sse,
                state,
                baseDelayMs: 100,
                maxDelayMs: 1000,
                streamRetryDelayMs: 50)
            .RunAsync(cancellation.Token);

        try
        {
            await firstRequest.Task.WaitAsync(WaitTimeout);
            var start = Volatile.Read(ref requests);

            var stopwatch = Stopwatch.StartNew();
            await Task.Delay(600);
            stopwatch.Stop();

            var duringWindow = Volatile.Read(ref requests) - start;

            // A busy loop would open hundreds of connections in this window. The adapter's
            // backoff ladder allows only a handful.
            Assert.InRange(duringWindow, 1, 10);
            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(3),
                $"The observation window took {stopwatch.Elapsed}.");

            await WaitUntilAsync(
                () => !state.Snapshot().IsConnected,
                "the flapping endpoint to be reported offline");
        }
        finally
        {
            await cancellation.CancelAsync();
            await run.WaitAsync(WaitTimeout);
        }
    }

    private static OpenCodeLiveProjection CreateProjection(
        FakeOpenCodeServer api,
        FakeSseServer sse,
        OpenCodeLiveState state,
        int baseDelayMs = 25,
        int maxDelayMs = 200,
        int streamRetryDelayMs = 20)
    {
        var apiHttp = new HttpClient
        {
            BaseAddress = api.BaseAddress,
            Timeout = TimeSpan.FromSeconds(10)
        };
        var streamHttp = new HttpClient
        {
            BaseAddress = sse.BaseAddress,
            Timeout = Timeout.InfiniteTimeSpan
        };

        var client = new OpenCodeClient(apiHttp, NullLogger<OpenCodeClient>.Instance);
        var stream = new OpenCodeEventStreamClient(
            streamHttp,
            Options.Create(new OpenCodeOptions
            {
                EventPath = "/event",
                ReconnectBaseDelayMs = baseDelayMs,
                ReconnectMaxDelayMs = maxDelayMs
            }),
            NullLogger<OpenCodeEventStreamClient>.Instance);

        return new OpenCodeLiveProjection(
            stream,
            client,
            state,
            TimeProvider.System,
            Options.Create(new OpenCodeLiveProjectionOptions
            {
                // Keep the periodic tick out of these tests: every assertion is about a stream
                // transition or an explicit resync, not a timer.
                ReconcileInterval = TimeSpan.FromMinutes(5),
                StreamRetryDelay = TimeSpan.FromMilliseconds(streamRetryDelayMs)
            }),
            NullLogger<OpenCodeLiveProjection>.Instance);
    }

    private static async Task<string> CreateRunningSessionAsync(FakeOpenCodeServer api, string title)
    {
        using var http = api.CreateClient();

        using var create = await http.PostAsJsonAsync(
            "api/session",
            new { location = new { directory = "/srv/repo" }, title });
        create.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        var id = document.RootElement
            .GetProperty("data")
            .GetProperty("id")
            .GetString();
        Assert.False(string.IsNullOrWhiteSpace(id));

        using var prompt = await http.PostAsJsonAsync(
            $"api/session/{id}/prompt",
            new { text = $"Work on {title}" });
        prompt.EnsureSuccessStatusCode();

        var session = api.FindSession(id!);
        Assert.NotNull(session);
        Assert.Equal("running", session!.Status);
        return id!;
    }

    private static async Task CompleteSessionAsync(FakeOpenCodeServer api, string sessionId)
    {
        using var http = api.CreateClient();
        using var wait = await http.PostAsync($"api/experimental/session/{sessionId}/wait", content: null);
        wait.EnsureSuccessStatusCode();
        Assert.Equal("completed", api.FindSession(sessionId)!.Status);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + WaitTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.Fail($"Timed out waiting for {what}.");
    }

    private static async Task WriteAsync(HttpContext context, params string[] blocks)
    {
        foreach (var block in blocks)
        {
            await context.Response.WriteAsync(block, context.RequestAborted);
        }

        await context.Response.Body.FlushAsync(context.RequestAborted);
    }

    private static async Task AwaitGateAsync(Task gate, CancellationToken cancellationToken)
    {
        try
        {
            await gate.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The projection stopped and closed the connection.
        }
    }

    private static async Task HoldUntilAbortedAsync(HttpContext context)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            // The client closed the connection.
        }
    }

    private static string Raw(string eventType, string data) =>
        $"event: {eventType}\ndata: {data}\n\n";

    private static string RawJson(string eventType, object payload) =>
        Raw(eventType, JsonSerializer.Serialize(payload));

    private static string SessionCreated(string sessionId, string title, string directory) =>
        RawJson(
            "session.created",
            new
            {
                type = "session.created",
                properties = new
                {
                    info = new { id = sessionId, title, directory, time = new { created = 1, updated = 2 } }
                }
            });

    private static string MessageTextPart(string sessionId, string text) =>
        RawJson(
            "message.part.updated",
            new
            {
                type = "message.part.updated",
                properties = new
                {
                    part = new
                    {
                        id = "prt_text",
                        sessionID = sessionId,
                        messageID = "msg_1",
                        type = "text",
                        text
                    }
                }
            });

    private static string ReasoningPart(string sessionId, string text) =>
        RawJson(
            "message.part.updated",
            new
            {
                type = "message.part.updated",
                properties = new
                {
                    part = new
                    {
                        id = "prt_reasoning",
                        sessionID = sessionId,
                        messageID = "msg_1",
                        type = "reasoning",
                        text
                    }
                }
            });

    private static string ToolPart(
        string sessionId,
        string tool,
        string status,
        string callId) =>
        RawJson(
            "message.part.updated",
            new
            {
                type = "message.part.updated",
                properties = new
                {
                    part = new
                    {
                        id = $"prt_{callId}",
                        sessionID = sessionId,
                        messageID = "msg_1",
                        type = "tool",
                        tool,
                        callID = callId,
                        state = new { status }
                    }
                }
            });

    private static string PermissionRequested(string sessionId, string type, string title) =>
        RawJson(
            "permission.updated",
            new
            {
                type = "permission.updated",
                properties = new { id = "per_1", sessionID = sessionId, type, title }
            });

    private static string SessionIdle(string sessionId) =>
        RawJson(
            "session.idle",
            new { type = "session.idle", properties = new { sessionID = sessionId } });
}
