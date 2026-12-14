using System.Text;
using System.Text.RegularExpressions;

namespace AgentAtrium.Core.Design;

/// <summary>One actionable design validation problem.</summary>
public sealed record DesignValidationIssue(string Code, string Message);

/// <summary>
/// Treats every rendered design document as untrusted static content. A design variant may use
/// markup, Tailwind classes and inline SVG, but it may not run code, submit data, frame another
/// page, reload itself or reach any external origin.
/// </summary>
public static class DesignSecurityValidator
{
    private static readonly (Regex Pattern, string Code, string Label)[] HtmlRules =
    [
        (new Regex(@"<\s*script\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "script", "<script>"),
        (new Regex(@"<\s*iframe\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "iframe", "<iframe>"),
        (new Regex(@"<\s*object\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "object", "<object>"),
        (new Regex(@"<\s*embed\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "embed", "<embed>"),
        (new Regex(@"<\s*form\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "form", "<form>"),
        (new Regex(@"<\s*base\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "base", "<base>"),
        (
            // Only a refresh is a navigation vector. A charset/content-type meta is legitimate
            // static markup and must not be rejected as a redirect.
            new Regex(
                @"<\s*meta\b[^>]*http-equiv\s*=\s*[""']?\s*refresh\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "meta_refresh",
            "a <meta http-equiv=\"refresh\"> redirect"),
        (new Regex(@"\ssrcdoc\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "srcdoc", "the srcdoc attribute"),
        (new Regex(@"\son[a-z]{2,}\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "event_handler", "an inline on* event handler"),
        (new Regex(@"\b(?:javascript|vbscript)\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "javascript_url", "a javascript:/vbscript: URL"),
        (new Regex(@"data\s*:\s*text/html", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "data_html_url", "a data:text/html URL"),
        (
            new Regex(
                @"\b(?:href|src|action|formaction|poster|data|srcset|xlink:href|background)\s*=\s*[""']?\s*(?:https?:)?//",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "external_resource",
            "an external http(s) resource"),
        (
            // A same-origin absolute link (/tasks) or a Razor application-relative link (~/admin)
            // reaches a production route. Only relative preview assets such as assets/app.css are
            // part of the static variant.
            new Regex(
                @"\b(?:href|src|action|formaction|poster|data|srcset|xlink:href|background|cite|longdesc|usemap)\s*=\s*(?:[""']\s*)?(?:~/|/(?!/))",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "production_route",
            "a production-route URL"),
        (
            new Regex(@"url\(\s*[""']?\s*(?:https?:)?//", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "external_resource",
            "an external url(...) resource"),
        (new Regex(@"@import\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "external_import", "a CSS @import")
    ];

    private static readonly Regex StyleBlockPattern = new(
        @"<\s*style\b[^>]*>(?<css>.*?)<\s*/\s*style\s*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex StyleAttributePattern = new(
        @"\bstyle\s*=\s*(?<quote>[""'])(?<css>.*?)\k<quote>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly (Regex Pattern, string Code, string Label)[] CssRules =
    [
        (new Regex(@"@import\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "external_import", "a CSS @import"),
        (new Regex(@"url\(\s*[""']?\s*(?:https?:)?//", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "external_resource", "an external url(...) resource"),
        (
            // A stylesheet cannot opt into a production route either. Only relative preview
            // assets (assets/...) and data: content belong to a static variant.
            new Regex(
                @"url\(\s*[""']?\s*(?:~/|/(?!/))",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "production_route",
            "a production-route url(...)"),
        (new Regex(@"\bexpression\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "css_expression", "a CSS expression()"),
        (new Regex(@"\bbehavior\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "css_behavior", "a CSS behavior: binding"),
        (new Regex(@"\b(?:javascript|vbscript)\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "javascript_url", "a javascript:/vbscript: URL"),
        (new Regex(@"data\s*:\s*text/html", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "data_html_url", "a data:text/html URL")
    ];

    /// <summary>Validates one rendered HTML document against the security and size contract.</summary>
    public static IReadOnlyList<DesignValidationIssue> ValidateHtml(string? html, int maxBytes)
    {
        var issues = new List<DesignValidationIssue>();
        if (string.IsNullOrWhiteSpace(html))
        {
            issues.Add(new DesignValidationIssue("empty_document", "The rendered HTML is empty."));
            return issues;
        }

        AddSizeIssue(issues, "HTML", Encoding.UTF8.GetByteCount(html), maxBytes);
        AddRuleIssues(issues, html, HtmlRules, "HTML");

        // Inline CSS is part of the untrusted document: a <style> block or a style attribute
        // must obey the same external-resource and JavaScript rules as the external stylesheet.
        foreach (Match match in StyleBlockPattern.Matches(html))
        {
            AddRuleIssues(issues, match.Groups["css"].Value, CssRules, "inline stylesheet");
        }

        foreach (Match match in StyleAttributePattern.Matches(html))
        {
            AddRuleIssues(issues, match.Groups["css"].Value, CssRules, "inline style attribute");
        }

        return issues;
    }

    /// <summary>Validates one stylesheet against the security and size contract.</summary>
    public static IReadOnlyList<DesignValidationIssue> ValidateCss(string? css, int maxBytes)
    {
        var issues = new List<DesignValidationIssue>();
        if (string.IsNullOrWhiteSpace(css))
        {
            issues.Add(new DesignValidationIssue("empty_stylesheet", "The rendered stylesheet is empty."));
            return issues;
        }

        AddSizeIssue(issues, "stylesheet", Encoding.UTF8.GetByteCount(css), maxBytes);
        AddRuleIssues(issues, css, CssRules, "stylesheet");
        return issues;
    }

    private static void AddSizeIssue(List<DesignValidationIssue> issues, string kind, int bytes, int maxBytes)
    {
        if (maxBytes > 0 && bytes > maxBytes)
        {
            issues.Add(new DesignValidationIssue(
                "size_cap",
                $"The rendered {kind} is {bytes} bytes; the limit is {maxBytes} bytes."));
        }
    }

    private static void AddRuleIssues(
        List<DesignValidationIssue> issues,
        string content,
        IEnumerable<(Regex Pattern, string Code, string Label)> rules,
        string kind)
    {
        foreach (var (pattern, code, label) in rules)
        {
            var match = pattern.Match(content);
            if (!match.Success)
            {
                continue;
            }

            var snippet = Snippet(content, match.Index);
            issues.Add(new DesignValidationIssue(
                code,
                $"The rendered {kind} contains {label}: {snippet} Design variants are static; remove it."));
        }
    }

    private static string Snippet(string content, int index)
    {
        var start = Math.Max(0, index - 20);
        var length = Math.Min(80, content.Length - start);
        var text = content.Substring(start, length).Replace('\r', ' ').Replace('\n', ' ');
        return "\"" + text + "\"";
    }
}
