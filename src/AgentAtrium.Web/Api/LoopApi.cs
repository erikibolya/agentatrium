using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Web.Api;

/// <summary>
/// HTTP surface for the board's loop controls. There is no authentication in M2: the endpoints
/// are intended for a local/LAN control surface only and must not be exposed publicly.
/// </summary>
public static class LoopApi
{
    public static IEndpointRouteBuilder MapLoopApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/loop");

        group.MapGet("/settings", async (
            LoopControlService loops,
            CancellationToken cancellationToken) =>
        {
            var settings = await loops.GetSettingsAsync(cancellationToken);
            return Results.Ok(SupervisorSettingsResponse.From(settings));
        });

        group.MapPut("/settings", async (
            SupervisorSettingsRequest request,
            LoopControlService loops,
            CancellationToken cancellationToken) =>
        {
            var result = await loops.SetMaxConcurrentRunsAsync(
                request.MaxConcurrentRuns,
                ProjectLoopActors.Human,
                cancellationToken);

            return result.Succeeded
                ? Results.Ok(SupervisorSettingsResponse.From(result))
                : Results.BadRequest(new LoopErrorResponse("invalid_limit", result.Message));
        });

        group.MapGet("/{projectId:guid}", async (
            Guid projectId,
            LoopControlService loops,
            CancellationToken cancellationToken) =>
        {
            var result = await loops.GetStatusAsync(projectId, cancellationToken);
            return result.Succeeded
                ? Results.Ok(LoopStatusResponse.From(result.Status!))
                : ToError(result);
        });

        group.MapPost("/{projectId:guid}/start", (
            Guid projectId,
            LoopControlService loops,
            CancellationToken cancellationToken) =>
            ExecuteAsync(loops.StartAsync(projectId, ProjectLoopActors.Human, cancellationToken)));

        group.MapPost("/{projectId:guid}/pause", (
            Guid projectId,
            LoopControlService loops,
            CancellationToken cancellationToken) =>
            ExecuteAsync(loops.PauseAsync(projectId, ProjectLoopActors.Human, cancellationToken)));

        group.MapPost("/{projectId:guid}/resume", (
            Guid projectId,
            LoopControlService loops,
            CancellationToken cancellationToken) =>
            ExecuteAsync(loops.ResumeAsync(projectId, ProjectLoopActors.Human, cancellationToken)));

        group.MapPost("/{projectId:guid}/stop", (
            Guid projectId,
            LoopControlService loops,
            CancellationToken cancellationToken) =>
            ExecuteAsync(loops.StopAsync(projectId, ProjectLoopActors.Human, cancellationToken)));

        group.MapPost("/{projectId:guid}/review-mode", (
            Guid projectId,
            ReviewModeRequest request,
            LoopControlService loops,
            CancellationToken cancellationToken) =>
        {
            if (!TryParseReviewMode(request.Mode, out var mode))
            {
                return Task.FromResult<IResult>(Results.BadRequest(new LoopErrorResponse(
                    "validation",
                    "mode must be 'human' or 'autonomous'.")));
            }

            return ExecuteAsync(loops.SetReviewModeAsync(
                projectId,
                mode,
                ProjectLoopActors.Human,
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
        _ => Results.Problem(result.Message)
    };
}
