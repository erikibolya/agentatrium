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

    /// <summary>
    /// Wraps a hand-written fragment into a full document with the variant marker and the local
    /// stylesheet link. A complete document is kept as written, but the marker and stylesheet are
    /// injected when missing so every stored variant has the same shape.
    /// </summary>
    private static string EnsureDocument(string variantId, string html)
    {
        var marker = "data-design-variant=\"" + variantId + "\"";
        if (html.Contains("<html", StringComparison.OrdinalIgnoreCase))
        {
            return html.Contains(marker, StringComparison.Ordinal)
                ? html
                : html.Replace("<body", "<body " + marker, StringComparison.OrdinalIgnoreCase);
        }

        return "<!DOCTYPE html>\n"
            + "<html lang=\"en\">\n"
            + "<head>\n"
            + "<meta charset=\"utf-8\">\n"
            + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n"
            + "<title>Design variant " + variantId + "</title>\n"
            + "<link rel=\"stylesheet\" href=\"assets/app.css\">\n"
            + "</head>\n"
            + "<body>\n"
            + "<div " + marker + ">" + html + "</div>\n"
            + "</body>\n"
            + "</html>\n";
    }
}
