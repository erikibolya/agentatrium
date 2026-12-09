using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class AccountMigrationTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task AccountMigration_PreservesExistingProjectsAndTasksAndBootstrapAssignsOwnership()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await using (var db = temp.CreateDbContext())
        {
            await MigrateToInitialAsync(db);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "Projects" ("Id", "Name", "RepoPath", "DefaultBranch", "BudgetUsd", "CreatedAt")
                VALUES ({projectId}, {"Existing project"}, {"D:/dev/existing"}, {"dev"}, {25m}, {now});
                """);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "TaskItems"
                    ("Id", "ProjectId", "RoleId", "Title", "Description", "AcceptanceCriteria",
                     "Status", "Priority", "Attempts", "MaxAttempts", "CreatedAt")
                VALUES
                    ({taskId}, {projectId}, NULL, {"Existing task"}, {"Pre-auth task body"}, {"It survives"}, {"Backlog"}, {3}, {0}, {3}, {now});
                """);
        }

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());

            var project = await db.Projects.AsNoTracking().SingleAsync();
            var task = await db.TaskItems.AsNoTracking().SingleAsync();
            Assert.Equal("Existing project", project.Name);
            Assert.Equal("Existing task", task.Title);
            Assert.Null(project.OwnerAccountId);
            Assert.Null(task.OwnerAccountId);
            Assert.Null(task.CreatedByAccountId);
            Assert.Equal(0, await db.Accounts.CountAsync());
        }

        Assert.True(await SchemaCatalog.TableExistsAsync(temp.ConnectionString, "Accounts"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "Projects", "OwnerAccountId"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "TaskItems", "OwnerAccountId"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "TaskItems", "CreatedByAccountId"));
        Assert.True(await SchemaCatalog.TableExistsAsync(temp.ConnectionString, "ProjectMemberships"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "ProjectMemberships", "CanReview"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "ProjectMemberships", "CreatedAt"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "ProjectMemberships", "UpdatedAt"));
        var membershipIndexes = await SchemaCatalog.IndexesAsync(temp.ConnectionString, "ProjectMemberships");
        Assert.Contains(
            membershipIndexes,
            index => index.Key == "ux_project_memberships_project_account" &&
                     index.Value.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase));

        var security = new AtriumSecurityOptions
        {
            BootstrapAdmin = new AtriumBootstrapOptions
            {
                Enabled = true,
                Email = "admin@example.com",
                DisplayName = "Migration Admin",
                Password = "Atrium-Migration-Password-1!"
            }
        };
        var manager = new AccountManager(
            temp.CreateFactory(),
            new PasswordHasher<Account>(),
            TimeProvider.System,
            Options.Create(security));
        var bootstrap = new AdminBootstrapService(
            temp.CreateFactory(),
            manager,
            Options.Create(security),
            NullLogger<AdminBootstrapService>.Instance);

        var outcome = await bootstrap.EnsureAsync();
        Assert.Equal(AdminBootstrapOutcome.Created, outcome);

        await using (var db = temp.CreateDbContext())
        {
            var account = await db.Accounts.AsNoTracking().SingleAsync();
            var project = await db.Projects.AsNoTracking().SingleAsync();
            var task = await db.TaskItems.AsNoTracking().SingleAsync();
            Assert.Equal(account.Id, project.OwnerAccountId);
            Assert.Equal(account.Id, task.OwnerAccountId);
            Assert.Equal("Existing project", project.Name);
            Assert.Equal("Existing task", task.Title);

            var membership = await db.ProjectMemberships.AsNoTracking().SingleAsync();
            Assert.Equal(account.Id, membership.AccountId);
            Assert.Equal(project.Id, membership.ProjectId);
            Assert.True(membership.CanReview);
        }
    }

    [Fact]
    public async Task Model_MatchesTheLatestMigrationSnapshot()
    {
        // The auth migration and the localization migration landed independently; if either model
        // change missed the snapshot, a fresh deployment would create a schema the EF model does
        // not match. EF compares the runtime model with the last migration and fails here.
        await using var db = Database.CreateDbContext();
        Assert.False(db.Database.HasPendingModelChanges());
    }

    private static async Task MigrateToInitialAsync(AtriumDbContext db)
    {
        var initial = db.Database.GetMigrations()
            .Single(migration => migration.EndsWith("_Initial", StringComparison.Ordinal));
        await db.GetService<IMigrator>().MigrateAsync(initial);
    }
}
