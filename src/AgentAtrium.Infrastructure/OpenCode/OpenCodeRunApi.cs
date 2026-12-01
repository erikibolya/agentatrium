using System.Net;
using System.Text;
using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Infrastructure.OpenCode;

/// <summary>
/// HTTP adapter for the published OpenCode v2 run surface: session creation, agent and model
/// selection, prompting, waiting and result collection. Event observation is handled by
/// <see cref="OpenCodeEventStreamClient"/>.
/// </summary>
/// <remarks>
/// Every response is read from the published <c>{ "data": ... }</c> envelope. Unknown fields
/// are ignored; missing required fields, wrong envelopes and malformed JSON are protocol errors.
/// The dedicated HttpClient uses an infinite request timeout, so calls are bounded by the
/// caller's <see cref="CancellationToken"/> and <see cref="WaitAsync"/> uses its deadline.
/// </remarks>
public sealed class OpenCodeRunApi(HttpClient http, ILogger<OpenCodeRunApi> logger) : IOpenCodeRunApi
{
    private const int MaxBodyLength = 4096;
    private const int MessagePageSize = 100;
    private const int MaxMessagePages = 100;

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

        var payload = new
        {
            location = new { directory },
            title
        };

        using var request = CreateJsonRequest(HttpMethod.Post, "/api/session", payload);
        using var response = await SendAsync(request, "create session", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "create session", cancellationToken).ConfigureAwait(false);

        using var document = await ReadRequiredDocumentAsync(response, "create session", cancellationToken)
            .ConfigureAwait(false);
        var data = RequireDataObject(document.RootElement, "create session");
        var id = RequireString(data, "id", "create session");
        var location = RequireObject(data, "location", "create session");
        var sessionDirectory = RequireString(location, "directory", "create session");
        var sessionTitle = ReadString(data, "title") ?? title;

