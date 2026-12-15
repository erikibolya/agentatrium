using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The small, server-side Markdown subset the knowledge pages render. Raw HTML is escaped before
/// any markup is applied, images never become &lt;img&gt; elements, and links are restricted to
/// http, https, mailto and relative paths that start with a single slash. No client-side parser and
/// no third-party Markdown dependency is involved.
/// </summary>
public static partial class KnowledgeMarkdown
{
    private static readonly HtmlEncoder Encoder = HtmlEncoder.Default;

    [GeneratedRegex(@"!\[([^\]]*)\]\(([^)\s]+)\)", RegexOptions.Compiled)]
    private static partial Regex ImagePattern();

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)\s]+)\)", RegexOptions.Compiled)]
    private static partial Regex LinkPattern();

    [GeneratedRegex(@"\*\*([^*]+)\*\*", RegexOptions.Compiled)]
    private static partial Regex BoldPattern();

    [GeneratedRegex(@"(?<!\*)\*([^*\n]+)\*(?!\*)", RegexOptions.Compiled)]
    private static partial Regex ItalicPattern();

    /// <summary>Escaped, sanitized HTML for a knowledge body. Never returns raw user HTML.</summary>
    public static string ToHtml(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return string.Empty;
        }

        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var html = new StringBuilder();
        var index = 0;

        while (index < lines.Length)
        {
            var line = lines[index];
            var trimmed = line.TrimStart();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                var language = trimmed[3..].Trim();
                var code = new StringBuilder();
                index++;
                while (index < lines.Length && !lines[index].TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    code.AppendLine(lines[index]);
                    index++;
                }

                if (index < lines.Length)
                {
                    index++;
                }

                var languageClass = language.Length == 0
                    ? string.Empty
                    : $" class=\"language-{Encoder.Encode(SanitizeToken(language))}\"";
                html.Append("<pre><code").Append(languageClass).Append('>')
                    .Append(Encoder.Encode(code.ToString().TrimEnd('\n')))
                    .Append("</code></pre>");
                continue;
            }

            if (string.IsNullOrWhiteSpace(trimmed))
            {
                index++;
                continue;
            }

            if (TryHeading(trimmed, out var level, out var heading))
            {
                html.Append("<h").Append(level).Append('>')
                    .Append(Inline(heading))
                    .Append("</h").Append(level).Append('>');
                index++;
                continue;
            }

            if (IsHorizontalRule(trimmed))
            {
                html.Append("<hr />");
                index++;
                continue;
            }

            if (IsTableHeader(lines, index))
            {
                index = RenderTable(lines, index, html);
                continue;
            }

            if (trimmed.StartsWith("> ", StringComparison.Ordinal) ||
                trimmed.Equals(">", StringComparison.Ordinal))
            {
                html.Append("<blockquote><p>")
                    .Append(Inline(trimmed.Length > 1 ? trimmed[1..].TrimStart() : string.Empty))
                    .Append("</p></blockquote>");
                index++;
                continue;
            }

            if (TryListItem(trimmed, out var ordered, out var itemText))
            {
                var tag = ordered ? "ol" : "ul";
                html.Append('<').Append(tag).Append('>');
                while (index < lines.Length && TryListItem(lines[index].TrimStart(), out var itemOrdered, out var text) &&
                       itemOrdered == ordered)
                {
                    html.Append("<li>").Append(Inline(text)).Append("</li>");
                    index++;
                }

                html.Append("</").Append(tag).Append('>');
                continue;
            }

            var paragraph = new StringBuilder();
            while (index < lines.Length)
            {
                var current = lines[index].TrimStart();
                if (string.IsNullOrWhiteSpace(current) ||
                    current.StartsWith("```", StringComparison.Ordinal) ||
                    TryHeading(current, out _, out _) ||
                    IsHorizontalRule(current) ||
                    current.StartsWith("> ", StringComparison.Ordinal) ||
                    TryListItem(current, out _, out _))
                {
                    break;
                }

                if (paragraph.Length > 0)
                {
                    paragraph.Append(' ');
                }

                paragraph.Append(current.Trim());
                index++;
            }

            if (paragraph.Length > 0)
            {
                html.Append("<p>").Append(Inline(paragraph.ToString())).Append("</p>");
            }
        }

        return html.ToString();
    }

    /// <summary>Plain-text excerpt source: Markdown syntax is removed, never rendered.</summary>
    public static string ToPlainText(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return string.Empty;
        }

        var text = ImagePattern().Replace(markdown, "$1");
        text = LinkPattern().Replace(text, "$1");
        text = text.Replace("**", string.Empty, StringComparison.Ordinal)
            .Replace("__", string.Empty, StringComparison.Ordinal);
        text = text.Replace("```", " ", StringComparison.Ordinal);
        var plain = new StringBuilder();
        foreach (var rawLine in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                plain.Append(' ');
                continue;
            }

            line = line.TrimStart('#', '>', '-', '*', '+', ' ');
            line = TrimOrderedListMarker(line);
            if (IsHorizontalRule(rawLine.Trim()))
            {
                continue;
            }

            plain.Append(line).Append(' ');
        }

        return Regex.Replace(plain.ToString(), @"\s+", " ").Trim();
    }

    private static string Inline(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var output = new StringBuilder();
        var index = 0;
        while (index < text.Length)
        {
            var tick = text.IndexOf('`', index);
            if (tick < 0)
            {
                output.Append(InlineText(text[index..]));
                break;
            }

            output.Append(InlineText(text[index..tick]));
            var close = text.IndexOf('`', tick + 1);
            if (close < 0)
            {
                output.Append(InlineText(text[tick..]));
                break;
            }

            output.Append("<code>")
                .Append(Encoder.Encode(text[(tick + 1)..close]))
                .Append("</code>");
            index = close + 1;
        }

        return output.ToString();
    }

    private static string InlineText(string text)
    {
        var output = new StringBuilder();
        var position = 0;
        while (position < text.Length)
        {
            var image = ImagePattern().Match(text, position);
            var link = LinkPattern().Match(text, position);
            var next = FirstMatch(image, link, position);
            if (next is null)
            {
                output.Append(Emphasis(text[position..]));
                break;
            }

            output.Append(Emphasis(text[position..next.Value.Index]));
            output.Append(next.Value.IsImage
                ? RenderLink(next.Value.Label, next.Value.Url, next.Value.Label)
                : RenderLink(next.Value.Label, next.Value.Url, next.Value.Label));
            position = next.Value.Index + next.Value.Length;
        }

        return output.ToString();
    }

    private readonly record struct InlineMatch(int Index, int Length, string Label, string Url, bool IsImage);

    private static InlineMatch? FirstMatch(Match image, Match link, int start)
    {
        var hasImage = image.Success && image.Index >= start;
        var hasLink = link.Success && link.Index >= start;
        if (!hasImage && !hasLink)
        {
            return null;
        }

        if (hasImage && (!hasLink || image.Index <= link.Index))
        {
            return new InlineMatch(image.Index, image.Length, image.Groups[1].Value, image.Groups[2].Value, true);
        }

        return new InlineMatch(link.Index, link.Length, link.Groups[1].Value, link.Groups[2].Value, false);
    }

    private static string Emphasis(string text)
    {
        var encoded = Encoder.Encode(text);
        encoded = BoldPattern().Replace(encoded, "<strong>$1</strong>");
        encoded = ItalicPattern().Replace(encoded, "<em>$1</em>");
        return encoded;
    }

    private static string RenderLink(string label, string url, string? imageAlt)
    {
        if (!IsAllowedUrl(url))
        {
            return Encoder.Encode(imageAlt ?? label);
        }

        var external = url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                       url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        var attributes = external
            ? " target=\"_blank\" rel=\"noopener noreferrer\""
            : string.Empty;
        return $"<a href=\"{Encoder.Encode(url)}\"{attributes}>{Encoder.Encode(label)}</a>";
    }

    /// <summary>Only http, https, mailto and single-slash relative links are allowed.</summary>
    public static bool IsAllowedUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var value = url.Trim();
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return value.StartsWith('/') && !value.StartsWith("//", StringComparison.Ordinal);
    }

    private static bool TryHeading(string line, out int level, out string text)
    {
        level = 0;
        text = string.Empty;
        var count = 0;
        while (count < line.Length && count < 6 && line[count] == '#')
        {
            count++;
        }

        if (count == 0 || count >= line.Length || line[count] != ' ')
        {
            return false;
        }

        level = count;
        text = line[(count + 1)..].Trim();
        return true;
    }

    private static bool TryListItem(string line, out bool ordered, out string text)
    {
        ordered = false;
        text = string.Empty;
        if (line.Length >= 2 && (line[0] == '-' || line[0] == '*' || line[0] == '+') && line[1] == ' ')
        {
            text = line[2..].Trim();
            return true;
        }

        var digits = 0;
        while (digits < line.Length && char.IsAsciiDigit(line[digits]))
        {
            digits++;
        }

        if (digits > 0 && digits + 1 < line.Length && line[digits] == '.' && line[digits + 1] == ' ')
        {
            ordered = true;
            text = line[(digits + 2)..].Trim();
            return true;
        }

        return false;
    }

    private static string TrimOrderedListMarker(string line)
    {
        var digits = 0;
        while (digits < line.Length && char.IsAsciiDigit(line[digits]))
        {
            digits++;
        }

        return digits > 0 && digits + 1 < line.Length && line[digits] == '.' && line[digits + 1] == ' '
            ? line[(digits + 2)..]
            : line;
    }

    private static bool IsHorizontalRule(string line)
    {
        var trimmed = line.Trim();
        return trimmed.Length >= 3 &&
               (trimmed.All(character => character == '-') ||
                trimmed.All(character => character == '*') ||
                trimmed.All(character => character == '_'));
    }

    private static bool IsTableHeader(string[] lines, int index)
    {
        if (index + 1 >= lines.Length || !lines[index].Contains('|', StringComparison.Ordinal))
        {
            return false;
        }

        var separator = lines[index + 1].Trim();
        return separator.Contains('|', StringComparison.Ordinal) &&
               separator.Replace("|", string.Empty, StringComparison.Ordinal)
                   .Replace(":", string.Empty, StringComparison.Ordinal)
                   .Replace("-", string.Empty, StringComparison.Ordinal)
                   .Trim().Length == 0;
    }

    private static int RenderTable(string[] lines, int index, StringBuilder html)
    {
        html.Append("<table><thead><tr>");
        foreach (var cell in SplitRow(lines[index]))
        {
            html.Append("<th>").Append(Inline(cell)).Append("</th>");
        }

        html.Append("</tr></thead><tbody>");
        index += 2;
        while (index < lines.Length && lines[index].Contains('|', StringComparison.Ordinal))
        {
            html.Append("<tr>");
            foreach (var cell in SplitRow(lines[index]))
            {
                html.Append("<td>").Append(Inline(cell)).Append("</td>");
            }

            html.Append("</tr>");
            index++;
        }

        html.Append("</tbody></table>");
        return index;
    }

    private static IEnumerable<string> SplitRow(string line)
    {
        var trimmed = line.Trim().Trim('|');
        return trimmed.Split('|').Select(cell => cell.Trim());
    }

    private static string SanitizeToken(string token) =>
        new(token.Where(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_').ToArray());

    /// <summary>Human-readable preview text decoded from an already-sanitized fragment.</summary>
    public static string Decode(string html) => WebUtility.HtmlDecode(html);
}
