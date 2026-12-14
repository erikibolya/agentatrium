using System.Text.RegularExpressions;
using AgentAtrium.Core.Design;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.Design;

/// <summary>
/// The static fallback for a project without a native renderer. The Designer writes HTML/CSS in
/// the study folder, and the same validation, artifact store, preview and review flow applies.
/// </summary>
public sealed class StaticHtmlDesignAdapter(IOptions<DesignStudioOptions> options) : IProjectDesignAdapter
{
    private readonly DesignStudioOptions _options = options.Value;

    public string Key => DesignStudioOptions.StaticHtmlAdapterKey;

    public Task<DesignValidationResult> ValidateAsync(
        DesignValidationContext context,
        CancellationToken cancellationToken = default)
    {
        var load = DesignManifestLoader.Load(context, _options, requireManifestStudy: true, Key);
        var issues = load.Issues.ToList();

        foreach (var entry in load.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.HtmlPath))
            {
                issues.Add(new DesignValidationIssue(
                    "variant_html_missing",
                    $"Variant '{entry.Id}' needs an html file for the static fallback."));
            }

            if (string.IsNullOrWhiteSpace(entry.CssPath))
            {
                issues.Add(new DesignValidationIssue(
                    "variant_css_missing",
                    $"Variant '{entry.Id}' needs a css file for the static fallback."));
            }

            if (entry.HtmlSource is { } html)
            {
                issues.AddRange(DesignSecurityValidator.ValidateHtml(html, _options.MaxHtmlBytes)
                    .Select(issue => new DesignValidationIssue(
                        issue.Code,
                        $"Variant '{entry.Id}': {issue.Message}")));
            }
        }

        return Task.FromResult(issues.Count == 0
            ? DesignValidationResult.Ok()
            : DesignValidationResult.Failed(issues));
    }

    public Task<DesignRenderResult> RenderAsync(
        DesignRenderContext context,
        CancellationToken cancellationToken = default)
    {
        var load = DesignManifestLoader.Load(
            context.Validation,
            _options,
            requireManifestStudy: true,
            Key);

        var issues = load.Issues.ToList();
        var rendered = new List<DesignRenderedVariant>();

        foreach (var entry in load.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.HtmlSource))
            {
                issues.Add(new DesignValidationIssue(
                    "variant_html_missing",
                    $"Variant '{entry.Id}' has no readable html file."));
                continue;
            }

            var css = entry.CssSource ?? string.Empty;
            if (string.IsNullOrWhiteSpace(css))
            {
                issues.Add(new DesignValidationIssue(
                    "variant_css_missing",
                    $"Variant '{entry.Id}' has no readable css file. The static fallback requires one stylesheet per variant."));
                continue;
            }

            var security = DesignSecurityValidator.ValidateHtml(entry.HtmlSource, _options.MaxHtmlBytes)
                .Concat(DesignSecurityValidator.ValidateCss(css, _options.MaxCssBytes))
                .ToArray();
            if (security.Length > 0)
            {
                issues.AddRange(security.Select(issue => new DesignValidationIssue(
                    issue.Code,
                    $"Variant '{entry.Id}': {issue.Message}")));
                continue;
            }

            var document = EnsureDocument(entry.Id, entry.HtmlSource);
            rendered.Add(new DesignRenderedVariant(
                entry.Id,
                entry.Name,
                entry.Rationale,
                null,
                document,
                css,
                entry.HtmlSource,
                []));
        }

        return Task.FromResult(issues.Count == 0 && rendered.Count == load.Entries.Count
            ? DesignRenderResult.Ok(rendered)
            : DesignRenderResult.Failed(issues));
    }

    private const string StylesheetLink = "<link rel=\"stylesheet\" href=\"assets/app.css\">";

    private static readonly Regex StylesheetLinkPattern = new(
        @"<link\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex HrefAttributePattern = new(
        @"(?<prefix>\bhref\s*=\s*)(?<quote>[""']?)(?<value>[^""'\s>]*)(?<suffix>\k<quote>)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Normalizes a hand-written variant to the stored shape. A fragment is wrapped into a full
    /// document. A complete document keeps its markup, but every local stylesheet link is rewritten
    /// to <c>assets/app.css</c> because the store writes the provided CSS to that path; a document
    /// without a link gets one. Absolute and external links were already rejected by the security
    /// validator, so the preview never points at a production route.
    /// </summary>
    private static string EnsureDocument(string variantId, string html)
    {
        var marker = "data-design-variant=\"" + variantId + "\"";
        if (html.Contains("<html", StringComparison.OrdinalIgnoreCase))
        {
            return EnsureCompleteDocument(variantId, marker, html);
        }

        return "<!DOCTYPE html>\n"
            + "<html lang=\"en\">\n"
            + "<head>\n"
            + "<meta charset=\"utf-8\">\n"
            + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n"
            + "<title>Design variant " + variantId + "</title>\n"
            + StylesheetLink + "\n"
            + "</head>\n"
            + "<body>\n"
            + "<div " + marker + ">" + html + "</div>\n"
            + "</body>\n"
            + "</html>\n";
    }

    private static string EnsureCompleteDocument(string variantId, string marker, string html)
    {
        var hasStylesheet = false;
        var normalized = StylesheetLinkPattern.Replace(html, match =>
        {
            var tag = match.Value;
            if (!tag.Contains("stylesheet", StringComparison.OrdinalIgnoreCase))
            {
                return tag;
            }

            hasStylesheet = true;
            return HrefAttributePattern.Replace(
                tag,
                href => href.Groups["prefix"].Value
                    + href.Groups["quote"].Value
                    + "assets/app.css"
                    + href.Groups["quote"].Value,
                1);
        });

        if (!hasStylesheet)
        {
            normalized = InsertInHead(normalized, StylesheetLink);
        }

        if (normalized.Contains(marker, StringComparison.Ordinal))
        {
            return normalized;
        }

        if (normalized.Contains("<body", StringComparison.OrdinalIgnoreCase))
        {
            return normalized.Replace("<body", "<body " + marker, StringComparison.OrdinalIgnoreCase);
        }

        return "<!DOCTYPE html>\n"
            + "<html lang=\"en\">\n"
            + "<head>\n"
            + "<meta charset=\"utf-8\">\n"
            + "<title>Design variant " + variantId + "</title>\n"
            + StylesheetLink + "\n"
            + "</head>\n"
            + "<body " + marker + ">\n"
            + normalized
            + "\n</body>\n"
            + "</html>\n";
    }

    private static string InsertInHead(string html, string tag)
    {
        var headClose = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (headClose >= 0)
        {
            return html.Insert(headClose, tag + "\n");
        }

        var headOpen = html.IndexOf("<head", StringComparison.OrdinalIgnoreCase);
        if (headOpen >= 0)
        {
            var headEnd = html.IndexOf('>', headOpen);
            if (headEnd >= 0)
            {
                return html.Insert(headEnd + 1, "\n" + tag);
            }
        }

        return tag + "\n" + html;
    }
}
