using System.Net;
using System.Text.RegularExpressions;

namespace AgentAtrium.Core.Design;

/// <summary>
/// Guards the boundary between a renderer/adaptor and the artifact store. A variant is only
/// accepted when it carries real rendered markup and a stylesheet; a placeholder or
/// "renderer unavailable" reconstruction is rejected instead of being saved and shown as a
/// valid preview.
/// </summary>
public static class DesignRenderOutputGuard
{
    private static readonly Regex CommentPattern = new(
        @"<!--.*?-->",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex TagPattern = new(
        @"<[^>]+>",
        RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex WhitespacePattern = new(
        @"\s+",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly string[] PlaceholderPhrases =
    [
        "reconstructed",
        "placeholder",
        "renderer unavailable",
        "renderer is unavailable",
        "preview unavailable",
        "preview is unavailable",
        "render unavailable",
        "design render failed",
        "renderer failed",
        "renderer did not run",
        "could not be rendered",
        "could not render"
    ];

    /// <summary>Returns every integrity issue for one rendered variant.</summary>
    public static IReadOnlyList<DesignValidationIssue> Validate(DesignRenderedVariant variant)
    {
        ArgumentNullException.ThrowIfNull(variant);
        var issues = new List<DesignValidationIssue>();

        if (string.IsNullOrWhiteSpace(variant.Html))
        {
            issues.Add(new DesignValidationIssue(
                "empty_document",
                $"Variant '{variant.Id}' has no rendered HTML."));
        }
        else if (LooksLikePlaceholder(variant.Html))
        {
            issues.Add(new DesignValidationIssue(
                "placeholder_output",
                $"Variant '{variant.Id}' contains a reconstructed/placeholder note instead of rendered component markup."));
        }

        if (string.IsNullOrWhiteSpace(variant.Css))
        {
            issues.Add(new DesignValidationIssue(
                "empty_stylesheet",
                $"Variant '{variant.Id}' has no rendered stylesheet."));
        }

        return issues;
    }

    /// <summary>True when the variant HTML carries the built-in variant marker.</summary>
    public static bool HasVariantMarker(DesignRenderedVariant variant) =>
        HasVariantMarker(variant.Html, variant.Id);

    /// <summary>True when an HTML document carries the <c>data-design-variant</c> marker.</summary>
    public static bool HasVariantMarker(string? html, string? id)
    {
        if (string.IsNullOrWhiteSpace(html) || string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        return html.Contains($"data-design-variant=\"{id}\"", StringComparison.OrdinalIgnoreCase)
            || html.Contains($"data-design-variant='{id}'", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when the visible text of an HTML document reads like a fallback/placeholder note
    /// rather than real variant markup. Attributes such as <c>placeholder="…"</c> are ignored.
    /// </summary>
    public static bool LooksLikePlaceholder(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return false;
        }

        var text = CommentPattern.Replace(html, " ");
        text = TagPattern.Replace(text, " ");
        text = WebUtility.HtmlDecode(text);
        text = WhitespacePattern.Replace(text, " ").Trim();
        if (text.Length == 0)
        {
            return false;
        }

        var lowered = text.ToLowerInvariant();
        if (PlaceholderPhrases.Any(phrase => lowered.Contains(phrase, StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }
}
