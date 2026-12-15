using System.Text;

namespace AgentAtrium.Core.Processes;

/// <summary>
/// Turns the two captured verify streams into feedback a builder can act on. A warning flood can
/// fill the 64 KB capture and hide the failing test; the runner keeps the tail (see
/// <see cref="CommandRunnerOptions.OutputCapBytes"/>), and this helper removes the NuGet security
/// audit warnings that produce most of the flood and prefers the error summary lines.
/// </summary>
/// <remarks>
/// The output is data, never instructions: it is kept verbatim except for dropping the two
/// well-known audit warning codes and bounding the result. Nothing here rewrites a compiler error
/// or a test failure into a summary that could hide its text.
/// </remarks>
public static class VerifyDiagnostics
{
    /// <summary>The NuGet audit warning codes that dominate a warning flood.</summary>
    public static readonly IReadOnlyList<string> FilteredWarningCodes = ["NU1902", "NU1903"];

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
    /// Builds bounded verify feedback from stdout and stderr. Audit warnings are dropped, the
    /// failure detail is kept first, and the combined evidence keeps the tail so the final error
    /// summary survives. The result is at most <paramref name="maxBytes"/> UTF-8 bytes.
    /// </summary>
    public static string Build(string? detail, string? stdout, string? stderr, int maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        var summary = string.IsNullOrWhiteSpace(detail) ? null : detail.TrimEnd();
        var evidence = new List<string>();
        AppendFiltered(evidence, stdout);
        AppendFiltered(evidence, stderr);
        var evidenceText = string.Join('\n', evidence);

        if (summary is null)
        {
            return TakeTail(evidenceText, maxBytes);
        }

        var summaryBytes = Encoding.UTF8.GetByteCount(summary) + 1;
        if (evidenceText.Length == 0)
        {
            return TakeTail(summary, maxBytes);
        }

        if (summaryBytes >= maxBytes)
        {
            return TakeTail(summary, maxBytes);
        }

        // Keep the error summary even when the evidence is a non-NuGet warning flood, and give
        // the remaining budget to the tail of the evidence so the final failing test survives.
        var tail = TakeTail(evidenceText, maxBytes - summaryBytes);
        return tail.Length == 0 ? summary : summary + "\n" + tail;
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

    private static void AppendFiltered(List<string> target, string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (IsFilteredWarning(raw))
            {
                continue;
            }

            target.Add(raw);
        }
    }
}
