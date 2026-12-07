using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// The live pool reads the roster on each wake. The observed bug was a durable value of two while
/// the running pool stayed at the appsettings default of one; capacity is now derived from the
/// persisted agents, so a hire applies without a restart.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class SupervisorCapacityTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Capacity_GrowsAsSoonAsAnAgentIsHired_WithoutARestart()
    {
        var graph = await SeedAsync();
        var provider = new RosterSupervisorCapacity(Database.CreateFactory());

        Assert.Equal(1, await provider.GetCapacityAsync());

        await using (var db = Database.CreateDbContext())
        {
            db.Agents.Add(new AgentInstance
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                DisplayName = "Second Agent",
                Initials = "SA",
                Color = "#ffffff",
                DeskIndex = 1
            });
            await db.SaveChangesAsync();
        }

        // The same provider instance is the running process; no restart or new service provider.
        Assert.Equal(2, await provider.GetCapacityAsync());
    }

    [Fact]
    public async Task Capacity_IgnoresArchivedProjectsAndNeverDropsBelowOne()
    {
        var graph = await SeedAsync();
        var provider = new RosterSupervisorCapacity(Database.CreateFactory());

        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
            project.ArchivedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, await provider.GetCapacityAsync());
    }

    private async Task<TaskGraph> SeedAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
    }
}
