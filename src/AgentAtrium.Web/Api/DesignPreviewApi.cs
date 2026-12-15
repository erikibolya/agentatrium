using System.Text;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Api;

/// <summary>Stable typed error for a preview that cannot be served.</summary>
public sealed record DesignPreviewErrorResponse(string Error, string Message);

/// <summary>
/// The static design preview. Every call is a project read: an anonymous request is refused by the
/// cookie gate, a non-member gets 404, and only a rendered variant is served. The document is
/// treated as untrusted static content with a restrictive CSP, no-sniff and no-store headers; the
/// assets route applies the same project membership and the store's path/symlink rules.
/// </summary>
public static class DesignPreviewApi
{
    /// <summary>
    /// The strict preview policy from DESIGN_STUDIO.md section 10. The stored stylesheet is inlined
    /// into the served document, so only <c>style-src 'unsafe-inline'</c> is needed and the
    /// document keeps a non-sandboxed origin that browsers can apply the policy to. Scripts,
    /// frames, forms and any external origin are denied.
    /// </summary>
    public const string PreviewContentSecurityPolicy =
        "default-src 'none'; style-src 'unsafe-inline'; img-src data:; "
        + "font-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'self'";

    private static readonly Regex StylesheetLinkPattern = new(
        @"<link\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static IEndpointRouteBuilder MapDesignPreviewApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/designs/{studyId:guid}/variants/{variantId:guid}");

        group.MapGet("/preview", PreviewAsync);
        group.MapGet("/assets/{**path}", AssetAsync);
        group.MapPost("/rebuild", RebuildAsync);

