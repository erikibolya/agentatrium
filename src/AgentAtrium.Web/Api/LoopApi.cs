using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Web.Api;

/// <summary>
/// HTTP surface for the board's loop controls. The HTTP gate protects every route here with the
/// first-party cookie; an anonymous call returns 401 before the handler runs.
/// </summary>
public static class LoopApi
{
    public static IEndpointRouteBuilder MapLoopApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/loop");

        // There is deliberately no concurrency endpoint: capacity is the persisted roster. Hire
        // an agent through the project settings surface to widen a role.
        group.MapGet("/{projectId:guid}", async (
            Guid projectId,
            HttpContext context,
            LoopControlService loops,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var result = await loops.GetStatusAsync(projectId, cancellationToken);
            return result.Succeeded
                ? Results.Ok(LoopStatusResponse.From(result.Status!))
                : ToError(result);
        });

        group.MapPost("/{projectId:guid}/start", async (
            Guid projectId,
            HttpContext context,
            LoopControlService loops,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ManageLoop,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var actor = await context.RequestServices.ResolveActorIdAsync(cancellationToken);
            return await ExecuteAsync(loops.StartAsync(projectId, actor, cancellationToken));
        });

        group.MapPost("/{projectId:guid}/pause", async (
            Guid projectId,
            HttpContext context,
            LoopControlService loops,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ManageLoop,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var actor = await context.RequestServices.ResolveActorIdAsync(cancellationToken);
            return await ExecuteAsync(loops.PauseAsync(projectId, actor, cancellationToken));
        });

        group.MapPost("/{projectId:guid}/resume", async (
            Guid projectId,
            HttpContext context,
            LoopControlService loops,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ManageLoop,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var actor = await context.RequestServices.ResolveActorIdAsync(cancellationToken);
            return await ExecuteAsync(loops.ResumeAsync(projectId, actor, cancellationToken));
        });

        group.MapPost("/{projectId:guid}/stop", async (
            Guid projectId,
            HttpContext context,
            LoopControlService loops,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ManageLoop,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var actor = await context.RequestServices.ResolveActorIdAsync(cancellationToken);
            return await ExecuteAsync(loops.StopAsync(projectId, actor, cancellationToken));
        });

        group.MapPost("/{projectId:guid}/review-mode", async (
            Guid projectId,
            ReviewModeRequest request,
            HttpContext context,
            LoopControlService loops,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ManageLoop,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            if (!TryParseReviewMode(request.Mode, out var mode))
            {
                return Results.BadRequest(new LoopErrorResponse(
                    "validation",
                    "mode must be 'human' or 'autonomous'."));
            }

            ReviewMode? expectedMode = null;
            if (!string.IsNullOrWhiteSpace(request.ExpectedMode))
            {
                if (!TryParseReviewMode(request.ExpectedMode, out var parsedExpected))
                {
                    return Results.BadRequest(new LoopErrorResponse(
                        "validation",
                        "expectedMode must be 'human' or 'autonomous'."));
                }

                expectedMode = parsedExpected;
            }

            var actor = await context.RequestServices.ResolveActorIdAsync(cancellationToken);
            return await ExecuteAsync(loops.SetReviewModeAsync(
                projectId,
                mode,
                expectedMode,
                actor,
                cancellationToken));
        });

        return app;
    }

    private static async Task<IResult> ExecuteAsync(Task<LoopControlResult> operation)
    {
        var result = await operation;
        return result.Succeeded
            ? Results.Ok(LoopStatusResponse.From(result.Status!))
            : ToError(result);
    }

    private static bool TryParseReviewMode(string? value, out ReviewMode mode)
    {
        mode = ReviewMode.Human;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "human":
            case "human-approval":
                mode = ReviewMode.Human;
                return true;
            case "autonomous":
            case "full":
            case "auto":
                mode = ReviewMode.Autonomous;
                return true;
            default:
                return false;
        }
    }

    private static IResult ToError(LoopControlResult result) => result.Error switch
    {
        LoopControlError.ProjectNotFound => Results.NotFound(
            new LoopErrorResponse("project_not_found", result.Message)),
        LoopControlError.InvalidState => Results.Conflict(
            new LoopErrorResponse("invalid_state", result.Message)),
        LoopControlError.Conflict => Results.Conflict(
            new LoopErrorResponse("conflict", result.Message)),
        LoopControlError.Forbidden => Results.Json(
            new LoopErrorResponse("forbidden", result.Message ?? "Only an administrator can change the loop."),
            statusCode: StatusCodes.Status403Forbidden),
        _ => Results.Problem(result.Message)
    };
}
