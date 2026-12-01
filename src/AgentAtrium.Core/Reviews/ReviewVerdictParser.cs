using System.Text.Json;

namespace AgentAtrium.Core.Reviews;

/// <summary>
/// Parses a reviewer model's response into a typed <see cref="ReviewVerdictResult"/>.
/// </summary>
/// <remarks>
/// <para>
/// The prompt asks for exactly one JSON object. Real models sometimes wrap it in a fenced code
/// block or surround it with a short sentence, so the parser accepts one fenced block or the first
/// balanced-looking object. It never guesses a verdict: a missing or invalid field is a typed
/// failure, and a failure never becomes an approval.
/// </para>
/// <para>
/// The parser is deterministic and bounded: input is capped before parsing, findings are capped,
/// and every accepted string has a length limit so a hostile or confused model cannot exhaust
/// memory or the <c>Approval.PayloadJson</c> column.
/// </para>
/// </remarks>
public static class ReviewVerdictParser
{
    /// <summary>Maximum raw model output inspected. Larger output is rejected, not truncated into a verdict.</summary>
    public const int MaxOutputBytes = 64 * 1024;

    public const int MaxFindings = 100;
    public const int MaxSummaryLength = 4000;
    public const int MaxFeedbackLength = 8000;
    public const int MaxFileLength = 500;
    public const int MaxMessageLength = 2000;

