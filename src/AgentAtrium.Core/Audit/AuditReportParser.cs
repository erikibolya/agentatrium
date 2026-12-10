using System.Text;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;

namespace AgentAtrium.Core.Audit;

/// <summary>Stable, machine-readable reasons an audit report was refused.</summary>
public enum AuditReportErrorCode
{
    None,

    /// <summary>No JSON object was found in the agent output.</summary>
    MissingReport,

    /// <summary>More than one JSON object looked like a report.</summary>
    MultipleReports,

    /// <summary>The report was not valid JSON.</summary>
    InvalidJson,

    /// <summary>The JSON object did not match the report schema.</summary>
    InvalidSchema,

    /// <summary>The untrusted output exceeded the parser's byte cap.</summary>
    TooLarge,

    /// <summary>The report contained more than <see cref="AuditLimits.MaxFindings"/> findings.</summary>
    TooManyFindings,

    /// <summary>A field still contained a credential-shaped value after redaction.</summary>
    SecretDetected
}

/// <summary>One normalized finding parsed from the agent report.</summary>
public sealed record AuditReportFinding(
    AuditSeverity Severity,
    string Area,
    string Title,
    string Evidence,
    string Impact,
    string SuggestedFix,
    string TestGap,
    string SuggestedRole,
    int Priority);

/// <summary>The normalized, bounded report produced by the parser.</summary>
public sealed record AuditReport(string Summary, IReadOnlyList<AuditReportFinding> Findings);

/// <summary>The typed result of one parser call. A failure never carries a partial report.</summary>
public sealed record AuditReportParseResult(
    bool Succeeded,
    AuditReport? Report,
    AuditReportErrorCode Error,
    string Message)
{
    public static AuditReportParseResult Ok(AuditReport report) =>
        new(true, report, AuditReportErrorCode.None, string.Empty);

    public static AuditReportParseResult Failed(AuditReportErrorCode error, string message) =>
        new(false, null, error, message);
}

/// <summary>
/// Parses one untrusted audit report: exactly one fenced JSON object (or one raw JSON object),
/// bounded fields, normalized severity/role and a hard finding cap. It never executes anything from
/// the text. Credential-shaped values are redacted with the existing knowledge scanner before the
/// row is persisted.
/// </summary>
public static class AuditReportParser
{
    private static readonly HashSet<string> RootProperties = new(StringComparer.Ordinal)
    {
        "summary",
        "findings"
    };

    private static readonly HashSet<string> FindingProperties = new(StringComparer.Ordinal)
    {
        "severity",
        "area",
        "title",
        "evidence",
        "impact",
        "suggestedFix",
        "testGap",
        "role",
        "priority"
    };

    public static AuditReportParseResult Parse(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return AuditReportParseResult.Failed(
                AuditReportErrorCode.MissingReport,
                "The agent returned no audit report.");
        }

        if (Encoding.UTF8.GetByteCount(output) > AuditLimits.MaxOutputBytes)
        {
            return AuditReportParseResult.Failed(
                AuditReportErrorCode.TooLarge,
                $"The agent output exceeds the {AuditLimits.MaxOutputBytes} byte audit report cap.");
        }

        var extraction = ExtractReportJson(output);
        if (!extraction.Succeeded)
        {
            return extraction.Result!;
        }

