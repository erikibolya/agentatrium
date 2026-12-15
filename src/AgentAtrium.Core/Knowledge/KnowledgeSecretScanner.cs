using System.Text;
using System.Text.RegularExpressions;

namespace AgentAtrium.Core.Knowledge;

/// <summary>
/// Refuses documents that look like they contain credentials or private addresses. Knowledge is
/// injected into prompts and persisted as evidence, so a secret must never enter that lane. The
/// scan is intentionally conservative: a false positive only means the author must rephrase, while
/// a false negative would persist a secret in the knowledge base.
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
        ("GitHub token", GitHubTokenRegex()),
        ("API secret key", ApiSecretKeyRegex()),
        ("Slack token", SlackTokenRegex()),
        ("Google API key", GoogleApiKeyRegex()),
        ("JSON web token", JwtRegex()),
        ("credential assignment", CredentialAssignmentRegex()),
        ("private URL", PrivateUrlRegex()),
        ("private URL", PrivateHostUrlRegex()),
        ("private URL", FileUrlRegex()),
        ("URL with credentials", CredentialUrlRegex()),
        ("private key", OpenSshPrivateKeyRegex())
    ];

    /// <summary>Returns the matched credential kind, or null when the body is clean.</summary>
    public static string? Scan(string? body) => FindFinding(body);

    /// <summary>Returns the matched rule label, or null when the text is clean.</summary>
    public static string? FindFinding(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        foreach (var (name, pattern) in Patterns)
        {
            if (pattern.IsMatch(text))
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>
    /// Replaces every credential-shaped match with a short redaction marker. The scanner is
    /// intentionally conservative; redacting a private URL may make evidence less specific, but a
    /// persisted secret is never acceptable. The result is rescanned by the caller when it must be
    /// proven clean.
    /// </summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var redacted = text;
        foreach (var (name, pattern) in Patterns)
        {
            redacted = pattern.Replace(redacted, $"[redacted {name}]");
        }

        return redacted;
    }

    /// <summary>Throws <see cref="KnowledgeSecretException"/> when any field carries a finding.</summary>
    public static void EnsureSafe(params string?[] fields)
    {
        foreach (var field in fields)
        {
            var finding = FindFinding(field);
            if (finding is not null)
            {
                throw new KnowledgeSecretException(
                    $"Knowledge content was rejected because it contains a possible {finding}.");
            }
        }
    }

    [GeneratedRegex(@"-----BEGIN (?:RSA |EC |OPENSSH |DSA )?PRIVATE KEY-----",
        RegexOptions.CultureInvariant)]
    private static partial Regex PrivateKeyRegex();

    [GeneratedRegex(@"-----BEGIN (?:[A-Z0-9]+ )?PRIVATE KEY-----",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex OpenSshPrivateKeyRegex();

    [GeneratedRegex(@"(?im)^\s*(?:password|passwd|pwd|secret)\s*[:=]\s*\S{3,}",
        RegexOptions.CultureInvariant)]
    private static partial Regex PasswordAssignmentRegex();

    [GeneratedRegex(@"(?im)^\s*(?:api[_-]?key|access[_-]?key|client[_-]?secret|auth[_-]?token|token)\s*[:=]\s*\S{8,}",
        RegexOptions.CultureInvariant)]
    private static partial Regex ApiKeyAssignmentRegex();

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9\-._~+/]{12,}=*",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.CultureInvariant)]
    private static partial Regex AwsAccessKeyRegex();

    [GeneratedRegex(@"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9]{20,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex ApiSecretKeyRegex();

    [GeneratedRegex(@"\bxox[baprs]-[A-Za-z0-9-]{10,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex SlackTokenRegex();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z\-_]{35}\b", RegexOptions.CultureInvariant)]
    private static partial Regex GoogleApiKeyRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(
        @"\b(?:api[_-]?key|secret|token|password|passwd|client[_-]?secret|access[_-]?key|private[_-]?key)\b\s*[:=]\s*[""']?[A-Za-z0-9\-_.~+/]{8,}",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CredentialAssignmentRegex();

    [GeneratedRegex(
        @"\b(?:https?|ftp)://(?:localhost|127\.0\.0\.1|0\.0\.0\.0|10\.\d{1,3}\.\d{1,3}\.\d{1,3}|192\.168\.\d{1,3}\.\d{1,3}|172\.(?:1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3})(?::\d+)?(?:[/?#]\S*)?",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PrivateUrlRegex();

    [GeneratedRegex(@"\bhttps?://[^\s/]+\.(?:internal|local|lan|home|corp)(?::\d+)?(?:[/?#]\S*)?",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PrivateHostUrlRegex();

    [GeneratedRegex(@"\bfile://[^\s]+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex FileUrlRegex();

    [GeneratedRegex(@"\bhttps?://[^/\s:@]+:[^/\s@]+@[^\s]+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CredentialUrlRegex();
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

    /// <summary>
    /// Collapses every control character and run of whitespace to a single space. Prompt headings
    /// use this so a stored title can never open a new markdown section or impersonate an
    /// instruction block.
    /// </summary>
    public static string SingleLine(string? value)
    {
        var cleaned = Clean(value);
        if (cleaned.Length == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(cleaned.Length);
        var pendingSpace = false;
        foreach (var character in cleaned)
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
