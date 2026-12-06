using System.Text.Json;

namespace AgentAtrium.Core.OpenCode;

/// <summary>
/// Pure mapping from the raw OpenCode SSE payloads to <see cref="OpenCodeLiveEvent"/> values.
/// It never throws: malformed JSON, non-object roots and unknown types become
/// <see cref="OpenCodeLiveSignal.Unknown"/> with the raw type preserved for a log line.
/// </summary>
/// <remarks>
/// OpenCode publishes an envelope such as
/// <c>{ "type": "message.part.updated", "properties": { "part": { ... } } }</c>. Older or
/// experimental servers nest the same object under <c>data</c> or send the properties at the
/// root, so the normalizer accepts all three. Session/part property names are matched in the
/// published camel-case and the common <c>sessionID</c> spelling.
/// </remarks>
public static class OpenCodeLiveEventNormalizer
{
    public static OpenCodeLiveEvent Normalize(OpenCodeEvent raw)
    {
        ArgumentNullException.ThrowIfNull(raw);

        if (string.IsNullOrWhiteSpace(raw.PayloadJson))
        {
            return Unknown(raw.Type);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(raw.PayloadJson);
        }
        catch (JsonException)
        {
            return Unknown(raw.Type);
        }

        using (document)
        {
            try
            {
                return Normalize(document.RootElement, raw.Type);
            }
            catch (Exception exception) when (exception is InvalidOperationException or FormatException)
            {
                // A payload that parses as JSON but has an unexpected shape is still not fatal.
                return Unknown(raw.Type);
            }
        }
    }

    /// <summary>Convenience overload for tests and adapters that already hold the raw pieces.</summary>
    public static OpenCodeLiveEvent Normalize(string type, string payloadJson) =>
        Normalize(new OpenCodeEvent(type, payloadJson, DateTimeOffset.UtcNow));

