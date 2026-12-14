using System.Security.Cryptography;
using System.Text;
using AgentAtrium.Supervisor;
using Microsoft.Extensions.Configuration;

namespace AgentAtrium.Web.Api;

/// <summary>
/// Deployment maintenance surface. The deployer calls <c>POST /api/maintenance/drain</c> before
/// pulling a new image and only restarts the app when the response is Ready. The new process (or
/// the deployer) calls resume; startup recovery does it automatically. <c>GET /status</c> reports
/// <c>Blocked</c> when the claim gate is closed without an active drain row, so no client treats a
/// missing drain as idle work. This is a machine surface, not a human one: it requires the
/// deployment key from <c>Maintenance:ApiKey</c> in the <see cref="KeyHeader"/> header and
/// returns 401 otherwise.
/// </summary>
public static class MaintenanceApi
{
    public const string KeyHeader = "X-Atrium-Maintenance-Key";

    public static IEndpointRouteBuilder MapMaintenanceApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/maintenance").AllowAnonymous();
        group.AddEndpointFilter(async (context, next) =>
        {
            var configuration = context.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
            var configured = configuration["Maintenance:ApiKey"];
            var provided = context.HttpContext.Request.Headers[KeyHeader].ToString();

            return KeyMatches(configured, provided)
                ? await next(context)
                : Results.Json(
                    new { error = "unauthorized" },
                    statusCode: StatusCodes.Status401Unauthorized);
        });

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

    private static bool KeyMatches(string? configured, string? provided)
    {
        if (string.IsNullOrWhiteSpace(configured) || string.IsNullOrWhiteSpace(provided))
        {
            return false;
        }

        // Hash both sides so the comparison is fixed-length even when the supplied key differs.
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(configured));
        var actual = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        return CryptographicOperations.FixedTimeEquals(expected, actual);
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
