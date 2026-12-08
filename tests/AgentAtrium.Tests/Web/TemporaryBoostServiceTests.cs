using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

[Collection(DatabaseCollection.Name)]
public sealed class TemporaryBoostServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Start_CreatesTemporaryAgentsThatStopContributingAfterStop()
    {
        var time = TimeProvider.System;
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = "boost-project-" + suffix,
            RepoPath = "/tmp/boost-" + suffix,
            DefaultBranch = "dev",
            CreatedAt = time.GetUtcNow()
        };
        var role = new Role
        {
            Name = "boost-role-" + suffix,
            AgentName = "build",
            Model = "fake/fake-model",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        db.Add(project);
        db.Add(role);
        await db.SaveChangesAsync();

        var service = new TemporaryBoostService(
            Database.CreateFactory(),
            new SupervisorSignal(time),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            time);

        var started = await service.StartAsync(project.Id, role.Id, 2, 30);
        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(2, started.Count);

        await using (var verify = Database.CreateDbContext())
        {
            var agents = await verify.Agents
                .AsNoTracking()
                .Where(agent => agent.ProjectId == project.Id)
                .ToListAsync();
            Assert.Equal(2, agents.Count);
            Assert.All(agents, agent => Assert.NotNull(agent.TemporaryUntil));
        }

        var active = await service.GetActiveAsync(project.Id);
        Assert.NotNull(active);
        Assert.Equal(2, active!.Agents);

        var stopped = await service.StopAsync(project.Id);
        Assert.Equal(2, stopped.Count);
        Assert.Null(await service.GetActiveAsync(project.Id));

        await using var capacityDb = Database.CreateDbContext();
        var capacity = await ProjectRoleCapacity.ReadAsync(capacityDb, project.Id);
        Assert.Empty(capacity);
    }
}
