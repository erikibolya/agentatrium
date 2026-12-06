using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Infrastructure.OpenCode;

/// <summary>
/// Reads the live session projection from a concrete OpenCode server over HTTP. The worker runs
/// this against its own local server; the app must never run it against its idle container
/// server when the active run belongs to a worker.
/// </summary>
/// <remarks>
/// The probe reuses <see cref="OpenCodeClient"/> for health and transcript normalization, and
/// reads the published active-session and session-info endpoints itself so a failed active-session
/// query is reported as a failed probe instead of masquerading as an empty session list.
/// </remarks>
public sealed class OpenCodeLiveProbe
{
    private const int MaxSessions = 16;
    private const int MaxTools = 12;
    private const int TranscriptMessages = 12;
    private const int MaxBodyLength = 2048;

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    private readonly HttpClient _http;
    private readonly OpenCodeClient _client;

    public OpenCodeLiveProbe(HttpClient http)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _client = new OpenCodeClient(http, NullLogger<OpenCodeClient>.Instance);
    }

    public async Task<WorkerOpenCodeLive> ReadAsync(CancellationToken cancellationToken = default)
    {
        var at = DateTimeOffset.UtcNow;

        OpenCodeHealth health;
        try
        {
            health = await _client.GetHealthAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return WorkerOpenCodeLive.Offline(
                $"OpenCode health probe failed: {Describe(ex)}",
                at);
        }

        if (!health.IsOnline)
        {
            // A probe that cannot answer is offline, never an empty but connected server.
            return WorkerOpenCodeLive.Offline(
                string.IsNullOrWhiteSpace(health.Message)
                    ? "OpenCode is offline."
                    : health.Message,
                at);
        }

        IReadOnlyList<OpenCodeSessionInfo> active;
        try
        {
            active = await ReadActiveSessionsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new WorkerOpenCodeLive(
                false,
                health.Version,
                $"OpenCode active-session query failed: {Describe(ex)}",
                [],
                at);
        }

        var sessions = new List<OpenCodeLiveSession>();
        foreach (var info in active.Take(MaxSessions))
        {
            sessions.Add(await ReadSessionAsync(info, at, cancellationToken).ConfigureAwait(false));
        }

        return new WorkerOpenCodeLive(
            true,
            health.Version,
            string.IsNullOrWhiteSpace(health.Message) ? "OpenCode API reachable" : health.Message,
            sessions,
            at);
    }

    private async Task<IReadOnlyList<OpenCodeSessionInfo>> ReadActiveSessionsAsync(
        CancellationToken cancellationToken)
    {
        using var response = await _http
            .GetAsync(ResolveUri("/api/session/active"), cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).{BodySuffix(body)}");
        }

        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new InvalidOperationException("The response body was empty.");
        }

        using var document = JsonDocument.Parse(payload, DocumentOptions);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("The response did not contain a data object.");
        }

        var sessions = new List<OpenCodeSessionInfo>();
        foreach (var session in data.EnumerateObject())
        {
            sessions.Add(new OpenCodeSessionInfo(
                session.Name,
                Title: null,
                Directory: null,
                Status: ReadString(session.Value, "type")));
        }

        return sessions;
    }

    private async Task<OpenCodeLiveSession> ReadSessionAsync(
        OpenCodeSessionInfo info,
        DateTimeOffset at,
        CancellationToken cancellationToken)
    {
        var metadata = await ReadSessionInfoAsync(info.Id, cancellationToken).ConfigureAwait(false);
        var transcript = await ReadTranscriptAsync(info.Id, cancellationToken).ConfigureAwait(false);
        var permission = await ReadPendingPermissionAsync(info.Id, cancellationToken).ConfigureAwait(false);

        var tools = new List<OpenCodeLiveTool>();
        string? currentTool = null;
        string? currentToolStatus = null;
        var isReasoning = false;
        DateTimeOffset? lastMessageAt = null;

        if (transcript is { } messages)
        {
            foreach (var message in messages)
            {
                if (message.CreatedAt is { } createdAt &&
                    (lastMessageAt is null || createdAt > lastMessageAt))
                {
                    lastMessageAt = createdAt;
                }

                if (message.Role != OpenCodeTranscriptRole.Assistant)
                {
                    continue;
                }

                var lastPart = message.Parts.LastOrDefault();
                if (lastPart is not null)
                {
                    // Mirror the SSE projection: the newest part decides whether the session is
                    // reasoning or running a tool.
                    isReasoning = lastPart.Kind == OpenCodeTranscriptPartKind.Reasoning;
                    if (lastPart.Kind == OpenCodeTranscriptPartKind.Tool)
                    {
                        currentTool = ToolName(lastPart);
                        currentToolStatus = lastPart.Status ?? "running";
                    }
                }

                foreach (var part in message.Parts.Where(part => part.Kind == OpenCodeTranscriptPartKind.Tool))
                {
                    tools.Add(new OpenCodeLiveTool(
                        ToolName(part),
                        part.Status ?? "running",
                        CallId: null,
                        message.CreatedAt ?? at));
                }
            }
        }

        if (tools.Count > MaxTools)
        {
            tools = tools.TakeLast(MaxTools).ToList();
        }

        var waitingForApproval = permission is not null;
        if (permission is { } permissionAction)
        {
            currentTool = permissionAction;
            currentToolStatus = "waiting";
            isReasoning = false;
        }

        return new OpenCodeLiveSession(
            info.Id,
            metadata.Title ?? DefaultTitle,
            metadata.Directory,
            info.Status ?? "running",
            currentTool,
            waitingForApproval ? "waiting" : currentToolStatus,
            waitingForApproval,
            isReasoning,
            metadata.UpdatedAt ?? lastMessageAt ?? at,
            Connected: false,
            metadata.CostUsd,
            metadata.InputTokens,
            metadata.OutputTokens,
            tools,
            transcript?.Count ?? 0);
    }

    private async Task<IReadOnlyList<OpenCodeTranscriptMessage>?> ReadTranscriptAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        try
        {
            var transcript = await _client
                .GetSessionTranscriptAsync(sessionId, TranscriptMessages, cancellationToken)
                .ConfigureAwait(false);
            return transcript.Messages;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // The session itself is real and stays visible. A transcript failure only means the
            // current tool is unknown, not that the session vanished.
            return null;
        }
    }

    private async Task<SessionMetadata> ReadSessionInfoAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http
                .GetAsync(ResolveUri($"/api/session/{Escape(sessionId)}"), cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return SessionMetadata.Empty;
            }

            var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(payload, DocumentOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Object)
            {
                return SessionMetadata.Empty;
            }

            var location = TryGetObject(data, "location");
            var tokens = TryGetObject(data, "tokens");
            var time = TryGetObject(data, "time");

            return new SessionMetadata(
                ReadString(data, "title"),
                location is { } locationObject ? ReadString(locationObject, "directory") : null,
                ReadDecimal(data, "cost"),
                tokens is { } tokenObject ? ReadLong(tokenObject, "input") : 0,
                tokens is { } outputObject ? ReadLong(outputObject, "output") : 0,
                time is { } timeObject ? ReadTimestamp(timeObject, "updated") : null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return SessionMetadata.Empty;
        }
    }

    private async Task<string?> ReadPendingPermissionAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http
                .GetAsync(ResolveUri($"/api/session/{Escape(sessionId)}/permission"), cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(payload, DocumentOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array ||
                data.GetArrayLength() == 0)
            {
                return null;
            }

            var first = data[0];
            return ReadString(first, "action")
                   ?? ReadString(first, "permission")
                   ?? ReadString(first, "type")
                   ?? "permission";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // An unreported permission surface must never invent an approval state.
            return null;
        }
    }

    private Uri ResolveUri(string path)
    {
        var baseAddress = _http.BaseAddress
            ?? throw new InvalidOperationException(
                "The OpenCode live probe requires an HttpClient with a BaseAddress.");

        var normalizedBase = new Uri(baseAddress.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
        return new Uri(normalizedBase, path.TrimStart('/'));
    }

    private static string ToolName(OpenCodeTranscriptPart part) =>
        string.IsNullOrWhiteSpace(part.Name) ? "tool" : part.Name;

    private static string Escape(string value) => Uri.EscapeDataString(value);

    private static JsonElement? TryGetObject(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return value;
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

    private static decimal ReadDecimal(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetDecimal(out var result))
        {
            return 0m;
        }

        return result;
    }

    private static long ReadLong(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }

        if (value.TryGetInt64(out var result))
        {
            return result;
        }

        return value.TryGetDecimal(out var decimalValue) ? (long)decimalValue : 0;
    }

    private static DateTimeOffset? ReadTimestamp(JsonElement element, string property)
    {
        var milliseconds = ReadLong(element, property);
        if (milliseconds <= 0)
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

    private static string Describe(Exception exception) =>
        string.IsNullOrWhiteSpace(exception.Message)
            ? exception.GetType().Name
            : exception.Message;

    private static string BodySuffix(string? body) =>
        string.IsNullOrWhiteSpace(body)
            ? string.Empty
            : $" Response body: {Truncate(body)}";

    private static string Truncate(string value) =>
        value.Length <= MaxBodyLength ? value : value[..MaxBodyLength] + "…";

    private const string DefaultTitle = "OpenCode session";

    private sealed record SessionMetadata(
        string? Title,
        string? Directory,
        decimal CostUsd,
        long InputTokens,
        long OutputTokens,
        DateTimeOffset? UpdatedAt)
    {
        public static SessionMetadata Empty { get; } = new(null, null, 0m, 0, 0, null);
    }
}
