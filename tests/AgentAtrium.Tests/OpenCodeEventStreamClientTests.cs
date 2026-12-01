using System.Diagnostics;
using System.Net;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.OpenCode;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests;

public sealed class OpenCodeEventStreamClientTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ReadAsync_EmitsEventWithMessageTypeWhenEventFieldIsAbsent()
    {
        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            var acceptsSse = context.Request.Headers.Accept.ToString()
                .Contains("text/event-stream", StringComparison.Ordinal);
            if (!acceptsSse || context.Request.Path.Value != "/event")
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            await WriteAsync(context, "id: 1\ndata: {\"kind\":\"message\"}\n\n");
            await HoldUntilAbortedAsync(context);
        });

        using var http = CreateHttpClient(server);
        var client = CreateClient(http);

        var before = DateTimeOffset.UtcNow;
        var events = await ReadEventsAsync(client, count: 1);
        var receivedAt = DateTimeOffset.UtcNow;

        var evt = Assert.Single(events);
        Assert.Equal("message", evt.Type);
        Assert.Equal("{\"kind\":\"message\"}", evt.PayloadJson);
        Assert.InRange(evt.ReceivedAt, before, receivedAt);
    }

    [Fact]
    public async Task ReadAsync_JoinsMultiLineDataAndHandlesCrlf()
    {
        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            await WriteAsync(context, "event: part\r\ndata: first line\r\ndata: second line\r\n\r\n");
            await HoldUntilAbortedAsync(context);
        });

        using var http = CreateHttpClient(server);
        var client = CreateClient(http);

        var events = await ReadEventsAsync(client, count: 1);

        var evt = Assert.Single(events);
        Assert.Equal("part", evt.Type);
        Assert.Equal("first line\nsecond line", evt.PayloadJson);
    }

    [Fact]
    public async Task ReadAsync_IgnoresCommentsAndKeepAlives()
    {
        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            await WriteAsync(context, ": keep-alive\n\n: another comment without data\n\ndata: real payload\n\n");
            await HoldUntilAbortedAsync(context);
        });

        using var http = CreateHttpClient(server);
        var client = CreateClient(http);

        var events = await ReadEventsAsync(client, count: 1);

        var evt = Assert.Single(events);
        Assert.Equal("message", evt.Type);
        Assert.Equal("real payload", evt.PayloadJson);
    }

    [Fact]
    public async Task ReadAsync_PreservesUnknownEventType()
    {
        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            await WriteAsync(context, "event: session.updated\ndata: {\"sessionID\": \"ses_1\", \"status\": \"active\"}\n\n");
            await HoldUntilAbortedAsync(context);
        });

        using var http = CreateHttpClient(server);
        var client = CreateClient(http);

        var events = await ReadEventsAsync(client, count: 1);

        var evt = Assert.Single(events);
        Assert.Equal("session.updated", evt.Type);
        Assert.Equal("{\"sessionID\": \"ses_1\", \"status\": \"active\"}", evt.PayloadJson);
    }

    [Fact]
    public async Task ReadAsync_ReconnectsAfterServerClosesStream()
    {
        var requests = 0;
        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            var request = Interlocked.Increment(ref requests);
            if (request == 1)
            {
                await WriteAsync(context, "event: first\ndata: one\n\n");
                // Returning ends the response; the client must reconnect and keep reading.
                return;
            }

            await WriteAsync(context, "event: second\ndata: two\n\n");
            await HoldUntilAbortedAsync(context);
        });

        using var http = CreateHttpClient(server);
        var client = CreateClient(http);

        var events = await ReadEventsAsync(client, count: 2);

        Assert.Equal(2, events.Count);
        Assert.Equal("first", events[0].Type);
        Assert.Equal("one", events[0].PayloadJson);
        Assert.Equal("second", events[1].Type);
        Assert.Equal("two", events[1].PayloadJson);
        Assert.Equal(2, Volatile.Read(ref requests));
    }

    [Fact]
    public async Task ReadAsync_ReconnectsAfterServerError()
    {
        var requests = 0;
        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            var request = Interlocked.Increment(ref requests);
            if (request == 1)
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsync("temporarily unavailable");
                return;
            }

            await WriteAsync(context, "event: recovered\ndata: ok\n\n");
            await HoldUntilAbortedAsync(context);
        });

        using var http = CreateHttpClient(server);
        var client = CreateClient(http);

        var events = await ReadEventsAsync(client, count: 1);

        var evt = Assert.Single(events);
        Assert.Equal("recovered", evt.Type);
        Assert.Equal("ok", evt.PayloadJson);
        Assert.True(Volatile.Read(ref requests) >= 2);
    }

    [Fact]
    public async Task ReadAsync_StopsPromptlyWhenCancelled()
    {
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            await WriteAsync(context, ": connected\n\n");
            connected.TrySetResult();

            try
            {
                while (true)
                {
                    await context.Response.WriteAsync(": ping\n\n", context.RequestAborted);
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                    await Task.Delay(50, context.RequestAborted);
                }
            }
            catch (OperationCanceledException)
            {
                // The client closed the connection.
            }
        });

        using var http = CreateHttpClient(server);
        var client = CreateClient(http);

        using var cancellation = new CancellationTokenSource();
        var readTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var _ in client.ReadAsync(cancellation.Token))
                {
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
        });

        await connected.Task.WaitAsync(TestTimeout);
        var stopwatch = Stopwatch.StartNew();
        cancellation.Cancel();
        await readTask.WaitAsync(TimeSpan.FromSeconds(5));
        stopwatch.Stop();

        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(5),
            $"Cancellation took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task ReadAsync_ThrowsForNotFoundWithoutRetrying()
    {
        var requests = 0;
        await using var server = await FakeSseServer.StartAsync(context =>
        {
            Interlocked.Increment(ref requests);
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        });

        using var http = CreateHttpClient(server);
        var client = CreateClient(http);
        using var cancellation = new CancellationTokenSource(TestTimeout);

        var exception = await Assert.ThrowsAsync<OpenCodeEventStreamException>(async () =>
        {
            await foreach (var _ in client.ReadAsync(cancellation.Token))
            {
            }
        });

        Assert.Equal(HttpStatusCode.NotFound, exception.StatusCode);
        Assert.Contains("404", exception.Message);
        Assert.Equal(1, Volatile.Read(ref requests));
    }

    [Fact]
    public void OpenCodeOptions_HaveStreamingDefaults()
    {
        var options = new OpenCodeOptions();

        Assert.Equal("/event", options.EventPath);
        Assert.Equal(500, options.ReconnectBaseDelayMs);
        Assert.Equal(15000, options.ReconnectMaxDelayMs);
    }

    private static HttpClient CreateHttpClient(FakeSseServer server) => new()
    {
        BaseAddress = server.BaseAddress,
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static OpenCodeEventStreamClient CreateClient(HttpClient http)
    {
        var options = Options.Create(new OpenCodeOptions
        {
            ReconnectBaseDelayMs = 25,
            ReconnectMaxDelayMs = 200,
        });

        return new OpenCodeEventStreamClient(http, options, NullLogger<OpenCodeEventStreamClient>.Instance);
    }

    private static async Task<List<OpenCodeEvent>> ReadEventsAsync(IOpenCodeEventStream stream, int count)
    {
        using var cancellation = new CancellationTokenSource(TestTimeout);
        var events = new List<OpenCodeEvent>(count);

        await foreach (var evt in stream.ReadAsync(cancellation.Token))
        {
            events.Add(evt);
            if (events.Count == count)
            {
                break;
            }
        }

        return events;
    }

    private static async Task WriteAsync(HttpContext context, string payload)
    {
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        await context.Response.WriteAsync(payload, context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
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
}
