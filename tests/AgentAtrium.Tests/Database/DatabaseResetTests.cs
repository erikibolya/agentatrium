using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class DatabaseResetTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task ResetAsync_RemovesInsertedProject()
    {
        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(TestData.NewProject("reset-probe"));
            await db.SaveChangesAsync();
            Assert.Equal(1, await db.Projects.CountAsync());
        }

        await Database.ResetAsync();

        await using var verify = Database.CreateDbContext();
        Assert.Equal(0, await verify.Projects.CountAsync());
    }

    [Fact]
    public async Task ResetAsync_EmptiesEveryAgentAtriumTable()
    {
        await Database.SeedAsync();

        await using (var seeded = Database.CreateDbContext())
        {
            Assert.NotEmpty(await seeded.Projects.ToListAsync());
            Assert.NotEmpty(await seeded.Roles.ToListAsync());
            Assert.NotEmpty(await seeded.Agents.ToListAsync());
            Assert.NotEmpty(await seeded.TaskItems.ToListAsync());
            Assert.NotEmpty(await seeded.Runs.ToListAsync());
            Assert.NotEmpty(await seeded.RunEvents.ToListAsync());
            Assert.NotEmpty(await seeded.Approvals.ToListAsync());
        }

        await Database.ResetAsync();

        await using var verify = Database.CreateDbContext();
        Assert.Equal(0, await verify.Projects.CountAsync());
        Assert.Equal(0, await verify.Roles.CountAsync());
        Assert.Equal(0, await verify.Agents.CountAsync());
        Assert.Equal(0, await verify.TaskItems.CountAsync());
        Assert.Equal(0, await verify.Runs.CountAsync());
        Assert.Equal(0, await verify.RunEvents.CountAsync());
        Assert.Equal(0, await verify.Approvals.CountAsync());
    }
}
