using AgentAtrium.Core.Workers;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Web.Api;

/// <summary>HTTP surface for the worker registry and heartbeat.</summary>
public static class WorkerApi
{
    public static IEndpointRouteBuilder MapWorkerApi(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/workers");
        var worker = app.MapGroup("/api/worker");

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
            CancellationToken cancellationToken) =>
        {
            var token = ReadBearerToken(context);
            var result = await workers.HeartbeatAsync(token, request, cancellationToken);
            return result is null
                ? Results.Unauthorized()
                : Results.Ok(result);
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
