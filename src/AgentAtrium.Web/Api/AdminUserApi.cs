using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Infrastructure;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Web.Api;

public sealed record AdminUserProjectResponse(
    Guid ProjectId,
    string ProjectName,
    bool CanReview,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? CreatedBy,
    string? UpdatedBy);

public sealed record AdminUserResponse(
    Guid Id,
    string DisplayName,
    string Email,
    string Role,
    bool IsActive,
    DateTimeOffset? DeactivatedAt,
    string? DeactivatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastLoginAt,
    DateTimeOffset? RoleChangedAt,
    string? RoleChangedBy,
    IReadOnlyList<AdminUserProjectResponse> Projects);

public sealed record AdminUserListResponse(
    IReadOnlyList<AdminUserResponse> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int TotalPages,
    int ActiveAdminCount);

public sealed record AdminUserRoleRequest(string? Role);

public sealed record AdminUserActiveRequest(bool Active);

/// <summary>
/// Administrator-only account administration over HTTP. Every endpoint re-checks the
/// administrator role in the service, so a user who knows the URL cannot list, promote, demote or
/// deactivate another account. The JSON never carries a password hash or security stamp.
/// </summary>
public static class AdminUserApi
{
    public static IEndpointRouteBuilder MapAdminUserApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/admin/users")
            .RequireAuthorization(AtriumPolicies.InstanceAdmin);

        group.MapGet("/", async (
            int? page,
            int? pageSize,
            HttpContext context,
            AdminUserService users,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeInstanceAdminAsync(cancellationToken) is { } denied)
            {
                return denied;
            }

            var result = await users.ListAsync(
                page ?? 1,
                pageSize ?? AdminUserService.DefaultPageSize,
                cancellationToken);
            if (result is null)
            {
                return Results.Forbid();
            }

            return Results.Ok(new AdminUserListResponse(
                result.Users.Select(ToResponse).ToArray(),
                result.Page,
                result.PageSize,
                result.TotalCount,
                result.TotalPages,
                result.ActiveAdminCount));
        });

        group.MapPost("/{accountId:guid}/role", async (
            Guid accountId,
            AdminUserRoleRequest request,
            HttpContext context,
            AdminUserService users,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeInstanceAdminAsync(cancellationToken) is { } denied)
            {
                return denied;
            }

            if (!Enum.TryParse<AccountRole>(request.Role, ignoreCase: true, out var role)
                || !Enum.IsDefined(role))
            {
                return Results.BadRequest(new ProjectAccessErrorResponse(
                    "validation",
                    "Choose a valid account role."));
            }

            var result = await users.SetRoleAsync(accountId, role, cancellationToken);
            return result.Succeeded
                ? Results.Ok(new { message = result.Message })
                : ToError(result);
        });

        group.MapPost("/{accountId:guid}/active", async (
            Guid accountId,
            AdminUserActiveRequest request,
            HttpContext context,
            AdminUserService users,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeInstanceAdminAsync(cancellationToken) is { } denied)
            {
                return denied;
            }

            var result = await users.SetActiveAsync(accountId, request.Active, cancellationToken);
            return result.Succeeded
                ? Results.Ok(new { message = result.Message })
                : ToError(result);
        });

        return app;
    }

    private static AdminUserResponse ToResponse(AdminUserView user) =>
        new(
            user.Id,
            user.DisplayName,
            user.Email,
            user.Role.ToString(),
            user.IsActive,
            user.DeactivatedAt,
            user.DeactivatedBy,
            user.CreatedAt,
            user.LastLoginAt,
            user.RoleChangedAt,
            user.RoleChangedBy,
            user.Projects.Select(project => new AdminUserProjectResponse(
                project.ProjectId,
                project.ProjectName,
                project.CanReview,
                project.CreatedAt,
                project.UpdatedAt,
                project.CreatedBy,
                project.UpdatedBy)).ToArray());

    private static IResult ToError(AdminUserResult result) => result.Error switch
    {
        AdminUserError.AdminRequired => Results.Json(
            new ProjectAccessErrorResponse("forbidden", result.Message ?? "Only an administrator can manage users."),
            statusCode: StatusCodes.Status403Forbidden),
        AdminUserError.UserNotFound => Results.NotFound(
            new ProjectAccessErrorResponse("account_not_found", result.Message ?? "The account does not exist.")),
        AdminUserError.LastAdminRequired => Results.Conflict(
            new ProjectAccessErrorResponse("last_admin", result.Message ?? "The last administrator is protected.")),
        _ => Results.BadRequest(
            new ProjectAccessErrorResponse("validation", result.Message ?? "The request is invalid."))
    };
}
