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

    [Fact]
    public async Task Start_ReducesTheBoostToTheWorkersRemainingSessionCapacity()
    {
        var time = TimeProvider.System;
        var suffix = Guid.NewGuid().ToString("N");
        await using var db = Database.CreateDbContext();
        var worker = new WorkerNode
        {
            Name = "boost-worker-" + suffix,
            TokenHash = Guid.NewGuid().ToString("N"),
            EffectiveSessionCapacity = 3,
            RecommendedSessionCapacity = 3,
            LastSeenAt = time.GetUtcNow()
        };
        var project = new Project
        {
            Name = "boost-capped-" + suffix,
            RepoPath = "/tmp/boost-capped-" + suffix,
            DefaultBranch = "dev",
            DefaultWorkerId = worker.Id,
            CreatedAt = time.GetUtcNow()
        };
        var role = new Role
        {
            Name = "boost-capped-role-" + suffix,
            AgentName = "build",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        db.AddRange(worker, project, role);
        db.Agents.Add(new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Permanent",
            Initials = "P",
            Color = "#ffffff",
            DeskIndex = 0
        });
        await db.SaveChangesAsync();

        var service = new TemporaryBoostService(
            Database.CreateFactory(),
            new SupervisorSignal(time),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            time);

        var capacity = await service.GetCapacityAsync(project.Id);
        Assert.Equal(3, capacity.EffectiveSessions);
        Assert.Equal(1, capacity.ExistingAgents);
        Assert.Equal(2, capacity.AvailableSessions);

        var started = await service.StartAsync(project.Id, role.Id, 5, 30);

        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(2, started.Count);
        Assert.Equal(5, started.RequestedCount);
        Assert.Equal(3, started.EffectiveCapacity);
        Assert.True(started.WasReduced);

        await using var verify = Database.CreateDbContext();
        Assert.Equal(3, await verify.Agents.CountAsync(agent => agent.ProjectId == project.Id));
    }

    [Fact]
    public async Task Start_CountsAgentsFromEveryProjectThatSharesTheWorker()
    {
        var time = TimeProvider.System;
        var suffix = Guid.NewGuid().ToString("N");
        await using var db = Database.CreateDbContext();
        var worker = new WorkerNode
        {
            Name = "shared-worker-" + suffix,
            TokenHash = Guid.NewGuid().ToString("N"),
            EffectiveSessionCapacity = 3,
            RecommendedSessionCapacity = 3,
            LastSeenAt = time.GetUtcNow()
        };
        var role = new Role
        {
            Name = "shared-role-" + suffix,
            AgentName = "build",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        var first = new Project
        {
            Name = "shared-first-" + suffix,
            RepoPath = "/tmp/shared-first-" + suffix,
            DefaultBranch = "dev",
            DefaultWorkerId = worker.Id,
            CreatedAt = time.GetUtcNow()
        };
        var second = new Project
        {
            Name = "shared-second-" + suffix,
            RepoPath = "/tmp/shared-second-" + suffix,
            DefaultBranch = "dev",
            DefaultWorkerId = worker.Id,
            CreatedAt = time.GetUtcNow()
        };
        db.AddRange(worker, role, first, second);
        db.Agents.Add(new AgentInstance
        {
            Project = first,
            Role = role,
            DisplayName = "First",
            Initials = "F",
            Color = "#ffffff",
            DeskIndex = 0
        });
        db.Agents.Add(new AgentInstance
        {
            Project = second,
            Role = role,
            DisplayName = "Second",
            Initials = "S",
            Color = "#ffffff",
            DeskIndex = 0
        });
        await db.SaveChangesAsync();

        var service = new TemporaryBoostService(
            Database.CreateFactory(),
            new SupervisorSignal(time),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            time);

        // The worker cap belongs to the machine: both projects already occupy one slot each.
        var capacity = await service.GetCapacityAsync(first.Id);
        Assert.Equal(3, capacity.EffectiveSessions);
        Assert.Equal(2, capacity.ExistingAgents);
        Assert.Equal(1, capacity.AvailableSessions);

        var started = await service.StartAsync(first.Id, role.Id, 5, 30);

        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(1, started.Count);
        Assert.Equal(5, started.RequestedCount);
        Assert.True(started.WasReduced);

        await using var verify = Database.CreateDbContext();
        Assert.Equal(3, await verify.Agents.CountAsync(agent => agent.ProjectId == first.Id || agent.ProjectId == second.Id));
    }

    [Fact]
    public async Task Start_RefusesABoostWhenTheWorkerIsAlreadyFull()
    {
        var time = TimeProvider.System;
        var suffix = Guid.NewGuid().ToString("N");
        await using var db = Database.CreateDbContext();
        var worker = new WorkerNode
        {
            Name = "full-worker-" + suffix,
            TokenHash = Guid.NewGuid().ToString("N"),
            EffectiveSessionCapacity = 1,
            RecommendedSessionCapacity = 1,
            LastSeenAt = time.GetUtcNow()
        };
        var project = new Project
        {
            Name = "boost-full-" + suffix,
            RepoPath = "/tmp/boost-full-" + suffix,
            DefaultBranch = "dev",
            DefaultWorkerId = worker.Id,
            CreatedAt = time.GetUtcNow()
        };
        var role = new Role
        {
            Name = "boost-full-role-" + suffix,
            AgentName = "build",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        db.AddRange(worker, project, role);
        db.Agents.Add(new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Only",
            Initials = "O",
            Color = "#ffffff",
            DeskIndex = 0
        });
        await db.SaveChangesAsync();

        var service = new TemporaryBoostService(
            Database.CreateFactory(),
            new SupervisorSignal(time),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            time);

        var started = await service.StartAsync(project.Id, role.Id, 2, 30);

        Assert.False(started.Succeeded);
        Assert.Contains("already uses", started.Error, StringComparison.OrdinalIgnoreCase);
    }
}
