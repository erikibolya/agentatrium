using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// Runs in a collection of its own, so xUnit may schedule it in parallel with
/// <see cref="DatabaseCollection"/>. It proves that a separate collection gets its own database on
/// the assembly-wide container and that truncating one database leaves the other intact.
/// </summary>
[Collection(ParallelDatabaseCollection.Name)]
public sealed class ParallelDatabaseCollectionTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task ParallelCollection_OwnsItsDatabaseAndDoesNotTruncateAnother()
    {
        Assert.Equal(1, PostgresServer.StartCount);

        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(TestData.NewProject("parallel-collection"));
            await db.SaveChangesAsync();
        }

        // A second fixture models a sibling collection. It must reuse the container but receive
        // its own database, so neither collection's reset can touch the other's rows.
        var sibling = new PostgresFixture();
        await sibling.InitializeAsync();

        try
        {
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
