using System.Diagnostics;
using System.Net;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure;
using AgentAtrium.Infrastructure.OpenCode;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests;

public sealed class OpenCodeEventStreamClientTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(60);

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
    public async Task ReadAsync_DoesNotEmitEventFieldWithoutData()
    {
        var pingWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendData = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            await WriteAsync(context, "event: ping\n\n");
            pingWritten.TrySetResult();
            await sendData.Task.WaitAsync(context.RequestAborted);
            await WriteAsync(context, "data: after ping\n\n");
            await HoldUntilAbortedAsync(context);
        });

        using var http = CreateHttpClient(server);
        var client = CreateClient(http);
        using var cancellation = new CancellationTokenSource(TestTimeout);
        await using var enumerator = client.ReadAsync(cancellation.Token).GetAsyncEnumerator();

        var next = enumerator.MoveNextAsync().AsTask();
        await pingWritten.Task.WaitAsync(TestTimeout);

        // The event-only block must not dispatch; no MoveNext may complete in this window.
        var winner = await Task.WhenAny(next, Task.Delay(250, cancellation.Token));
        Assert.NotSame(next, winner);
        Assert.False(next.IsCompleted);

        sendData.TrySetResult();

        Assert.True(await next.WaitAsync(TestTimeout));
        Assert.Equal("message", enumerator.Current.Type);
        Assert.Equal("after ping", enumerator.Current.PayloadJson);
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
    public async Task ReadSignalsAsync_ReportsConnectedAndDisconnectedAroundEachSubscription()
    {
        var requests = 0;
        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            var request = Interlocked.Increment(ref requests);
            if (request == 1)
            {
                await WriteAsync(context, "event: first\ndata: one\n\n");
                // Returning ends the response; the adapter must report the drop and reconnect.
                return;
            }

            await WriteAsync(context, "event: second\ndata: two\n\n");
            await HoldUntilAbortedAsync(context);
        });

        using var http = CreateHttpClient(server);
        var client = CreateClient(http);
        using var cancellation = new CancellationTokenSource(TestTimeout);
        var signals = new List<OpenCodeStreamSignal>();

        await foreach (var signal in client.ReadSignalsAsync(cancellation.Token))
        {
            signals.Add(signal);
            if (signals.Count(item => item.Kind == OpenCodeStreamSignalKind.Event) == 2)
            {
                break;
            }
        }

        Assert.Equal(
            [
                OpenCodeStreamSignalKind.Connected,
                OpenCodeStreamSignalKind.Event,
                OpenCodeStreamSignalKind.Disconnected,
                OpenCodeStreamSignalKind.Connected,
                OpenCodeStreamSignalKind.Event
            ],
            signals.Select(signal => signal.Kind));
        Assert.Equal("one", signals[1].Event!.PayloadJson);
        Assert.Equal("two", signals[4].Event!.PayloadJson);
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
    public async Task ReadAsync_DoesNotThrowWhenDisposedAfterVoluntaryStop()
    {
        var secondRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            var request = Interlocked.Increment(ref requests);
            if (request == 1)
            {
                await WriteAsync(context, "event: one\ndata: payload\n\n");
                return;
            }

            secondRequest.TrySetResult();
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        });

        using var http = CreateHttpClient(server);
        var client = CreateClient(http);
        using var cancellation = new CancellationTokenSource(TestTimeout);
        await using var enumerator = client.ReadAsync(cancellation.Token).GetAsyncEnumerator();

        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout));
        Assert.Equal("one", enumerator.Current.Type);

        // The producer is now failing with 404 on the reconnect while nobody is reading.
        await secondRequest.Task.WaitAsync(TestTimeout);

        await enumerator.DisposeAsync();
    }

    [Fact]
    public async Task ReadAsync_DoesNotBusyLoopWhenServerClosesImmediately()
    {
        var requests = 0;
        var firstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await FakeSseServer.StartAsync(context =>
        {
            Interlocked.Increment(ref requests);
            firstRequest.TrySetResult();
            context.Response.ContentType = "text/event-stream";
            return Task.CompletedTask;
        });

        using var http = CreateHttpClient(server);
        var client = CreateClient(http, baseDelayMs: 100, maxDelayMs: 1000);
        using var cancellation = new CancellationTokenSource(TestTimeout);
        var readTask = RunReaderAsync(client, cancellation.Token);

        await firstRequest.Task.WaitAsync(TestTimeout);
        var start = Volatile.Read(ref requests);
        await Task.Delay(500);
        var duringWindow = Volatile.Read(ref requests) - start;

        cancellation.Cancel();
        await readTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.InRange(duringWindow, 1, 12);
    }

    [Fact]
    public async Task ReadAsync_GrowsBackoffWhileEndpointFlaps()
    {
        var requests = 0;
        var timestamps = new long[5];
        var fourthRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await FakeSseServer.StartAsync(context =>
        {
            var request = Interlocked.Increment(ref requests);
            if (request < timestamps.Length)
            {
                Volatile.Write(ref timestamps[request], Stopwatch.GetTimestamp());
            }

            if (request >= 4)
            {
                fourthRequest.TrySetResult();
            }

            context.Response.ContentType = "text/event-stream";
            return Task.CompletedTask;
        });

        using var http = CreateHttpClient(server);
        var client = CreateClient(http, baseDelayMs: 200, maxDelayMs: 3000);
        using var cancellation = new CancellationTokenSource(TestTimeout);
        var readTask = RunReaderAsync(client, cancellation.Token);

        await fourthRequest.Task.WaitAsync(TestTimeout);

        // Each empty 200 doubles the ladder: 200, 400, 800 ms (plus <=25% jitter).
        var thirdToFourth = Stopwatch.GetElapsedTime(
            Volatile.Read(ref timestamps[3]),
            Volatile.Read(ref timestamps[4]));

        cancellation.Cancel();
        await readTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(
            thirdToFourth > TimeSpan.FromMilliseconds(600),
            $"Expected a grown backoff, but request 4 arrived after {thirdToFourth}.");
    }

    [Fact]
    public async Task ReadAsync_ResetsBackoffAfterProductiveConnection()
    {
        var requests = 0;
        var timestamps = new long[5];
        var fourthRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            var request = Interlocked.Increment(ref requests);
            if (request < timestamps.Length)
            {
                Volatile.Write(ref timestamps[request], Stopwatch.GetTimestamp());
            }

            if (request <= 2)
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return;
            }

            if (request == 3)
            {
                await WriteAsync(context, "data: recovered\n\n");
                return;
            }

            fourthRequest.TrySetResult();
            await HoldUntilAbortedAsync(context);
        });

        using var http = CreateHttpClient(server);
        var client = CreateClient(http, baseDelayMs: 400, maxDelayMs: 3000);
        using var cancellation = new CancellationTokenSource(TestTimeout);
        var readTask = RunReaderAsync(client, cancellation.Token);

        await fourthRequest.Task.WaitAsync(TestTimeout);

        var thirdToFourth = Stopwatch.GetElapsedTime(
            Volatile.Read(ref timestamps[3]),
            Volatile.Read(ref timestamps[4]));

        cancellation.Cancel();
        await readTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(
            thirdToFourth < TimeSpan.FromMilliseconds(1200),
            $"Expected the backoff to reset after a productive connection, but request 4 arrived after {thirdToFourth}.");
    }

    [Fact]
    public async Task ReadAsync_StopsPromptlyWhenCancelledWithoutReconnecting()
    {
        var requests = 0;
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            Interlocked.Increment(ref requests);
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
        var readTask = RunReaderAsync(client, cancellation.Token);

        await connected.Task.WaitAsync(TestTimeout);
        var requestsAtCancel = Volatile.Read(ref requests);

        var stopwatch = Stopwatch.StartNew();
        cancellation.Cancel();
        await readTask.WaitAsync(TimeSpan.FromSeconds(30));
        stopwatch.Stop();

        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(1),
            $"Cancellation took {stopwatch.Elapsed}.");

        await Task.Delay(300);
        Assert.Equal(requestsAtCancel, Volatile.Read(ref requests));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task ReadAsync_ThrowsForNonRetryableStatusWithoutRetrying(HttpStatusCode statusCode)
    {
        var requests = 0;
        await using var server = await FakeSseServer.StartAsync(context =>
        {
            Interlocked.Increment(ref requests);
            context.Response.StatusCode = (int)statusCode;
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

        Assert.Equal(statusCode, exception.StatusCode!.Value);
        Assert.Contains(((int)statusCode).ToString(), exception.Message);
        Assert.Equal(1, Volatile.Read(ref requests));
    }

    [Fact]
    public async Task ReadAsync_UsesBaseUrlPathPrefix()
    {
        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            if (context.Request.Path.Value != "/opencode/event")
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await WriteAsync(context, "data: prefixed\n\n");
            await HoldUntilAbortedAsync(context);
        });

        using var http = new HttpClient
        {
            BaseAddress = new Uri(server.BaseAddress, "opencode"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        var client = CreateClient(http);

        var events = await ReadEventsAsync(client, count: 1);

        var evt = Assert.Single(events);
        Assert.Equal("prefixed", evt.PayloadJson);
    }

    [Fact]
    public async Task ReadAsync_ResolvesDefaultEventPathAgainstBaseAddress()
    {
        string? requestedPath = null;
        await using var server = await FakeSseServer.StartAsync(async context =>
        {
            requestedPath = context.Request.Path.Value;
            if (requestedPath != "/opencode/event")
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await WriteAsync(context, "data: resolved\n\n");
            await HoldUntilAbortedAsync(context);
        });

        using var http = new HttpClient
        {
            BaseAddress = new Uri(server.BaseAddress, "opencode/"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        var client = CreateClient(http, eventPath: OpenCodeOptions.DefaultEventPath);

        var events = await ReadEventsAsync(client, count: 1);

        Assert.Equal("/opencode/event", requestedPath);
        Assert.Equal("resolved", Assert.Single(events).PayloadJson);
    }

    [Fact]
    public void OpenCodeOptions_HaveStreamingDefaults()
    {
        var options = new OpenCodeOptions();

        Assert.Equal(OpenCodeOptions.DefaultEventPath, options.EventPath);
        Assert.Equal("/event", options.EventPath);
        Assert.Equal(500, options.ReconnectBaseDelayMs);
        Assert.Equal(15000, options.ReconnectMaxDelayMs);
    }

    [Fact]
    public void AddAtriumInfrastructure_RegistersEventStreamWithInfiniteTimeout()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAtriumInfrastructure(new ConfigurationBuilder().Build());

        using var provider = services.BuildServiceProvider();

        var factory = provider.GetRequiredService<IHttpClientFactory>();
        var http = factory.CreateClient(DependencyInjection.EventStreamHttpClientName);

        Assert.Equal(Timeout.InfiniteTimeSpan, http.Timeout);
        Assert.Equal(new Uri("http://127.0.0.1:4096/"), http.BaseAddress);
        Assert.IsType<OpenCodeEventStreamClient>(provider.GetRequiredService<IOpenCodeEventStream>());
    }

    private static HttpClient CreateHttpClient(FakeSseServer server) => new()
    {
        BaseAddress = server.BaseAddress,
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static OpenCodeEventStreamClient CreateClient(
        HttpClient http,
        int baseDelayMs = 25,
        int maxDelayMs = 200,
        string? eventPath = null)
    {
        var options = Options.Create(new OpenCodeOptions
        {
            EventPath = eventPath ?? OpenCodeOptions.DefaultEventPath,
            ReconnectBaseDelayMs = baseDelayMs,
            ReconnectMaxDelayMs = maxDelayMs,
        });

        return new OpenCodeEventStreamClient(http, options, NullLogger<OpenCodeEventStreamClient>.Instance);
    }

    private static Task RunReaderAsync(IOpenCodeEventStream stream, CancellationToken cancellationToken)
    {
        return Task.Run(async () =>
        {
            try
            {
                await foreach (var _ in stream.ReadAsync(cancellationToken))
                {
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        });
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
        if (!context.Response.HasStarted)
        {
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
        }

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
