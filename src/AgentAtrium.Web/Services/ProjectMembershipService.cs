using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Security;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Localization;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>One account's access to one project, as shown in the admin sharing panel.</summary>
public sealed record ProjectMemberView(
    Guid AccountId,
    string DisplayName,
    string Email,
    AccountRole Role,
    bool CanReview,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? CreatedBy = null,
    string? UpdatedBy = null,
    bool IsActive = true)
{
    public bool IsAdmin => Role == AccountRole.Admin;
}

/// <summary>One account that can be shared into a project.</summary>
public sealed record ProjectAccountOption(Guid Id, string DisplayName, string Email, AccountRole Role);

public enum ProjectMembershipError
{
    None,
    ProjectNotFound,
    AccountNotFound,
    AccountInactive,
    AdminRequired,
    Validation,
    Conflict
}

public sealed record ProjectMembershipResult(
    bool Succeeded,
    ProjectMembershipError Error,
    string? Message,
    ProjectMemberView? Member = null)
{
    public static ProjectMembershipResult Success(ProjectMemberView? member, string? message = null) =>
        new(true, ProjectMembershipError.None, message, member);

    public static ProjectMembershipResult Failed(ProjectMembershipError error, string message) =>
        new(false, error, message);
}

/// <summary>
/// Administrators share and revoke project access. A membership is the unique (project, account)
/// row; <see cref="ProjectMembership.CanReview"/> separately grants review decisions. Every method
/// re-checks the administrator role on the server; the page controls are only a convenience.
/// </summary>
public sealed class ProjectMembershipService(
    IDbContextFactory<AtriumDbContext> factory,
    IProjectAccess access,
    TimeProvider time)
{
    public async Task<IReadOnlyList<ProjectMemberView>?> ListAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.IsAdminAsync(cancellationToken))
        {
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (!await db.Projects.AsNoTracking().AnyAsync(row => row.Id == projectId, cancellationToken))
        {
            return null;
        }

        var members = await db.ProjectMemberships
            .AsNoTracking()
            .Include(row => row.Account)
            .Include(row => row.CreatedByAccount)
            .Include(row => row.UpdatedByAccount)
            .Where(row => row.ProjectId == projectId)
            .OrderBy(row => row.Account.DisplayName)
            .ThenBy(row => row.AccountId)
            .Select(row => new ProjectMemberView(
                row.AccountId,
                row.Account.DisplayName,
                row.Account.Email,
                row.Account.Role,
                row.CanReview,
                row.CreatedAt,
                row.UpdatedAt,
                row.CreatedByAccount != null ? row.CreatedByAccount.DisplayName : null,
                row.UpdatedByAccount != null ? row.UpdatedByAccount.DisplayName : null,
                row.Account.DeactivatedAt == null))
            .ToListAsync(cancellationToken);

        return members;
    }

    public async Task<IReadOnlyList<ProjectAccountOption>?> ListAccountsAsync(
        CancellationToken cancellationToken = default)
    {
        if (!await access.IsAdminAsync(cancellationToken))
        {
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Accounts
            .AsNoTracking()
            .OrderBy(row => row.DisplayName)
            .ThenBy(row => row.Id)
            .Select(row => new ProjectAccountOption(row.Id, row.DisplayName, row.Email, row.Role))
            .ToListAsync(cancellationToken);
    }

    public async Task<ProjectMembershipResult> SetAsync(
        Guid projectId,
        Guid accountId,
        bool canReview,
        CancellationToken cancellationToken = default)
    {
        var adminId = await access.GetAccountIdAsync(cancellationToken);
        if (adminId is null || !await access.IsAdminAsync(cancellationToken))
        {
            return ProjectMembershipResult.Failed(
                ProjectMembershipError.AdminRequired,
                UiText.Messages.AdminOnly);
        }

        if (accountId == Guid.Empty)
        {
            return ProjectMembershipResult.Failed(
                ProjectMembershipError.Validation,
                UiText.Messages.MemberAccountRequired);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (!await db.Projects.AsNoTracking().AnyAsync(row => row.Id == projectId, cancellationToken))
        {
            return ProjectMembershipResult.Failed(
                ProjectMembershipError.ProjectNotFound,
                UiText.Messages.ProjectGone);
        }

        var account = await db.Accounts
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == accountId, cancellationToken);
        if (account is null)
        {
            return ProjectMembershipResult.Failed(
                ProjectMembershipError.AccountNotFound,
                UiText.Messages.MemberAccountMissing);
        }

        return await SetCoreAsync(db, projectId, account, canReview, adminId.Value, cancellationToken);
    }

    /// <summary>
    /// Shares a project by email address. The address is the only input the administrator has to
    /// type; an unknown address and a malformed address are distinct, safe errors, and granting an
    /// existing member updates that one row instead of creating a duplicate.
    /// </summary>
    public async Task<ProjectMembershipResult> GrantByEmailAsync(
        Guid projectId,
        string? email,
        bool canReview,
        CancellationToken cancellationToken = default)
    {
        var adminId = await access.GetAccountIdAsync(cancellationToken);
        if (adminId is null || !await access.IsAdminAsync(cancellationToken))
        {
            return ProjectMembershipResult.Failed(
                ProjectMembershipError.AdminRequired,
                UiText.Messages.AdminOnly);
        }

        if (!AccountValidation.TryNormalizeEmail(email, out var normalizedEmail, out var emailError))
        {
            return ProjectMembershipResult.Failed(
                ProjectMembershipError.Validation,
                emailError ?? UiText.Messages.MemberEmailInvalid);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (!await db.Projects.AsNoTracking().AnyAsync(row => row.Id == projectId, cancellationToken))
        {
            return ProjectMembershipResult.Failed(
                ProjectMembershipError.ProjectNotFound,
                UiText.Messages.ProjectGone);
        }

        var account = await db.Accounts
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.NormalizedEmail == normalizedEmail, cancellationToken);
        if (account is null)
        {
            return ProjectMembershipResult.Failed(
                ProjectMembershipError.AccountNotFound,
                UiText.Messages.MemberEmailUnknown);
        }

        return await SetCoreAsync(db, projectId, account, canReview, adminId.Value, cancellationToken);
    }

    private async Task<ProjectMembershipResult> SetCoreAsync(
        AtriumDbContext db,
        Guid projectId,
        Account account,
        bool canReview,
        Guid adminId,
        CancellationToken cancellationToken)
    {
        if (account.DeactivatedAt is not null)
        {
            return ProjectMembershipResult.Failed(
                ProjectMembershipError.AccountInactive,
                UiText.Messages.MemberAccountInactive);
        }

        var now = time.GetUtcNow();
        var membership = await db.ProjectMemberships.SingleOrDefaultAsync(
            row => row.ProjectId == projectId && row.AccountId == account.Id,
            cancellationToken);

        var alreadyHadAccess = membership is not null;
        if (membership is null)
        {
            membership = new ProjectMembership
            {
                ProjectId = projectId,
                AccountId = account.Id,
                CanReview = canReview,
                CreatedAt = now,
                UpdatedAt = now,
                CreatedByAccountId = adminId,
                UpdatedByAccountId = adminId
            };
            db.ProjectMemberships.Add(membership);
        }
        else
        {
            membership.CanReview = canReview;
            membership.UpdatedAt = now;
            membership.UpdatedByAccountId = adminId;
        }

        await db.SaveChangesAsync(cancellationToken);

        var actor = await db.Accounts
            .AsNoTracking()
            .Where(row => row.Id == adminId)
            .Select(row => row.DisplayName)
            .SingleOrDefaultAsync(cancellationToken);

        return ProjectMembershipResult.Success(
            new ProjectMemberView(
                account.Id,
                account.DisplayName,
                account.Email,
                account.Role,
                membership.CanReview,
                membership.CreatedAt,
                membership.UpdatedAt,
                alreadyHadAccess ? null : actor,
                actor,
                account.DeactivatedAt is null),
            alreadyHadAccess
                ? UiText.Messages.MemberAccessUpdated
                : UiText.Messages.MemberSaved);
    }

    public async Task<ProjectMembershipResult> RemoveAsync(
        Guid projectId,
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        var adminId = await access.GetAccountIdAsync(cancellationToken);
        if (adminId is null || !await access.IsAdminAsync(cancellationToken))
        {
            return ProjectMembershipResult.Failed(
                ProjectMembershipError.AdminRequired,
                UiText.Messages.AdminOnly);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var membership = await db.ProjectMemberships.SingleOrDefaultAsync(
            row => row.ProjectId == projectId && row.AccountId == accountId,
            cancellationToken);

        if (membership is null)
        {
            return ProjectMembershipResult.Failed(
                ProjectMembershipError.AccountNotFound,
                UiText.Messages.MemberMissing);
        }

        db.ProjectMemberships.Remove(membership);
        await db.SaveChangesAsync(cancellationToken);
        return ProjectMembershipResult.Success(null, UiText.Messages.MemberRemoved);
    }
}
