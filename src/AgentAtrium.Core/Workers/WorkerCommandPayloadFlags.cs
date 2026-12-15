using System.Text.Json;

namespace AgentAtrium.Core.Workers;

/// <summary>
/// The payload flags the server sets on a bridged OpenCode command. They are part of the worker
/// protocol because both the worker's lane router and the server's idle check must read them the
/// same way.
/// </summary>
public static class WorkerCommandPayloadFlags
{
    /// <summary>Marks every command of a reviewer session.</summary>
    public const string Reviewer = "reviewer";

    /// <summary>Marks every command of a remediation chat session.</summary>
    public const string Chat = "chat";

    /// <summary>
    /// Marks a <c>command.run</c> request as a full project test/verify suite. The worker routes it
    /// to the separate suite lane, so the hardware session cap does not widen the number of full
    /// suites running at once.
    /// </summary>
    public const string FullTestSuite = "fullTestSuite";

    public static bool HasTrueFlag(string? payloadJson, string flagName)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty(flagName, out var flag) &&
                   flag.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
