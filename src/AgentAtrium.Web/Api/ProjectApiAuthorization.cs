using AgentAtrium.Web.Services;

namespace AgentAtrium.Web.Api;

/// <summary>Stable JSON body for a refused project-scoped API call.</summary>
public sealed record ProjectAccessErrorResponse(string Error, string Message);

/// <summary>
/// Server-side API authorization. Every project-, run- or session-scoped endpoint names the
/// capability it needs; a non-member gets 404 (the project is never confirmed to exist), a member
/// without the capability gets 403. When the host has no access service (isolated endpoint tests)
/// the guard is a no-op; production always registers <see cref="IProjectAccess"/>.
/// </summary>
internal static class ProjectApiAuthorization
{
    public static Task<IResult?> AuthorizeProjectAsync(
        this HttpContext context,
        Guid projectId,
        ProjectCapability capability,
        CancellationToken cancellationToken)
    {
        var access = context.RequestServices.GetService<IProjectAccess>();
        return access is null
            ? Task.FromResult<IResult?>(null)
            : CheckAsync(
                access.CheckAsync(projectId, capability, cancellationToken),
                "project_not_found",
                "The requested project is not available.");
    }

    public static Task<IResult?> AuthorizeRunAsync(
        this HttpContext context,
        Guid runId,
        ProjectCapability capability,
        CancellationToken cancellationToken)
    {
        var access = context.RequestServices.GetService<IProjectAccess>();
        return access is null
            ? Task.FromResult<IResult?>(null)
            : CheckAsync(
                access.CheckRunAsync(runId, capability, cancellationToken),
                "run_not_found",
                "The requested run is not available.");
    }

    public static Task<IResult?> AuthorizeAutonomySessionAsync(
        this HttpContext context,
        Guid sessionId,
        ProjectCapability capability,
        CancellationToken cancellationToken)
    {
        var access = context.RequestServices.GetService<IProjectAccess>();
        return access is null
            ? Task.FromResult<IResult?>(null)
            : CheckAsync(
                access.CheckAutonomySessionAsync(sessionId, capability, cancellationToken),
                "session_not_found",
                "The requested autonomy session is not available.");
    }

    public static async Task<IResult?> AuthorizeInstanceAdminAsync(
        this HttpContext context,
        CancellationToken cancellationToken)
    {
        var access = context.RequestServices.GetService<IProjectAccess>();
        if (access is null || await access.IsAdminAsync(cancellationToken))
        {
            return null;
        }

        return Forbidden("Only an administrator can use this endpoint.");
    }

    private static async Task<IResult?> CheckAsync(
        Task<ProjectAccessDecision> pending,
        string notFoundError,
        string notFoundMessage)
    {
        var decision = await pending;
        if (decision.Allowed)
        {
            return null;
        }

        return decision.Error switch
        {
            ProjectAccessError.NotAuthenticated => Results.Unauthorized(),
            ProjectAccessError.ProjectNotFound or ProjectAccessError.NotMember =>
                Results.NotFound(new ProjectAccessErrorResponse(notFoundError, notFoundMessage)),
            _ => Forbidden("Your account does not have permission for this action.")
        };
    }

    private static IResult Forbidden(string message) =>
        Results.Json(
            new ProjectAccessErrorResponse("forbidden", message),
            statusCode: StatusCodes.Status403Forbidden);
}
