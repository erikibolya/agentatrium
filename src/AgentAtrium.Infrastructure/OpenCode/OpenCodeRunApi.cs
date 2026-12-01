using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Infrastructure.OpenCode;

/// <summary>
/// HTTP adapter for the OpenCode run surface: session creation, agent selection, prompting,
/// waiting and result collection. Event observation is handled by <see cref="OpenCodeEventStreamClient"/>.
/// </summary>
/// <remarks>
/// The dedicated HttpClient uses an infinite request timeout; every call is bounded by the
/// caller's <see cref="CancellationToken"/> and <see cref="WaitAsync"/> uses its deadline.
/// Unknown response fields are ignored. A missing or malformed body is a protocol error, and
/// 5xx or transport failures are unavailable. The wait endpoint is experimental, so a 404
/// falls back to polling the session status every two seconds.
/// </remarks>
public sealed class OpenCodeRunApi(HttpClient http, ILogger<OpenCodeRunApi> logger) : IOpenCodeRunApi
{
    private const int MaxDiagnosticBodyLength = 4096;
    private const int MaxLoggedBodyLength = 4096;

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan InterruptTimeout = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    public async Task<OpenCodeCreatedSession> CreateSessionAsync(
        string directory,
        string title,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        // The run contract sends the directory and title directly. Responses from newer
        // servers wrap the session in { data: { location: { directory } } }; ReadDirectory
        // accepts both shapes.
        var payload = new Dictionary<string, object?>
        {
            ["directory"] = directory,
            ["title"] = title
        };
        using var request = CreateJsonRequest(HttpMethod.Post, "/api/session", payload);
        using var response = await SendAsync(request, "create session", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "create session", cancellationToken).ConfigureAwait(false);

        using var document = await ReadRequiredDocumentAsync(response, "create session", cancellationToken)
            .ConfigureAwait(false);
        var root = UnwrapData(document.RootElement);

        var id = ReadString(root, "id", "sessionID");
        var sessionDirectory = ReadDirectory(root);
        var sessionTitle = ReadString(root, "title") ?? title;

        if (string.IsNullOrWhiteSpace(id))
        {
            throw Protocol(
                "create session",
                "returned no session id",
                response.StatusCode,
                document.RootElement.GetRawText());
        }

        if (string.IsNullOrWhiteSpace(sessionDirectory))
        {
            throw Protocol(
                "create session",
                "returned no session directory",
                response.StatusCode,
                document.RootElement.GetRawText());
        }

        return new OpenCodeCreatedSession(id, sessionDirectory, sessionTitle);
    }

    public async Task SetAgentAsync(
        string sessionId,
        string agent,
        string? model,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agent);

        var payload = new Dictionary<string, object?>
        {
            ["agent"] = agent
        };

        if (!string.IsNullOrWhiteSpace(model))
        {
            payload["model"] = model;
        }

