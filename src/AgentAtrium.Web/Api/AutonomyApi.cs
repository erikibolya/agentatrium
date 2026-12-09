using AgentAtrium.Core.Domain;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Web.Api;

/// <summary>
/// HTTP surface for scheduled autonomy. The HTTP gate protects every route here with the
/// first-party cookie; an anonymous call returns 401 before the handler runs. These endpoints
/// never change the project review mode.
/// </summary>
public static class AutonomyApi
{
    public static IEndpointRouteBuilder MapAutonomyApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/autonomy");

        group.MapGet("/{projectId:guid}", ReadStatusAsync);
        group.MapGet("/{projectId:guid}/status", ReadStatusAsync);

        group.MapPost("/{projectId:guid}/start", async (
            Guid projectId,
            AutonomyStartRequest? request,
            HttpContext context,
            AutonomySessionRunner sessions,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ManageLoop,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var result = await sessions.StartAsync(
                projectId,
                (request ?? new AutonomyStartRequest(null, null, null, null)).ToRequest(),
                ProjectLoopActors.Human,
                cancellationToken);

            return result.Succeeded
                ? Results.Ok(AutonomyStatusResponse.From(result.Status!))
                : ToError(result);
        });

        group.MapPost("/{projectId:guid}/stop", async (
            Guid projectId,
            HttpContext context,
            AutonomySessionRunner sessions,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ManageLoop,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var result = await sessions.StopAsync(
                projectId,
                ProjectLoopActors.Human,
                cancellationToken);

            return result.Succeeded
                ? Results.Ok(AutonomyStatusResponse.From(result.Status!))
                : ToError(result);
        });

        group.MapPost("/{projectId:guid}/schedule", async (
            Guid projectId,
            AutonomyScheduleRequest? request,
            HttpContext context,
            AutonomySessionRunner sessions,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ManageLoop,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            if (request is null)
            {
                return Results.BadRequest(new AutonomyErrorResponse(
                    "invalid_schedule",
                    "A schedule request is required."));
            }

            if (!request.TryToRequest(out var start, out var parseError))
            {
                return Results.BadRequest(new AutonomyErrorResponse(
                    "invalid_schedule",
                    parseError ?? "The schedule request is invalid."));
            }

            var result = await sessions.StartScheduleAsync(
                projectId,
                start!,
                ProjectLoopActors.Human,
                cancellationToken);

            return result.Succeeded
                ? Results.Ok(AutonomyStatusResponse.From(result.Status!))
                : ToError(result);
        });

        return app;
    }

    private static async Task<IResult> ReadStatusAsync(
        Guid projectId,
        HttpContext context,
        AutonomySessionRunner sessions,
        CancellationToken cancellationToken)
    {
        if (await context.AuthorizeProjectAsync(
                projectId,
                ProjectCapability.Read,
                cancellationToken) is { } denied)
        {
            return denied;
        }

        var result = await sessions.GetStatusAsync(projectId, cancellationToken);
        return result.Succeeded
            ? Results.Ok(AutonomyStatusResponse.From(result.Status!))
            : ToError(result);
    }

    private static IResult ToError(AutonomyControlResult result)
    {
        var sessionId = result.Session?.Id;
        return result.Error switch
        {
            AutonomyControlError.ProjectNotFound => Results.NotFound(
                new AutonomyErrorResponse("project_not_found", result.Message, Issues: result.Issues)),
            AutonomyControlError.ReviewModeAutonomous => Results.Conflict(
                new AutonomyErrorResponse(
                    "autonomy_requires_human_review",
                    result.Message,
                    sessionId,
                    result.Issues)),
            AutonomyControlError.SupervisorPaused => Results.Conflict(
                new AutonomyErrorResponse("supervisor_paused", result.Message, sessionId, result.Issues)),
            AutonomyControlError.SupervisorStopped => Results.Conflict(
                new AutonomyErrorResponse("supervisor_stopped", result.Message, sessionId, result.Issues)),
            AutonomyControlError.InvalidState => Results.Conflict(
                new AutonomyErrorResponse("invalid_state", result.Message, sessionId, result.Issues)),
            _ => Results.Problem(result.Message)
        };
    }
}
