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

        // Platform-triggered self-update. It is queued, not awaited: the worker may take minutes to
        // publish, stop and restart. The next heartbeat proves the new commit.
        admin.MapPost("/{workerId:guid}/update", async (
            Guid workerId,
            WorkerUpdateService updates,
            CancellationToken cancellationToken) =>
        {
            var decision = await updates.RequestAsync(workerId, cancellationToken);
            return decision.Accepted
                ? Results.Ok(decision)
                : Results.Json(decision, statusCode: StatusCodes.Status409Conflict);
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

            await commands.ExtendLeasesAsync(result.WorkerId, cancellationToken);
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
            WorkerRegistryService workers,
            WorkerCommandService commands,
            CancellationToken cancellationToken) =>
        {
            var worker = await workers.GetByTokenAsync(ReadBearerToken(context), cancellationToken);
            if (worker is null)
            {
                return Results.Unauthorized();
            }

            var command = await commands.NextAsync(worker.Id, cancellationToken);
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
            return applied ? Results.NoContent() : Results.NotFound();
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
