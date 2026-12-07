using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading.Channels;
using AgentAtrium.Core.OpenCode;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.OpenCode;

/// <summary>
/// Read-only server-sent events client for the OpenCode event endpoint.
/// Events are parsed into <see cref="OpenCodeEvent"/> records and published through
/// a channel so the reconnect loop never sits in an iterator that yields.
/// </summary>
public sealed class OpenCodeEventStreamClient(
    HttpClient http,
    IOptions<OpenCodeOptions> options,
    ILogger<OpenCodeEventStreamClient> logger) : IOpenCodeEventStream
{
    private const int EventChannelCapacity = 1024;

    public IAsyncEnumerable<OpenCodeStreamSignal> ReadSignalsAsync(
        CancellationToken cancellationToken = default)
        => ReadCoreAsync(cancellationToken);

    /// <summary>Event-only view for callers that do not render a connection state.</summary>
    public async IAsyncEnumerable<OpenCodeEvent> ReadAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var signal in ReadSignalsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (signal.Event is { } raw)
            {
                yield return raw;
            }
        }
    }

    private async IAsyncEnumerable<OpenCodeStreamSignal> ReadCoreAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var channel = Channel.CreateBounded<OpenCodeStreamSignal>(new BoundedChannelOptions(EventChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var producer = ProduceAsync(channel.Writer, linked.Token);
        var completedNaturally = false;

        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return item;
            }

            completedNaturally = true;
        }
        finally
        {
            linked.Cancel();
            var failure = await producer.ConfigureAwait(false);

            // A failure the caller never observed because it stopped early (break or dispose)
            // must not escape from DisposeAsync and mask the caller's own exception.
            if (completedNaturally && failure is not null && !cancellationToken.IsCancellationRequested)
            {
                ExceptionDispatchInfo.Throw(failure);
            }
        }
    }

    private async Task<Exception?> ProduceAsync(
        ChannelWriter<OpenCodeStreamSignal> writer,
        CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            await RunAsync(writer, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown requested by the caller.
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            writer.TryComplete();
        }

        return failure;
    }

    private async Task RunAsync(
        ChannelWriter<OpenCodeStreamSignal> writer,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var baseDelay = TimeSpan.FromMilliseconds(Math.Max(1, settings.ReconnectBaseDelayMs));
        var maxDelay = TimeSpan.FromMilliseconds(Math.Max(baseDelay.TotalMilliseconds, settings.ReconnectMaxDelayMs));
        var reconnectDelay = baseDelay;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var attempt = new StreamAttempt();
            try
            {
                await StreamOnceAsync(writer, attempt, cancellationToken).ConfigureAwait(false);
                logger.LogInformation("OpenCode event stream closed by the server; reconnecting");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OpenCodeEventStreamException)
            {
                throw;
            }
            catch (Exception exception) when (IsTransient(exception))
            {
                logger.LogWarning(exception, "OpenCode event stream connection failed; retrying");
            }

            // Tell the consumer that this connection is gone before spending the backoff delay,
            // so a drop is reported as offline (and triggers an API resync) immediately. An
            // attempt that never opened needs no transition; the state was already offline.
            if (attempt.Connected)
            {
                await writer
                    .WriteAsync(OpenCodeStreamSignal.Disconnected(), cancellationToken)
                    .ConfigureAwait(false);
            }

            // Only a connection that delivered events counts as healthy. A server that accepts
            // and immediately closes must not reset the ladder or it reconnects in a storm.
            if (attempt.EventsReceived > 0)
            {
                reconnectDelay = baseDelay;
            }

            var delay = WithJitter(reconnectDelay, maxDelay);
            logger.LogDebug(
                "OpenCode event stream reconnecting in {DelayMs:0} ms",
                delay.TotalMilliseconds);
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);

            if (attempt.EventsReceived == 0)
            {
                var next = TimeSpan.FromMilliseconds(reconnectDelay.TotalMilliseconds * 2);
                reconnectDelay = next < maxDelay ? next : maxDelay;
            }
        }
    }

    private async Task StreamOnceAsync(
        ChannelWriter<OpenCodeStreamSignal> writer,
        StreamAttempt attempt,
        CancellationToken cancellationToken)
    {
        var eventUri = ResolveEventUri();

        using var request = new HttpRequestMessage(HttpMethod.Get, eventUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            logger.LogError(
                "OpenCode event stream request to {EventUri} was rejected with HTTP {StatusCode}; not retrying",
                eventUri,
                (int)response.StatusCode);
            throw new OpenCodeEventStreamException(
                $"OpenCode event stream request to '{eventUri}' was rejected with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}). " +
                "Check the OpenCode base URL and server configuration.",
                response.StatusCode);
        }

        if ((int)response.StatusCode >= 500 ||
            response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
        {
            throw new HttpRequestException(
                $"OpenCode event stream request to '{eventUri}' failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).",
                inner: null,
                response.StatusCode);
        }

        if (!response.IsSuccessStatusCode)
        {
            logger.LogError(
                "OpenCode event stream request to {EventUri} returned unexpected HTTP {StatusCode}; not retrying",
                eventUri,
                (int)response.StatusCode);
            throw new OpenCodeEventStreamException(
                $"OpenCode event stream request to '{eventUri}' returned unexpected HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).",
                response.StatusCode);
        }

        // The subscription is open as soon as the server accepted the request. Report it before
        // the first event so a connected-but-idle stream is not shown as offline.
        await writer
            .WriteAsync(OpenCodeStreamSignal.Connected(), cancellationToken)
            .ConfigureAwait(false);
        attempt.Connected = true;

        await using var stream = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var reader = new StreamReader(
            stream,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 8192,
            leaveOpen: true);

        await ReadMessagesAsync(reader, writer, attempt, cancellationToken).ConfigureAwait(false);
    }

    private Uri ResolveEventUri()
    {
        var baseAddress = http.BaseAddress
            ?? throw new InvalidOperationException(
                "The OpenCode event stream requires an HttpClient with a BaseAddress.");

        var eventPath = string.IsNullOrWhiteSpace(options.Value.EventPath)
            ? OpenCodeOptions.DefaultEventPath
            : options.Value.EventPath;

        if (Uri.TryCreate(eventPath, UriKind.Absolute, out var absoluteUri) &&
            (absoluteUri.Scheme == Uri.UriSchemeHttp || absoluteUri.Scheme == Uri.UriSchemeHttps))
        {
            // Only http(s) targets are absolute; on Unix a rooted path such as "/event"
            // parses as a file:// URI and must still resolve against the base address.
            return absoluteUri;
        }

        // Keep a base path such as http://host/opencode/ when resolving /event.
        var normalizedBase = new Uri(baseAddress.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
        return new Uri(normalizedBase, eventPath.TrimStart('/'));
    }

    private static async Task ReadMessagesAsync(
        StreamReader reader,
        ChannelWriter<OpenCodeStreamSignal> writer,
        StreamAttempt attempt,
        CancellationToken cancellationToken)
    {
        var data = new StringBuilder();
        var hasData = false;
        string? eventType = null;

        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                // End of stream. An unterminated message is discarded per the SSE spec.
                return;
            }

            if (line.Length == 0)
            {
                // An event field without data is not a dispatched message.
                if (hasData)
                {
                    var message = new OpenCodeEvent(
                        string.IsNullOrEmpty(eventType) ? "message" : eventType,
                        data.ToString(),
                        DateTimeOffset.UtcNow);
                    await writer
                        .WriteAsync(OpenCodeStreamSignal.FromEvent(message), cancellationToken)
                        .ConfigureAwait(false);
                    attempt.EventsReceived++;
                }

                data.Clear();
                hasData = false;
                eventType = null;
                continue;
            }

            if (line[0] == ':')
            {
                // Comment or keep-alive; never dispatched as an event.
                continue;
            }

            var colon = line.IndexOf(':');
            string field;
            string value;
            if (colon < 0)
            {
                field = line;
                value = string.Empty;
            }
            else
            {
                field = line[..colon];
                value = line[(colon + 1)..];
                if (value.Length > 0 && value[0] == ' ')
                {
                    value = value[1..];
                }
            }

            switch (field)
            {
                case "event":
                    eventType = value.Length == 0 ? null : value;
                    break;
                case "data":
                    if (hasData)
                    {
                        data.Append('\n');
                    }

                    data.Append(value);
                    hasData = true;
                    break;
                case "id":
                case "retry":
                    // Parsed and ignored; the public event contract does not expose them.
                    break;
                default:
                    // Unknown fields are ignored per the SSE spec.
                    break;
            }
        }
    }

    private static bool IsTransient(Exception exception) =>
        exception is HttpRequestException or IOException or SocketException or OperationCanceledException;

    private static TimeSpan WithJitter(TimeSpan delay, TimeSpan maxDelay)
    {
        var jitter = delay.TotalMilliseconds * 0.25 * Random.Shared.NextDouble();
        var jittered = Math.Min(delay.TotalMilliseconds + jitter, maxDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(Math.Max(1, jittered));
    }

    private sealed class StreamAttempt
    {
        public int EventsReceived { get; set; }

        /// <summary>True once this attempt reported an open subscription to the consumer.</summary>
        public bool Connected { get; set; }
    }
}