        return ParseObject(extraction.Json!);
    }

    private static ExtractionResult ExtractReportJson(string output)
    {
        var fenced = ExtractFencedJson(output);
        if (fenced.Result is not null)
        {
            return fenced;
        }

        return ExtractRawJson(output);
    }

    private static ExtractionResult ExtractFencedJson(string output)
    {
        var valid = new List<string>();
        string? invalidBody = null;
        var index = 0;

        while (index < output.Length)
        {
            var start = output.IndexOf("```", index, StringComparison.Ordinal);
            if (start < 0)
            {
                break;
            }

            var headerEnd = output.IndexOf('\n', start + 3);
            if (headerEnd < 0)
            {
                break;
            }

            var close = output.IndexOf("```", headerEnd + 1, StringComparison.Ordinal);
            if (close < 0)
            {
                break;
            }

            var body = output[(headerEnd + 1)..close].Trim();
            if (body.StartsWith('{'))
            {
                if (IsJsonObject(body))
                {
                    valid.Add(body);
                }
                else
                {
                    invalidBody ??= body;
                }
            }

            index = close + 3;
        }

        if (valid.Count > 1)
        {
            return ExtractionResult.Fail(
                AuditReportErrorCode.MultipleReports,
                $"The agent returned {valid.Count} JSON report objects; exactly one is required.");
        }

        if (valid.Count == 1)
        {
            return ExtractionResult.Ok(valid[0]);
        }

        if (invalidBody is not null)
        {
            return ExtractionResult.Fail(
                AuditReportErrorCode.InvalidJson,
                "The fenced audit report is not valid JSON.");
        }

        return ExtractionResult.None;
    }

    private static ExtractionResult ExtractRawJson(string output)
    {
        var objects = new List<string>();
        var index = 0;
        while (index < output.Length)
        {
            var start = output.IndexOf('{', index);
            if (start < 0)
            {
                break;
            }

            var end = FindBalancedObjectEnd(output, start);
            if (end < 0)
            {
                index = start + 1;
                continue;
            }

            var candidate = output[start..(end + 1)];
            if (IsJsonObject(candidate))
            {
                objects.Add(candidate);
            }

            index = end + 1;
        }

        if (objects.Count > 1)
        {
            return ExtractionResult.Fail(
                AuditReportErrorCode.MultipleReports,
                $"The agent returned {objects.Count} JSON report objects; exactly one is required.");
        }

        return objects.Count == 1
            ? ExtractionResult.Ok(objects[0])
            : ExtractionResult.Fail(
                AuditReportErrorCode.MissingReport,
                "No JSON audit report object was found in the agent output.");
    }

    private static int FindBalancedObjectEnd(string text, int start)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;

        for (var index = start; index < text.Length; index++)
        {
            var character = text[index];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (character == '\\')
                {
                    escaped = true;
                }
                else if (character == '"')
                {
                    inString = false;
                }

                continue;
            }

            switch (character)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                    depth++;
                    break;
                case '}':
                    depth--;
                    if (depth == 0)
                    {
                        return index;
                    }

                    break;
            }
        }

        return -1;
    }

    private static bool IsJsonObject(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(
                text,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow
                });
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static AuditReportParseResult ParseObject(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(
                json,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow
                });
        }
        catch (JsonException exception)
        {
            return AuditReportParseResult.Failed(
                AuditReportErrorCode.InvalidJson,
                "The audit report is not valid JSON: " + FirstLine(exception.Message));
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Schema("The audit report root must be a JSON object.");
            }

            foreach (var property in root.EnumerateObject())
            {
                if (!RootProperties.Contains(property.Name))
                {
                    return Schema($"The audit report contains an unknown field '{property.Name}'.");
                }
            }

            var summary = string.Empty;
            if (root.TryGetProperty("summary", out var summaryElement))
            {
                if (summaryElement.ValueKind != JsonValueKind.String)
                {
                    return Schema("'summary' must be a string.");
                }

                summary = CapSafe(summaryElement.GetString(), AuditLimits.SummaryBytes);
            }

            if (!root.TryGetProperty("findings", out var findingsElement))
            {
                return Schema("The audit report is missing the 'findings' array.");
            }

            if (findingsElement.ValueKind != JsonValueKind.Array)
            {
                return Schema("'findings' must be an array.");
            }

            if (findingsElement.GetArrayLength() > AuditLimits.MaxFindings)
            {
                return AuditReportParseResult.Failed(
                    AuditReportErrorCode.TooManyFindings,
                    $"The audit report contains {findingsElement.GetArrayLength()} findings; the cap is {AuditLimits.MaxFindings}.");
            }

            var findings = new List<AuditReportFinding>(findingsElement.GetArrayLength());
            var position = 0;
            foreach (var element in findingsElement.EnumerateArray())
            {
                var parsed = ParseFinding(element, position);
                if (parsed.Error is not null)
                {
                    return parsed.Error;
                }

                findings.Add(parsed.Finding!);
                position++;
            }

            return AuditReportParseResult.Ok(new AuditReport(summary, findings));
        }
    }

    private static (AuditReportFinding? Finding, AuditReportParseResult? Error) ParseFinding(
        JsonElement element,
        int position)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return (null, FindingSchema(position, "each finding must be a JSON object."));
        }

        foreach (var property in element.EnumerateObject())
        {
            if (!FindingProperties.Contains(property.Name))
            {
                return (null, FindingSchema(position, $"unknown field '{property.Name}'."));
            }
        }

        var severity = AuditSeverity.Info;
        if (element.TryGetProperty("severity", out var severityElement))
        {
            if (severityElement.ValueKind != JsonValueKind.String ||
                !Enum.TryParse<AuditSeverity>(severityElement.GetString(), ignoreCase: true, out severity) ||
                !Enum.IsDefined(severity))
            {
                return (null, FindingSchema(position, "severity must be Critical, High, Medium, Low or Info."));
            }
        }

        var area = AuditLimits.DefaultArea;
        if (element.TryGetProperty("area", out var areaElement))
        {
            if (areaElement.ValueKind != JsonValueKind.String)
            {
                return (null, FindingSchema(position, "area must be a string."));
            }

            area = CapChars(CapSafe(areaElement.GetString(), AuditLimits.AreaChars * 4), AuditLimits.AreaChars);
            if (area.Length == 0)
            {
                area = AuditLimits.DefaultArea;
            }
        }

        var title = RequiredSafe(element, "title", AuditLimits.TitleChars, position, out var titleError);
        if (titleError is not null)
        {
            return (null, titleError);
        }

        var evidence = RequiredSafe(element, "evidence", AuditLimits.EvidenceBytes, position, out var evidenceError);
        if (evidenceError is not null)
        {
            return (null, evidenceError);
        }

        var impact = OptionalSafe(element, "impact", AuditLimits.ImpactBytes, position, out var impactError);
        if (impactError is not null)
        {
            return (null, impactError);
        }

        var suggestedFix = OptionalSafe(
            element,
            "suggestedFix",
            AuditLimits.SuggestedFixBytes,
            position,
            out var fixError);
        if (fixError is not null)
        {
            return (null, fixError);
        }

        var testGap = OptionalSafe(element, "testGap", AuditLimits.TestGapBytes, position, out var testGapError);
        if (testGapError is not null)
        {
            return (null, testGapError);
        }

        var role = string.Empty;
        if (element.TryGetProperty("role", out var roleElement))
        {
            if (roleElement.ValueKind != JsonValueKind.String)
            {
                return (null, FindingSchema(position, "role must be a string."));
            }

            role = CapChars(
                CapSafe(roleElement.GetString(), AuditLimits.RoleChars * 4),
                AuditLimits.RoleChars);
            role = CapChars(AuditRoleNames.Normalize(role), AuditLimits.RoleChars);
        }

        // Priority is app-owned: it is derived from severity, not taken from the model. A present
        // suggestion is still validated so a malformed field cannot slip through unnoticed.
        var priority = AuditSeverityRules.PriorityFor(severity);
        if (element.TryGetProperty("priority", out var priorityElement) &&
            (priorityElement.ValueKind != JsonValueKind.Number ||
             !priorityElement.TryGetInt32(out _)))
        {
            return (null, FindingSchema(position, "priority must be an integer."));
        }

        return (new AuditReportFinding(
            severity,
            area,
            CapChars(title, AuditLimits.TitleChars),
            evidence,
            impact,
            suggestedFix,
            testGap,
            role,
            priority), null);
    }

    private static string RequiredSafe(
        JsonElement element,
        string property,
        int cap,
        int position,
        out AuditReportParseResult? error)
    {
        error = null;
        if (!element.TryGetProperty(property, out var value))
        {
            error = FindingSchema(position, $"'{property}' is required.");
            return string.Empty;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            error = FindingSchema(position, $"'{property}' must be a string.");
            return string.Empty;
        }

        var text = CapSafe(value.GetString(), cap);
        if (text.Trim().Length == 0)
        {
            error = FindingSchema(position, $"'{property}' must not be blank.");
            return string.Empty;
        }

        return text;
    }

    private static string OptionalSafe(
        JsonElement element,
        string property,
        int cap,
        int position,
        out AuditReportParseResult? error)
    {
        error = null;
        if (!element.TryGetProperty(property, out var value))
        {
            return string.Empty;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            error = FindingSchema(position, $"'{property}' must be a string.");
            return string.Empty;
        }

        return CapSafe(value.GetString(), cap);
    }

    private static AuditReportParseResult FindingSchema(int position, string detail) =>
        Schema($"Finding {position + 1} is invalid: {detail}");

    private static AuditReportParseResult Schema(string message) =>
        AuditReportParseResult.Failed(AuditReportErrorCode.InvalidSchema, message);

    /// <summary>Clean, redact, rescan and cap a field. A stubborn match is replaced entirely.</summary>
    private static string CapSafe(string? value, int maxBytes)
    {
        var cleaned = KnowledgeText.Clean(value);
        if (cleaned.Length == 0)
        {
            return string.Empty;
        }

        var redacted = KnowledgeSecretScanner.Redact(cleaned);
        if (KnowledgeSecretScanner.FindFinding(redacted) is not null)
        {
            redacted = "[redacted]";
        }

        return KnowledgeText.TakeUtf8Prefix(redacted, maxBytes);
    }

    private static string CapChars(string value, int maxChars) =>
        value.Length <= maxChars ? value : value[..maxChars];

    private static string FirstLine(string value)
    {
        var index = value.IndexOfAny(['\r', '\n']);
        return index < 0 ? value : value[..index];
    }

    private sealed record ExtractionResult(
        bool Succeeded,
        string? Json,
        AuditReportParseResult? Result)
    {
        public static ExtractionResult Ok(string json) => new(true, json, null);

        public static ExtractionResult Fail(AuditReportErrorCode error, string message) =>
            new(false, null, AuditReportParseResult.Failed(error, message));

        public static ExtractionResult None => new(false, null, null);
    }
}
