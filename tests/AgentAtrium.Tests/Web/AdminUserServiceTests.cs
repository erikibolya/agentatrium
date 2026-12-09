using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The administrator user surface against PostgreSQL. Every assertion also reads the persisted
/// row, so a successful handler is not enough: the role, the deactivation marker and the single
/// membership row must be stored.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class AdminUserServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task ListAsync_PagesUsersWithTheirProjectMembershipsAndAudit()
    {
        var admin = await CreateAccountAsync("Ada Admin", "ada@example.test", AccountRole.Admin);
        var member = await CreateAccountAsync("Mia Member", "mia@example.test");
        var other = await CreateAccountAsync("Ola Other", "ola@example.test");
        var project = await SeedProjectAsync("Shared project");

        var service = ServiceFor(admin.Id);
        var membership = await MembershipFor(admin.Id).GrantByEmailAsync(
            project.Id,
            "mia@example.test",
            canReview: true);
        Assert.True(membership.Succeeded);

        var page = await service.ListAsync(page: 1, pageSize: 2);
        Assert.NotNull(page);
        Assert.Equal(3, page!.TotalCount);
        Assert.Equal(2, page.TotalPages);
        Assert.Equal(2, page.Users.Count);
        Assert.Equal(2, page.PageSize);
        Assert.Equal(1, page.ActiveAdminCount);
        Assert.True(page.HasNext);
        Assert.False(page.HasPrevious);

        var firstPageNames = page.Users.Select(user => user.DisplayName).ToArray();
        Assert.Equal(firstPageNames.OrderBy(name => name, StringComparer.Ordinal), firstPageNames);
        Assert.DoesNotContain(page.Users, user => user.Id == other.Id && user.Email == "not-an-email");

        var second = await service.ListAsync(page: 2, pageSize: 2);
        Assert.NotNull(second);
        Assert.Equal(1, second!.Users.Count);
        Assert.True(second.HasPrevious);
        Assert.False(second.HasNext);

        var all = await service.ListAsync(page: 1, pageSize: 100);
        Assert.NotNull(all);
        var mia = Assert.Single(all!.Users, user => user.Id == member.Id);
        Assert.False(mia.IsAdmin);
        Assert.True(mia.IsActive);
        var shared = Assert.Single(mia.Projects);
        Assert.Equal(project.Id, shared.ProjectId);
        Assert.Equal(project.Name, shared.ProjectName);
        Assert.True(shared.CanReview);
        Assert.Equal(admin.DisplayName, shared.UpdatedBy);
        Assert.NotNull(shared.UpdatedAt);

        var ada = Assert.Single(all.Users, user => user.Id == admin.Id);
        Assert.True(ada.IsAdmin);
        Assert.Equal(AccountRole.Admin, ada.Role);
    }

    [Fact]
    public async Task SetRole_PromotesAndDemotes_ButTheLastActiveAdminCannotBeDemoted()
    {
        var admin = await CreateAccountAsync("Ada Admin", "ada@example.test", AccountRole.Admin);
        var user = await CreateAccountAsync("Una User", "una@example.test");
        var service = ServiceFor(admin.Id);

        var promoted = await service.SetRoleAsync(user.Id, AccountRole.Admin);
        Assert.True(promoted.Succeeded);

        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Accounts.AsNoTracking().SingleAsync(row => row.Id == user.Id);
            Assert.Equal(AccountRole.Admin, stored.Role);
            Assert.Equal(admin.Id, stored.RoleChangedByAccountId);
            Assert.NotNull(stored.RoleChangedAt);
        }

        // Removing one of the two administrators is allowed; the promoted account performs it.
        var demoted = await ServiceFor(user.Id).SetRoleAsync(admin.Id, AccountRole.User);
        Assert.True(demoted.Succeeded);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(AccountRole.User, (await db.Accounts.AsNoTracking().SingleAsync(row => row.Id == admin.Id)).Role);
            Assert.Equal(1, await db.Accounts.CountAsync(row => row.Role == AccountRole.Admin));
        }

        // The only remaining active administrator is protected.
        var refused = await ServiceFor(user.Id).SetRoleAsync(user.Id, AccountRole.User);
        Assert.False(refused.Succeeded);
        Assert.Equal(AdminUserError.LastAdminRequired, refused.Error);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(AccountRole.Admin, (await db.Accounts.AsNoTracking().SingleAsync(row => row.Id == user.Id)).Role);
        }
    }

    [Fact]
    public async Task SetActive_DeactivatesWithoutDeletingHistory_AndProtectsTheLastAdmin()
    {
        var admin = await CreateAccountAsync("Ada Admin", "ada@example.test", AccountRole.Admin);
        var user = await CreateAccountAsync("Una User", "una@example.test");
        var project = await SeedProjectAsync("History project");
        var membership = await MembershipFor(admin.Id).GrantByEmailAsync(project.Id, user.Email, canReview: false);
        Assert.True(membership.Succeeded);
        var taskId = await SeedTaskAsync(project.Id, "Historical task");

        var service = ServiceFor(admin.Id);
        var refused = await service.SetActiveAsync(admin.Id, active: false);
        Assert.False(refused.Succeeded);
        Assert.Equal(AdminUserError.LastAdminRequired, refused.Error);

        var deactivated = await service.SetActiveAsync(user.Id, active: false);
        Assert.True(deactivated.Succeeded);

        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Accounts.AsNoTracking().SingleAsync(row => row.Id == user.Id);
            Assert.NotNull(stored.DeactivatedAt);
            Assert.Equal(admin.Id, stored.DeactivatedByAccountId);
            Assert.True(await db.ProjectMemberships.AnyAsync(row =>
                row.ProjectId == project.Id && row.AccountId == user.Id));
            Assert.True(await db.TaskItems.AnyAsync(row => row.Id == taskId));
        }

        var listed = await service.ListAsync(pageSize: 100);
        Assert.NotNull(listed);
        var inactive = Assert.Single(listed!.Users, row => row.Id == user.Id);
        Assert.False(inactive.IsActive);
        Assert.Equal(admin.DisplayName, inactive.DeactivatedBy);

        // A deactivated member still has a visible membership and cannot be granted again until
        // the account is reactivated.
        var grantRefused = await MembershipFor(admin.Id).GrantByEmailAsync(project.Id, user.Email, canReview: true);
        Assert.False(grantRefused.Succeeded);
        Assert.Equal(ProjectMembershipError.AccountInactive, grantRefused.Error);

        var reactivated = await service.SetActiveAsync(user.Id, active: true);
        Assert.True(reactivated.Succeeded);
        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Accounts.AsNoTracking().SingleAsync(row => row.Id == user.Id);
            Assert.Null(stored.DeactivatedAt);
            Assert.Null(stored.DeactivatedByAccountId);
        }
    }

    [Fact]
    public async Task ProjectMembership_GrantsByEmail_TogglesCanReviewAndKeepsOneRow()
    {
        var admin = await CreateAccountAsync("Ada Admin", "ada@example.test", AccountRole.Admin);
        var user = await CreateAccountAsync("Una User", "una@example.test");
        var project = await SeedProjectAsync("Shared project");
        var service = MembershipFor(admin.Id);

        var invalid = await service.GrantByEmailAsync(project.Id, "not-an-email", canReview: false);
        Assert.False(invalid.Succeeded);
        Assert.Equal(ProjectMembershipError.Validation, invalid.Error);

        var unknown = await service.GrantByEmailAsync(project.Id, "missing@example.test", canReview: false);
        Assert.False(unknown.Succeeded);
        Assert.Equal(ProjectMembershipError.AccountNotFound, unknown.Error);

        var granted = await service.GrantByEmailAsync(project.Id, "UNA@example.test", canReview: false);
        Assert.True(granted.Succeeded);
        Assert.False(granted.Member!.CanReview);
        Assert.Equal(admin.DisplayName, granted.Member.UpdatedBy);

        var duplicate = await service.GrantByEmailAsync(project.Id, user.Email, canReview: true);
        Assert.True(duplicate.Succeeded);
        Assert.True(duplicate.Member!.CanReview);

        await using (var db = Database.CreateDbContext())
        {
            var row = Assert.Single(await db.ProjectMemberships
                .Where(membership => membership.ProjectId == project.Id && membership.AccountId == user.Id)
                .ToListAsync());
            Assert.True(row.CanReview);
            Assert.Equal(admin.Id, row.CreatedByAccountId);
            Assert.Equal(admin.Id, row.UpdatedByAccountId);
            Assert.True(row.UpdatedAt >= row.CreatedAt);
        }

        var toggled = await service.SetAsync(project.Id, user.Id, canReview: false);
        Assert.True(toggled.Succeeded);
        var listed = await service.ListAsync(project.Id);
        Assert.NotNull(listed);
        var member = Assert.Single(listed!);
        Assert.False(member.CanReview);
        Assert.Equal(admin.DisplayName, member.UpdatedBy);
        Assert.NotNull(member.UpdatedAt);

        var revoked = await service.RemoveAsync(project.Id, user.Id);
        Assert.True(revoked.Succeeded);
        Assert.Empty((await service.ListAsync(project.Id))!);
    }

    [Fact]
    public async Task ProjectDirectory_ShowsTheProjectAfterAGrant_AndHidesItAfterRevocation()
    {
        var admin = await CreateAccountAsync("Ada Admin", "ada@example.test", AccountRole.Admin);
        var user = await CreateAccountAsync("Una User", "una@example.test");
        var project = await SeedProjectAsync("Shared project");
        var memberAccess = AccessFor(user.Id);
        var directory = new ProjectDirectory(Database.CreateFactory(), memberAccess);

        Assert.Empty(await directory.ListAsync());
        Assert.Null(await directory.GetAsync(project.Id));

        var grant = await MembershipFor(admin.Id).GrantByEmailAsync(project.Id, user.Email, canReview: false);
        Assert.True(grant.Succeeded);

        var visible = await directory.ListAsync();
        Assert.Contains(visible, row => row.Id == project.Id);
        Assert.NotNull(await directory.GetAsync(project.Id));

        var revoke = await MembershipFor(admin.Id).RemoveAsync(project.Id, user.Id);
        Assert.True(revoke.Succeeded);
        Assert.Empty(await directory.ListAsync());
    }

    [Fact]
    public async Task ARegularUser_CannotListRolesOrShareProjects()
    {
        var admin = await CreateAccountAsync("Ada Admin", "ada@example.test", AccountRole.Admin);
        var user = await CreateAccountAsync("Una User", "una@example.test");
        var project = await SeedProjectAsync("Shared project");
        var userService = ServiceFor(user.Id);

        Assert.Null(await userService.ListAsync());
        var role = await userService.SetRoleAsync(user.Id, AccountRole.Admin);
        Assert.False(role.Succeeded);
        Assert.Equal(AdminUserError.AdminRequired, role.Error);
        var active = await userService.SetActiveAsync(admin.Id, active: false);
        Assert.False(active.Succeeded);
        Assert.Equal(AdminUserError.AdminRequired, active.Error);

        var membership = await MembershipFor(user.Id).GrantByEmailAsync(project.Id, user.Email, canReview: true);
        Assert.False(membership.Succeeded);
        Assert.Equal(ProjectMembershipError.AdminRequired, membership.Error);

        await using var db = Database.CreateDbContext();
        Assert.Equal(AccountRole.User, (await db.Accounts.AsNoTracking().SingleAsync(row => row.Id == user.Id)).Role);
        Assert.Equal(AccountRole.Admin, (await db.Accounts.AsNoTracking().SingleAsync(row => row.Id == admin.Id)).Role);
        Assert.False(await db.ProjectMemberships.AnyAsync());
    }

    private AdminUserService ServiceFor(Guid actorId) =>
        new(
            Database.CreateFactory(),
            AccessFor(actorId),
            new AtriumCircuitAuthSignal(NullLogger<AtriumCircuitAuthSignal>.Instance),
            TimeProvider.System);

    private ProjectMembershipService MembershipFor(Guid actorId) =>
        new(Database.CreateFactory(), AccessFor(actorId), TimeProvider.System);

    private ProjectAccessService AccessFor(Guid accountId) =>
        new(Database.CreateFactory(), new FixedCurrentAccount(accountId));

    private async Task<Account> CreateAccountAsync(
        string displayName,
        string email,
        AccountRole role = AccountRole.User)
    {
        await using var db = Database.CreateDbContext();
        var account = new Account
        {
            DisplayName = displayName,
            Email = email,
            NormalizedEmail = email.Trim().ToLowerInvariant(),
            PasswordHash = "not-a-real-hash",
            SecurityStamp = "stamp",
            Role = role,
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        return account;
    }

    private async Task<Project> SeedProjectAsync(string name)
    {
        await using var db = Database.CreateDbContext();
        var project = new Project
        {
            Name = $"{name} {Guid.NewGuid():N}",
            RepoPath = Path.Combine(Path.GetTempPath(), "atrium-admin-tests", Guid.NewGuid().ToString("N")),
            DefaultBranch = "dev",
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project;
    }

    private async Task<Guid> SeedTaskAsync(Guid projectId, string title)
    {
        await using var db = Database.CreateDbContext();
        var task = new TaskItem
        {
            ProjectId = projectId,
            Title = $"{title} {Guid.NewGuid():N}",
            Description = "History must survive account administration.",
            AcceptanceCriteria = "The task row remains after deactivation.",
            CreatedAt = DateTimeOffset.UtcNow,
            AvailableAt = DateTimeOffset.UtcNow
        };
        db.TaskItems.Add(task);
        await db.SaveChangesAsync();
        return task.Id;
    }

    private sealed class FixedCurrentAccount(Guid accountId) : ICurrentAccount
    {
        public Task<CurrentAccountIdentity?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CurrentAccountIdentity?>(
                new CurrentAccountIdentity(accountId, IsMachine: false));
    }
}
