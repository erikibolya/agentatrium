using System.Security.Claims;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>The two global capabilities that can be granted to a project member.</summary>
public enum ProjectCapability
{
    /// <summary>Read the project's board, runs, review evidence and reports.</summary>
    Read,

    /// <summary>Create a task or intake goal inside the project.</summary>
    SubmitTask,

    /// <summary>Approve or reject reviewer-approved work for the project.</summary>
    ReviewDecision,

    /// <summary>Edit project settings and archive, restore or delete the project.</summary>
    ManageProject,

    /// <summary>Hire, boost or remove agents on the project roster.</summary>
    HireAgent,

    /// <summary>Start, pause, stop or reconfigure the project loop and autonomy runs.</summary>
    ManageLoop
}

/// <summary>Typed result of one project access check. Never carries another project's data.</summary>
public enum ProjectAccessError
{
    None,

    /// <summary>No authenticated human or machine principal.</summary>
    NotAuthenticated,

    /// <summary>The project row does not exist.</summary>
    ProjectNotFound,

    /// <summary>The account is not a member; callers must treat this as not found.</summary>
    NotMember,

    /// <summary>The account is a member but lacks the capability, for example CanReview.</summary>
    Forbidden,

    /// <summary>The operation is reserved for administrators.</summary>
    AdminRequired
}

public sealed record ProjectAccessDecision(
    bool Allowed,
    ProjectAccessError Error,
    Guid ProjectId,
    bool IsAdmin = false,
    bool CanReview = false)
{
    public static ProjectAccessDecision AllowedAccess(
        Guid projectId,
        bool isAdmin,
        bool canReview) =>
        new(true, ProjectAccessError.None, projectId, isAdmin, canReview);

    public static ProjectAccessDecision Denied(ProjectAccessError error, Guid projectId) =>
        new(false, error, projectId);
}

/// <summary>
/// The authenticated identity the request or circuit is acting as. <see cref="AccountId"/> is null
/// for a machine principal such as the MCP bearer token.
/// </summary>
public sealed record CurrentAccountIdentity(Guid? AccountId, bool IsMachine);

/// <summary>Supplies the acting identity to the authorization layer.</summary>
public interface ICurrentAccount
{
    Task<CurrentAccountIdentity?> GetAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Resolves the acting account from the HTTP cookie first and from the Blazor circuit's
/// authentication state second. The HTTP context is present during static SSR and API requests;
/// after a circuit starts, the scoped <see cref="AuthenticationStateProvider"/> is the live source.
/// </summary>
public sealed class AtriumCurrentAccount(
    IHttpContextAccessor httpContextAccessor,
    IServiceProvider services) : ICurrentAccount
{
    public async Task<CurrentAccountIdentity?> GetAsync(
        CancellationToken cancellationToken = default)
    {
        var principal = httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true)
        {
            var provider = services.GetService<AuthenticationStateProvider>();
            if (provider is not null)
            {
                try
                {
                    principal = (await provider.GetAuthenticationStateAsync()).User;
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // A circuit that cannot resolve its state is anonymous, never implicitly allowed.
                    principal = null;
                }
            }
        }

        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        // The MCP surface authenticates a machine, not an account. Read-only tool calls keep their
        // existing full-instance read behavior; they can never reach a human write path here.
        if (principal.IsInRole("Mcp"))
        {
            return new CurrentAccountIdentity(null, IsMachine: true);
        }

        return Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var accountId)
            ? new CurrentAccountIdentity(accountId, IsMachine: false)
            : null;
    }
}

/// <summary>
/// Single server-side authority for project access. Admin bypasses membership; a User must have a
/// <see cref="ProjectMembership"/> row and, for a review decision, <c>CanReview</c>.
/// </summary>
public interface IProjectAccess
{
    Task<ProjectAccessDecision> CheckAsync(
        Guid projectId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default);

    Task<ProjectAccessDecision> CheckRunAsync(
        Guid runId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default);

    Task<ProjectAccessDecision> CheckAutonomySessionAsync(
        Guid sessionId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default);

    Task<bool> IsAdminAsync(CancellationToken cancellationToken = default);

    Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Null means every project (an administrator or the read-only machine principal). A regular
    /// user gets only the ids that have a membership; an unauthenticated caller gets an empty set.
    /// </summary>
    Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class ProjectAccessService(
    IDbContextFactory<AtriumDbContext> factory,
    ICurrentAccount currentAccount) : IProjectAccess
{
    public async Task<ProjectAccessDecision> CheckAsync(
        Guid projectId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default)
    {
        var identity = await currentAccount.GetAsync(cancellationToken);
        if (identity is null)
        {
            return ProjectAccessDecision.Denied(ProjectAccessError.NotAuthenticated, projectId);
        }

        if (identity.IsMachine && capability == ProjectCapability.Read)
        {
            // The machine surface is a full-instance *reader*, not an administrator or a reviewer.
            // Read authority is the Allowed result itself (and the null visible-project set); the
            // public decision must never hand a future write path the human admin bypass.
            return ProjectAccessDecision.AllowedAccess(projectId, isAdmin: false, canReview: false);
        }

        if (identity.AccountId is not { } accountId)
        {
            return ProjectAccessDecision.Denied(ProjectAccessError.NotAuthenticated, projectId);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var account = await db.Accounts
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == accountId, cancellationToken);
        if (account is null || account.DeactivatedAt is not null)
        {
            return ProjectAccessDecision.Denied(ProjectAccessError.NotAuthenticated, projectId);
        }

        if (!await db.Projects.AsNoTracking().AnyAsync(row => row.Id == projectId, cancellationToken))
        {
            return ProjectAccessDecision.Denied(ProjectAccessError.ProjectNotFound, projectId);
        }

        if (account.Role == AccountRole.Admin)
        {
            return ProjectAccessDecision.AllowedAccess(projectId, isAdmin: true, canReview: true);
        }

        var membership = await db.ProjectMemberships
            .AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.ProjectId == projectId && row.AccountId == accountId,
                cancellationToken);
        if (membership is null)
        {
            return ProjectAccessDecision.Denied(ProjectAccessError.NotMember, projectId);
        }

        return capability switch
        {
            ProjectCapability.Read or ProjectCapability.SubmitTask =>
                ProjectAccessDecision.AllowedAccess(
                    projectId,
                    isAdmin: false,
                    canReview: membership.CanReview),
            ProjectCapability.ReviewDecision when membership.CanReview =>
                ProjectAccessDecision.AllowedAccess(projectId, isAdmin: false, canReview: true),
            ProjectCapability.ReviewDecision =>
                ProjectAccessDecision.Denied(ProjectAccessError.Forbidden, projectId),
            ProjectCapability.ManageProject or
                ProjectCapability.HireAgent or
                ProjectCapability.ManageLoop =>
                ProjectAccessDecision.Denied(ProjectAccessError.AdminRequired, projectId),
            _ => ProjectAccessDecision.Denied(ProjectAccessError.Forbidden, projectId)
        };
    }

