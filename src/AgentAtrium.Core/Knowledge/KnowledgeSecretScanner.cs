using System.Text;
using System.Text.RegularExpressions;

namespace AgentAtrium.Core.Knowledge;

/// <summary>
/// Refuses documents that look like they contain credentials. Knowledge is injected into prompts
/// and persisted as evidence, so a secret must never enter that lane. The scan is intentionally
/// conservative: it matches concrete credential shapes, not the words alone.
/// </summary>
public static partial class KnowledgeSecretScanner
{
    private static readonly (string Name, Regex Pattern)[] Patterns =
    [
        ("private key", PrivateKeyRegex()),
        ("password assignment", PasswordAssignmentRegex()),
        ("api key assignment", ApiKeyAssignmentRegex()),
        ("bearer token", BearerTokenRegex()),
        ("AWS access key", AwsAccessKeyRegex()),
        ("GitHub token", GitHubTokenRegex())
    ];

    /// <summary>Returns the matched credential kind, or null when the body is clean.</summary>
    public static string? Scan(string? body)
    {
        if (string.IsNullOrEmpty(body))
        {
            return null;
        }

        foreach (var (name, pattern) in Patterns)
        {
            if (pattern.IsMatch(body))
            {
                return name;
            }
        }

        return null;
    }

    [GeneratedRegex(@"-----BEGIN (?:RSA |EC |OPENSSH |DSA )?PRIVATE KEY-----",
        RegexOptions.CultureInvariant)]
    private static partial Regex PrivateKeyRegex();

    [GeneratedRegex(@"(?im)^\s*(?:password|passwd|pwd|secret)\s*[:=]\s*\S{3,}",
        RegexOptions.CultureInvariant)]
    private static partial Regex PasswordAssignmentRegex();

    [GeneratedRegex(@"(?im)^\s*(?:api[_-]?key|access[_-]?key|client[_-]?secret|auth[_-]?token|token)\s*[:=]\s*\S{8,}",
        RegexOptions.CultureInvariant)]
    private static partial Regex ApiKeyAssignmentRegex();

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9\-._~+/]{20,}=*", RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.CultureInvariant)]
    private static partial Regex AwsAccessKeyRegex();

    [GeneratedRegex(@"\bgh[pousr]_[A-Za-z0-9]{20,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex GitHubTokenRegex();
}

/// <summary>
/// Text helpers for the prompt lane. Bodies are normalized to plain text: control characters are
/// removed and the content is fenced so it cannot close the surrounding markdown block.
/// </summary>
public static class KnowledgeText
{
    /// <summary>Strips NUL and other control characters except tab and newline.</summary>
    public static string Clean(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (character == '\r')
            {
                continue;
            }

            if (character == '\n' || character == '\t' || !char.IsControl(character))
            {
                builder.Append(character);
            }
        }

        return builder.ToString().Trim();
    }

    /// <summary>Returns the text truncated to at most <paramref name="maxBytes"/> UTF-8 bytes on a codepoint boundary.</summary>
    public static string TakeUtf8Prefix(string value, int maxBytes)
    {
        if (maxBytes <= 0 || value.Length == 0)
        {
            return string.Empty;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length <= maxBytes)
        {
            return value;
        }

        var length = maxBytes;
        while (length > 0 && (bytes[length] & 0xC0) == 0x80)
        {
            length--;
        }

        return Encoding.UTF8.GetString(bytes, 0, length);
    }

    /// <summary>UTF-8 byte count, the unit the caps use.</summary>
    public static int Utf8Length(string? value) => value is null ? 0 : Encoding.UTF8.GetByteCount(value);

    /// <summary>Returns a fence longer than any backtick run so fenced content cannot escape.</summary>
    public static string FenceFor(string content)
    {
        var longest = 0;
        var current = 0;
        foreach (var character in content)
        {
            if (character == '`')
            {
                current++;
                longest = Math.Max(longest, current);
            }
            else
            {
                current = 0;
            }
        }

        return new string('`', Math.Max(3, longest + 1));
    }
}
