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
    /// The strict preview policy. Scripts, frames, forms and any external origin are denied; inline
    /// styles and same-origin preview assets plus data: images/fonts remain available to a Tailwind
    /// component. <c>'self'</c> is required for the stored <c>app.css</c> and local assets.
    /// </summary>
    public const string PreviewContentSecurityPolicy =
        "sandbox; default-src 'none'; style-src 'self' 'unsafe-inline'; img-src data: 'self'; "
        + "font-src data: 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'self'";

    public static IEndpointRouteBuilder MapDesignPreviewApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/designs/{studyId:guid}/variants/{variantId:guid}");

        group.MapGet("/preview", PreviewAsync);
        group.MapGet("/assets/{**path}", AssetAsync);

        return app;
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

        ApplyPreviewHeaders(context);
        return Results.File(file.Path, "text/html; charset=utf-8", enableRangeProcessing: false);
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

        context.Response.Headers["Content-Security-Policy"] = "sandbox; default-src 'none'";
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