    public async Task<ProjectAccessDecision> CheckRunAsync(
        Guid runId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var projectId = await db.Runs
            .AsNoTracking()
            .Where(row => row.Id == runId)
            .Select(row => (Guid?)row.Task.ProjectId)
            .SingleOrDefaultAsync(cancellationToken);

        return projectId is { } id
            ? await CheckAsync(id, capability, cancellationToken)
            : ProjectAccessDecision.Denied(ProjectAccessError.ProjectNotFound, Guid.Empty);
    }

    public async Task<ProjectAccessDecision> CheckAutonomySessionAsync(
        Guid sessionId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var projectId = await db.AutonomySessions
            .AsNoTracking()
            .Where(row => row.Id == sessionId)
            .Select(row => (Guid?)row.ProjectId)
            .SingleOrDefaultAsync(cancellationToken);

        return projectId is { } id
            ? await CheckAsync(id, capability, cancellationToken)
            : ProjectAccessDecision.Denied(ProjectAccessError.ProjectNotFound, Guid.Empty);
    }

    public async Task<bool> IsAdminAsync(CancellationToken cancellationToken = default)
    {
        var identity = await currentAccount.GetAsync(cancellationToken);
        if (identity is null)
        {
            return false;
        }

        if (identity.IsMachine)
        {
            // The machine surface is a full-instance *reader* only. It is never an administrator:
            // a future write tool must not inherit the human admin bypass.
            return false;
        }

        if (identity.AccountId is not { } accountId)
        {
            return false;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var account = await db.Accounts
            .AsNoTracking()
            .Where(row => row.Id == accountId)
            .Select(row => new { row.Role, row.DeactivatedAt })
            .SingleOrDefaultAsync(cancellationToken);
        return account is { DeactivatedAt: null, Role: AccountRole.Admin };
    }

    public async Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default)
    {
        var identity = await currentAccount.GetAsync(cancellationToken);
        return identity is { IsMachine: false } ? identity.AccountId : null;
    }

    public async Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(
        CancellationToken cancellationToken = default)
    {
        var identity = await currentAccount.GetAsync(cancellationToken);
        if (identity is null)
        {
            return new HashSet<Guid>();
        }

        if (identity.IsMachine)
        {
            return null;
        }

        if (identity.AccountId is not { } accountId)
        {
            return new HashSet<Guid>();
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var account = await db.Accounts
            .AsNoTracking()
            .Where(row => row.Id == accountId)
            .Select(row => new { row.Role, row.DeactivatedAt })
            .SingleOrDefaultAsync(cancellationToken);
        if (account is null || account.DeactivatedAt is not null)
        {
            return new HashSet<Guid>();
        }

        if (account.Role == AccountRole.Admin)
        {
            return null;
        }

        var ids = await db.ProjectMemberships
            .AsNoTracking()
            .Where(row => row.AccountId == accountId)
            .Select(row => row.ProjectId)
            .ToListAsync(cancellationToken);
        return ids.ToHashSet();
    }
}

/// <summary>
/// Convenience checks for services whose authorization is optional in isolated unit tests. A null
/// access service means the caller is a test or an internal system path and is allowed; production
/// always resolves the registered service, so every real read and write is checked.
/// </summary>
public static class ProjectAccessExtensions
{
    public static async Task<bool> AllowsAsync(
        this IProjectAccess? access,
        Guid projectId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default) =>
        access is null || (await access.CheckAsync(projectId, capability, cancellationToken)).Allowed;

    public static async Task<bool> AllowsRunAsync(
        this IProjectAccess? access,
        Guid runId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default) =>
        access is null || (await access.CheckRunAsync(runId, capability, cancellationToken)).Allowed;

    public static async Task<bool> AllowsAutonomySessionAsync(
        this IProjectAccess? access,
        Guid sessionId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default) =>
        access is null || (await access.CheckAutonomySessionAsync(sessionId, capability, cancellationToken)).Allowed;

    public static async Task<bool> IsAdminOrSystemAsync(
        this IProjectAccess? access,
        CancellationToken cancellationToken = default) =>
        access is null || await access.IsAdminAsync(cancellationToken);

    public static async Task<IReadOnlySet<Guid>?> VisibleProjectIdsOrAllAsync(
        this IProjectAccess? access,
        CancellationToken cancellationToken = default) =>
        access is null ? null : await access.GetVisibleProjectIdsAsync(cancellationToken);
}
