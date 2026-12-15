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

        group.MapGet("/{projectId:guid}/sync-state", async (
            Guid projectId,
            HttpContext context,
            IDbContextFactory<AtriumDbContext> factory,
            ProjectSyncStateStore state,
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

            var report = await state.GetOrLoadAsync(factory, projectId, cancellationToken);
            return Results.Ok(ProjectSyncStateResponse.From(project, report));
        });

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

            try
            {
                var result = await worktrees.SyncCheckoutAsync(
                    project,
                    request?.ReplaceStaleAutoSyncBranches ?? true,
                    cancellationToken);

                var response = ProjectSyncResponse.From(result);
                return result.Succeeded
                    ? Results.Ok(response)
                    : Results.Json(response, statusCode: StatusCodes.Status409Conflict);
            }
            catch (WorktreeMutationNotPermittedException ex)
            {
                // This web process is passive for supervisor scheduling. The active instance owns
                // the checkout; report a typed conflict instead of starting a competing merge.
                return Results.Json(
                    new ProjectSyncErrorResponse("supervisor_passive", ex.Message),
                    statusCode: StatusCodes.Status409Conflict);
            }
        });

        group.MapPost("/{projectId:guid}/publish-now", async (
            Guid projectId,
            HttpContext context,
            IDbContextFactory<AtriumDbContext> factory,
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

            if (context.RequestServices.GetService<ProjectSyncService>() is not { } sync)
            {
                return Results.Json(
                    new ProjectSyncErrorResponse(
                        "sync_service_unavailable",
                        "The platform project sync service is not registered."),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var actor = await context.RequestServices.ResolveActorIdAsync(cancellationToken);
            var report = await sync.PublishNowAsync(projectId, actor, cancellationToken);
            if (report is null)
            {
                return Results.Json(
                    new ProjectSyncErrorResponse(
                        "publish_disabled",
                        "Project synchronization is disabled; Publish now cannot run."),
                    statusCode: StatusCodes.Status409Conflict);
            }

            var state = await SyncStateFromServicesAsync(context, factory, projectId, report, cancellationToken);
            var response = ProjectSyncStateResponse.From(project, state);
            var succeeded = report.State is ProjectSyncState.Published
                or ProjectSyncState.Superseded
                or ProjectSyncState.Batching
                or ProjectSyncState.Synchronized
                or ProjectSyncState.UpToDate;
            return succeeded
                ? Results.Ok(response)
                : Results.Json(response, statusCode: StatusCodes.Status409Conflict);
        });

        return app;
    }

    private static async Task<ProjectSyncReport?> SyncStateFromServicesAsync(
        HttpContext context,
        IDbContextFactory<AtriumDbContext> factory,
        Guid projectId,
        ProjectSyncReport report,
        CancellationToken cancellationToken)
    {
        if (context.RequestServices.GetService<ProjectSyncStateStore>() is { } store &&
            await store.GetOrLoadAsync(factory, projectId, cancellationToken) is { } persisted)
        {
            return persisted;
        }

        return report;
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
    string? Detail,
    DateTimeOffset? OldestUnpublishedCommitAt = null)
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
        status.Detail,
        status.OldestUnpublishedCommitAt);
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
    IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> ActiveBranches,
    IReadOnlyList<string> ActiveRemoteBranches)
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
        result.Conflicts,
        result.ActiveLocalBranches,
        result.ActiveRemoteBranchesList);
}

/// <summary>
/// The typed last result of the platform synchronization. <c>state</c> is a
/// <see cref="ProjectSyncState"/> name; the checkout snapshot is the same shape the review preflight
/// reports so the board and an operator read one vocabulary.
/// </summary>
public sealed record ProjectSyncStateResponse(
    Guid ProjectId,
    Guid? WorkerId,
    string State,
    string Message,
    DateTimeOffset? OccurredAt,
    ProjectCheckoutResponse? Checkout,
    string? Branch,
    string? CommitSha,
    string? PullRequestUrl,
    IReadOnlyList<string> SupersededBranches,
    IReadOnlyList<string> BackupBranches,
    IReadOnlyList<string> SupersededPullRequests,
    string? Error,
    string PublishPolicy,
    int PublishBatchMinCommits,
    int PublishBatchMaxAgeMinutes,
    int PendingCommitCount,
    DateTimeOffset? OldestPendingCommitAt,
    string? WaitingReason,
    DateTimeOffset? NextTriggerAt,
    string? LastTrigger,
    DateTimeOffset? LastPublishAt,
    DateTimeOffset? ManualPublishRequestedAt,
    string? ManualPublishRequestedBy,
    DateTimeOffset? ManualPublishCompletedAt)
{
    public static ProjectSyncStateResponse From(
        AgentAtrium.Core.Domain.Project project,
        ProjectSyncReport? report)
    {
        var policy = report?.PublishPolicy ?? project.PublishPolicy;
        var minCommits = project.PublishBatchMinCommits;
        var maxAgeMinutes = project.PublishBatchMaxAgeMinutes;
        if (report is null)
        {
            var state = project.DefaultWorkerId is null
                ? ProjectSyncState.NoWorker
                : ProjectSyncState.Idle;

            return new ProjectSyncStateResponse(
                project.Id,
                project.DefaultWorkerId,
                state.ToString(),
                state == ProjectSyncState.NoWorker
                    ? "The project has no assigned worker; the platform cannot inspect its checkout."
                    : "The platform synchronization has not run for this project yet.",
                null,
                null,
                null,
                null,
                null,
                [],
                [],
                [],
                null,
                policy.ToString(),
                minCommits,
                maxAgeMinutes,
                0,
                null,
                state == ProjectSyncState.NoWorker
                    ? "No worker is assigned; publication is unavailable."
                    : "Waiting for the first platform synchronization pass.",
                null,
                null,
                null,
                null,
                null,
                null);
        }

        return new ProjectSyncStateResponse(
            report.ProjectId,
            report.WorkerId,
            report.State.ToString(),
            report.Message,
            report.OccurredAt,
            report.Checkout is null ? null : ProjectCheckoutResponse.From(report.Checkout),
            report.Branch,
            report.CommitSha,
            report.PullRequestUrl,
            report.SupersededBranches ?? [],
            report.BackupBranches ?? [],
            report.SupersededPullRequests ?? [],
            report.Error,
            policy.ToString(),
            minCommits,
            maxAgeMinutes,
            report.PendingCommitCount,
            report.OldestPendingCommitAt,
            report.WaitingReason,
            report.NextTriggerAt,
            report.LastTrigger?.ToString(),
            report.LastPublishAt,
            report.ManualPublishRequestedAt,
            report.ManualPublishRequestedBy,
            report.ManualPublishCompletedAt);
    }
}
