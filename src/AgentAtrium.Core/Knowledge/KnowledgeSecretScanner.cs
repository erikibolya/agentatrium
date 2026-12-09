using System.Text.RegularExpressions;

namespace AgentAtrium.Core.Knowledge;

/// <summary>
/// Rejects content that looks like it would leak a credential, token or private address. This is
/// deliberately conservative: a false positive only means the author must rephrase, while a false
/// negative would persist a secret in the knowledge base.
/// </summary>
public static class KnowledgeSecretScanner
{
    private static readonly (Regex Pattern, string Label)[] Rules =
    [
        (new Regex(@"-----BEGIN (?:[A-Z0-9]+ )?PRIVATE KEY-----", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            "private key"),
        (new Regex(@"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})\b", RegexOptions.Compiled),
            "GitHub token"),
        (new Regex(@"\bsk-[A-Za-z0-9]{20,}\b", RegexOptions.Compiled), "API secret key"),
        (new Regex(@"\bxox[baprs]-[A-Za-z0-9-]{10,}\b", RegexOptions.Compiled), "Slack token"),
        (new Regex(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.Compiled), "AWS access key"),
        (new Regex(@"\bAIza[0-9A-Za-z\-_]{35}\b", RegexOptions.Compiled), "Google API key"),
        (new Regex(@"\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b", RegexOptions.Compiled),
            "JSON web token"),
        (new Regex(@"\bBearer\s+[A-Za-z0-9\-._~+/]{12,}=*", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            "bearer token"),
        (new Regex(
            @"\b(?:api[_-]?key|secret|token|password|passwd|client[_-]?secret|access[_-]?key|private[_-]?key)\b\s*[:=]\s*[""']?[A-Za-z0-9\-_.~+/]{8,}",
            RegexOptions.Compiled | RegexOptions.IgnoreCase),
            "credential assignment"),
        (new Regex(
            @"\b(?:https?|ftp)://(?:localhost|127\.0\.0\.1|0\.0\.0\.0|10\.\d{1,3}\.\d{1,3}\.\d{1,3}|192\.168\.\d{1,3}\.\d{1,3}|172\.(?:1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3})(?::\d+)?(?:[/?#]\S*)?",
            RegexOptions.Compiled | RegexOptions.IgnoreCase),
            "private URL"),
        (new Regex(
            @"\bhttps?://[^\s/]+\.(?:internal|local|lan|home|corp)(?::\d+)?(?:[/?#]\S*)?",
            RegexOptions.Compiled | RegexOptions.IgnoreCase),
            "private URL"),
        (new Regex(@"\bfile://[^\s]+", RegexOptions.Compiled | RegexOptions.IgnoreCase), "private URL"),
        (new Regex(@"\bhttps?://[^/\s:@]+:[^/\s@]+@[^\s]+", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            "URL with credentials")
    ];

    /// <summary>Returns the matched rule label, or null when the text is clean.</summary>
    public static string? FindFinding(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        foreach (var (pattern, label) in Rules)
        {
            if (pattern.IsMatch(text))
            {
                return label;
            }
        }

        return null;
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
}
