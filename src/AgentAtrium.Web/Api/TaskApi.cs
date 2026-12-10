using AgentAtrium.Web.Services;

namespace AgentAtrium.Web.Api;

/// <summary>
/// A member's direct task submission. The project and creator are never in the body: the route
/// names the active project and the server resolves the account from the cookie.
/// </summary>
public sealed record TaskSubmitRequest(
    string? Title,
    string? Description,
    string? AcceptanceCriteria,
    Guid? RoleId,
    int? Priority = null,
    int? MaxAttempts = null,
    decimal? BudgetUsd = null,
    bool? VisualChange = null);

/// <summary>The persisted task read back after a submission or read.</summary>
public sealed record TaskResponse(
    Guid Id,
    Guid ProjectId,
    Guid? RoleId,
    string Title,
    string Description,
    string AcceptanceCriteria,
    string Status,
    int Priority,
    int MaxAttempts,
    decimal? BudgetUsd,
    Guid? CreatedByAccountId,
    DateTimeOffset CreatedAt,
    DateTimeOffset AvailableAt,
    string Kind,
    Guid? SourceDesignStudyId)
{
    public static TaskResponse From(TaskReadResult task) =>
        new(
            task.Id,
            task.ProjectId,
            task.RoleId,
            task.Title,
            task.Description,
            task.AcceptanceCriteria,
            task.Status.ToString(),
            task.Priority,
            task.MaxAttempts,
            task.BudgetUsd,
            task.CreatedByAccountId,
            task.CreatedAt,
            task.AvailableAt,
            task.Kind.ToString(),
            task.SourceDesignStudyId);
}

/// <summary>Stable JSON body for a refused task write.</summary>
public sealed record TaskErrorResponse(string Error, string Message);

/// <summary>
/// Project-scoped task submission and read. The route's project id is checked by the same
/// <see cref="ProjectApiAuthorization"/> guard as every other project surface; a non-member gets
/// 404 and a member without submission permission gets 403. A normal member may submit and read
/// tasks in their own projects only. The supervisor remains the owner of any later status or run
/// transition; this surface only inserts a Ready task and reads the persisted row.
/// </summary>
public static class TaskApi
{
    public static IEndpointRouteBuilder MapTaskApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/projects/{projectId:guid}/tasks");

        group.MapPost("/", async (
            Guid projectId,
            TaskSubmitRequest request,
            HttpContext context,
            ITaskService tasks,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.SubmitTask,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var result = await tasks.CreateAsync(
                projectId,
                new TaskCreateInput
                {
                    Title = request.Title ?? string.Empty,
                    Description = request.Description ?? string.Empty,
                    AcceptanceCriteria = request.AcceptanceCriteria ?? string.Empty,
                    RoleId = request.RoleId ?? Guid.Empty,
                    Priority = request.Priority ?? 2,
                    MaxAttempts = request.MaxAttempts ?? 3,
                    BudgetUsd = request.BudgetUsd,
                    VisualChange = request.VisualChange ?? false
                },
                cancellationToken);

            if (!result.Succeeded || result.TaskId is not { } taskId)
            {
                return Results.BadRequest(new TaskErrorResponse(
                    "validation",
                    result.Error ?? "The task was not created."));
            }

            var created = await tasks.GetAsync(projectId, taskId, cancellationToken);
            return created is null
                ? Results.Problem("The task was created but could not be re-read.", statusCode: 500)
                : Results.Ok(TaskResponse.From(created));
        });

        group.MapGet("/{taskId:guid}", async (
            Guid projectId,
            Guid taskId,
            HttpContext context,
            ITaskService tasks,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var task = await tasks.GetAsync(projectId, taskId, cancellationToken);
            return task is null
                ? Results.NotFound(new TaskErrorResponse(
                    "task_not_found",
                    "The requested task is not available."))
                : Results.Ok(TaskResponse.From(task));
        });

        return app;
    }
}
