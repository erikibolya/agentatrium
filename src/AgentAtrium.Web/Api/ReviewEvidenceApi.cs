using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Api;

/// <summary>One captured screenshot in the review gallery.</summary>
public sealed record ReviewScreenshotResponse(
    string FileName,
    string Title,
    string Caption,
    string ContentType,
    long ByteLength,
    string Url);

/// <summary>The screenshots captured for one run.</summary>
public sealed record ReviewEvidenceListResponse(
    Guid RunId,
    IReadOnlyList<ReviewScreenshotResponse> Screenshots);

/// <summary>
/// The read-only visual evidence surface. It follows the review API's cookie boundary; an
/// anonymous request returns 401.
/// </summary>
public static class ReviewEvidenceApi
{
    public static IEndpointRouteBuilder MapReviewEvidenceApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/runs/{runId:guid}/evidence");

        group.MapGet("/", async (
            Guid runId,
            HttpContext context,
            IDbContextFactory<AtriumDbContext> factory,
            IReviewEvidenceStore evidence,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeRunAsync(
                    runId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            if (!await RunExistsAsync(factory, runId, cancellationToken))
            {
                return Results.NotFound();
            }

            var screenshots = await evidence.ListAsync(runId, cancellationToken);
            return Results.Ok(new ReviewEvidenceListResponse(
                runId,
                screenshots.Select(screenshot => new ReviewScreenshotResponse(
                    screenshot.FileName,
                    screenshot.Title,
                    screenshot.Caption,
                    screenshot.ContentType,
                    screenshot.ByteLength,
                    $"/api/runs/{runId}/evidence/{Uri.EscapeDataString(screenshot.FileName)}")).ToArray()));
        });

        group.MapGet("/{fileName}", async (
            Guid runId,
            string fileName,
            HttpContext context,
            IDbContextFactory<AtriumDbContext> factory,
            IReviewEvidenceStore evidence,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeRunAsync(
                    runId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            if (!await RunExistsAsync(factory, runId, cancellationToken))
            {
                return Results.NotFound();
            }

            var file = await evidence.OpenAsync(runId, fileName, cancellationToken);
            return file is null
                ? Results.NotFound()
                : Results.File(file.Path, file.ContentType, enableRangeProcessing: true);
        });

        return app;
    }

    private static async Task<bool> RunExistsAsync(
        IDbContextFactory<AtriumDbContext> factory,
        Guid runId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Runs
            .AsNoTracking()
            .AnyAsync(run => run.Id == runId, cancellationToken);
    }
}
