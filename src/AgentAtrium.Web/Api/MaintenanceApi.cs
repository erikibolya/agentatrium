using AgentAtrium.Supervisor;

namespace AgentAtrium.Web.Api;

/// <summary>
/// Deployment maintenance surface. The deployer calls <c>POST /api/maintenance/drain</c> before
/// pulling a new image and only restarts the app when the response is Ready. The new process (or
/// the deployer) calls resume; startup recovery does it automatically. Like the loop API, this is
/// a local/LAN control surface until the application authentication boundary exists.
/// </summary>
public static class MaintenanceApi
{
    public static IEndpointRouteBuilder MapMaintenanceApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/maintenance");

        group.MapGet("/status", async (
            MaintenanceCoordinator maintenance,
            CancellationToken cancellationToken) =>
            Results.Ok(await maintenance.GetStatusAsync(cancellationToken)));

        group.MapPost("/drain", async (
            MaintenanceDrainApiRequest? request,
            MaintenanceCoordinator maintenance,
            CancellationToken cancellationToken) =>
        {
            var drainRequest = new MaintenanceDrainRequest(
                request?.Actor,
                request?.TimeoutSeconds,
                request?.Reason);

            var status = await maintenance.BeginDrainAsync(drainRequest, cancellationToken);

            // A caller that does not want to hold the HTTP request open polls /status itself.
            if (request?.Wait == false)
            {
                return Results.Json(status, statusCode: StatusCodes.Status202Accepted);
            }

            if (status.State == nameof(AgentAtrium.Core.Domain.MaintenanceDrainState.Draining)
                && status.DrainId is { } drainId)
            {
                status = await maintenance.WaitForDrainAsync(drainId, cancellationToken);
            }

            return status.IsReady
                ? Results.Ok(status)
                : Results.Json(status, statusCode: StatusCodes.Status409Conflict);
        });

        // Called by the deployer after the new app is healthy, or by a human rolling a drain back.
        group.MapPost("/resume", async (
            MaintenanceActorApiRequest? request,
            MaintenanceCoordinator maintenance,
            CancellationToken cancellationToken) =>
        {
            var actor = MaintenanceCoordinator.NormalizeActor(request?.Actor ?? "deploy");
            return Results.Ok(await maintenance.ResumeAsync(actor, cancellationToken));
        });

        // Cancels the deploy and resumes the paused loops. The response keeps the remaining work
        // in the report so an aborted deploy is never silent.
        group.MapPost("/abort", async (
            MaintenanceActorApiRequest? request,
            MaintenanceCoordinator maintenance,
            CancellationToken cancellationToken) =>
        {
            var actor = MaintenanceCoordinator.NormalizeActor(request?.Actor ?? "deploy");
            return Results.Ok(await maintenance.AbortAsync(actor, cancellationToken));
        });

        return app;
    }
}

/// <summary>Body for <c>POST /api/maintenance/drain</c>. All fields are optional.</summary>
public sealed record MaintenanceDrainApiRequest(
    string? Actor,
    int? TimeoutSeconds,
    bool? Wait,
    string? Reason);

/// <summary>Body for <c>POST /api/maintenance/resume</c> and <c>/abort</c>.</summary>
public sealed record MaintenanceActorApiRequest(string? Actor);
