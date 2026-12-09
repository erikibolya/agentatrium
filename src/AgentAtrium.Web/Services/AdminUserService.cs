using System.Data;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Security;
using AgentAtrium.Web.Localization;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>One project membership shown in the administrator's user list.</summary>
public sealed record AdminUserProjectAccess(
    Guid ProjectId,
    string ProjectName,
    bool CanReview,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? CreatedBy,
    string? UpdatedBy);

/// <summary>One human account as seen by an administrator. It never carries the password hash.</summary>
public sealed record AdminUserView(
    Guid Id,
    string DisplayName,
    string Email,
    AccountRole Role,
    bool IsActive,
    DateTimeOffset? DeactivatedAt,
    string? DeactivatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastLoginAt,
    DateTimeOffset? RoleChangedAt,
    string? RoleChangedBy,
    IReadOnlyList<AdminUserProjectAccess> Projects)
{
    public bool IsAdmin => Role == AccountRole.Admin;
}

/// <summary>A stable page of accounts; the page number is already clamped to the last page.</summary>
public sealed record AdminUserPage(
    IReadOnlyList<AdminUserView> Users,
    int Page,
    int PageSize,
    int TotalCount,
    int ActiveAdminCount)
{
    public int TotalPages => TotalCount == 0
        ? 1
        : (int)Math.Ceiling(TotalCount / (double)PageSize);

    public bool HasPrevious => Page > 1;

    public bool HasNext => Page < TotalPages;
}

public enum AdminUserError
{
    None,
    AdminRequired,
    UserNotFound,
    LastAdminRequired,
    Validation
}

public sealed record AdminUserResult(
    bool Succeeded,
    AdminUserError Error,
    string? Message)
{
    public static AdminUserResult Success(string message) =>
        new(true, AdminUserError.None, message);

    public static AdminUserResult Failed(AdminUserError error, string message) =>
        new(false, error, message);
}

