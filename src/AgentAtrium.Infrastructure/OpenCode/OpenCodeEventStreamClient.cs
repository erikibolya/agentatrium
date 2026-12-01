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
    private const string DefaultEventPath = "/event";

    public IAsyncEnumerable<OpenCodeEvent> ReadAsync(CancellationToken cancellationToken = default)
        => ReadCoreAsync(cancellationToken);

    private async IAsyncEnumerable<OpenCodeEvent> ReadCoreAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var channel = Channel.CreateBounded<OpenCodeEvent>(new BoundedChannelOptions(EventChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var producer = ProduceAsync(channel.Writer, linked.Token);

        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return item;
            }
        }
        finally
        {
            linked.Cancel();
            var failure = await producer.ConfigureAwait(false);
            if (failure is not null && !cancellationToken.IsCancellationRequested)
            {
                ExceptionDispatchInfo.Throw(failure);
            }
        }
    }

    private async Task<Exception?> ProduceAsync(ChannelWriter<OpenCodeEvent> writer, CancellationToken cancellationToken)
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

    private async Task RunAsync(ChannelWriter<OpenCodeEvent> writer, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var baseDelay = TimeSpan.FromMilliseconds(Math.Max(1, settings.ReconnectBaseDelayMs));
        var maxDelay = TimeSpan.FromMilliseconds(Math.Max(baseDelay.TotalMilliseconds, settings.ReconnectMaxDelayMs));
        var reconnectDelay = baseDelay;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var connected = false;
            try
            {
                await StreamOnceAsync(writer, () => connected = true, cancellationToken).ConfigureAwait(false);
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
            finally
            {
                if (connected)
                {
                    // A successful connection (and a clean close) always restarts the backoff ladder.
                    reconnectDelay = baseDelay;
                }
            }

            var delay = WithJitter(reconnectDelay, maxDelay);
            logger.LogDebug(
                "OpenCode event stream reconnecting in {DelayMs:0} ms",
                delay.TotalMilliseconds);
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);

            if (!connected)
            {
                var next = TimeSpan.FromMilliseconds(reconnectDelay.TotalMilliseconds * 2);
                reconnectDelay = next < maxDelay ? next : maxDelay;
            }
        }
    }

    private async Task StreamOnceAsync(
        ChannelWriter<OpenCodeEvent> writer,
        Action onConnected,
        CancellationToken cancellationToken)
    {
        var eventPath = string.IsNullOrWhiteSpace(options.Value.EventPath)
            ? DefaultEventPath
            : options.Value.EventPath;

        using var request = new HttpRequestMessage(HttpMethod.Get, eventPath);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            logger.LogError(
                "OpenCode event stream request to {EventPath} was rejected with HTTP {StatusCode}; not retrying",
                eventPath,
                (int)response.StatusCode);
            throw new OpenCodeEventStreamException(
                $"OpenCode event stream request to '{eventPath}' was rejected with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}). " +
                "Check the OpenCode base URL and server configuration.",
                response.StatusCode);
        }

        if ((int)response.StatusCode >= 500 ||
            response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
        {
            throw new HttpRequestException(
                $"OpenCode event stream request to '{eventPath}' failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).",
                inner: null,
                response.StatusCode);
        }

        if (!response.IsSuccessStatusCode)
        {
            logger.LogError(
                "OpenCode event stream request to {EventPath} returned unexpected HTTP {StatusCode}; not retrying",
                eventPath,
                (int)response.StatusCode);
            throw new OpenCodeEventStreamException(
                $"OpenCode event stream request to '{eventPath}' returned unexpected HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).",
                response.StatusCode);
        }

        onConnected();

        await using var stream = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var reader = new StreamReader(
            stream,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 8192,
            leaveOpen: true);

        await ReadMessagesAsync(reader, writer, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ReadMessagesAsync(
        StreamReader reader,
        ChannelWriter<OpenCodeEvent> writer,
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
                if (hasData || eventType is not null)
                {
                    var message = new OpenCodeEvent(
                        string.IsNullOrEmpty(eventType) ? "message" : eventType,
                        data.ToString(),
                        DateTimeOffset.UtcNow);
                    await writer.WriteAsync(message, cancellationToken).ConfigureAwait(false);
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
        var multiplier = 0.5 + Random.Shared.NextDouble();
        var jittered = Math.Max(1, delay.TotalMilliseconds * multiplier);
        return TimeSpan.FromMilliseconds(Math.Min(jittered, maxDelay.TotalMilliseconds));
    }
}
