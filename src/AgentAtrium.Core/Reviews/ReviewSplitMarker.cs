namespace AgentAtrium.Core.Reviews;

/// <summary>
/// The durable marker written into a split remediation goal's description. It carries the source
/// task, the split depth and the stalled reviewer signature without a schema change. The marker is
/// machine-readable evidence, not prose; the goal description around it is human-readable.
/// </summary>
public sealed record ReviewSplitMarker(Guid SourceTaskId, int Depth, string? Signature)
{
    public const string Token = "[atrium:review-split";

    /// <summary>Builds the one-line marker appended to the split goal description.</summary>
    public static string Build(Guid sourceTaskId, int depth, string? signature) =>
        $"{Token} source={sourceTaskId:N} depth={Math.Max(0, depth)} signature={signature ?? string.Empty}]";

    /// <summary>Reads a marker from a task description, or returns false for a normal task.</summary>
    public static bool TryParse(string? description, out ReviewSplitMarker marker)
    {
        marker = null!;
        if (string.IsNullOrWhiteSpace(description))
        {
            return false;
        }

        var index = description.IndexOf(Token, StringComparison.Ordinal);
        if (index < 0)
        {
            return false;
        }

        var end = description.IndexOf(']', index + Token.Length);
        if (end < 0)
        {
            return false;
        }

        var body = description[(index + Token.Length)..end].Trim();
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in body.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            values[part[..separator]] = part[(separator + 1)..];
        }

        if (!values.TryGetValue("source", out var source) ||
            !Guid.TryParseExact(source, "N", out var sourceTaskId))
        {
            return false;
        }

        var depth = 0;
        if (values.TryGetValue("depth", out var depthText))
        {
            int.TryParse(depthText, out depth);
        }

        values.TryGetValue("signature", out var signature);
        marker = new ReviewSplitMarker(
            sourceTaskId,
            Math.Max(0, depth),
            string.IsNullOrWhiteSpace(signature) ? null : signature);
        return true;
    }
}