/// <summary>
/// Administrator-only account administration. Every method re-checks the administrator role on
/// the server; the page controls are only a convenience. The last active administrator cannot be
/// demoted or deactivated, and the guard locks the administrator rows in a transaction so two
/// concurrent demotions cannot both see two administrators and remove both.
/// </summary>
public sealed class AdminUserService(
    IDbContextFactory<AtriumDbContext> factory,
    IProjectAccess access,
    AtriumCircuitAuthSignal circuits,
    TimeProvider time)
{
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    public async Task<AdminUserPage?> ListAsync(
        int page = 1,
        int pageSize = DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        if (!await access.IsAdminAsync(cancellationToken))
        {
            return null;
        }

        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
        page = Math.Max(1, page);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var totalCount = await db.Accounts.AsNoTracking().CountAsync(cancellationToken);
        var activeAdminCount = await db.Accounts
            .AsNoTracking()
            .CountAsync(
                row => row.Role == AccountRole.Admin && row.DeactivatedAt == null,
                cancellationToken);
        var totalPages = totalCount == 0
            ? 1
            : (int)Math.Ceiling(totalCount / (double)pageSize);
        if (page > totalPages)
        {
            page = totalPages;
        }

        var accounts = await db.Accounts
            .AsNoTracking()
            .Include(row => row.ProjectMemberships)
                .ThenInclude(row => row.Project)
            .Include(row => row.ProjectMemberships)
                .ThenInclude(row => row.CreatedByAccount)
            .Include(row => row.ProjectMemberships)
                .ThenInclude(row => row.UpdatedByAccount)
            .Include(row => row.RoleChangedByAccount)
            .Include(row => row.DeactivatedByAccount)
            .OrderBy(row => row.DisplayName)
            .ThenBy(row => row.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var users = accounts
            .Select(ToView)
            .ToArray();

        return new AdminUserPage(users, page, pageSize, totalCount, activeAdminCount);
    }

    public Task<AdminUserResult> SetRoleAsync(
        Guid accountId,
        AccountRole role,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(role))
        {
            return Task.FromResult(AdminUserResult.Failed(
                AdminUserError.Validation,
                UiText.Messages.AdminUserInvalidRole));
        }

        return MutateAsync(
            accountId,
            UiText.Messages.AdminUserRoleUpdated,
            (account, activeAdmins) =>
            {
                if (account.Role == role)
                {
                    return AdminUserResult.Success(UiText.Messages.AdminUserRoleUnchanged);
                }

                if (account.Role == AccountRole.Admin
                    && role == AccountRole.User
                    && account.DeactivatedAt is null
                    && activeAdmins.Count <= 1)
                {
                    return AdminUserResult.Failed(
                        AdminUserError.LastAdminRequired,
                        UiText.Messages.AdminUserLastAdmin);
                }

                return null;
            },
            (account, adminId, now) =>
            {
                account.Role = role;
                account.RoleChangedAt = now;
                account.RoleChangedByAccountId = adminId;
            },
            cancellationToken);
    }

    public Task<AdminUserResult> SetActiveAsync(
        Guid accountId,
        bool active,
        CancellationToken cancellationToken = default) =>
        MutateAsync(
            accountId,
            active ? UiText.Messages.AdminUserReactivated : UiText.Messages.AdminUserDeactivated,
            (account, activeAdmins) =>
            {
                if (active == (account.DeactivatedAt is null))
                {
                    return AdminUserResult.Success(
                        active
                            ? UiText.Messages.AdminUserAlreadyActive
                            : UiText.Messages.AdminUserAlreadyDeactivated);
                }

                if (!active
                    && account.Role == AccountRole.Admin
                    && account.DeactivatedAt is null
                    && activeAdmins.Count <= 1)
                {
                    return AdminUserResult.Failed(
                        AdminUserError.LastAdminRequired,
                        UiText.Messages.AdminUserLastAdmin);
                }

                return null;
            },
            (account, adminId, now) =>
            {
                account.DeactivatedAt = active ? null : now;
                account.DeactivatedByAccountId = active ? null : adminId;
            },
            cancellationToken);

    private async Task<AdminUserResult> MutateAsync(
        Guid accountId,
        string successMessage,
        Func<Account, List<Account>, AdminUserResult?> guard,
        Action<Account, Guid, DateTimeOffset> apply,
        CancellationToken cancellationToken)
    {
        var adminId = await access.GetAccountIdAsync(cancellationToken);
        if (adminId is null || !await access.IsAdminAsync(cancellationToken))
        {
            return AdminUserResult.Failed(
                AdminUserError.AdminRequired,
                UiText.Messages.AdminOnly);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var outcome = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken);

            // The lock is the authority: two administrators cannot both observe two active
            // administrators and then demote/deactivate both. The second transaction waits, then
            // re-evaluates the still-active rows under READ COMMITTED.
            var activeAdmins = await db.Accounts
                .FromSqlRaw("""
                    SELECT * FROM "Accounts"
                    WHERE "Role" = 'Admin' AND "DeactivatedAt" IS NULL
                    ORDER BY "Id"
                    FOR UPDATE
                    """)
                .ToListAsync(cancellationToken);

            var account = activeAdmins.FirstOrDefault(row => row.Id == accountId)
                ?? await db.Accounts.SingleOrDefaultAsync(
                    row => row.Id == accountId,
                    cancellationToken);

            if (account is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return AdminUserResult.Failed(
                    AdminUserError.UserNotFound,
                    UiText.Messages.AdminUserNotFound);
            }

            var refused = guard(account, activeAdmins);
            if (refused is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return refused;
            }

            var now = time.GetUtcNow();
            apply(account, adminId.Value, now);

            // A role change or deactivation must invalidate every existing cookie and live
            // circuit, otherwise the old role claim could stay in use after the change.
            account.SecurityStamp = AccountManager.CreateSecurityStamp();
            account.AccessFailedCount = 0;
            account.LockoutEnd = null;

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return AdminUserResult.Success(successMessage);
        });

        if (outcome.Succeeded)
        {
            await circuits.NotifySecurityStampChangedAsync(accountId);
        }

        return outcome;
    }

    private static AdminUserView ToView(Account account)
    {
        var projects = account.ProjectMemberships
            .OrderBy(row => row.Project.Name)
            .ThenBy(row => row.ProjectId)
            .Select(row => new AdminUserProjectAccess(
                row.ProjectId,
                row.Project.Name,
                row.CanReview,
                row.CreatedAt,
                row.UpdatedAt,
                row.CreatedByAccount?.DisplayName,
                row.UpdatedByAccount?.DisplayName))
            .ToArray();

        return new AdminUserView(
            account.Id,
            account.DisplayName,
            account.Email,
            account.Role,
            account.DeactivatedAt is null,
            account.DeactivatedAt,
            account.DeactivatedByAccount?.DisplayName,
            account.CreatedAt,
            account.LastLoginAt,
            account.RoleChangedAt,
            account.RoleChangedByAccount?.DisplayName,
            projects);
    }
}
