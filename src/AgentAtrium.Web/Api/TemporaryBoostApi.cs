using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Web.Api;

/// <summary>
/// HTTP surface for temporary capacity boosts and their estimate.
/// </summary>
/// <remarks>
/// Reading a boost needs project read access. Previewing, starting and stopping one needs the
/// <see cref="ProjectCapability.HireAgent"/> capability, which the auth model reserves for an
/// administrator or a project member the owner deliberately allowed to manage the roster. The
/// estimate is read-only and never creates agents. Start and stop record the authenticated account
/// id as the boost actor; the body cannot choose it.
/// </remarks>
public static class TemporaryBoostApi
{
    public static IEndpointRouteBuilder MapTemporaryBoostApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/boost");

        group.MapGet("/{projectId:guid}", async (
            Guid projectId,
            HttpContext context,
            TemporaryBoostService boosts,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId, ProjectCapability.Read, cancellationToken) is { } denied)
            {
                return denied;
            }

            var views = await boosts.GetBoostsAsync(projectId, cancellationToken);
            var active = views.Where(view => view.IsActive).ToArray();
            return Results.Ok(new TemporaryBoostListResponse(
                projectId,
                active.Sum(view => view.GrantedAgents),
                active.Select(TemporaryBoostStatusResponse.From).ToArray(),
                views.Select(TemporaryBoostStatusResponse.From).ToArray()));
        });

        group.MapGet("/{projectId:guid}/preview", async (
            Guid projectId,
            string? mode,
            Guid? roleId,
            int? count,
            int? minutes,
            int? ceiling,
            Guid[]? taskId,
            bool? snapshot,
            HttpContext context,
            TemporaryBoostService boosts,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId, ProjectCapability.HireAgent, cancellationToken) is { } denied)
            {
                return denied;
            }

            if (!TryParseMode(mode, out var parsedMode))
            {
                return Results.BadRequest(new TemporaryBoostErrorResponse(
                    "validation",
                    "mode must be 'duration', 'taskset' or 'auto'."));
            }

            TemporaryBoostStartRequest request;
            if (parsedMode == TemporaryBoostMode.Auto)
            {
                if (ceiling is null)
                {
                    return Results.BadRequest(new TemporaryBoostErrorResponse(
                        "validation",
                        "ceiling is required for auto mode."));
                }

                request = TemporaryBoostStartRequest.Auto(minutes ?? 30, ceiling.Value);
            }
            else
            {
                if (roleId is not { } selectedRole || count is not { } selectedCount)
                {
                    return Results.BadRequest(new TemporaryBoostErrorResponse(
                        "validation",
                        "roleId and count are required."));
                }

                request = new TemporaryBoostStartRequest(
                    parsedMode,
                    [new TemporaryBoostRoleRequest(selectedRole, selectedCount)],
                    minutes ?? 30,
                    taskId is { Length: > 0 } ? taskId : null,
                    snapshot ?? (taskId is not { Length: > 0 }));
            }

            var preview = await boosts.PreviewAsync(projectId, request, cancellationToken);
            return preview.Error is null && preview.CanStart
                ? Results.Ok(TemporaryBoostPreviewResponse.From(preview))
                : Results.BadRequest(TemporaryBoostPreviewResponse.From(preview));
        });

        group.MapPost("/{projectId:guid}", async (
            Guid projectId,
            TemporaryBoostApiRequest request,
            HttpContext context,
            TemporaryBoostService boosts,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId, ProjectCapability.HireAgent, cancellationToken) is { } denied)
            {
                return denied;
            }

            if (!TryParseMode(request.Mode, out var mode))
            {
                return Results.BadRequest(new TemporaryBoostErrorResponse(
                    "validation",
                    "mode must be 'duration', 'taskset' or 'auto'."));
            }

            if (mode != TemporaryBoostMode.Auto && request.Roles is not { Count: > 0 })
            {
                return Results.BadRequest(new TemporaryBoostErrorResponse(
                    "validation",
                    "At least one role is required."));
            }

            var start = new TemporaryBoostStartRequest(
                mode,
                request.Roles?
                    .Select(role => new TemporaryBoostRoleRequest(role.RoleId, role.Count))
                    .ToArray() ?? [],
                request.Minutes ?? 30,
                request.TaskIds,
                request.SnapshotClaimableTasks ?? request.TaskIds is not { Count: > 0 },
                request.Ceiling);

            // The durable actor is the authenticated account, never the request body. The legacy
            // Actor field stays in the payload for wire compatibility but is deliberately ignored.
            var actor = await context.RequestServices.ResolveActorIdAsync(cancellationToken);
            var result = await boosts.StartAsync(projectId, start, actor, cancellationToken);
            return result.Succeeded
                ? Results.Ok(new TemporaryBoostStartResponse(
                    TemporaryBoostStatusResponse.From(result.Boost!),
                    TemporaryBoostPreviewResponse.From(result.Preview)))
                : Results.BadRequest(new TemporaryBoostErrorResponse(
                    "boost_rejected",
                    result.Error ?? result.Preview.Error ?? "The boost could not be started.",
                    TemporaryBoostPreviewResponse.From(result.Preview)));
        });

        group.MapPost("/{projectId:guid}/stop", async (
            Guid projectId,
            Guid? boostId,
            HttpContext context,
            TemporaryBoostService boosts,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId, ProjectCapability.HireAgent, cancellationToken) is { } denied)
            {
                return denied;
            }

            var actor = await context.RequestServices.ResolveActorIdAsync(cancellationToken);
            var result = await boosts.StopAsync(
                projectId,
                boostId,
                actor,
                cancellationToken);
            return result.Succeeded
                ? Results.Ok(new TemporaryBoostStopResponse(
                    result.Boosts.Sum(view => view.GrantedAgents),
                    result.Boosts.Select(TemporaryBoostStatusResponse.From).ToArray()))
                : Results.BadRequest(new TemporaryBoostErrorResponse(
                    "stop_failed",
                    result.Error ?? "No active boost was stopped."));
        });

        return app;
    }

    private static bool TryParseMode(string? value, out TemporaryBoostMode mode)
    {
        mode = TemporaryBoostMode.Duration;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "duration":
            case "time":
                mode = TemporaryBoostMode.Duration;
                return true;
            case "taskset":
            case "task-set":
            case "tasks":
                mode = TemporaryBoostMode.TaskSet;
                return true;
            case "auto":
            case "elastic":
                mode = TemporaryBoostMode.Auto;
                return true;
            default:
                return false;
        }
    }
}

