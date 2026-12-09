using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Api;

/// <summary>
/// Read-only checkout inspection and an explicit repair action for the shared project checkout.
/// The review gate refuses a stale merge target on its own; this surface lets a human or the
/// deployment watchdog see why and repair it (including replacing a stale auto-sync branch) before
/// approving again. Like every other human control surface it requires the first-party cookie;
/// anonymous callers receive 401 (see <c>docs/AUTH.md</c>).
/// </summary>
public static class ProjectSyncApi
{
    public static IEndpointRouteBuilder MapProjectSyncApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/projects");

        group.MapGet("/{projectId:guid}/checkout", async (
            Guid projectId,
            HttpContext context,
            IDbContextFactory<AtriumDbContext> factory,
            GitWorktreeService worktrees,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var project = await LoadProjectAsync(factory, projectId, cancellationToken);
            if (project is null)
            {
                return Results.NotFound(new ProjectSyncErrorResponse(
                    "project_not_found",
                    $"No project exists with id {projectId}."));
            }

            var status = await worktrees.InspectCheckoutAsync(project, cancellationToken);
            return Results.Ok(ProjectCheckoutResponse.From(status));
        });

        group.MapPost("/{projectId:guid}/sync", async (
            Guid projectId,
            ProjectSyncRequest? request,
            HttpContext context,
            IDbContextFactory<AtriumDbContext> factory,
            GitWorktreeService worktrees,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ManageProject,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var project = await LoadProjectAsync(factory, projectId, cancellationToken);
            if (project is null)
            {
                return Results.NotFound(new ProjectSyncErrorResponse(
                    "project_not_found",
                    $"No project exists with id {projectId}."));
            }

            var result = await worktrees.SyncCheckoutAsync(
                project,
                request?.ReplaceStaleAutoSyncBranches ?? true,
                cancellationToken);

            var response = ProjectSyncResponse.From(result);
            return result.Succeeded
                ? Results.Ok(response)
                : Results.Json(response, statusCode: StatusCodes.Status409Conflict);
        });

        return app;
    }

    private static async Task<AgentAtrium.Core.Domain.Project?> LoadProjectAsync(
        IDbContextFactory<AtriumDbContext> factory,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Projects
            .AsNoTracking()
            .SingleOrDefaultAsync(project => project.Id == projectId, cancellationToken);
    }
}

/// <summary>Optional body for <c>POST /api/projects/{id}/sync</c>.</summary>
public sealed record ProjectSyncRequest(bool? ReplaceStaleAutoSyncBranches);

/// <summary>Typed error body for the project sync surface.</summary>
public sealed record ProjectSyncErrorResponse(string Code, string Message);

/// <summary>String-valued checkout preflight for the HTTP surface.</summary>
public sealed record ProjectCheckoutResponse(
    string State,
    bool Ready,
    string DefaultBranch,
    string CurrentBranch,
    string? HeadSha,
    string? UpstreamRef,
    string? UpstreamSha,
    int Ahead,
    int Behind,
    string? Detail)
{
    public static ProjectCheckoutResponse From(ProjectCheckoutStatus status) => new(
        status.State.ToString(),
        status.IsReady,
        status.DefaultBranch,
        status.CurrentBranch,
        status.HeadSha,
        status.UpstreamRef,
        status.UpstreamSha,
        status.Ahead,
        status.Behind,
        status.Detail);
}

/// <summary>String-valued synchronization report for the HTTP surface.</summary>
public sealed record ProjectSyncResponse(
    string Outcome,
    string Blocker,
    bool Succeeded,
    string? Message,
    ProjectCheckoutResponse Before,
    ProjectCheckoutResponse After,
    IReadOnlyList<string> ReplacedBranches,
    IReadOnlyList<string> CreatedBranches,
    IReadOnlyList<string> BackupBranches,
    IReadOnlyList<string> OpenPullRequestBranches,
    IReadOnlyList<string> Conflicts)
{
    public static ProjectSyncResponse From(ProjectSyncResult result) => new(
        result.Outcome.ToString(),
        result.Blocker.ToString(),
        result.Succeeded,
        result.Message,
        ProjectCheckoutResponse.From(result.Before),
        ProjectCheckoutResponse.From(result.After),
        result.ReplacedBranches,
        result.CreatedBranches,
        result.BackupBranches,
        result.OpenPullRequestBranches,
        result.Conflicts);
}
