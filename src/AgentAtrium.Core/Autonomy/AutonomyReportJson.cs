using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentAtrium.Core.Autonomy;

/// <summary>
/// Shared serialization and content hashing for the persisted autonomy report. The generated time
/// is stored in the payload but excluded from the hash: it is an observation of the generation,
/// not an input, so regenerating unchanged data keeps the same content hash.
/// </summary>
public static class AutonomyReportJson
{
    public static readonly JsonSerializerOptions Options = CreateOptions();

    public static string Serialize(AutonomyReportPayload payload) =>
        JsonSerializer.Serialize(payload, Options);

    public static AutonomyReportPayload? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<AutonomyReportPayload>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A lowercase SHA-256 hex digest over the canonical payload without generated time.</summary>
    public static string ContentHash(AutonomyReportPayload payload)
    {
        var canonical = Serialize(payload with { GeneratedAt = default });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