        return new OpenCodeCreatedSession(id, sessionDirectory, sessionTitle);
    }

    public async Task SetAgentAsync(
        string sessionId,
        string agent,
        OpenCodeModelRef? model,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agent);

        if (model is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(model.Id);
            ArgumentException.ThrowIfNullOrWhiteSpace(model.ProviderId);
        }

        using var agentRequest = CreateJsonRequest(
            HttpMethod.Post,
            $"/api/session/{Escape(sessionId)}/agent",
            new { agent });
        using var agentResponse = await SendAsync(agentRequest, "set agent", cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(agentResponse, "set agent", cancellationToken).ConfigureAwait(false);

        if (model is null)
        {
            return;
        }

        var modelPayload = new Dictionary<string, object?>
        {
            ["id"] = model.Id,
            ["providerID"] = model.ProviderId
        };

        if (!string.IsNullOrWhiteSpace(model.Variant))
        {
            modelPayload["variant"] = model.Variant;
        }

        using var modelRequest = CreateJsonRequest(
            HttpMethod.Post,
            $"/api/session/{Escape(sessionId)}/model",
            new Dictionary<string, object?> { ["model"] = modelPayload });
        using var modelResponse = await SendAsync(modelRequest, "set model", cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(modelResponse, "set model", cancellationToken).ConfigureAwait(false);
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
            new { text });
        using var response = await SendAsync(request, "prompt", cancellationToken).ConfigureAwait(false);

        // In the published contract 502 is SkillLoadError, a semantic failure of the request,
        // not a transport failure that should be retried. A proxy can also return a bare 502;
        // only the tagged SkillLoadError is terminal.
        if (response.StatusCode == HttpStatusCode.BadGateway)
        {
            var body = await ReadBodyAsync(response, "prompt", cancellationToken).ConfigureAwait(false);
            if (string.Equals(ReadErrorTag(body), "SkillLoadError", StringComparison.Ordinal))
            {
                logger.LogWarning(
                    "OpenCode prompt failed with HTTP 502 (SkillLoadError); raw body: {Body}",
                    Truncate(body, MaxBodyLength));
                throw new OpenCodeProtocolException(
                    "OpenCode prompt failed with HTTP 502 (SkillLoadError)." + BodySuffix(body),
                    response.StatusCode,
                    body);
            }

            logger.LogWarning(
                "OpenCode prompt returned HTTP 502 without SkillLoadError; raw body: {Body}",
                Truncate(body, MaxBodyLength));
            throw new OpenCodeUnavailableException(
                "OpenCode prompt failed with HTTP 502 without a SkillLoadError tag." + BodySuffix(body),
                response.StatusCode);
        }

        await EnsureSuccessAsync(response, "prompt", cancellationToken).ConfigureAwait(false);
    }

    public async Task WaitAsync(
        string sessionId,
        DateTimeOffset deadline,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var remaining = deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            // The wait was never in flight, so no running session was observed.
            throw Timeout(sessionId, deadline);
        }

        using var deadlineSource = new CancellationTokenSource(remaining);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadlineSource.Token);

        var idleConfirmed = false;
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                ResolveUri($"/api/experimental/session/{Escape(sessionId)}/wait"));
            using var response = await SendAsync(request, "wait", linked.Token).ConfigureAwait(false);

            await EnsureSuccessAsync(response, "wait", linked.Token).ConfigureAwait(false);

            if (response.StatusCode != HttpStatusCode.NoContent)
            {
                var body = await ReadBodyAsync(response, "wait", linked.Token).ConfigureAwait(false);
                throw new OpenCodeProtocolException(
                    $"OpenCode wait returned HTTP {(int)response.StatusCode}; expected 204 No Content." +
                    BodySuffix(body),
                    response.StatusCode,
                    body);
            }

            idleConfirmed = true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
                                                  deadlineSource.IsCancellationRequested)
        {
            // Only a completed 204 proves the session was idle. A timeout while headers or a
            // non-204 body are still pending means the wait was in flight, so interrupt it.
            if (!idleConfirmed)
            {
                await InterruptAfterTimeoutAsync(sessionId).ConfigureAwait(false);
            }

            throw Timeout(sessionId, deadline);
        }
    }

    public async Task<OpenCodeMessages> GetMessagesAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var messages = new List<OpenCodeMessage>();
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        var completed = false;

        for (var page = 0; page < MaxMessagePages; page++)
        {
            // `order` is only valid on the first page; the published cursor contract forbids
            // combining it with `cursor`.
            var query = cursor is null
                ? $"?order=asc&limit={MessagePageSize}"
                : $"?limit={MessagePageSize}&cursor={Uri.EscapeDataString(cursor)}";

            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                ResolveUri($"/api/session/{Escape(sessionId)}/message{query}"));
            using var response = await SendAsync(request, "get messages", cancellationToken)
                .ConfigureAwait(false);
            await EnsureSuccessAsync(response, "get messages", cancellationToken).ConfigureAwait(false);

            using var document = await ReadRequiredDocumentAsync(response, "get messages", cancellationToken)
                .ConfigureAwait(false);
            var (pageMessages, nextCursor) = ParseMessagePage(document.RootElement);
            messages.AddRange(pageMessages);

            if (nextCursor is null)
            {
                completed = true;
                break;
            }

            if (!seenCursors.Add(nextCursor))
            {
                throw Protocol("get messages", $"cursor '{nextCursor}' repeated");
            }

            cursor = nextCursor;
        }

        if (!completed)
        {
            throw Protocol("get messages", $"exceeded {MaxMessagePages} pages");
        }

        return new OpenCodeMessages(messages, FindAssistantSummary(messages));
    }

    public async Task<OpenCodeStats> GetStatsAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        using var statsRequest = new HttpRequestMessage(
            HttpMethod.Get,
            ResolveUri("/api/experimental/session/stats"));
        using var statsResponse = await SendAsync(statsRequest, "get stats", cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(statsResponse, "get stats", cancellationToken).ConfigureAwait(false);

        using var statsDocument = await ReadRequiredDocumentAsync(statsResponse, "get stats", cancellationToken)
            .ConfigureAwait(false);
        var statsData = RequireDataObject(statsDocument.RootElement, "get stats");
        var total = ParseUsage(statsData, "get stats");
        var sessionCount = RequireLong(statsData, "sessions", "get stats");
        if (sessionCount < 0)
        {
            throw Protocol("get stats", "reported a negative session count", statsData);
        }

        using var sessionRequest = new HttpRequestMessage(
            HttpMethod.Get,
            ResolveUri($"/api/session/{Escape(sessionId)}"));
        using var sessionResponse = await SendAsync(sessionRequest, "get session", cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(sessionResponse, "get session", cancellationToken).ConfigureAwait(false);

        using var sessionDocument = await ReadRequiredDocumentAsync(sessionResponse, "get session", cancellationToken)
            .ConfigureAwait(false);
        var sessionData = RequireDataObject(sessionDocument.RootElement, "get session");
        var id = RequireString(sessionData, "id", "get session");
        if (!string.Equals(id, sessionId, StringComparison.Ordinal))
        {
            throw Protocol("get session", $"returned session '{id}' instead of '{sessionId}'", sessionData);
        }

        var usage = ParseUsage(sessionData, "get session");
        var outcome = ReadString(sessionData, "outcome");
        if (outcome is not null && outcome is not ("succeeded" or "failed" or "interrupted"))
        {
            throw Protocol("get session", $"reported unknown outcome '{outcome}'", sessionData);
        }

        return new OpenCodeStats(total, sessionCount, new OpenCodeSessionUsage(id, usage, outcome));
    }

    public async Task<OpenCodeDiff> GetDiffAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            ResolveUri($"/api/session/{Escape(sessionId)}/diff"));
        using var response = await SendAsync(request, "get diff", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "get diff", cancellationToken).ConfigureAwait(false);

        using var document = await ReadRequiredDocumentAsync(response, "get diff", cancellationToken)
            .ConfigureAwait(false);
        var data = RequireDataArray(document.RootElement, "get diff");

        var files = new List<OpenCodeDiffFile>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw Protocol("get diff", "diff entry was not a JSON object", document.RootElement);
            }

            var file = RequireString(item, "file", "get diff");
            var patch = RequireStringValue(item, "patch", "get diff");
            var additions = RequireLong(item, "additions", "get diff");
            var deletions = RequireLong(item, "deletions", "get diff");
            var status = RequireString(item, "status", "get diff");

            if (additions < 0 || deletions < 0)
            {
                throw Protocol("get diff", "reported negative line counts", item);
            }

            if (status is not ("added" or "deleted" or "modified"))
            {
                throw Protocol("get diff", $"reported unknown status '{status}'", item);
            }

            files.Add(new OpenCodeDiffFile(file, patch, additions, deletions, status));
        }

        return new OpenCodeDiff(files);
    }

    public async Task InterruptAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            ResolveUri($"/api/session/{Escape(sessionId)}/interrupt"));
        using var response = await SendAsync(request, "interrupt", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "interrupt", cancellationToken).ConfigureAwait(false);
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

        var body = await ReadBodyAsync(response, operation, cancellationToken).ConfigureAwait(false);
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
                Truncate(body, MaxBodyLength));
            throw new OpenCodeUnavailableException(message, response.StatusCode);
        }

        logger.LogWarning(
            "OpenCode {Operation} returned unexpected HTTP {StatusCode}; raw body: {Body}",
            operation,
            status,
            Truncate(body, MaxBodyLength));
        throw new OpenCodeProtocolException(message, response.StatusCode, body);
    }

    private async Task<JsonDocument> ReadRequiredDocumentAsync(
        HttpResponseMessage response,
        string operation,
        CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(response, operation, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            throw Protocol(operation, "returned an empty response");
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
                Truncate(body, MaxBodyLength));
            throw new OpenCodeProtocolException(
                $"OpenCode {operation} returned malformed JSON.",
                response.StatusCode,
                body,
                ex);
        }
    }

    private static async Task<string> ReadBodyAsync(
        HttpResponseMessage response,
        string operation,
        CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            if (response.IsSuccessStatusCode)
            {
                throw new OpenCodeUnavailableException(
                    $"OpenCode {operation} response body could not be read: {ex.Message}",
                    response.StatusCode,
                    ex);
            }

            // The status error is the primary failure; an unreadable error body must not mask it.
            return string.Empty;
        }
    }

    private HttpRequestMessage CreateJsonRequest(HttpMethod method, string path, object payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        return new HttpRequestMessage(method, ResolveUri(path))
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private Uri ResolveUri(string path)
    {
        var baseAddress = http.BaseAddress
            ?? throw new InvalidOperationException(
                "The OpenCode run API requires an HttpClient with a BaseAddress.");

        // Keep a base path such as http://host/opencode/ when resolving /api/session.
        var normalizedBase = new Uri(baseAddress.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
        return new Uri(normalizedBase, path.TrimStart('/'));
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);

    private static (List<OpenCodeMessage> Messages, string? NextCursor) ParseMessagePage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Protocol("get messages", "response was not a JSON object", root);
        }

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            throw Protocol("get messages", "response did not contain a data array", root);
        }

        var cursor = RequireObject(root, "cursor", "get messages");
        var next = ReadNullableString(cursor, "next", "get messages");

        var messages = new List<OpenCodeMessage>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw Protocol("get messages", "message was not a JSON object", root);
            }

            var id = RequireString(item, "id", "get messages");
            var type = RequireString(item, "type", "get messages");
            var time = RequireObject(item, "time", "get messages");
            var created = RequireLong(time, "created", "get messages");
            if (created < 0)
            {
                throw Protocol("get messages", "message time was negative", item);
            }

            DateTimeOffset createdAt;
            try
            {
                createdAt = DateTimeOffset.FromUnixTimeMilliseconds(created);
            }
            catch (ArgumentOutOfRangeException)
            {
                throw Protocol("get messages", "message time was out of range", item);
            }

            var text = type switch
            {
                "assistant" => ParseAssistantText(item),
                "user" => RequireStringValue(item, "text", "get messages"),
                _ => ReadString(item, "text") ?? string.Empty
            };

            string? outcome = null;
            OpenCodeMessageError? error = null;
            if (string.Equals(type, "idle", StringComparison.Ordinal))
            {
                outcome = RequireString(item, "outcome", "get messages");
                if (outcome is not ("succeeded" or "failed" or "interrupted"))
                {
                    throw Protocol("get messages", $"idle message reported unknown outcome '{outcome}'", item);
                }

                error = ParseMessageError(item);
            }

            messages.Add(new OpenCodeMessage(id, type, text, createdAt, outcome, error));
        }

        return (messages, next);
    }

    private static OpenCodeMessageError? ParseMessageError(JsonElement item)
    {
        if (!item.TryGetProperty("error", out var error) || error.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (error.ValueKind != JsonValueKind.Object)
        {
            throw Protocol("get messages", "idle error was not a JSON object", item);
        }

        var type = RequireString(error, "type", "get messages");
        var message = RequireStringValue(error, "message", "get messages");
        var status = ReadOptionalInt(error, "status", "get messages");
        string? responseBody = null;

        if (error.TryGetProperty("response", out var response) &&
            response.ValueKind == JsonValueKind.Object)
        {
            responseBody = ReadString(response, "body");
        }

        return new OpenCodeMessageError(type, message, status, responseBody);
    }

    private static string ParseAssistantText(JsonElement item)
    {
        var content = RequireArray(item, "content", "get messages");
        var texts = new List<string>();

        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object)
            {
                throw Protocol("get messages", "assistant content part was not a JSON object", item);
            }

            var type = RequireString(part, "type", "get messages");
            if (!string.Equals(type, "text", StringComparison.Ordinal))
            {
                continue;
            }

            if (!part.TryGetProperty("text", out var textValue) ||
                textValue.ValueKind != JsonValueKind.String)
            {
                throw Protocol("get messages", "assistant text part had no text", part);
            }

            if (textValue.GetString() is { Length: > 0 } text)
            {
                texts.Add(text);
            }
        }

        return string.Join("\n", texts);
    }

    private static string? FindAssistantSummary(IReadOnlyList<OpenCodeMessage> messages)
    {
        var latest = messages
            .Select((message, index) => (message, index))
            .Where(item => string.Equals(item.message.Type, "assistant", StringComparison.Ordinal) &&
                           !string.IsNullOrWhiteSpace(item.message.Text))
            .OrderByDescending(item => item.message.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(item => item.index)
            .Select(item => item.message.Text)
            .FirstOrDefault();

        return latest;
    }

    private static OpenCodeUsage ParseUsage(JsonElement element, string operation)
    {
        var cost = RequireDecimal(element, "cost", operation);
        var tokens = RequireObject(element, "tokens", operation);
        var input = RequireLong(tokens, "input", operation);
        var output = RequireLong(tokens, "output", operation);
        var reasoning = RequireLong(tokens, "reasoning", operation);
        var cache = RequireObject(tokens, "cache", operation);
        var cacheRead = RequireLong(cache, "read", operation);
        var cacheWrite = RequireLong(cache, "write", operation);

        if (input < 0 || output < 0 || reasoning < 0 || cacheRead < 0 || cacheWrite < 0)
        {
            throw Protocol(operation, "reported negative token usage", element);
        }

        return new OpenCodeUsage(
            cost,
            input + output,
            input,
            output,
            reasoning,
            cacheRead + cacheWrite);
    }

    private static JsonElement RequireDataObject(JsonElement root, string operation)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Object)
        {
            throw Protocol(operation, "response did not contain a data object", root);
        }

        return data;
    }

    private static JsonElement RequireDataArray(JsonElement root, string operation)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array)
        {
            throw Protocol(operation, "response did not contain a data array", root);
        }

        return data;
    }

    private static JsonElement RequireObject(JsonElement element, string property, string operation)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.Object)
        {
            throw Protocol(operation, $"response did not contain a '{property}' object", element);
        }

        return value;
    }

    private static JsonElement RequireArray(JsonElement element, string property, string operation)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.Array)
        {
            throw Protocol(operation, $"response did not contain a '{property}' array", element);
        }

        return value;
    }

    private static string RequireString(JsonElement element, string property, string operation)
    {
        var value = RequireStringValue(element, property, operation);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw Protocol(operation, $"response contained an empty '{property}'", element);
        }

        return value;
    }

    private static string RequireStringValue(JsonElement element, string property, string operation)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.String)
        {
            throw Protocol(operation, $"response did not contain a string '{property}'", element);
        }

        return value.GetString()!;
    }

    private static string? ReadString(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return value.GetString();
    }

    private static string? ReadNullableString(JsonElement element, string property, string operation)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw Protocol(operation, $"response contained a non-string '{property}'", element);
        }

        return value.GetString();
    }

    private static int? ReadOptionalInt(JsonElement element, string property, string operation)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var result))
        {
            throw Protocol(operation, $"response contained a non-integer '{property}'", element);
        }

        return result;
    }

    private static long RequireLong(JsonElement element, string property, string operation)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.Number)
        {
            throw Protocol(operation, $"response did not contain an integer '{property}'", element);
        }

        if (value.TryGetInt64(out var result))
        {
            return result;
        }

        if (value.TryGetDecimal(out var decimalValue))
        {
            return (long)decimalValue;
        }

        throw Protocol(operation, $"response did not contain an integer '{property}'", element);
    }

    private static decimal RequireDecimal(JsonElement element, string property, string operation)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetDecimal(out var result))
        {
            throw Protocol(operation, $"response did not contain a number '{property}'", element);
        }

        return result;
    }

    private static OpenCodeProtocolException Protocol(
        string operation,
        string detail,
        JsonElement? body = null)
    {
        var raw = body?.GetRawText();
        return new OpenCodeProtocolException(
            $"OpenCode {operation} {detail}." + BodySuffix(raw),
            responseBody: raw);
    }

    private static string? ReadErrorTag(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body, DocumentOptions);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   root.TryGetProperty("_tag", out var tag) &&
                   tag.ValueKind == JsonValueKind.String
                ? tag.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static OpenCodeTimeoutException Timeout(string sessionId, DateTimeOffset deadline) =>
        new(
            $"OpenCode session '{sessionId}' did not become idle before {deadline:O}.",
            deadline);

    private static string BodySuffix(string? body) =>
        string.IsNullOrWhiteSpace(body)
            ? string.Empty
            : $" Response body: {Truncate(body, MaxBodyLength)}";

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value ?? string.Empty;
        }

        return value[..maxLength] + "…";
    }
}
