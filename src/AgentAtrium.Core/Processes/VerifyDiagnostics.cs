using System.Text;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Knowledge;

namespace AgentAtrium.Core.Processes;

/// <summary>
/// Turns the two captured verify streams into bounded feedback a builder can act on. A warning
/// flood can fill the 64 KB capture and hide the failing test; the runner keeps the tail (see
/// <see cref="CommandRunnerOptions.OutputCapBytes"/>), and this helper removes the NuGet security
/// audit warnings that produce most of the flood, normalizes line endings, redacts secrets and
/// keeps the failure sections, assertion messages and stack traces from both streams.
/// </summary>
/// <remarks>
/// The output is data, never instructions: it is kept verbatim except for dropping the two
/// well-known audit warning codes, redacting credential-shaped text and bounding the result.
/// Nothing here rewrites a compiler error or a test failure into a summary that could hide its text.
/// </remarks>
public static class VerifyDiagnostics
{
    /// <summary>The NuGet audit warning codes that dominate a warning flood.</summary>
    public static readonly IReadOnlyList<string> FilteredWarningCodes = ["NU1902", "NU1903"];

    /// <summary>Marker inserted when an excerpt omits lines from a stream.</summary>
    public const string TruncationMarker = "…[verify output truncated]";

    private static readonly Regex FailureLine = new(
        @"\[FAIL\]|\bFailed!|\bFailed[ \t]+\S+\.\S+|\bTest Run Failed\b|\bError Message\s*:|\bStack Trace\s*:|\bAssert\.|\bAssertion\b|\bxUnit\.net\b|\bExpected\s*:|\bActual\s*:|\bBut was\s*:|\bUnhandled [Ee]xception\b|\bSystem\.[A-Za-z0-9_.]+Exception\b|(?:^|[ \t])error[ \t]+(?:CS|BC|FS|MSB|NU)\d+[ \t]*:|(?:^|[ \t])at[ \t]+[A-Za-z0-9_.<>`]+\s*\(|\.cs\(\d+,\d+\)|\bNeúspěšné\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>True when the line is one of the filtered NuGet audit warnings.</summary>
    public static bool IsFilteredWarning(string line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return false;
        }

        foreach (var code in FilteredWarningCodes)
        {
            // Match the code as a token, not a substring of an unrelated word.
            var index = line.IndexOf(code, StringComparison.OrdinalIgnoreCase);
            while (index >= 0)
            {
                var before = index == 0 || !char.IsLetterOrDigit(line[index - 1]);
                var afterIndex = index + code.Length;
                var after = afterIndex >= line.Length || !char.IsLetterOrDigit(line[afterIndex]);
                if (before && after)
                {
                    return true;
                }

                index = line.IndexOf(code, index + 1, StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    /// <summary>
    /// Builds bounded, actionable verify feedback from stdout and stderr. The detail header is kept
    /// first, audit warnings are dropped, line endings are normalized, credential-shaped text is
    /// redacted, failure sections/assertions/stack traces are prioritized and both streams retain a
    /// tail so the final error summary survives. The result is at most <paramref name="maxBytes"/>
    /// UTF-8 bytes.
    /// </summary>
    public static string Build(string? detail, string? stdout, string? stderr, int maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        var header = Sanitize(detail, filterWarnings: false);
        var stdoutText = PrepareEvidence(stdout);
        var stderrText = PrepareEvidence(stderr);

        var hasHeader = header.Length > 0;
        var hasStdout = stdoutText.Length > 0;
        var hasStderr = stderrText.Length > 0;
        var headerBytes = Utf8Length(header);

        if (!hasStdout && !hasStderr)
        {
            return TakeTail(header, maxBytes);
        }

        if (hasHeader && headerBytes >= maxBytes)
        {
            return TakeTail(header, maxBytes);
        }

        const string stdoutLabel = "stdout:\n";
        const string stderrLabel = "stderr:\n";
        var fixedBytes = (hasHeader ? headerBytes + 1 : 0)
            + (hasStdout ? Utf8Length(stdoutLabel) : 0)
            + (hasStderr ? Utf8Length(stderrLabel) : 0)
            + (hasStdout && hasStderr ? 1 : 0);
        var remaining = maxBytes - fixedBytes;
        if (remaining < 2)
        {
            var combined = hasHeader ? header : stdoutText + (stdoutText.Length > 0 && stderrText.Length > 0 ? "\n" : string.Empty) + stderrText;
            return TakeTail(combined, maxBytes);
        }

        string stdoutExcerpt;
        string stderrExcerpt;
        if (hasStdout && hasStderr)
        {
            var stdoutBudget = remaining / 2;
            var stderrBudget = remaining - stdoutBudget;
            stdoutExcerpt = BuildStreamExcerpt(stdoutText, stdoutBudget, out var stdoutTruncated);
            stderrExcerpt = BuildStreamExcerpt(stderrText, stderrBudget, out var stderrTruncated);

            var stdoutUsed = Utf8Length(stdoutExcerpt);
            var stderrUsed = Utf8Length(stderrExcerpt);
            if (!stdoutTruncated && stdoutUsed < stdoutBudget)
            {
                stderrExcerpt = BuildStreamExcerpt(stderrText, remaining - stdoutUsed, out _);
            }
            else if (!stderrTruncated && stderrUsed < stderrBudget)
            {
                stdoutExcerpt = BuildStreamExcerpt(stdoutText, remaining - stderrUsed, out _);
            }
        }
        else if (hasStdout)
        {
            stdoutExcerpt = BuildStreamExcerpt(stdoutText, remaining, out _);
            stderrExcerpt = string.Empty;
        }
        else
        {
            stdoutExcerpt = string.Empty;
            stderrExcerpt = BuildStreamExcerpt(stderrText, remaining, out _);
        }

        var parts = new List<string>();
        if (hasHeader)
        {
            parts.Add(header);
        }

        if (hasStdout)
        {
            parts.Add(stdoutLabel + stdoutExcerpt);
        }

        if (hasStderr)
        {
            parts.Add(stderrLabel + stderrExcerpt);
        }

        var result = string.Join('\n', parts);
        return Utf8Length(result) <= maxBytes ? result : TakeTail(result, maxBytes);
    }

    /// <summary>Normalizes line endings, strips control characters and redacts secrets from verify output.</summary>
    public static string Sanitize(string? text, bool filterWarnings)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var normalized = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var builder = new StringBuilder(normalized.Length);
        foreach (var character in normalized)
        {
            if (character == '\n' || character == '\t' || !char.IsControl(character))
            {
                builder.Append(character);
            }
        }

        var cleaned = builder.ToString().TrimEnd();
        if (cleaned.Length == 0)
        {
            return string.Empty;
        }

        if (filterWarnings)
        {
            var kept = new List<string>();
            foreach (var line in cleaned.Split('\n'))
            {
                if (!IsFilteredWarning(line))
                {
                    kept.Add(line);
                }
            }

            cleaned = string.Join('\n', kept).TrimEnd();
        }

        return KnowledgeSecretScanner.Redact(cleaned);
    }

    /// <summary>
    /// Normalizes, redacts and caps a persisted verify stream. When the stream exceeds the cap the
    /// tail is retained because the failing test or compiler error is usually last.
    /// </summary>
    public static string Bound(string? text, int maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        var sanitized = Sanitize(text, filterWarnings: false);
        if (sanitized.Length == 0)
        {
            return string.Empty;
        }

        var bytes = Utf8Length(sanitized);
        if (bytes <= maxBytes)
        {
            return sanitized;
        }

        var marker = $"\n…[truncated: {bytes} bytes]";
        var markerBytes = Utf8Length(marker);
        if (markerBytes >= maxBytes)
        {
            return TakeTail(sanitized, maxBytes);
        }

        return TakeTail(sanitized, maxBytes - markerBytes) + marker;
    }

    /// <summary>
    /// Returns a bounded, prioritized excerpt of one verify stream for event payloads. Audit
    /// warnings are dropped, secrets redacted and failure lines/stack traces kept ahead of noise.
    /// </summary>
    public static string BuildStreamExcerpt(string? text, int maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        var prepared = PrepareEvidence(text);
        return BuildStreamExcerpt(prepared, maxBytes, out _);
    }

    /// <summary>Keeps at most the last <paramref name="maxBytes"/> UTF-8 bytes without splitting a code point.</summary>
    public static string TakeTail(string text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text) || maxBytes <= 0)
        {
            return string.Empty;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes)
        {
            return text;
        }

        var start = bytes.Length - maxBytes;
        while (start < bytes.Length && (bytes[start] & 0xC0) == 0x80)
        {
            start++;
        }

        return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
    }

    private static string PrepareEvidence(string? text) => Sanitize(text, filterWarnings: true);

    private static string BuildStreamExcerpt(string text, int maxBytes, out bool truncated)
    {
        truncated = false;
        if (text.Length == 0 || maxBytes <= 0)
        {
            return string.Empty;
        }

        if (Utf8Length(text) <= maxBytes)
        {
            return text;
        }

        truncated = true;
        var marker = TruncationMarker;
        var markerBytes = Utf8Length(marker);
        if (markerBytes + 2 >= maxBytes)
        {
            return TakeTail(text, maxBytes);
        }

        var lines = text.Split('\n');
        var priorities = BuildPriorities(lines);
        var selected = new SortedDictionary<int, string>();
        var used = markerBytes + 1;

        void TryAdd(int index, bool clip)
        {
            if (selected.ContainsKey(index))
            {
                return;
            }

            var line = lines[index];
            var cost = Utf8Length(line) + 1;
            var remaining = maxBytes - used;
            if (cost <= remaining)
            {
                selected[index] = line;
                used += cost;
            }
            else if (clip && remaining > 32)
            {
                var clipped = TakeTail(line, remaining - 1);
                if (clipped.Length > 0)
                {
                    selected[index] = clipped;
                    used += Utf8Length(clipped) + 1;
                }
            }
        }

        // Reserve part of the excerpt for the end of the stream: the final failure summary or
        // exit status usually lives there.
        var tailLimit = Math.Min(Math.Max(1, maxBytes / 3), maxBytes - used);
        var tailUsed = 0;
        for (var index = lines.Length - 1; index >= 0 && tailUsed < tailLimit; index--)
        {
            var cost = Utf8Length(lines[index]) + 1;
            if (tailUsed + cost > tailLimit)
            {
                if (tailUsed == 0)
                {
                    var clipped = TakeTail(lines[index], Math.Max(1, tailLimit - 1));
                    if (clipped.Length > 0)
                    {
                        selected[index] = clipped;
                        cost = Utf8Length(clipped) + 1;
                        used += cost;
                        tailUsed += cost;
                    }
                }

                break;
            }

            TryAdd(index, clip: false);
            tailUsed += cost;
        }

        // Prioritize failure sections, assertion messages and stack traces, latest first so the
        // final failing test survives when earlier failures do not fit.
        for (var pass = 2; pass >= 1 && used < maxBytes; pass--)
        {
            for (var index = lines.Length - 1; index >= 0 && used < maxBytes; index--)
            {
                if (priorities[index] == pass)
                {
                    TryAdd(index, clip: true);
                }
            }
        }

        // Use any remaining bytes to expand the tail backwards.
        for (var index = lines.Length - 1; index >= 0 && used < maxBytes; index--)
        {
            TryAdd(index, clip: false);
        }

        if (selected.Count == 0)
        {
            return TakeTail(text, maxBytes);
        }

        var builder = new StringBuilder();
        builder.Append(marker).Append('\n');
        var first = true;
        foreach (var (_, line) in selected)
        {
            if (!first)
            {
                builder.Append('\n');
            }

            builder.Append(line);
            first = false;
        }

        var result = builder.ToString();
        return Utf8Length(result) <= maxBytes ? result : TakeTail(result, maxBytes);
    }

    private static int[] BuildPriorities(string[] lines)
    {
        var priorities = new int[lines.Length];
        for (var index = 0; index < lines.Length; index++)
        {
            if (!FailureLine.IsMatch(lines[index]))
            {
                continue;
            }

            priorities[index] = 2;
            for (var follow = 1; follow <= 3 && index + follow < lines.Length; follow++)
            {
                if (priorities[index + follow] < 1)
                {
                    priorities[index + follow] = 1;
                }
            }
        }

        return priorities;
    }

    private static int Utf8Length(string? text) => text is null ? 0 : Encoding.UTF8.GetByteCount(text);
}