/// <summary>
/// The boost start body.
/// </summary>
/// <remarks>
/// <c>Actor</c> is kept for wire compatibility and ignored: the endpoint derives the durable actor
/// from the authenticated account, so a request can never attribute a boost to another person or to
/// a trusted internal label such as <c>supervisor</c>.
/// </remarks>
public sealed record TemporaryBoostApiRequest(
    string? Mode,
    IReadOnlyList<TemporaryBoostRoleApiRequest>? Roles,
    int? Minutes = null,
    IReadOnlyList<Guid>? TaskIds = null,
    bool? SnapshotClaimableTasks = null,
    string? Actor = null,
    int? Ceiling = null);

public sealed record TemporaryBoostRoleApiRequest(Guid RoleId, int Count);

public sealed record TemporaryBoostRoleResponse(string Role, int Agents, Guid RoleId)
{
    public static TemporaryBoostRoleResponse From(TemporaryBoostRole role) =>
        new(role.Role, role.Agents, role.RoleId);
}

public sealed record TemporaryBoostPreviewResponse(
    string Mode,
    int RequestedAgents,
    int GrantedAgents,
    int ExtraSlots,
    IReadOnlyList<TemporaryBoostRoleResponse> RoleMix,
    int WorkerLaneCapacity,
    string WorkerSource,
    int ReviewerReservedLanes,
    int WorkerAvailableSlots,
    int? FairShareLimit,
    int OtherReadyProjects,
    int PermanentAgents,
    int ActiveTemporaryAgents,
    int TaskSetSize,
    int RemainingTaskSetTasks,
    DateTimeOffset? ExpiresAt,
    int EstimatedMinutes,
    decimal EstimatedCostUsd,
    bool Capped,
    string? Warning,
    int? Ceiling,
    int WaitingTasks)
{
    public static TemporaryBoostPreviewResponse From(TemporaryBoostPreviewResult preview) =>
        new(
            preview.Mode.ToString(),
            preview.RequestedAgents,
            preview.GrantedAgents,
            preview.ExtraSlots,
            preview.RoleMix.Select(TemporaryBoostRoleResponse.From).ToArray(),
            preview.WorkerLaneCapacity,
            preview.WorkerSource,
            preview.ReviewerReservedLanes,
            preview.WorkerAvailableSlots,
            preview.FairShareLimit,
            preview.OtherReadyProjects,
            preview.PermanentAgents,
            preview.ActiveTemporaryAgents,
            preview.TaskSetSize,
            preview.RemainingTaskSetTasks,
            preview.ExpiresAt,
            preview.EstimatedMinutes,
            preview.EstimatedCostUsd,
            preview.Capped,
            preview.Warning,
            preview.Ceiling,
            preview.WaitingTasks);
}

public sealed record TemporaryBoostStatusResponse(
    Guid Id,
    string Mode,
    string Status,
    int RequestedAgents,
    int GrantedAgents,
    int? Ceiling,
    IReadOnlyList<TemporaryBoostRoleResponse> Roles,
    int TaskSetSize,
    int? RemainingTaskSetTasks,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? StoppedAt,
    bool IsActive,
    string? Warning,
    string CreatedBy)
{
    public static TemporaryBoostStatusResponse From(TemporaryBoostView view) =>
        new(
            view.Id,
            view.Mode.ToString(),
            view.Status.ToString(),
            view.RequestedAgents,
            view.GrantedAgents,
            view.Ceiling,
            view.Roles.Select(TemporaryBoostRoleResponse.From).ToArray(),
            view.TaskSetSize,
            view.RemainingTaskSetTasks,
            view.ExpiresAt,
            view.CreatedAt,
            view.CompletedAt,
            view.StoppedAt,
            view.IsActive,
            view.Warning,
            view.CreatedBy);
}

public sealed record TemporaryBoostListResponse(
    Guid ProjectId,
    int ActiveAgents,
    IReadOnlyList<TemporaryBoostStatusResponse> Active,
    IReadOnlyList<TemporaryBoostStatusResponse> All);

public sealed record TemporaryBoostStartResponse(
    TemporaryBoostStatusResponse Boost,
    TemporaryBoostPreviewResponse Preview);

public sealed record TemporaryBoostStopResponse(
    int StoppedAgents,
    IReadOnlyList<TemporaryBoostStatusResponse> Boosts);

public sealed record TemporaryBoostErrorResponse(
    string Error,
    string Message,
    TemporaryBoostPreviewResponse? Preview = null);