        using var request = CreateJsonRequest(
            HttpMethod.Post,
            $"/api/session/{Escape(sessionId)}/agent",
            payload);
        using var response = await SendAsync(request, "set agent", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "set agent", cancellationToken).ConfigureAwait(false);
    }

    public async Task PromptAsync(
        string sessionId,
        string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        using var request = CreateJsonRequest(
            HttpMethod.Post,
            $"/api/session/{Escape(sessionId)}/prompt",
            new Dictionary<string, object?> { ["text"] = text });
        using var response = await SendAsync(request, "prompt", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "prompt", cancellationToken).ConfigureAwait(false);
    }

    public async Task<OpenCodeWaitResult> WaitAsync(
        string sessionId,
        DateTimeOffset deadline,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var remaining = deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            await InterruptAfterTimeoutAsync(sessionId).ConfigureAwait(false);
            throw Timeout(sessionId, deadline);
        }

        using var deadlineSource = new CancellationTokenSource(remaining);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadlineSource.Token);

        try
        {
            return await WaitCoreAsync(sessionId, deadline, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
                                                  deadlineSource.IsCancellationRequested)
        {
            await InterruptAfterTimeoutAsync(sessionId).ConfigureAwait(false);
            throw Timeout(sessionId, deadline);
        }
    }

    public async Task<OpenCodeMessages> GetMessagesAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/session/{Escape(sessionId)}/message");
        using var response = await SendAsync(request, "get messages", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "get messages", cancellationToken).ConfigureAwait(false);

        using var document = await ReadRequiredDocumentAsync(response, "get messages", cancellationToken)
            .ConfigureAwait(false);
        return ParseMessages(document.RootElement);
    }

    public async Task<OpenCodeStats> GetStatsAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/experimental/session/stats");
        using var response = await SendAsync(request, "get stats", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "get stats", cancellationToken).ConfigureAwait(false);

        using var document = await ReadRequiredDocumentAsync(response, "get stats", cancellationToken)
            .ConfigureAwait(false);
        return ParseStats(document.RootElement, sessionId);
    }

    public async Task<OpenCodeDiff> GetDiffAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/session/{Escape(sessionId)}/diff");
        using var response = await SendAsync(request, "get diff", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "get diff", cancellationToken).ConfigureAwait(false);

        using var document = await ReadRequiredDocumentAsync(response, "get diff", cancellationToken)
            .ConfigureAwait(false);
        return ParseDiff(document.RootElement);
    }

    public async Task InterruptAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/session/{Escape(sessionId)}/interrupt");
        using var response = await SendAsync(request, "interrupt", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "interrupt", cancellationToken).ConfigureAwait(false);
    }

    private async Task<OpenCodeWaitResult> WaitCoreAsync(
        string sessionId,
        DateTimeOffset deadline,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/experimental/session/{Escape(sessionId)}/wait");
        using var response = await SendAsync(request, "wait", cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            logger.LogDebug(
                "OpenCode wait endpoint is unavailable for session {SessionId}; polling session status",
                sessionId);
            return await PollUntilIdleAsync(sessionId, deadline, cancellationToken).ConfigureAwait(false);
        }

        await EnsureSuccessAsync(response, "wait", cancellationToken).ConfigureAwait(false);

        // The documented wait endpoint returns 204 when the session is already idle.
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return new OpenCodeWaitResult("idle", true);
        }

        using var document = await ReadRequiredDocumentAsync(response, "wait", cancellationToken)
            .ConfigureAwait(false);
        return ParseWaitResult(document.RootElement);
    }

    private async Task<OpenCodeWaitResult> PollUntilIdleAsync(
        string sessionId,
        DateTimeOffset deadline,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"/api/session/{Escape(sessionId)}");
            using var response = await SendAsync(request, "session status", cancellationToken)
                .ConfigureAwait(false);
            await EnsureSuccessAsync(response, "session status", cancellationToken).ConfigureAwait(false);

            using var document = await ReadRequiredDocumentAsync(response, "session status", cancellationToken)
                .ConfigureAwait(false);
            var result = ParseSessionStatus(document.RootElement);

            if (IsTerminalStatus(result.Status))
            {
                return result;
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                await InterruptAfterTimeoutAsync(sessionId).ConfigureAwait(false);
                throw Timeout(sessionId, deadline);
            }

            var delay = remaining < PollInterval ? remaining : PollInterval;
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task InterruptAfterTimeoutAsync(string sessionId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(InterruptTimeout);
            await InterruptAsync(sessionId, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OpenCodeException or OperationCanceledException)
        {
            // The timeout is the failure the caller must see; a failed cleanup is only logged.
            logger.LogWarning(
                ex,
                "OpenCode session {SessionId} could not be interrupted after its wait deadline",
                sessionId);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        string operation,
        CancellationToken cancellationToken)
    {
        try
        {
            return await http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new OpenCodeUnavailableException(
                $"OpenCode {operation} did not answer before the request was cancelled.",
                innerException: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new OpenCodeUnavailableException(
                $"OpenCode is unavailable during {operation}: {ex.Message}",
                ex.StatusCode,
                ex);
        }
        catch (IOException ex)
        {
            throw new OpenCodeUnavailableException(
                $"OpenCode connection failed during {operation}: {ex.Message}",
                innerException: ex);
        }
    }

    private async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        string operation,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        var message =
            $"OpenCode {operation} failed with HTTP {status} ({response.ReasonPhrase})." +
            BodySuffix(body);

        if (status >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
        {
            logger.LogWarning(
                "OpenCode {Operation} failed with HTTP {StatusCode}; raw body: {Body}",
                operation,
                status,
                Truncate(body, MaxLoggedBodyLength));
            throw new OpenCodeUnavailableException(message, response.StatusCode);
        }

        logger.LogWarning(
            "OpenCode {Operation} returned unexpected HTTP {StatusCode}; raw body: {Body}",
            operation,
            status,
            Truncate(body, MaxLoggedBodyLength));
        throw new OpenCodeProtocolException(message, response.StatusCode, body);
    }

    private async Task<JsonDocument> ReadRequiredDocumentAsync(
        HttpResponseMessage response,
        string operation,
        CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            throw Protocol(operation, "returned an empty response", response.StatusCode);
        }

        try
        {
            return JsonDocument.Parse(body, DocumentOptions);
        }
        catch (JsonException ex)
        {
            logger.LogError(
                ex,
                "OpenCode {Operation} returned malformed JSON: {Body}",
                operation,
                Truncate(body, MaxLoggedBodyLength));
            throw new OpenCodeProtocolException(
                $"OpenCode {operation} returned malformed JSON.",
                response.StatusCode,
                body,
                ex);
        }
    }

    private static async Task<string> ReadBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            return string.Empty;
        }
    }

    private static HttpRequestMessage CreateJsonRequest(HttpMethod method, string path, object payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        return new HttpRequestMessage(method, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);

    private static JsonElement UnwrapData(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("data", out var data) &&
            data.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
        {
            return data;
        }

        return root;
    }

    private static OpenCodeWaitResult ParseWaitResult(JsonElement root)
    {
        var element = UnwrapData(root);
        var status = ReadString(element, "status", "outcome", "type", "state") ?? ReadNestedStatus(element);
        var completed = ReadBool(element, "completed");

        if (status is null && completed is null)
        {
            throw new OpenCodeProtocolException(
                "OpenCode wait response contained neither a status nor a completed flag.");
        }

        status ??= completed!.Value ? "completed" : "unknown";
        return new OpenCodeWaitResult(status, completed ?? IsCompletedStatus(status));
    }

    private static OpenCodeWaitResult ParseSessionStatus(JsonElement root)
    {
        var element = UnwrapData(root);
        var status = ReadString(element, "status", "outcome", "type", "state") ?? ReadNestedStatus(element);
        var completed = ReadBool(element, "completed");

        if (status is null)
        {
            // A real session object carries no status while it is running. Only accept that
            // shape when the body still identifies a session; anything else is malformed.
            if (ReadString(element, "id", "sessionID") is null)
            {
                throw new OpenCodeProtocolException(
                    "OpenCode session status response contained no status.");
            }

            status = "running";
        }

        return new OpenCodeWaitResult(status, completed ?? IsCompletedStatus(status));
    }

    private static OpenCodeMessages ParseMessages(JsonElement root)
    {
        var element = UnwrapData(root);

        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("messages", out var messages) &&
                messages.ValueKind == JsonValueKind.Array)
            {
                element = messages;
            }
            else if (element.TryGetProperty("items", out var items) &&
                     items.ValueKind == JsonValueKind.Array)
            {
                element = items;
            }
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new OpenCodeProtocolException(
                "OpenCode messages response was not a JSON array.");
        }

        var result = new List<OpenCodeMessage>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var info = item.TryGetProperty("info", out var infoElement) &&
                       infoElement.ValueKind == JsonValueKind.Object
                ? infoElement
                : item;

            var id = ReadString(info, "id") ?? ReadString(item, "id") ?? $"message-{result.Count}";
            var role = ReadString(info, "role", "type") ??
                       ReadString(item, "role", "type") ??
                       "unknown";
            var text = ReadMessageText(item, info);
            var createdAt = ReadTimestamp(info) ?? ReadTimestamp(item);

            result.Add(new OpenCodeMessage(id, role, text, createdAt));
        }

        var summary = result
            .LastOrDefault(message =>
                string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(message.Text))
            ?.Text;

        summary ??= result.LastOrDefault(message => !string.IsNullOrWhiteSpace(message.Text))?.Text;
        return new OpenCodeMessages(result, summary);
    }

    private static OpenCodeStats ParseStats(JsonElement root, string sessionId)
    {
        var element = UnwrapData(root);
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new OpenCodeProtocolException("OpenCode stats response was not a JSON object.");
        }

        var total = ReadUsage(element);
        int? sessionCount = null;

        if (ReadInt(element, "sessionCount") is { } reportedCount)
        {
            sessionCount = reportedCount;
        }

        OpenCodeSessionUsage? session = null;
        if (element.TryGetProperty("sessions", out var sessions))
        {
            if (sessions.ValueKind == JsonValueKind.Number &&
                sessions.TryGetInt32(out var numericCount))
            {
                sessionCount ??= numericCount;
            }
            else if (sessions.ValueKind == JsonValueKind.Array)
            {
                sessionCount ??= sessions.GetArrayLength();

                foreach (var entry in sessions.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var id = ReadString(entry, "id", "sessionID");
                    if (!string.Equals(id, sessionId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    session = new OpenCodeSessionUsage(
                        id!,
                        ReadUsage(entry),
                        ReadString(entry, "status", "outcome"));
                    break;
                }
            }
        }

        return new OpenCodeStats(total, sessionCount, session);
    }

    private static OpenCodeDiff ParseDiff(JsonElement root)
    {
        var element = UnwrapData(root);

        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty("files", out var files) &&
            files.ValueKind == JsonValueKind.Array)
        {
            element = files;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new OpenCodeProtocolException("OpenCode diff response was not a JSON array.");
        }

        var result = new List<OpenCodeDiffFile>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var file = ReadString(item, "file", "path");
            if (string.IsNullOrWhiteSpace(file))
            {
                throw new OpenCodeProtocolException(
                    "OpenCode diff entry did not contain a file path.");
            }

            result.Add(new OpenCodeDiffFile(
                file,
                ReadString(item, "patch", "diff") ?? string.Empty,
                ReadInt(item, "additions") ?? 0,
                ReadInt(item, "deletions") ?? 0,
                ReadString(item, "status")));
        }

        return new OpenCodeDiff(result);
    }

    private static OpenCodeUsage ReadUsage(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return new OpenCodeUsage(null, null);
        }

        var cost = ReadDecimal(element, "cost", "totalCost");
        var tokens = ReadTokens(element);
        return new OpenCodeUsage(
            cost,
            tokens.Total,
            tokens.Input,
            tokens.Output,
            tokens.Reasoning,
            tokens.Cached);
    }

    private static (long? Total, long? Input, long? Output, long? Reasoning, long? Cached) ReadTokens(
        JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty("tokens", out var tokens))
        {
            if (tokens.ValueKind == JsonValueKind.Number && tokens.TryGetInt64(out var scalar))
            {
                return (scalar, null, null, null, null);
            }

            if (tokens.ValueKind == JsonValueKind.Object)
            {
                var input = ReadLong(tokens, "input");
                var output = ReadLong(tokens, "output");
                var reasoning = ReadLong(tokens, "reasoning");
                var cached = ReadCachedTokens(tokens);

                long? total = input is null && output is null ? null : (input ?? 0) + (output ?? 0);
                return (total, input, output, reasoning, cached);
            }
        }

        return (ReadLong(element, "totalTokens", "tokensTotal"), null, null, null, null);
    }

    private static long? ReadCachedTokens(JsonElement tokens)
    {
        if (!tokens.TryGetProperty("cache", out var cache) ||
            cache.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var read = ReadLong(cache, "read");
        var write = ReadLong(cache, "write");
        if (read is null && write is null)
        {
            return null;
        }

        return (read ?? 0) + (write ?? 0);
    }

    private static string ReadMessageText(JsonElement item, JsonElement info)
    {
        var texts = new List<string>();
        CollectPartText(item, texts);
        CollectPartText(info, texts);

        if (ReadString(item, "text") is { Length: > 0 } direct)
        {
            texts.Add(direct);
        }

        return string.Join("\n", texts);
    }

    private static void CollectPartText(JsonElement element, List<string> texts)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (!element.TryGetProperty("parts", out var parts) ||
            parts.ValueKind != JsonValueKind.Array)
        {
            element.TryGetProperty("content", out parts);
        }

        if (parts.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var type = ReadString(part, "type");
            if (type is not null && !type.Equals("text", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var text = ReadString(part, "text");
            if (!string.IsNullOrEmpty(text))
            {
                texts.Add(text);
            }
        }
    }

    private static DateTimeOffset? ReadTimestamp(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("time", out var time) ||
            time.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (ReadLong(time, "created") is not { } millis || millis <= 0)
        {
            return null;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(millis);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static string? ReadDirectory(JsonElement element)
    {
        var direct = ReadString(element, "directory", "path");
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty("location", out var location))
        {
            if (location.ValueKind == JsonValueKind.String)
            {
                return location.GetString();
            }

            if (location.ValueKind == JsonValueKind.Object)
            {
                return ReadString(location, "directory");
            }
        }

        return null;
    }

    private static string? ReadNestedStatus(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in new[] { "state", "status" })
        {
            if (!element.TryGetProperty(name, out var nested))
            {
                continue;
            }

            if (nested.ValueKind == JsonValueKind.String)
            {
                return nested.GetString();
            }

            if (nested.ValueKind == JsonValueKind.Object)
            {
                return ReadString(nested, "type", "status");
            }
        }

        return null;
    }

    private static string? ReadString(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }

        return null;
    }

    private static bool? ReadBool(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                continue;
            }

            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return value.GetBoolean();
            }

            if (value.ValueKind == JsonValueKind.String &&
                bool.TryParse(value.GetString(), out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static int? ReadInt(JsonElement element, params string[] names)
    {
        var value = ReadLong(element, names);
        if (value is null)
        {
            return null;
        }

        return value.Value is > int.MaxValue or < int.MinValue
            ? null
            : (int)value.Value;
    }

    private static long? ReadLong(JsonElement element, params string[] names)
    {
        if (!TryGetProperty(element, names, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var integer) => integer,
            JsonValueKind.Number when value.TryGetDecimal(out var decimalValue) => (long)decimalValue,
            JsonValueKind.String when long.TryParse(
                value.GetString(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var parsed) => parsed,
            _ => null
        };
    }

    private static decimal? ReadDecimal(JsonElement element, params string[] names)
    {
        if (!TryGetProperty(element, names, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDecimal(out var decimalValue) => decimalValue,
            JsonValueKind.String when decimal.TryParse(
                value.GetString(),
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out var parsed) => parsed,
            _ => null
        };
    }

    private static bool TryGetProperty(JsonElement element, string[] names, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in names)
            {
                if (element.TryGetProperty(name, out value))
                {
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static bool IsCompletedStatus(string status) =>
        status.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("succeeded", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("idle", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("done", StringComparison.OrdinalIgnoreCase);

    private static bool IsTerminalStatus(string status) =>
        IsCompletedStatus(status) ||
        status.Equals("failed", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("error", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("interrupted", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("cancelled", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("canceled", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("waiting_for_permission", StringComparison.OrdinalIgnoreCase);

    private static OpenCodeProtocolException Protocol(
        string operation,
        string detail,
        HttpStatusCode statusCode,
        string? body = null) =>
        new(
            $"OpenCode {operation} {detail} (HTTP {(int)statusCode})." + BodySuffix(body),
            statusCode,
            body);

    private static OpenCodeTimeoutException Timeout(string sessionId, DateTimeOffset deadline) =>
        new(
            $"OpenCode session '{sessionId}' did not stop running before {deadline:O}. " +
            "An interrupt was requested.",
            deadline);

    private static string BodySuffix(string? body) =>
        string.IsNullOrWhiteSpace(body)
            ? string.Empty
            : $" Response body: {Truncate(body, MaxDiagnosticBodyLength)}";

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value ?? string.Empty;
        }

        return value[..maxLength] + "…";
    }
}
