using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// Runs in a separate xUnit collection, but deliberately does not synchronize with
/// <see cref="DatabaseCollection"/>. It models a sibling collection by creating a second fixture
/// and proves the harness contract: fixtures share one container and each gets a private database.
/// It does not assert that xUnit scheduled the two collections at the same moment.
/// </summary>
[Collection(ParallelDatabaseCollection.Name)]
public sealed class SiblingFixtureIsolationTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task SiblingFixtures_GetDistinctDatabasesOnOneContainer()
    {
        Assert.Equal(1, PostgresServer.StartCount);

        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(TestData.NewProject("parallel-collection"));
            await db.SaveChangesAsync();
        }

        var sibling = new PostgresFixture();

        try
        {
            await sibling.InitializeAsync();

            Assert.Equal(Fixture.ContainerId, sibling.ContainerId);
            Assert.NotEqual(Fixture.DatabaseName, sibling.DatabaseName);
            Assert.Equal(1, PostgresServer.StartCount);

            await using (var siblingDb = sibling.CreateDbContext())
            {
                Assert.Equal(0, await siblingDb.Projects.CountAsync());
                siblingDb.Projects.Add(TestData.NewProject("sibling-collection"));
                await siblingDb.SaveChangesAsync();
            }

            await Database.ResetAsync();

            await using (var siblingVerify = sibling.CreateDbContext())
            {
                Assert.Equal("sibling-collection", (await siblingVerify.Projects.SingleAsync()).Name);
            }

            await using var ownVerify = Database.CreateDbContext();
            Assert.Equal(0, await ownVerify.Projects.CountAsync());
        }
        finally
        {
            await sibling.DisposeAsync();
        }
    }
}