    private static readonly HashSet<string> ApproveWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "approve", "approved"
    };

    private static readonly HashSet<string> RejectWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "reject", "rejected"
    };

    /// <summary>
    /// Extracts and validates a verdict from <paramref name="output"/>. The returned failure is
    /// typed; callers persist it as <see cref="ReviewVerdict.Error"/>, never as an approval.
    /// </summary>
    public static ReviewParseResult Parse(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return ReviewParseResult.Failure(
                "EmptyVerdict",
                "The reviewer produced no final text, so there is no verdict to record.");
        }

        if (System.Text.Encoding.UTF8.GetByteCount(output) > MaxOutputBytes)
        {
            return ReviewParseResult.Failure(
                "VerdictTooLarge",
                $"The reviewer output exceeds the {MaxOutputBytes} byte limit and was not parsed.");
        }

        var json = ExtractJson(output);
        if (json is null)
        {
            return ReviewParseResult.Failure(
                "MalformedVerdict",
                "The reviewer output did not contain a JSON object.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            return ReviewParseResult.Failure(
                "MalformedVerdict",
                "The reviewer output was not valid JSON: " + ex.Message);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ReviewParseResult.Failure(
                    "MalformedVerdict",
                    "The reviewer output JSON was not an object.");
            }

            var verdictText = ReadString(root, "verdict");
            if (string.IsNullOrWhiteSpace(verdictText))
            {
                return ReviewParseResult.Failure(
                    "MissingVerdict",
                    "The reviewer JSON has no 'verdict' string.");
            }

            ReviewVerdict verdict;
            if (ApproveWords.Contains(verdictText.Trim()))
            {
                verdict = ReviewVerdict.Approve;
            }
            else if (RejectWords.Contains(verdictText.Trim()))
            {
                verdict = ReviewVerdict.Reject;
            }
            else
            {
                return ReviewParseResult.Failure(
                    "InvalidVerdict",
                    $"The reviewer verdict '{verdictText}' is not 'approve' or 'reject'.");
            }

            var summary = ReadString(root, "summary")?.Trim();
            if (string.IsNullOrEmpty(summary))
            {
                return ReviewParseResult.Failure(
                    "MissingSummary",
                    "The reviewer JSON has no non-empty 'summary' string.");
            }

            if (summary.Length > MaxSummaryLength)
            {
                summary = summary[..MaxSummaryLength];
            }

            var feedback = ReadString(root, "feedback")?.Trim() ?? string.Empty;
            if (feedback.Length > MaxFeedbackLength)
            {
                feedback = feedback[..MaxFeedbackLength];
            }

            if (feedback.Length == 0)
            {
                feedback = summary;
            }

            var findings = new List<ReviewFinding>();
            if (root.TryGetProperty("findings", out var findingsElement) &&
                findingsElement.ValueKind != JsonValueKind.Null)
            {
                if (findingsElement.ValueKind != JsonValueKind.Array)
                {
                    return ReviewParseResult.Failure(
                        "InvalidFindings",
                        "The reviewer JSON 'findings' value is not an array.");
                }

                var index = 0;
                foreach (var findingElement in findingsElement.EnumerateArray())
                {
                    if (index++ >= MaxFindings)
                    {
                        return ReviewParseResult.Failure(
                            "TooManyFindings",
                            $"The reviewer returned more than {MaxFindings} findings.");
                    }

                    var finding = ParseFinding(findingElement, out var findingError);
                    if (finding is null)
                    {
                        return ReviewParseResult.Failure(findingError!.Value.Code, findingError.Value.Message);
                    }

                    findings.Add(finding);
                }
            }

            return ReviewParseResult.Success(new ReviewVerdictResult(
                verdict,
                summary,
                findings,
                feedback));
        }
    }

    private static ReviewFinding? ParseFinding(
        JsonElement element,
        out (string Code, string Message)? error)
    {
        error = null;

        if (element.ValueKind != JsonValueKind.Object)
        {
            error = ("InvalidFinding", "A reviewer finding is not a JSON object.");
            return null;
        }

        var file = ReadString(element, "file")?.Trim();
        if (string.IsNullOrEmpty(file))
        {
            error = ("InvalidFinding", "A reviewer finding has no non-empty 'file' string.");
            return null;
        }

        if (file.Length > MaxFileLength)
        {
            file = file[..MaxFileLength];
        }

        int? line = null;
        if (element.TryGetProperty("line", out var lineElement) &&
            lineElement.ValueKind != JsonValueKind.Null)
        {
            if (lineElement.ValueKind != JsonValueKind.Number ||
                !lineElement.TryGetInt32(out var lineValue) ||
                lineValue <= 0)
            {
                error = ("InvalidFinding", $"Reviewer finding '{file}' has an invalid 'line'; it must be a positive integer or null.");
                return null;
            }

            line = lineValue;
        }

        var severityText = ReadString(element, "severity")?.Trim();
        if (string.IsNullOrEmpty(severityText) ||
            !Enum.TryParse<ReviewFindingSeverity>(severityText, ignoreCase: true, out var severity) ||
            !Enum.IsDefined(severity))
        {
            error = ("InvalidFinding", $"Reviewer finding '{file}' has no valid 'severity' (blocker, major, minor or nit).");
            return null;
        }

        var message = ReadString(element, "message")?.Trim();
        if (string.IsNullOrEmpty(message))
        {
            error = ("InvalidFinding", $"Reviewer finding '{file}' has no non-empty 'message' string.");
            return null;
        }

        if (message.Length > MaxMessageLength)
        {
            message = message[..MaxMessageLength];
        }

        return new ReviewFinding(file, line, severity, message);
    }

    /// <summary>
    /// Returns the JSON text a model meant to produce: the first fenced block, or the first object
    /// through the last closing brace. The result is still validated by <see cref="JsonDocument"/>.
    /// </summary>
    internal static string? ExtractJson(string output)
    {
        var fenced = ExtractFencedBlock(output);
        if (fenced is not null)
        {
            return fenced;
        }

        var start = output.IndexOf('{', StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        var end = output.LastIndexOf('}');
        if (end <= start)
        {
            return null;
        }

        return output[start..(end + 1)].Trim();
    }

    private static string? ExtractFencedBlock(string output)
    {
        var fenceStart = output.IndexOf("```", StringComparison.Ordinal);
        if (fenceStart < 0)
        {
            return null;
        }

        var contentStart = fenceStart + 3;
        // Skip an optional language tag such as "json" on the same line.
        var lineEnd = output.IndexOf('\n', contentStart);
        if (lineEnd < 0)
        {
            return null;
        }

        var fenceEnd = output.IndexOf("```", lineEnd, StringComparison.Ordinal);
        if (fenceEnd < 0)
        {
            return null;
        }

        var candidate = output[lineEnd..fenceEnd].Trim();
        return candidate.Length == 0 ? null : candidate;
    }

    private static string? ReadString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return value.GetString();
    }
}
