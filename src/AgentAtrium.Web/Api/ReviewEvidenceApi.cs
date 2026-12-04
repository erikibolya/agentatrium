using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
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
/// The read-only visual evidence surface. It is local/LAN like the review API and must not be
/// exposed publicly before the M5 auth boundary.
/// </summary>
public static class ReviewEvidenceApi
{
    public static IEndpointRouteBuilder MapReviewEvidenceApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/runs/{runId:guid}/evidence");

        group.MapGet("/", async (
            Guid runId,
            IDbContextFactory<AtriumDbContext> factory,
            IReviewEvidenceStore evidence,
            CancellationToken cancellationToken) =>
        {
            var project = await LoadProjectAsync(factory, runId, cancellationToken);
            if (project is null)
            {
                return Results.NotFound();
            }

            var screenshots = await evidence.ListAsync(project.RepoPath, runId, cancellationToken);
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
            IDbContextFactory<AtriumDbContext> factory,
            IReviewEvidenceStore evidence,
            CancellationToken cancellationToken) =>
        {
            var project = await LoadProjectAsync(factory, runId, cancellationToken);
            if (project is null)
            {
                return Results.NotFound();
            }

            var file = await evidence.OpenAsync(project.RepoPath, runId, fileName, cancellationToken);
            return file is null
                ? Results.NotFound()
                : Results.File(file.Path, file.ContentType, enableRangeProcessing: true);
        });

        return app;
    }

    private static async Task<ProjectPath?> LoadProjectAsync(
        IDbContextFactory<AtriumDbContext> factory,
        Guid runId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Runs
            .AsNoTracking()
            .Where(run => run.Id == runId)
            .Select(run => new ProjectPath(run.Task.Project.RepoPath))
            .FirstOrDefaultAsync(cancellationToken);
    }

    private sealed record ProjectPath(string RepoPath);
}
