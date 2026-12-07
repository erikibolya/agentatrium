using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentAtrium.Web.Mcp;

/// <summary>
/// Scrubs credentials from text and JSON before it leaves the read-only MCP surface. Atrium never
/// exposes OpenCode/provider passwords; this also removes token-like keys from persisted event
/// payloads and caps every free-text field so one event cannot dominate a response.
/// </summary>
public static partial class McpRedaction
{
    public const int DefaultMaxLength = 4000;
    public const string Redacted = "[redacted]";

    [GeneratedRegex(
        @"(?i)(bearer\s+)[A-Za-z0-9._~+/=-]+",
        RegexOptions.CultureInvariant)]
    private static partial Regex BearerPattern();

    [GeneratedRegex(
        @"(?i)((?:password|passwd|token|secret|api[\s_-]?key|authorization|credential)\s*[=:]\s*)[^\s,;""']+",
        RegexOptions.CultureInvariant)]
    private static partial Regex AssignmentPattern();

    public static string? Text(string? value, int maxLength = DefaultMaxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        var scrubbed = BearerPattern().Replace(value, "$1" + Redacted);
        scrubbed = AssignmentPattern().Replace(scrubbed, "$1" + Redacted);

        return scrubbed.Length <= maxLength
            ? scrubbed
            : scrubbed[..maxLength] + "…";
    }

    public static string Json(string? value, int maxLength = DefaultMaxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "{}";
        }

        if (value.Length > maxLength * 4)
        {
            value = value[..(maxLength * 4)];
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(value);
        }
        catch (JsonException)
        {
            return JsonSerializer.Serialize(new { raw = Text(value, maxLength) });
        }

        if (node is null)
        {
            return "{}";
        }

        Scrub(node);

        var serialized = node.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return serialized.Length <= maxLength
            ? serialized
            : JsonSerializer.Serialize(new { truncated = true, preview = Text(serialized, maxLength) });
    }

    private static void Scrub(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var property in obj.ToArray())
                {
                    if (IsSensitive(property.Key))
                    {
                        obj[property.Key] = Redacted;
                    }
                    else if (property.Value is JsonValue value &&
                             value.TryGetValue<string>(out var text))
                    {
                        obj[property.Key] = Text(text);
                    }
                    else if (property.Value is not null)
                    {
                        Scrub(property.Value);
                    }
                }

                break;

            case JsonArray array:
                for (var index = 0; index < array.Count; index++)
                {
                    var item = array[index];
                    if (item is JsonValue value && value.TryGetValue<string>(out var text))
                    {
                        array[index] = Text(text);
                    }
                    else if (item is not null)
                    {
                        Scrub(item);
                    }
                }

                break;
        }
    }

    private static bool IsSensitive(string key)
    {
        var normalized = new string(key
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray());

        return normalized.Contains("token", StringComparison.Ordinal)
            || normalized.Contains("secret", StringComparison.Ordinal)
            || normalized.Contains("password", StringComparison.Ordinal)
            || normalized.Contains("passwd", StringComparison.Ordinal)
            || normalized.Contains("apikey", StringComparison.Ordinal)
            || normalized.Contains("authorization", StringComparison.Ordinal)
            || normalized.Contains("credential", StringComparison.Ordinal)
            || normalized.Contains("privatekey", StringComparison.Ordinal)
            || normalized.Contains("sessionid", StringComparison.Ordinal);
    }
}
