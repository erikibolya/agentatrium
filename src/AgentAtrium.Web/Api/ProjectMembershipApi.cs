using AgentAtrium.Web.Infrastructure;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Web.Api;

public sealed record ProjectMemberResponse(
    Guid AccountId,
    string DisplayName,
    string Email,
    string Role,
    bool CanReview,
    bool IsActive,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? CreatedBy,
    string? UpdatedBy);

public sealed record ProjectMemberRequest(Guid AccountId, bool CanReview);

public sealed record ProjectMemberEmailRequest(string? Email, bool CanReview);

public sealed record ProjectAccountResponse(Guid Id, string DisplayName, string Email, string Role);

/// <summary>
/// Administrator-only project sharing. A membership is the unique (project, account) row and
/// <c>CanReview</c> separately grants review decisions. Every endpoint re-checks the administrator
/// role in the service, so a forged project id cannot bypass the Blazor page.
/// </summary>
public static class ProjectMembershipApi
{
    public static IEndpointRouteBuilder MapProjectMembershipApi(this IEndpointRouteBuilder app)
    {
        var projects = app.MapGroup("/api/projects")
            .RequireAuthorization(AtriumPolicies.InstanceAdmin);
        var accounts = app.MapGroup("/api/accounts")
            .RequireAuthorization(AtriumPolicies.InstanceAdmin);

        projects.MapGet("/{projectId:guid}/members", async (
            Guid projectId,
            HttpContext context,
            ProjectMembershipService members,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ManageProject,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var list = await members.ListAsync(projectId, cancellationToken);
            return list is null
                ? Results.NotFound()
                : Results.Ok(list.Select(ToResponse).ToArray());
        });

        projects.MapPost("/{projectId:guid}/members", async (
            Guid projectId,
            ProjectMemberRequest request,
            HttpContext context,
            ProjectMembershipService members,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ManageProject,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var result = await members.SetAsync(
                projectId,
                request.AccountId,
                request.CanReview,
                cancellationToken);
            return result.Succeeded
                ? Results.Ok(result.Member is null ? null : ToResponse(result.Member))
                : ToError(result);
        });

        projects.MapPost("/{projectId:guid}/members/by-email", async (
            Guid projectId,
            ProjectMemberEmailRequest request,
            HttpContext context,
            ProjectMembershipService members,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ManageProject,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var result = await members.GrantByEmailAsync(
                projectId,
                request.Email,
                request.CanReview,
                cancellationToken);
            return result.Succeeded
                ? Results.Ok(result.Member is null ? null : ToResponse(result.Member))
                : ToError(result);
        });

        projects.MapDelete("/{projectId:guid}/members/{accountId:guid}", async (
            Guid projectId,
            Guid accountId,
            HttpContext context,
            ProjectMembershipService members,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ManageProject,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var result = await members.RemoveAsync(projectId, accountId, cancellationToken);
            return result.Succeeded
                ? Results.NoContent()
                : ToError(result);
        });

        accounts.MapGet("/", async (
            HttpContext context,
            ProjectMembershipService members,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeInstanceAdminAsync(cancellationToken) is { } denied)
            {
                return denied;
            }

            var list = await members.ListAccountsAsync(cancellationToken);
            return list is null
                ? Results.Forbid()
                : Results.Ok(list.Select(account => new ProjectAccountResponse(
                    account.Id,
                    account.DisplayName,
                    account.Email,
                    account.Role.ToString())).ToArray());
        });

        return app;
    }

    private static ProjectMemberResponse ToResponse(ProjectMemberView member) =>
        new(
            member.AccountId,
            member.DisplayName,
            member.Email,
            member.Role.ToString(),
            member.CanReview,
            member.IsActive,
            member.CreatedAt,
            member.UpdatedAt,
            member.CreatedBy,
            member.UpdatedBy);

    private static IResult ToError(ProjectMembershipResult result) => result.Error switch
    {
        ProjectMembershipError.ProjectNotFound => Results.NotFound(
            new ProjectAccessErrorResponse("project_not_found", result.Message ?? "The project does not exist.")),
        ProjectMembershipError.AccountNotFound => Results.NotFound(
            new ProjectAccessErrorResponse("account_not_found", result.Message ?? "The account does not exist.")),
        ProjectMembershipError.AccountInactive => Results.BadRequest(
            new ProjectAccessErrorResponse("account_inactive", result.Message ?? "The account is deactivated.")),
        ProjectMembershipError.AdminRequired => Results.Json(
            new ProjectAccessErrorResponse("forbidden", result.Message ?? "Only an administrator can share projects."),
            statusCode: StatusCodes.Status403Forbidden),
        ProjectMembershipError.Validation => Results.BadRequest(
            new ProjectAccessErrorResponse("validation", result.Message ?? "The request is invalid.")),
        _ => Results.Conflict(
            new ProjectAccessErrorResponse("conflict", result.Message ?? "The membership changed."))
    };
}
