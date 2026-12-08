using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// The claim never starts more sessions than a worker's effective capacity, a second worker adds
/// its own independent room, and the pool width is the roster capped by the cluster's capacity.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class WorkerSessionCapacityTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private ITaskQueue Queue => new DapperTaskQueue(Database.CreateFactory());

    [Fact]
    public async Task TryClaim_StopsAtTheWorkersEffectiveCapacityAndLeavesTheRestReady()
    {
        var seed = await SeedProjectAsync(agentCount: 3, workerCapacity: 2);
        var tasks = await SeedTasksAsync(seed, 3);

        var first = await Queue.TryClaimAsync(seed.Project.Id, "worker-1", TimeSpan.FromMinutes(10));
        var second = await Queue.TryClaimAsync(seed.Project.Id, "worker-2", TimeSpan.FromMinutes(10));
        var third = await Queue.TryClaimAsync(seed.Project.Id, "worker-3", TimeSpan.FromMinutes(10));

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(third);

        await using (var verify = Database.CreateDbContext())
        {
            var stored = await verify.TaskItems
                .AsNoTracking()
                .Where(task => task.ProjectId == seed.Project.Id)
                .ToListAsync();
            Assert.Equal(2, stored.Count(task => task.Status == WorkItemStatus.Running));
            var waiting = Assert.Single(stored.Where(task => task.Status == WorkItemStatus.Ready));
            Assert.Contains(waiting.Id, tasks.Select(task => task.Id));
        }

        var blocked = await Queue.GetWorkerCapacityBlockedReadyAsync(seed.Project.Id);
        Assert.NotNull(blocked);
        Assert.Equal(seed.WorkerName, blocked!.Worker);
        Assert.Equal(1, blocked.ReadyCount);
        Assert.Equal(2, blocked.EffectiveCapacity);
    }

    [Fact]
    public async Task TryClaim_TwoWorkersAddCapacityIndependently()
    {
        var first = await SeedProjectAsync(agentCount: 1, workerCapacity: 1, namePrefix: "alpha");
        var second = await SeedProjectAsync(agentCount: 2, workerCapacity: 2, namePrefix: "beta");
        await SeedTasksAsync(first, 2);
        await SeedTasksAsync(second, 3);

        var firstClaim = await Queue.TryClaimAsync(first.Project.Id, "worker-1", TimeSpan.FromMinutes(10));
        var firstExtra = await Queue.TryClaimAsync(first.Project.Id, "worker-2", TimeSpan.FromMinutes(10));
        var secondClaim = await Queue.TryClaimAsync(second.Project.Id, "worker-3", TimeSpan.FromMinutes(10));
        var secondExtra = await Queue.TryClaimAsync(second.Project.Id, "worker-4", TimeSpan.FromMinutes(10));
        var secondOverflow = await Queue.TryClaimAsync(second.Project.Id, "worker-5", TimeSpan.FromMinutes(10));

        Assert.NotNull(firstClaim);
        Assert.Null(firstExtra);
        Assert.NotNull(secondClaim);
        Assert.NotNull(secondExtra);
        Assert.Null(secondOverflow);
    }

    [Fact]
    public async Task HardwareAwareCapacity_SumsIndependentWorkersAndCapsAtTheRoster()
    {
        var project = await SeedProjectAsync(agentCount: 6, workerCapacity: 2, namePrefix: "capacity");
        await AddWorkerAsync("capacity-second", capacity: 3);

        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());

        // 2 + 3 = 5 worker sessions; the six-agent roster cannot run the sixth.
        Assert.Equal(5, await provider.GetCapacityAsync());

        await RevokeWorkerAsync(project.WorkerId);
        // The revoked worker no longer contributes: the remaining worker caps the pool at 3.
        Assert.Equal(3, await provider.GetCapacityAsync());
    }

    [Fact]
    public async Task HardwareAwareCapacity_FallsBackToTheRosterWhenNoWorkerReportsAHardwareCap()
    {
        var project = await SeedProjectAsync(agentCount: 3, workerCapacity: null, namePrefix: "legacy");
        await AddWorkerAsync("legacy-second", capacity: null);

        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());

        Assert.Equal(3, await provider.GetCapacityAsync());
    }

    [Fact]
    public async Task TryClaim_AnAgentOnAFreeWorkerCanStillRunWhenAnotherWorkerIsFull()
    {
        // One project, but one agent is pinned to the full worker and one to a free worker. The
        // queue must use the free agent rather than wait for the pinned one.
        var seed = await SeedProjectAsync(agentCount: 2, workerCapacity: 1, namePrefix: "mixed");
        var freeWorker = await AddWorkerAsync("mixed-free", capacity: 1);

        await using (var db = Database.CreateDbContext())
        {
            var pinned = await db.Agents
                .Where(agent => agent.ProjectId == seed.Project.Id)
                .OrderBy(agent => agent.DeskIndex)
                .FirstAsync();
            pinned.WorkerId = seed.WorkerId;
            var free = await db.Agents
                .Where(agent => agent.ProjectId == seed.Project.Id)
                .OrderByDescending(agent => agent.DeskIndex)
                .FirstAsync();
            free.WorkerId = freeWorker.Id;
            await db.SaveChangesAsync();
        }

        await SeedTasksAsync(seed, 2);

        var first = await Queue.TryClaimAsync(seed.Project.Id, "worker-1", TimeSpan.FromMinutes(10));
        var second = await Queue.TryClaimAsync(seed.Project.Id, "worker-2", TimeSpan.FromMinutes(10));
        var third = await Queue.TryClaimAsync(seed.Project.Id, "worker-3", TimeSpan.FromMinutes(10));

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(third);
    }

    private async Task<Seed> SeedProjectAsync(
        int agentCount,
        int? workerCapacity,
        string namePrefix = "capacity")
    {
        var suffix = Guid.NewGuid().ToString("N");
        await using var db = Database.CreateDbContext();

        var worker = new WorkerNode
        {
            Name = $"{namePrefix}-{suffix}",
            TokenHash = Guid.NewGuid().ToString("N"),
            EffectiveSessionCapacity = workerCapacity,
            RecommendedSessionCapacity = workerCapacity,
            LastSeenAt = DateTimeOffset.UtcNow
        };
        db.Workers.Add(worker);

        var role = new Role
        {
            Name = $"{namePrefix}-role-{suffix}",
            AgentName = $"{namePrefix}-agent",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        db.Roles.Add(role);

        var project = new Project
        {
            Name = $"{namePrefix}-{suffix}",
            RepoPath = "/tmp/agentatrium-tests",
            DefaultBranch = "dev",
            DefaultWorkerId = worker.Id,
            VerifyCommand = "true"
        };
        db.Projects.Add(project);

        for (var index = 0; index < agentCount; index++)
        {
            db.Agents.Add(new AgentInstance
            {
                Project = project,
                Role = role,
                DisplayName = $"{namePrefix} agent {index}",
                Initials = $"{namePrefix[..1].ToUpperInvariant()}{index}",
                Color = "#ffffff",
                DeskIndex = index
            });
        }

        await db.SaveChangesAsync();
        return new Seed(project, worker.Id, worker.Name, role.Id);
    }

    private async Task<List<TaskItem>> SeedTasksAsync(Seed seed, int count)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = Database.CreateDbContext();
        var tasks = new List<TaskItem>(count);
        for (var index = 0; index < count; index++)
        {
            tasks.Add(new TaskItem
            {
                ProjectId = seed.Project.Id,
                RoleId = seed.RoleId,
                Title = $"task-{index}-{Guid.NewGuid():N}",
                Description = "test",
                AcceptanceCriteria = "test",
                Status = WorkItemStatus.Ready,
                Priority = index,
                CreatedAt = now.AddMinutes(-10 + index),
                AvailableAt = now.AddMinutes(-1),
                DependsOnTaskIds = []
            });
        }

        db.TaskItems.AddRange(tasks);
        await db.SaveChangesAsync();
        return tasks;
    }

    private async Task<WorkerNode> AddWorkerAsync(string name, int? capacity)
    {
        await using var db = Database.CreateDbContext();
        var worker = new WorkerNode
        {
            Name = $"{name}-{Guid.NewGuid():N}",
            TokenHash = Guid.NewGuid().ToString("N"),
            EffectiveSessionCapacity = capacity,
            RecommendedSessionCapacity = capacity,
            LastSeenAt = DateTimeOffset.UtcNow
        };
        db.Workers.Add(worker);
        await db.SaveChangesAsync();
        return worker;
    }

    private async Task RevokeWorkerAsync(Guid workerId)
    {
        await using var db = Database.CreateDbContext();
        await db.Workers
            .Where(worker => worker.Id == workerId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(
                worker => worker.RevokedAt,
                DateTimeOffset.UtcNow));
    }

    private async Task<TaskItem> ReadTaskAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == taskId);
    }

    private sealed record Seed(Project Project, Guid WorkerId, string WorkerName, Guid RoleId);
}
