using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Infrastructure.OpenCode;

public sealed class OpenCodeClient(HttpClient http, ILogger<OpenCodeClient> logger) : IOpenCodeClient
{
    private const int MaxBodyLength = 4096;

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    public async Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // GET /api/info is the published v2 health surface.
            using var response = await http.GetAsync(ResolveUri("/api/info"), cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var document = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
                var version = ReadString(document?.RootElement, "version");
                return new OpenCodeHealth(true, version, "OpenCode API reachable");
            }

            // Older servers only expose /global/health; keep it as a legacy fallback.
            return await ProbeLegacyHealthAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogDebug(ex, "OpenCode health check failed");
            return new OpenCodeHealth(false, null, ex.Message);
        }
    }

    public async Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await http.GetAsync(ResolveUri("/api/session/active"), cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;

            // Published shape: { "data": { "ses_x": { "type": "running" } } }.
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            var result = new List<OpenCodeSessionInfo>();
            foreach (var session in data.EnumerateObject())
            {
                var status = ReadString(session.Value, "type");
                result.Add(new OpenCodeSessionInfo(session.Name, null, null, status));
            }

            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogDebug(ex, "OpenCode active session query failed");
            return [];
        }
    }

    public async Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
        string sessionId,
        int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var limit = Math.Clamp(maxMessages, 1, OpenCodeTranscriptLimits.MaxMessages);
        var path = $"/api/session/{Escape(sessionId)}/message?order=desc&limit={limit}";

        HttpResponseMessage response;
        try
        {
            response = await http.GetAsync(ResolveUri(path), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            logger.LogDebug(ex, "OpenCode transcript query failed for {SessionId}", sessionId);
            throw new OpenCodeUnavailableException(
                $"OpenCode transcript read failed: {ex.Message}",
                innerException: ex);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new OpenCodeSessionNotFoundException(sessionId);
            }

            if (!response.IsSuccessStatusCode)
            {
                var body = await ReadBodyAsync(response, cancellationToken);
                var status = (int)response.StatusCode;
                var message = $"OpenCode transcript read failed with HTTP {status} ({response.ReasonPhrase})." +
                              BodySuffix(body);

                if (status >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
                {
                    logger.LogWarning(
                        "OpenCode transcript read failed with HTTP {StatusCode}; raw body: {Body}",
                        status,
                        Truncate(body, MaxBodyLength));
                    throw new OpenCodeUnavailableException(message, response.StatusCode);
                }

                logger.LogWarning(
                    "OpenCode transcript read returned HTTP {StatusCode}; raw body: {Body}",
                    status,
                    Truncate(body, MaxBodyLength));
                throw new OpenCodeProtocolException(message, response.StatusCode, body);
            }

            var payload = await ReadBodyAsync(response, cancellationToken);
            if (string.IsNullOrWhiteSpace(payload))
            {
                throw new OpenCodeProtocolException(
                    "OpenCode transcript read returned an empty response.",
                    response.StatusCode,
                    payload);
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(payload, DocumentOptions);
            }
            catch (JsonException ex)
            {
                logger.LogError(
                    ex,
                    "OpenCode transcript read returned malformed JSON: {Body}",
                    Truncate(payload, MaxBodyLength));
                throw new OpenCodeProtocolException(
                    "OpenCode transcript read returned malformed JSON.",
                    response.StatusCode,
                    payload,
                    ex);
            }

            using (document)
            {
                var (messages, truncated) = ParseTranscript(document.RootElement, limit);
                return new OpenCodeSessionTranscript(
                    sessionId,
                    messages,
                    DateTimeOffset.UtcNow,
                    truncated);
            }
        }
    }

    private async Task<OpenCodeHealth> ProbeLegacyHealthAsync(CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(ResolveUri("/global/health"), cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return new OpenCodeHealth(false, null, $"HTTP {(int)response.StatusCode}");
        }

        var document = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
        var version = ReadString(document?.RootElement, "version");
        return new OpenCodeHealth(true, version, "OpenCode API reachable");
    }

    private static (IReadOnlyList<OpenCodeTranscriptMessage> Messages, bool Truncated) ParseTranscript(
        JsonElement root,
        int limit)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array)
        {
            throw Protocol("transcript read", "response did not contain a data array", root);
        }

        var parsed = new List<OpenCodeTranscriptMessage>();
        var index = 0;
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw Protocol("transcript read", "message was not a JSON object", root);
            }

            parsed.Add(ParseMessage(item, index++));
        }

        // The server was asked for descending order, so the response should already be newest
        // first. Reverse it for the chronological transcript, then sort by the reported creation
        // time when one exists. OrderBy is stable, so messages without a time keep that order.
        parsed.Reverse();
        var ordered = parsed
            .OrderBy(message => message.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();

        var truncated = ordered.Count > limit;
        if (truncated)
        {
            ordered = ordered.TakeLast(limit).ToList();
        }

        return (ordered, truncated);
    }

    private static OpenCodeTranscriptMessage ParseMessage(JsonElement item, int index)
    {
        var id = ReadString(item, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw Protocol("transcript read", "message did not contain an id", item);
        }

        var type = ReadString(item, "type") ?? "unknown";
        var createdAt = ReadCreatedAt(item);
        var role = MapRole(type);
        var parts = new List<OpenCodeTranscriptPart>();

        // v2 publishes assistant content in `content`; older events use `parts`. Both are read
        // when present, and the same normalizer handles text, reasoning, tools and images.
        AppendParts(item, "content", parts);
        AppendParts(item, "parts", parts);

        var text = ReadString(item, "text");
        if (!string.IsNullOrWhiteSpace(text) && !parts.Any(part => part.Kind == OpenCodeTranscriptPartKind.Text))
        {
            parts.Add(new OpenCodeTranscriptPart(OpenCodeTranscriptPartKind.Text, text));
        }

        if (string.Equals(type, "assistant", StringComparison.Ordinal) && parts.Count == 0)
        {
            // An assistant message with no readable part is still a real message; it is not
            // replaced with invented text.
            parts.Add(new OpenCodeTranscriptPart(
                OpenCodeTranscriptPartKind.Text,
                "The assistant message contained no readable parts."));
        }

        var outcome = ReadString(item, "outcome");
        if (string.Equals(type, "idle", StringComparison.Ordinal))
        {
            var error = TryGetObject(item, "error");
            if (error is { } errorObject)
            {
                var errorType = ReadString(errorObject, "type") ?? "error";
                var errorMessage = ReadString(errorObject, "message") ?? string.Empty;
                parts.Add(new OpenCodeTranscriptPart(
                    OpenCodeTranscriptPartKind.Error,
                    string.IsNullOrWhiteSpace(errorMessage)
                        ? errorType
                        : $"{errorType}: {errorMessage}",
                    Name: errorType));
            }
            else if (string.Equals(outcome, "failed", StringComparison.Ordinal) ||
                     string.Equals(outcome, "interrupted", StringComparison.Ordinal))
            {
                parts.Add(new OpenCodeTranscriptPart(
                    OpenCodeTranscriptPartKind.Error,
                    $"The session finished with outcome '{outcome}'."));
            }
        }

        if (string.Equals(type, "tool", StringComparison.Ordinal) && parts.Count == 0)
        {
            parts.Add(ParseTool(item));
        }

        if (string.Equals(type, "error", StringComparison.Ordinal) && parts.Count == 0)
        {
            parts.Add(new OpenCodeTranscriptPart(
                OpenCodeTranscriptPartKind.Error,
                text ?? "The session reported an error."));
        }

        var messageText = parts
            .Where(part => part.Kind == OpenCodeTranscriptPartKind.Text && !string.IsNullOrWhiteSpace(part.Text))
            .Select(part => part.Text!)
            .FirstOrDefault();

        // A stable fallback id keeps malformed-but-readable messages distinguishable without
        // inventing content. Real OpenCode messages always carry their own id.
        return new OpenCodeTranscriptMessage(
            id,
            role,
            messageText,
            createdAt,
            parts,
            outcome);
    }

    private static void AppendParts(
        JsonElement message,
        string property,
        List<OpenCodeTranscriptPart> parts)
    {
        if (!message.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw Protocol("transcript read", $"message '{property}' was not an array", message);
        }

        foreach (var part in value.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object)
            {
                throw Protocol("transcript read", "message part was not a JSON object", part);
            }

            ParsePart(part, parts);
        }
    }

    private static void ParsePart(JsonElement part, List<OpenCodeTranscriptPart> parts)
    {
        var type = ReadString(part, "type") ?? string.Empty;

        switch (type)
        {
            case "text":
                if (ReadString(part, "text") is { Length: > 0 } text)
                {
                    parts.Add(new OpenCodeTranscriptPart(OpenCodeTranscriptPartKind.Text, text));
                }
                return;

            case "reasoning":
            case "thinking":
                if (ReadString(part, "text") is { Length: > 0 } reasoning)
                {
                    parts.Add(new OpenCodeTranscriptPart(OpenCodeTranscriptPartKind.Reasoning, reasoning));
                }
                return;

            case "tool":
                parts.Add(ParseTool(part));
                return;

            case "image":
                parts.Add(ParseImage(part, type));
                return;

            case "file":
                if (LooksLikeImage(part, type))
                {
                    parts.Add(ParseImage(part, type));
                }
                return;

            case "error":
                parts.Add(new OpenCodeTranscriptPart(
                    OpenCodeTranscriptPartKind.Error,
                    ReadString(part, "text") ?? ReadString(part, "message") ?? "The session reported an error."));
                return;

            case "step-start":
            case "step-finish":
            case "snapshot":
            case "patch":
            case "":
                // Structural/metadata parts carry no readable transcript content.
                return;

            default:
                // An unknown part with readable text is still rendered as text; an unknown
                // structural part is ignored instead of being invented into the transcript.
                if (ReadString(part, "text") is { Length: > 0 } unknownText)
                {
                    parts.Add(new OpenCodeTranscriptPart(OpenCodeTranscriptPartKind.Text, unknownText));
                }
                return;
        }
    }

    private static OpenCodeTranscriptPart ParseTool(JsonElement part)
    {
        var state = TryGetObject(part, "state");
        var name = ReadString(part, "tool")
                   ?? ReadString(part, "name")
                   ?? ReadString(state, "title")
                   ?? "tool";
        var status = ReadString(state, "status") ?? ReadString(part, "status");
        var text = ReadString(state, "title");
        var output = ReadString(state, "output");
        var input = state is { } stateObject ? TryGetObject(stateObject, "input") : TryGetObject(part, "input");
        var command = ReadString(input, "command")
                      ?? ReadString(input, "description")
                      ?? ReadString(input, "filePath")
                      ?? ReadString(input, "path");

        if (!string.IsNullOrWhiteSpace(command))
        {
            text = string.IsNullOrWhiteSpace(text) ? command : $"{text}\n{command}";
        }

        if (!string.IsNullOrWhiteSpace(output))
        {
            text = string.IsNullOrWhiteSpace(text) ? output : $"{text}\n{output}";
        }

        if (string.IsNullOrWhiteSpace(text) && input is { ValueKind: JsonValueKind.Object } inputObject)
        {
            text = inputObject.GetRawText();
        }

        return new OpenCodeTranscriptPart(
            OpenCodeTranscriptPartKind.Tool,
            text,
            name,
            status);
    }

    private static OpenCodeTranscriptPart ParseImage(JsonElement part, string type)
    {
        var source = TryGetObject(part, "source");
        var url = ReadString(part, "url")
                  ?? ReadString(part, "src")
                  ?? ReadString(source, "url");
        var path = ReadString(part, "path")
                   ?? ReadString(part, "filename")
                   ?? ReadString(source, "path");
        var mime = ReadString(part, "mimeType")
                   ?? ReadString(part, "mime")
                   ?? ReadString(part, "contentType");

        // A server may put a file path in the URL field. Treat anything that is not a URL as a
        // path so the view can label it honestly instead of rendering a broken image.
        if (!string.IsNullOrWhiteSpace(url) && !IsRenderableUrl(url))
        {
            path ??= url;
            url = null;
        }

        var available = !string.IsNullOrWhiteSpace(url) || !string.IsNullOrWhiteSpace(path);
        return new OpenCodeTranscriptPart(
            OpenCodeTranscriptPartKind.Image,
            available
                ? null
                : $"Generated image unavailable: the OpenCode part has no URL or path ({type}).",
            mime,
            Url: url,
            Path: path,
            IsAvailable: available);
    }

    private static bool LooksLikeImage(JsonElement part, string type)
    {
        var mime = ReadString(part, "mimeType")
                   ?? ReadString(part, "mime")
                   ?? ReadString(part, "contentType");
        if (string.Equals(type, "image", StringComparison.Ordinal) ||
            (!string.IsNullOrWhiteSpace(mime) &&
             mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var path = ReadString(part, "path") ?? ReadString(part, "filename");
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return Path.GetExtension(path) is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp";
    }

    private static bool IsRenderableUrl(string value) =>
        value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase);

    private static OpenCodeTranscriptRole MapRole(string type) => type switch
    {
        "user" => OpenCodeTranscriptRole.User,
        "assistant" => OpenCodeTranscriptRole.Assistant,
        "idle" or "system" or "error" => OpenCodeTranscriptRole.System,
        "tool" => OpenCodeTranscriptRole.Tool,
        _ => OpenCodeTranscriptRole.Unknown
    };

    private static DateTimeOffset? ReadCreatedAt(JsonElement item)
    {
        if (!item.TryGetProperty("time", out var time) || time.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!time.TryGetProperty("created", out var created) || created.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        if (!created.TryGetInt64(out var milliseconds) || milliseconds < 0)
        {
            return null;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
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

    private static async Task<string> ReadBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            if (response.IsSuccessStatusCode)
            {
                throw new OpenCodeUnavailableException(
                    $"OpenCode response body could not be read: {ex.Message}",
                    response.StatusCode,
                    ex);
            }

            return string.Empty;
        }
    }

    private Uri ResolveUri(string path)
    {
        var baseAddress = http.BaseAddress
            ?? throw new InvalidOperationException("The OpenCode client requires an HttpClient with a BaseAddress.");

        var normalizedBase = new Uri(baseAddress.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
        return new Uri(normalizedBase, path.TrimStart('/'));
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);

    private static JsonElement? TryGetObject(JsonElement? element, string property)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty(property, out var propertyValue) ||
            propertyValue.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return propertyValue;
    }

    private static string? ReadString(JsonElement? element, string property)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty(property, out var propertyValue))
        {
            return null;
        }

        return propertyValue.ValueKind == JsonValueKind.String
            ? propertyValue.GetString()
            : null;
    }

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
