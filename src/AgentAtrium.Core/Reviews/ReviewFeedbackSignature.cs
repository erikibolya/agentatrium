using System.Security.Cryptography;
using System.Text;

namespace AgentAtrium.Core.Reviews;

/// <summary>
/// The deterministic fingerprint of the reviewer evidence that drives an automatic retry. It covers
/// the verdict, the typed error code/message, the reviewer summary and feedback, and the blocker and
/// major findings sorted by severity, file, line and message.
/// </summary>
/// <remarks>
/// Timestamps, approval/run ids and the order in which the model happened to list findings are not
/// part of the hash. A new signature means the reviewer is asking for something different; the same
/// signature means the builder is stuck on the same requirement. The value is a lower-case SHA-256
/// hex string, stored in the <c>review.decision/v1</c> payload and in the transition/split events.
/// </remarks>
public static class ReviewFeedbackSignature
{
    /// <summary>The full signature length (SHA-256 in hex).</summary>
    public const int Length = 64;

    /// <summary>A short prefix suitable for a compact UI label.</summary>
    public const int ShortLength = 12;

    /// <summary>
    /// Computes the signature from reviewer evidence. A missing verdict cannot describe a review
    /// decision, so the caller gets <see langword="null"/> instead of a fabricated hash.
    /// </summary>
    public static string? Compute(
        ReviewVerdict? verdict,
        string? errorCode,
        string? summary,
        IReadOnlyList<ReviewFinding>? findings,
        string? error,
        string? feedback = null)
    {
        if (verdict is null)
        {
            return null;
        }

        var builder = new StringBuilder(512);
        Append(builder, "verdict", verdict.Value.ToString());
        Append(builder, "errorCode", Normalize(errorCode));
        Append(builder, "summary", Normalize(summary));
        Append(builder, "feedback", Normalize(feedback));
        Append(builder, "error", Normalize(error));

        if (findings is not null)
        {
            var significant = findings
                .Where(finding =>
                    finding.Severity is ReviewFindingSeverity.Blocker or ReviewFindingSeverity.Major)
                .OrderBy(finding => finding.Severity)
                .ThenBy(finding => Normalize(finding.File), StringComparer.Ordinal)
                .ThenBy(finding => finding.Line ?? int.MaxValue)
                .ThenBy(finding => Normalize(finding.Message), StringComparer.Ordinal)
                .ToArray();

            Append(builder, "findings", significant.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var finding in significant)
            {
                Append(
                    builder,
                    "finding",
                    $"{finding.Severity}|{Normalize(finding.File)}|{finding.Line?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty}|{Normalize(finding.Message)}");
            }
        }

        var bytes = Encoding.UTF8.GetBytes(builder.ToString());
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    /// <summary>Computes the signature from one stored reviewer approval payload.</summary>
    public static string? Compute(ReviewApprovalPayload? payload) =>
        payload is null
            ? null
            : Compute(
                payload.Verdict,
                payload.ErrorCode,
                payload.Summary,
                payload.Findings,
                payload.Error,
                payload.Feedback);

    /// <summary>Computes the signature from one stored decision payload's reviewer snapshot.</summary>
    public static string? Compute(ReviewDecisionPayload? payload) =>
        payload is null
            ? null
            : Compute(
                payload.ReviewerVerdict,
                payload.ReviewerErrorCode,
                payload.ReviewerSummary,
                payload.ReviewerFindings,
                payload.ReviewerError,
                payload.ReviewerFeedback);

    /// <summary>A short display form that never claims more precision than it has.</summary>
    public static string Shorten(string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature))
        {
            return string.Empty;
        }

        var trimmed = signature.Trim();
        return trimmed.Length <= ShortLength ? trimmed : trimmed[..ShortLength];
    }

    private static void Append(StringBuilder builder, string name, string value)
    {
        // Length-prefixing keeps field boundaries unambiguous even when a reviewer message
        // contains the separator characters.
        builder.Append(name).Append(':').Append(value.Length).Append(':').Append(value).Append('\n');
    }

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var character in value.Trim())
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(character);
        }

        return builder.ToString();
    }
}
