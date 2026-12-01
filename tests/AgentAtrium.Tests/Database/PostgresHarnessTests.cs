using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class PostgresHarnessTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Fixture_QueriesEmptyProjectsTable()
    {
        await using var db = Database.CreateDbContext();

        Assert.Equal(0, await db.Projects.CountAsync());

        await db.Database.OpenConnectionAsync();
        Assert.StartsWith("17.", db.Database.GetDbConnection().ServerVersion);
    }

    [Fact]
    public async Task Fixture_CreatesContextsFromFactory()
    {
        var factory = Database.CreateFactory();

        await using var db = factory.CreateDbContext();

        Assert.Equal(0, await db.Projects.CountAsync());
    }

    [Fact]
    public async Task Fixture_AppliesInitialMigration()
    {
        await using var db = Database.CreateDbContext();

        var pending = await db.Database.GetPendingMigrationsAsync();
        Assert.Empty(pending);

        var applied = await db.Database.GetAppliedMigrationsAsync();
        Assert.Contains(applied, migration => migration.EndsWith("_Initial", StringComparison.Ordinal));
    }
}
