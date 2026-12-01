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

    [Fact]
    public async Task Fixture_RunsPostgres17()
    {
        await using var db = Database.CreateDbContext();
        await db.Database.OpenConnectionAsync();

        Assert.StartsWith("17.", db.Database.GetDbConnection().ServerVersion);
    }

    [Fact]
    public async Task ConcurrentFixtures_GetDistinctDatabasesOnOneContainer()
    {
        var fixtures = new[] { new PostgresFixture(), new PostgresFixture(), new PostgresFixture() };

        try
        {
            await Task.WhenAll(fixtures.Select(fixture => fixture.InitializeAsync()));

            Assert.Equal(1, PostgresServer.StartCount);
            Assert.Single(fixtures.Select(fixture => fixture.ContainerId).Distinct());
            Assert.Equal(
                fixtures.Length,
                fixtures.Select(fixture => fixture.DatabaseName).Distinct().Count());

            foreach (var concurrent in fixtures)
            {
                await using var db = concurrent.CreateDbContext();
                Assert.Equal(0, await db.Projects.CountAsync());
            }
        }
        finally
        {
            await Task.WhenAll(fixtures.Select(fixture => fixture.DisposeAsync()));
        }
    }
}
