using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Knowledge;

/// <summary>Normalizes and hashes knowledge content before it is stored.</summary>
public static class KnowledgeContent
{
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex ControlCharacters = new(@"[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F]", RegexOptions.Compiled);
    private static readonly Regex ScriptBlocks = new(
        @"<script\b[^>]*>.*?</script\s*>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex StyleBlocks = new(
        @"<style\b[^>]*>.*?</style\s*>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex EmbedBlocks = new(
        @"<(?:iframe|object|embed)\b[^>]*>.*?</(?:iframe|object|embed)\s*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex HtmlComments = new(
        @"<!--.*?-->", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex EventAttributes = new(
        @"\son\w+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DangerousScheme = new(
        @"(?:javascript|vbscript)\s*:|data\s*:\s*text/html",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Lower-cases, trims and collapses whitespace in a title.</summary>
    public static string NormalizeTitle(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        return Whitespace.Replace(title.Trim().ToLowerInvariant(), " ");
    }

    /// <summary>
    /// Removes executable markup and control characters from markdown before storage. The result
    /// is capped at <see cref="KnowledgeLimits.MaxBodyLength"/>.
    /// </summary>
    public static string SanitizeMarkdown(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var text = body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        text = ScriptBlocks.Replace(text, string.Empty);
        text = StyleBlocks.Replace(text, string.Empty);
        text = EmbedBlocks.Replace(text, string.Empty);
        text = HtmlComments.Replace(text, string.Empty);
        text = EventAttributes.Replace(text, string.Empty);
        text = DangerousScheme.Replace(text, string.Empty);
        text = ControlCharacters.Replace(text, string.Empty);
        text = text.Trim();

        if (text.Length > KnowledgeLimits.MaxBodyLength)
        {
            throw new KnowledgeValidationException(
                $"Knowledge body exceeds the {KnowledgeLimits.MaxBodyLength} character limit.");
        }

        return text;
    }

    /// <summary>Trims, de-duplicates and caps tags. An empty tag is removed.</summary>
    public static List<string> NormalizeTags(IEnumerable<string>? tags)
    {
        var normalized = new List<string>();
        foreach (var tag in tags ?? [])
        {
            var value = tag.Trim();
            if (value.Length == 0)
            {
                continue;
            }

            if (value.Length > KnowledgeLimits.MaxTagLength)
            {
                throw new KnowledgeValidationException(
                    $"A tag exceeds the {KnowledgeLimits.MaxTagLength} character limit.");
            }

            if (!normalized.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                normalized.Add(value);
            }
        }

        if (normalized.Count > KnowledgeLimits.MaxTags)
        {
            throw new KnowledgeValidationException(
                $"A knowledge entry may have at most {KnowledgeLimits.MaxTags} tags.");
        }

        return normalized;
    }

    /// <summary>SHA-256 over the normalized title, sanitized body and normalized tags.</summary>
    public static string ComputeHash(string normalizedTitle, string body, IEnumerable<string> tags)
    {
        var payload = new StringBuilder()
            .Append(normalizedTitle)
            .Append('\n')
            .Append(body)
            .Append('\n')
            .AppendJoin('\n', tags.Select(tag => tag.Trim().ToLowerInvariant()))
            .ToString();

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }
}
