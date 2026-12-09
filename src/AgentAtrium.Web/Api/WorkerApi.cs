using AgentAtrium.Core.Workers;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Web.Api;

/// <summary>HTTP surface for the worker registry and heartbeat.</summary>
public static class WorkerApi
{
    public static IEndpointRouteBuilder MapWorkerApi(this IEndpointRouteBuilder app)
    {
        // The registry UI is a human surface and uses the cookie. Worker-facing calls carry a
        // per-worker bearer token and are checked by the service, so they stay off the cookie
        // challenge and return 401 themselves.
        var admin = app.MapGroup("/api/workers");
        admin.AddEndpointFilter(async (context, next) =>
        {
            var denied = await context.HttpContext.AuthorizeInstanceAdminAsync(
                context.HttpContext.RequestAborted);
            return denied ?? await next(context);
        });
        var worker = app.MapGroup("/api/worker").AllowAnonymous();

        admin.MapGet("/", async (
            WorkerRegistryService workers,
            CancellationToken cancellationToken) =>
            Results.Ok(await workers.GetAllAsync(cancellationToken)));

        admin.MapPost("/", async (
            WorkerCreateRequest request,
            WorkerRegistryService workers,
            CancellationToken cancellationToken) =>
        {
            var result = await workers.CreateAsync(request.Name, cancellationToken);
            return result.Succeeded
                ? Results.Ok(new WorkerCreateResponse(result.Worker!, result.Token!))
                : Results.BadRequest(new WorkerErrorResponse("validation", result.Error ?? "The worker was not created."));
        });

        admin.MapPost("/{workerId:guid}/revoke", async (
            Guid workerId,
            WorkerRegistryService workers,
            CancellationToken cancellationToken) =>
        {
            var result = await workers.RevokeAsync(workerId, cancellationToken);
            return result.Succeeded
                ? Results.Ok(result.Worker)
                : Results.NotFound(new WorkerErrorResponse("not_found", result.Error ?? "The worker does not exist."));
        });

        worker.MapPost("/heartbeat", async (
            HttpContext context,
            WorkerHeartbeatRequest request,
            WorkerRegistryService workers,
            WorkerCommandService commands,
            CancellationToken cancellationToken) =>
        {
            var token = ReadBearerToken(context);
            var result = await workers.HeartbeatAsync(token, request, cancellationToken);
            if (result is null)
            {
                return Results.Unauthorized();
            }

            await commands.ExtendLeasesAsync(
                result.WorkerId,
                request.WorkerInstanceId,
                request.ActiveCommandIds,
                cancellationToken);
            return Results.Ok(result);
        });

        worker.MapGet("/me", async (
            HttpContext context,
            WorkerRegistryService workers,
            CancellationToken cancellationToken) =>
        {
            var token = ReadBearerToken(context);
            var result = await workers.GetByTokenAsync(token, cancellationToken);
            return result is null
                ? Results.Unauthorized()
                : Results.Ok(result);
        });

        worker.MapPost("/commands/next", async (
            HttpContext context,
            WorkerCommandClaimRequest? claim,
            WorkerRegistryService workers,
            WorkerCommandService commands,
            CancellationToken cancellationToken) =>
        {
            var worker = await workers.GetByTokenAsync(ReadBearerToken(context), cancellationToken);
            if (worker is null)
            {
                return Results.Unauthorized();
            }

            // Older workers send no body and keep the unconditional claim. A current worker sends
            // exactly the lanes whose bounded queue has room, so a full lane cannot starve the rest.
            // NextAsync re-checks the worker registry inside the claim SQL, so a revoke that commits
            // between this token check and the claim cannot hand a command to the revoked worker.
            var command = await commands.NextAsync(worker.Id, claim?.Lanes, cancellationToken);
            return command is null ? Results.NoContent() : Results.Ok(command);
        });

        worker.MapPost("/commands/{commandId:guid}/complete", async (
            Guid commandId,
            HttpContext context,
            WorkerCommandResultRequest request,
            WorkerRegistryService workers,
            WorkerCommandService commands,
            CancellationToken cancellationToken) =>
        {
            var worker = await workers.GetByTokenAsync(ReadBearerToken(context), cancellationToken);
            if (worker is null)
            {
                return Results.Unauthorized();
            }

            var applied = await commands.CompleteAsync(worker.Id, commandId, request, cancellationToken);
            return applied is null
                ? Results.NotFound(new WorkerErrorResponse(
                    "not_found",
                    "The worker command does not exist for this worker."))
                : Results.Ok(applied);
        });

        return app;
    }

    private static string? ReadBearerToken(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        return header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? header[prefix.Length..].Trim()
            : null;
    }
}

/// <summary>Typed error body for worker registry failures.</summary>
public sealed record WorkerErrorResponse(string Error, string? Message);
