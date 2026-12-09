using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class AdminBootstrapTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string AdminPassword = "Atrium-Bootstrap-Password-1!";
    private const string RecoveryPassword = "Atrium-Recovery-Password-2!";
    private const string UserPassword = "Atrium-User-Password-3!";

    [Fact]
    public async Task Bootstrap_CreatesExactlyOneAdminAndAssignsExistingProjectAndTask()
    {
        var (projectId, taskId) = await SeedWorkAsync();
        var security = Security(new AtriumBootstrapOptions
        {
            Enabled = true,
            Email = "admin@example.com",
            DisplayName = "First Admin",
            Password = AdminPassword
        });
        var bootstrap = CreateBootstrap(security);

        var outcome = await bootstrap.EnsureAsync();

        Assert.Equal(AdminBootstrapOutcome.Created, outcome);

        await using var db = Database.CreateDbContext();
        var account = await db.Accounts.AsNoTracking().SingleAsync();
        Assert.Equal("admin@example.com", account.NormalizedEmail);
        Assert.Equal("First Admin", account.DisplayName);
        Assert.Equal(AccountRole.Admin, account.Role);
        Assert.True(account.IsBootstrapAdmin);
        Assert.NotEqual(AdminPassword, account.PasswordHash);
        Assert.NotEmpty(account.SecurityStamp);

        var project = await db.Projects.AsNoTracking().SingleAsync(x => x.Id == projectId);
        var task = await db.TaskItems.AsNoTracking().SingleAsync(x => x.Id == taskId);
        Assert.Equal(account.Id, project.OwnerAccountId);
        Assert.Equal(account.Id, task.OwnerAccountId);
        Assert.Equal("Existing project", project.Name);
        Assert.Equal("Existing task", task.Title);

        // Existing projects are shared with the bootstrap admin explicitly, so a later demotion
        // or an audit of sharing still sees the original access.
        var membership = await db.ProjectMemberships.AsNoTracking().SingleAsync();
        Assert.Equal(account.Id, membership.AccountId);
        Assert.Equal(projectId, membership.ProjectId);
        Assert.True(membership.CanReview);
        Assert.Equal(account.Id, membership.CreatedByAccountId);
    }

    [Fact]
    public async Task Bootstrap_CannotCreateASecondAdminAndOpenRegistrationStaysAUser()
    {
        await SeedWorkAsync();
        var firstSecurity = Security(new AtriumBootstrapOptions
        {
            Enabled = true,
            Email = "admin@example.com",
            DisplayName = "First Admin",
            Password = AdminPassword
        });
        await CreateBootstrap(firstSecurity).EnsureAsync();

        var secondSecurity = Security(new AtriumBootstrapOptions
        {
            Enabled = true,
            Email = "other-admin@example.com",
            DisplayName = "Other Admin",
            Password = AdminPassword
        });
        var second = await CreateBootstrap(secondSecurity).EnsureAsync();

        Assert.Equal(AdminBootstrapOutcome.Skipped, second);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(1, await db.Accounts.CountAsync());
            Assert.Equal(1, await db.Accounts.CountAsync(x => x.Role == AccountRole.Admin));
        }

        var manager = CreateManager(secondSecurity);
        var registered = await manager.RegisterAsync(
            "Normal User",
            "user@example.com",
            UserPassword,
            UserPassword);
        Assert.Equal(RegistrationStatus.Success, registered.Status);
        Assert.Equal(AccountRole.User, registered.Account!.Role);
        Assert.False(registered.Account.IsBootstrapAdmin);
    }

    [Fact]
    public async Task Recovery_PromotesAnExistingAccountAndRotatesItsCredentialsWithoutCreatingAnother()
    {
        var account = await SeedAccountAsync("recover@example.com", UserPassword);
        await SeedWorkAsync();
        var security = Security(new AtriumBootstrapOptions
        {
            RecoveryEnabled = true,
            Email = "recover@example.com",
            DisplayName = "Recovered Administrator",
            Password = RecoveryPassword
        });
        var bootstrap = CreateBootstrap(security);

        var outcome = await bootstrap.EnsureAsync();

        Assert.Equal(AdminBootstrapOutcome.Recovered, outcome);

        var manager = CreateManager(security);
        var reset = await manager.AuthenticateAsync("recover@example.com", RecoveryPassword);
        Assert.Equal(AuthenticationStatus.Success, reset.Status);
        Assert.NotNull(reset.Account);
        Assert.Equal(AccountRole.Admin, reset.Account!.Role);
        Assert.True(reset.Account.IsBootstrapAdmin);
        Assert.NotEqual(account.SecurityStamp, reset.Account.SecurityStamp);

        var old = await manager.AuthenticateAsync("recover@example.com", UserPassword);
        Assert.Equal(AuthenticationStatus.InvalidCredentials, old.Status);

        await using var db = Database.CreateDbContext();
        Assert.Equal(1, await db.Accounts.CountAsync());
        var stored = await db.Accounts.AsNoTracking().SingleAsync();
        Assert.Equal(reset.Account.Id, stored.Id);
        Assert.All(
            await db.Projects.AsNoTracking().ToListAsync(),
            project => Assert.Equal(stored.Id, project.OwnerAccountId));
        Assert.All(
            await db.TaskItems.AsNoTracking().ToListAsync(),
            task => Assert.Equal(stored.Id, task.OwnerAccountId));
        Assert.All(
            await db.ProjectMemberships.AsNoTracking().ToListAsync(),
            membership =>
            {
                Assert.Equal(stored.Id, membership.AccountId);
                Assert.True(membership.CanReview);
            });
    }

    [Fact]
    public async Task DisabledBootstrap_StillSharesAProjectAddedAfterTheFirstStartWithTheBootstrapAdmin()
    {
        await SeedWorkAsync();
        await CreateBootstrap(Security(new AtriumBootstrapOptions
        {
            Enabled = true,
            Email = "admin@example.com",
            DisplayName = "First Admin",
            Password = AdminPassword
        })).EnsureAsync();

        Guid lateProjectId;
        await using (var db = Database.CreateDbContext())
        {
            var lateProject = new Project
            {
                Name = "Late project",
                RepoPath = "/tmp/late-project",
                DefaultBranch = "dev",
                CreatedAt = DateTimeOffset.UtcNow
            };
            db.Projects.Add(lateProject);
            await db.SaveChangesAsync();
            lateProjectId = lateProject.Id;
        }

        // After the one-time configuration is removed, the explicit bootstrap admin still gets a
        // membership for a project that predates the membership rows.
        var outcome = await CreateBootstrap(Security(new AtriumBootstrapOptions())).EnsureAsync();
        Assert.Equal(AdminBootstrapOutcome.Disabled, outcome);

        await using var check = Database.CreateDbContext();
        var admin = await check.Accounts.AsNoTracking().SingleAsync(row => row.IsBootstrapAdmin);
        Assert.True(await check.ProjectMemberships.AnyAsync(row =>
            row.ProjectId == lateProjectId && row.AccountId == admin.Id && row.CanReview));
    }

    [Fact]
    public async Task DisabledBootstrap_LeavesTheAccountTableEmpty()
    {
        var security = Security(new AtriumBootstrapOptions());
        var outcome = await CreateBootstrap(security).EnsureAsync();

        Assert.Equal(AdminBootstrapOutcome.Disabled, outcome);

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.Accounts.CountAsync());
    }

    [Fact]
    public async Task Bootstrap_StopsStartupWhenTheDatabaseIsUnavailable()
    {
        // An unreachable database must not be treated as "no accounts": if the host came up, open
        // registration could create the first (User) account and the one-time bootstrap would be
        // skipped forever, leaving the installation without an administrator.
        var security = Security(new AtriumBootstrapOptions
        {
            Enabled = true,
            Email = "admin@example.com",
            DisplayName = "First Admin",
            Password = AdminPassword
        });
        var options = new DbContextOptionsBuilder<AtriumDbContext>()
            .UseNpgsql(
                "Host=127.0.0.1;Port=1;Database=atrium_unreachable;Username=atrium;Password=atrium;Timeout=2;Pooling=false")
            .Options;
        var manager = new AccountManager(
            new UnreachableDbContextFactory(options),
            new PasswordHasher<Account>(),
            TimeProvider.System,
            Options.Create(security));
        var bootstrap = new AdminBootstrapService(
            new UnreachableDbContextFactory(options),
            manager,
            Options.Create(security),
            NullLogger<AdminBootstrapService>.Instance);

        await Assert.ThrowsAnyAsync<Exception>(() => bootstrap.StartAsync(CancellationToken.None));
    }

    private sealed class UnreachableDbContextFactory(DbContextOptions<AtriumDbContext> options)
        : IDbContextFactory<AtriumDbContext>
    {
        public AtriumDbContext CreateDbContext() => new(options);
    }

    private async Task<(Guid ProjectId, Guid TaskId)> SeedWorkAsync()
    {
        var project = new Project
        {
            Name = "Existing project",
            RepoPath = "D:/dev/existing",
            DefaultBranch = "dev"
        };
        var task = new TaskItem
        {
            Project = project,
            Title = "Existing task",
            Description = "The task existed before accounts did.",
            AcceptanceCriteria = "It survives the account migration."
        };

        await using var db = Database.CreateDbContext();
        db.Projects.Add(project);
        db.TaskItems.Add(task);
        await db.SaveChangesAsync();
        return (project.Id, task.Id);
    }

    private async Task<Account> SeedAccountAsync(string email, string password)
    {
        var manager = CreateManager(Security(new AtriumBootstrapOptions()));
        var result = await manager.RegisterAsync("Existing User", email, password, password);
        Assert.Equal(RegistrationStatus.Success, result.Status);
        return result.Account!;
    }

    private AdminBootstrapService CreateBootstrap(AtriumSecurityOptions security)
    {
        var manager = CreateManager(security);
        return new AdminBootstrapService(
            Database.CreateFactory(),
            manager,
            Options.Create(security),
            NullLogger<AdminBootstrapService>.Instance);
    }

    private AccountManager CreateManager(AtriumSecurityOptions security) =>
        new(
            Database.CreateFactory(),
            new PasswordHasher<Account>(),
            TimeProvider.System,
            Options.Create(security));

    private static AtriumSecurityOptions Security(AtriumBootstrapOptions bootstrap) =>
        new()
        {
            MaxFailedAccessAttempts = 5,
            LockoutMinutes = 15,
            BootstrapAdmin = bootstrap
        };
}
