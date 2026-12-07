using AgentAtrium.Core.Domain;
using AgentAtrium.Supervisor;

namespace AgentAtrium.Web.Api;

/// <summary>
/// HTTP surface for scheduled autonomy. The endpoints are local/LAN control only until the M5 auth
/// boundary exists; they never change the project review mode.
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
            AutonomySessionRunner sessions,
            CancellationToken cancellationToken) =>
        {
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
            AutonomySessionRunner sessions,
            CancellationToken cancellationToken) =>
        {
            var result = await sessions.StopAsync(
                projectId,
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
        AutonomySessionRunner sessions,
        CancellationToken cancellationToken)
    {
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
                new AutonomyErrorResponse("project_not_found", result.Message)),
            AutonomyControlError.ReviewModeAutonomous => Results.Conflict(
                new AutonomyErrorResponse(
                    "autonomy_requires_human_review",
                    result.Message,
                    sessionId)),
            AutonomyControlError.SupervisorPaused => Results.Conflict(
                new AutonomyErrorResponse("supervisor_paused", result.Message, sessionId)),
            AutonomyControlError.SupervisorStopped => Results.Conflict(
                new AutonomyErrorResponse("supervisor_stopped", result.Message, sessionId)),
            AutonomyControlError.InvalidState => Results.Conflict(
                new AutonomyErrorResponse("invalid_state", result.Message, sessionId)),
            _ => Results.Problem(result.Message)
        };
    }
}