        return app;
    }

    /// <summary>
    /// Manager-only recovery for a variant whose stored preview files disappeared. Re-renders the
    /// retained design source through the render engine and rewrites the artifact store; a source
    /// that genuinely cannot be rebuilt returns a typed conflict instead of a fake preview.
    /// </summary>
    private static async Task<IResult> RebuildAsync(
        Guid studyId,
        Guid variantId,
        HttpContext context,
        IDbContextFactory<AtriumDbContext> factory,
        IDesignVariantRecoveryService recoveries,
        CancellationToken cancellationToken)
    {
        var study = await LoadStudyAsync(factory, studyId, cancellationToken);
        if (study is null)
        {
            return Results.NotFound(new DesignPreviewErrorResponse(
                "design_not_found",
                "The design study does not exist."));
        }

        if (await context.AuthorizeProjectAsync(
                study.ProjectId,
                ProjectCapability.ManageProject,
                cancellationToken) is { } denied)
        {
            return denied;
        }

        var result = await recoveries.RebuildVariantAsync(
            study.ProjectId,
            studyId,
            variantId,
            cancellationToken: cancellationToken);
        if (result.Succeeded && result.Variant is not null)
        {
            return Results.Ok(result.Variant);
        }

        var status = result.Error switch
        {
            DesignError.DesignNotFound or DesignError.VariantNotFound => StatusCodes.Status404NotFound,
            DesignError.VariantNotRendered or DesignError.DesignBranchMissing
                or DesignError.VariantRebuildFailed => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status400BadRequest
        };
        return Results.Json(
            new DesignPreviewErrorResponse(
                result.Error.Code(),
                result.Message ?? "The design variant could not be rebuilt."),
            statusCode: status);
    }

    private static async Task<IResult> PreviewAsync(
        Guid studyId,
        Guid variantId,
        HttpContext context,
        IDbContextFactory<AtriumDbContext> factory,
        IDesignArtifactStore artifacts,
        CancellationToken cancellationToken)
    {
        var study = await LoadStudyAsync(factory, studyId, cancellationToken);
        if (study is null)
        {
            return Results.NotFound(new DesignPreviewErrorResponse(
                "design_not_found",
                "The design study does not exist."));
        }

        if (await context.AuthorizeProjectAsync(
                study.ProjectId,
                ProjectCapability.Read,
                cancellationToken) is { } denied)
        {
            return denied;
        }

        var variant = await LoadVariantAsync(factory, studyId, variantId, cancellationToken);
        if (variant is null || !IsServable(variant))
        {
            return Results.NotFound(new DesignPreviewErrorResponse(
                "variant_not_rendered",
                "The design variant has not been rendered."));
        }

        var file = await artifacts.OpenAsync(
            study.ProjectId,
            studyId,
            variant.Round,
            variant.Id,
            "index.html",
            cancellationToken);
        if (file is null)
        {
            return Results.NotFound(new DesignPreviewErrorResponse(
                "variant_not_rendered",
                "The rendered preview file is unavailable."));
        }

        var html = await File.ReadAllTextAsync(file.Path, Encoding.UTF8, cancellationToken);
        if (DesignRenderOutputGuard.LooksLikePlaceholder(html))
        {
            return Results.NotFound(new DesignPreviewErrorResponse(
                "preview_placeholder",
                "The stored preview is a reconstructed placeholder, not rendered variant markup. Rebuild the preview from the retained design source."));
        }

        var document = await InlineStylesheetAsync(
            artifacts,
            study,
            variant,
            html,
            cancellationToken);

        ApplyPreviewHeaders(context);
        return Results.Text(document, "text/html; charset=utf-8", Encoding.UTF8);
    }

    /// <summary>
    /// The stored document links <c>assets/app.css</c>; the preview inlines that stored stylesheet
    /// so the documented strict CSP (<c>style-src 'unsafe-inline'</c>) applies without a cross-origin
    /// or <c>'self'</c> exception. The link itself is never rewritten in the stored artifact.
    /// </summary>
    private static async Task<string> InlineStylesheetAsync(
        IDesignArtifactStore artifacts,
        DesignStudySummary study,
        DesignVariantSummary variant,
        string html,
        CancellationToken cancellationToken)
    {
        var cssFile = await artifacts.OpenAsync(
            study.ProjectId,
            study.Id,
            variant.Round,
            variant.Id,
            "app.css",
            cancellationToken);
        if (cssFile is null)
        {
            return html;
        }

        var css = await File.ReadAllTextAsync(cssFile.Path, Encoding.UTF8, cancellationToken);
        // A CSS comment or string containing </style> must not close the inline element early.
        css = css.Replace("</style", "<\\/style", StringComparison.OrdinalIgnoreCase);
        var style = "<style>" + css + "</style>";

        var replaced = false;
        var document = StylesheetLinkPattern.Replace(html, match =>
        {
            if (replaced || !match.Value.Contains("stylesheet", StringComparison.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            replaced = true;
            return style;
        });

        if (replaced)
        {
            return document;
        }

        var headClose = document.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        return headClose >= 0
            ? document.Insert(headClose, style)
            : style + document;
    }

    private static async Task<IResult> AssetAsync(
        Guid studyId,
        Guid variantId,
        string? path,
        HttpContext context,
        IDbContextFactory<AtriumDbContext> factory,
        IDesignArtifactStore artifacts,
        CancellationToken cancellationToken)
    {
        var study = await LoadStudyAsync(factory, studyId, cancellationToken);
        if (study is null)
        {
            return Results.NotFound(new DesignPreviewErrorResponse(
                "design_not_found",
                "The design study does not exist."));
        }

        if (await context.AuthorizeProjectAsync(
                study.ProjectId,
                ProjectCapability.Read,
                cancellationToken) is { } denied)
        {
            return denied;
        }

        var variant = await LoadVariantAsync(factory, studyId, variantId, cancellationToken);
        if (variant is null)
        {
            return Results.NotFound(new DesignPreviewErrorResponse(
                "variant_not_found",
                "The design variant does not exist."));
        }

        // The store rejects traversal, symlinks, unknown extensions and oversized files. A null
        // result is indistinguishable from a missing asset so a probe cannot confirm a file exists.
        var file = await artifacts.OpenAsync(
            study.ProjectId,
            studyId,
            variant.Round,
            variant.Id,
            path ?? string.Empty,
            cancellationToken);
        if (file is null)
        {
            return Results.NotFound();
        }

        context.Response.Headers["Content-Security-Policy"] = "default-src 'none'";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Cache-Control"] = "private, max-age=300";
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";

        return Results.File(file.Path, file.ContentType, enableRangeProcessing: true);
    }

    private static void ApplyPreviewHeaders(HttpContext context)
    {
        context.Response.Headers["Content-Security-Policy"] = PreviewContentSecurityPolicy;
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
        context.Response.Headers["Cache-Control"] = "private, no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
    }

    private static bool IsServable(DesignVariantSummary variant) =>
        variant.Status is DesignVariantStatus.Rendered or DesignVariantStatus.Selected
        && !string.IsNullOrWhiteSpace(variant.RenderPath);

    private static async Task<DesignStudySummary?> LoadStudyAsync(
        IDbContextFactory<AtriumDbContext> factory,
        Guid studyId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.DesignStudies
            .AsNoTracking()
            .Where(study => study.Id == studyId)
            .Select(study => new DesignStudySummary(study.Id, study.ProjectId))
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static async Task<DesignVariantSummary?> LoadVariantAsync(
        IDbContextFactory<AtriumDbContext> factory,
        Guid studyId,
        Guid variantId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.DesignVariants
            .AsNoTracking()
            .Where(variant => variant.Id == variantId && variant.StudyId == studyId)
            .Select(variant => new DesignVariantSummary(
                variant.Id,
                variant.Round,
                variant.RenderPath,
                variant.Status))
            .SingleOrDefaultAsync(cancellationToken);
    }

    private sealed record DesignStudySummary(Guid Id, Guid ProjectId);

    private sealed record DesignVariantSummary(
        Guid Id,
        int Round,
        string? RenderPath,
        DesignVariantStatus Status);
}