    private static OpenCodeLiveEvent Normalize(JsonElement root, string? envelopeType)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return Unknown(envelopeType);
        }

        var type = ReadString(root, "type") ?? envelopeType;
        if (string.IsNullOrWhiteSpace(type))
        {
            return Unknown(envelopeType);
        }

        var properties = TryGetObject(root, "properties")
            ?? TryGetObject(root, "data")
            ?? root;

        return type switch
        {
            "session.created" => SessionLifecycle(OpenCodeLiveSignal.SessionCreated, properties, type),
            "session.updated" => SessionLifecycle(OpenCodeLiveSignal.SessionUpdated, properties, type),
            "session.deleted" => SessionIdentity(OpenCodeLiveSignal.SessionDeleted, properties, type),
            "session.status" => SessionStatus(properties, type),
            "session.idle" => SessionIdentity(OpenCodeLiveSignal.Idle, properties, type),
            "session.error" => SessionIdentity(OpenCodeLiveSignal.Idle, properties, type),
            "message.updated" => MessageUpdated(properties, type),
            "message.part.updated" => PartUpdated(properties, type),
            "message.part.delta" => PartDelta(properties, type),
            "permission.updated" or "permission.asked" or "permission.requested" =>
                PermissionRequested(properties, type),
            "permission.replied" or "permission.resolved" =>
                PermissionResolved(properties, type),
            "usage" or "session.usage" or "message.usage" => Usage(properties, type),
            _ => Unknown(type),
        };
    }

    private static OpenCodeLiveEvent SessionLifecycle(
        OpenCodeLiveSignal signal,
        JsonElement properties,
        string type)
    {
        var info = TryGetObject(properties, "info")
            ?? TryGetObject(properties, "session")
            ?? properties;

        return new OpenCodeLiveEvent(
            signal,
            SessionId: ReadString(info, "id", "sessionID", "sessionId"),
            Title: ReadString(info, "title"),
            Directory: ReadString(info, "directory", "path"),
            Status: ReadStatus(info),
            RawType: type);
    }

    private static OpenCodeLiveEvent SessionIdentity(
        OpenCodeLiveSignal signal,
        JsonElement properties,
        string type)
    {
        var info = TryGetObject(properties, "info") ?? TryGetObject(properties, "session");

        return new OpenCodeLiveEvent(
            signal,
            SessionId: ReadString(properties, "sessionID", "sessionId")
                ?? ReadString(info, "id", "sessionID", "sessionId"),
            Status: ReadStatus(properties),
            RawType: type);
    }

    private static OpenCodeLiveEvent SessionStatus(JsonElement properties, string type)
    {
        var info = TryGetObject(properties, "info") ?? TryGetObject(properties, "session");

        return new OpenCodeLiveEvent(
            OpenCodeLiveSignal.SessionStatus,
            SessionId: ReadString(properties, "sessionID", "sessionId")
                ?? ReadString(info, "id", "sessionID", "sessionId"),
            Status: ReadStatus(properties) ?? ReadStatus(info),
            RawType: type);
    }

    private static OpenCodeLiveEvent MessageUpdated(JsonElement properties, string type)
    {
        var info = TryGetObject(properties, "info")
            ?? TryGetObject(properties, "message")
            ?? properties;

        var usage = ReadUsage(properties) ?? ReadUsage(info);
        if (usage is { } value)
        {
            return new OpenCodeLiveEvent(
                OpenCodeLiveSignal.Usage,
                SessionId: ReadString(info, "sessionID", "sessionId"),
                MessageId: ReadString(info, "id", "messageID", "messageId"),
                CostUsd: value.CostUsd,
                InputTokens: value.InputTokens,
                OutputTokens: value.OutputTokens,
                RawType: type);
        }

        // A message envelope without readable text or usage is structural; it is preserved as
        // unknown instead of being invented into a transcript line.
        return new OpenCodeLiveEvent(
            OpenCodeLiveSignal.Unknown,
            SessionId: ReadString(info, "sessionID", "sessionId"),
            MessageId: ReadString(info, "id", "messageID", "messageId"),
            RawType: type);
    }

    private static OpenCodeLiveEvent PartUpdated(JsonElement properties, string type)
    {
        var part = TryGetObject(properties, "part")
            ?? TryGetObject(properties, "delta")
            ?? properties;

        var sessionId = ReadString(part, "sessionID", "sessionId")
            ?? ReadString(properties, "sessionID", "sessionId");
        var messageId = ReadString(part, "messageID", "messageId")
            ?? ReadString(properties, "messageID", "messageId");
        var partId = ReadString(part, "id", "partID", "partId")
            ?? ReadString(properties, "partID", "partId");
        var partType = ReadString(part, "type") ?? ReadString(properties, "type");

        switch (partType)
        {
            case "text":
                return new OpenCodeLiveEvent(
                    OpenCodeLiveSignal.MessageText,
                    SessionId: sessionId,
                    MessageId: messageId,
                    PartId: partId,
                    Text: ReadString(part, "text") ?? ReadString(properties, "delta"),
                    RawType: type);

            case "reasoning":
            case "thinking":
                return new OpenCodeLiveEvent(
                    OpenCodeLiveSignal.Reasoning,
                    SessionId: sessionId,
                    MessageId: messageId,
                    PartId: partId,
                    Text: ReadString(part, "text"),
                    RawType: type);

            case "tool":
                return ToolEvent(part, sessionId, messageId, partId, type);

            case "step-finish":
                if (ReadUsage(part) is { } stepUsage)
                {
                    return new OpenCodeLiveEvent(
                        OpenCodeLiveSignal.Usage,
                        SessionId: sessionId,
                        MessageId: messageId,
                        PartId: partId,
                        CostUsd: stepUsage.CostUsd,
                        InputTokens: stepUsage.InputTokens,
                        OutputTokens: stepUsage.OutputTokens,
                        RawType: type);
                }

                return Unknown(type);

            default:
                return new OpenCodeLiveEvent(
                    OpenCodeLiveSignal.Unknown,
                    SessionId: sessionId,
                    MessageId: messageId,
                    PartId: partId,
                    RawType: type);
        }
    }

    private static OpenCodeLiveEvent PartDelta(JsonElement properties, string type)
    {
        var sessionId = ReadString(properties, "sessionID", "sessionId");
        var messageId = ReadString(properties, "messageID", "messageId");
        var partId = ReadString(properties, "partID", "partId");
        var field = ReadString(properties, "field");
        var delta = ReadString(properties, "delta");

        var signal = field switch
        {
            "text" => OpenCodeLiveSignal.MessageText,
            "reasoning" or "thinking" => OpenCodeLiveSignal.Reasoning,
            _ => OpenCodeLiveSignal.Unknown
        };

        return new OpenCodeLiveEvent(
            signal,
            SessionId: sessionId,
            MessageId: messageId,
            PartId: partId,
            Text: delta,
            RawType: type);
    }

    private static OpenCodeLiveEvent ToolEvent(
        JsonElement part,
        string? sessionId,
        string? messageId,
        string? partId,
        string type)
    {
        var state = TryGetObject(part, "state");
        var status = ReadString(state, "status") ?? ReadString(part, "status");
        var name = ReadString(part, "tool")
            ?? ReadString(part, "name")
            ?? ReadString(state, "title");
        var callId = ReadString(part, "callID", "callId")
            ?? ReadString(state, "callID", "callId")
            ?? partId;

        var signal = status switch
        {
            "completed" => OpenCodeLiveSignal.ToolCompleted,
            "error" => OpenCodeLiveSignal.ToolFailed,
            _ => OpenCodeLiveSignal.ToolStarted
        };

        return new OpenCodeLiveEvent(
            signal,
            SessionId: sessionId,
            MessageId: messageId,
            PartId: partId,
            ToolName: string.IsNullOrWhiteSpace(name) ? null : name,
            ToolStatus: status ?? "running",
            CallId: callId,
            RawType: type);
    }

    private static OpenCodeLiveEvent PermissionRequested(JsonElement properties, string type)
    {
        var info = TryGetObject(properties, "permission") ?? properties;
        var sessionId = ReadString(info, "sessionID", "sessionId")
            ?? ReadString(properties, "sessionID", "sessionId");

        return new OpenCodeLiveEvent(
            OpenCodeLiveSignal.PermissionRequested,
            SessionId: sessionId,
            MessageId: ReadString(info, "messageID", "messageId"),
            ToolName: ReadString(info, "title")
                ?? ReadString(info, "tool")
                ?? ReadString(info, "type"),
            ToolStatus: "waiting",
            RawType: type);
    }

    private static OpenCodeLiveEvent PermissionResolved(JsonElement properties, string type)
    {
        var info = TryGetObject(properties, "permission") ?? properties;

        return new OpenCodeLiveEvent(
            OpenCodeLiveSignal.PermissionResolved,
            SessionId: ReadString(info, "sessionID", "sessionId")
                ?? ReadString(properties, "sessionID", "sessionId"),
            MessageId: ReadString(info, "messageID", "messageId"),
            RawType: type);
    }

    private static OpenCodeLiveEvent Usage(JsonElement properties, string type)
    {
        var info = TryGetObject(properties, "info") ?? properties;
        var usage = ReadUsage(properties) ?? ReadUsage(info);
        if (usage is not { } value)
        {
            return Unknown(type);
        }

        return new OpenCodeLiveEvent(
            OpenCodeLiveSignal.Usage,
            SessionId: ReadString(info, "sessionID", "sessionId")
                ?? ReadString(properties, "sessionID", "sessionId"),
            MessageId: ReadString(info, "id", "messageID", "messageId"),
            PartId: ReadString(properties, "partID", "partId"),
            CostUsd: value.CostUsd,
            InputTokens: value.InputTokens,
            OutputTokens: value.OutputTokens,
            RawType: type);
    }

    private static string? ReadStatus(JsonElement? element)
    {
        var direct = ReadString(element, "status");
        if (direct is not null)
        {
            return direct;
        }

        var statusObject = TryGetObject(element, "status");
        return ReadString(statusObject, "type") ?? ReadString(statusObject, "status");
    }

    private static (decimal? CostUsd, long? InputTokens, long? OutputTokens)? ReadUsage(JsonElement element)
    {
        var cost = ReadDecimal(element, "cost");
        var tokens = TryGetObject(element, "tokens");
        var input = ReadLong(tokens, "input");
        var output = ReadLong(tokens, "output");

        if (cost is null && input is null && output is null)
        {
            return null;
        }

        return (cost, input, output);
    }

    private static OpenCodeLiveEvent Unknown(string? type) =>
        new(OpenCodeLiveSignal.Unknown, RawType: type);

    private static JsonElement? TryGetObject(JsonElement? element, string name)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty(name, out var property) ||
            property.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return property;
    }

    private static JsonElement? TryGetObject(JsonElement element, string name) =>
        TryGetObject((JsonElement?)element, name);

    private static string? ReadString(JsonElement? element, params string[] names)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (value.TryGetProperty(name, out var property) &&
                property.ValueKind == JsonValueKind.String)
            {
                var text = property.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }

        return null;
    }

    private static decimal? ReadDecimal(JsonElement? element, string name)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty(name, out var property) ||
            property.ValueKind != JsonValueKind.Number ||
            !property.TryGetDecimal(out var number))
        {
            return null;
        }

        return number;
    }

    private static long? ReadLong(JsonElement? element, string name)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty(name, out var property) ||
            property.ValueKind != JsonValueKind.Number ||
            !property.TryGetInt64(out var number))
        {
            return null;
        }

        return number;
    }
}
