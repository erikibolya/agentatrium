using System.Text;
using System.Text.RegularExpressions;

namespace AgentAtrium.Core.Guidance;

/// <summary>
/// Normalizes the short note a human attaches to a retry before it is stored on the task or
/// rendered into the next run prompt.
/// </summary>
/// <remarks>
/// The note is advice, not a new task: it is trimmed, capped, stripped of control characters and
/// scrubbed of common credential shapes. The same normalization runs before persistence and again
/// before rendering, so a row written by an older build cannot leak a secret into a prompt.
/// </remarks>
public static partial class HumanGuidance
{
    /// <summary>The longest guidance note accepted from a human, in characters.</summary>
    public const int MaxLength = 2000;

    /// <summary>Replacement text for a detected credential.</summary>
    public const string Redacted = "[redacted]";

    [GeneratedRegex(
        @"(?i)(bearer\s+)[A-Za-z0-9._~+/=-]+",
        RegexOptions.CultureInvariant)]
    private static partial Regex BearerPattern();

    // The optional Basic/Bearer scheme keeps the readable scheme while redacting the value, so
    // "Authorization: Basic <base64>" does not leak the credential after the scheme word.
    [GeneratedRegex(
        @"(?i)((?:password|passwd|token|secret|api[\s_-]?key|authorization|credential)\s*[=:]\s*(?:(?:basic|bearer)\s+)?)[^\s,;""']+",
        RegexOptions.CultureInvariant)]
    private static partial Regex AssignmentPattern();

    [GeneratedRegex(
        @"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex AwsAccessKeyPattern();

    [GeneratedRegex(
        @"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex GitHubTokenPattern();

    [GeneratedRegex(
        @"\bsk-[A-Za-z0-9_-]{16,}\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex ProviderKeyPattern();

    [GeneratedRegex(
        @"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----",
        RegexOptions.CultureInvariant)]
    private static partial Regex PrivateKeyPattern();

    /// <summary>True when the raw note is longer than <see cref="MaxLength"/> after trimming.</summary>
    public static bool IsTooLong(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim().Length > MaxLength;

    /// <summary>
    /// True when the caller supplied something other than blank whitespace that normalizes to no
    /// readable text, for example a note made only of control characters. The retry surface must
    /// report this instead of silently dropping the note and retrying without it.
    /// </summary>
    public static bool IsUnusable(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Normalize(value) is null;

    /// <summary>
    /// Trims and sanitizes a note. Returns <c>null</c> for blank input so "no note" keeps the
    /// previous retry behavior. The result never contains detected credentials or control
    /// characters other than tabs and newlines.
    /// </summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = Cap(value.Trim());

        var text = normalized.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var builder = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            // Keep readable whitespace; drop NUL and every other control character.
            if (character == '\n' || character == '\t' || !char.IsControl(character))
            {
                builder.Append(character);
            }
        }

        var scrubbed = builder.ToString();
        scrubbed = PrivateKeyPattern().Replace(scrubbed, Redacted);
        scrubbed = BearerPattern().Replace(scrubbed, "$1" + Redacted);
        scrubbed = AssignmentPattern().Replace(scrubbed, "$1" + Redacted);
        scrubbed = AwsAccessKeyPattern().Replace(scrubbed, Redacted);
        scrubbed = GitHubTokenPattern().Replace(scrubbed, Redacted);
        scrubbed = ProviderKeyPattern().Replace(scrubbed, Redacted);

        // Redaction can expand a short credential marker ("token=a" becomes
        // "token=[redacted]"), so cap once more after scrubbing: the stored value must always fit
        // the documented limit and the 2000-character columns.
        var result = Cap(scrubbed.Trim());
        return result.Length == 0 ? null : result;
    }

    /// <summary>
    /// Keeps a value within <see cref="MaxLength"/> characters. The ellipsis that marks a
    /// truncation is part of the limit, so the result is never one character over the contract.
    /// </summary>
    private static string Cap(string text)
    {
        if (text.Length <= MaxLength)
        {
            return text;
        }

        return text[..(MaxLength - 1)].TrimEnd() + "…";
    }
}
