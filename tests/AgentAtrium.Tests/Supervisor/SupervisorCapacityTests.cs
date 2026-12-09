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
    private static readonly Guid AlphaId = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid BetaId = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid GammaId = Guid.Parse("00000000-0000-0000-0000-00000000000c");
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

    [Fact]
    public async Task ProjectCapacities_ReportOwnAgentsPerProjectAndExcludeExpiredTemporaryAgents()
    {
        var now = new DateTimeOffset(2026, 12, 8, 9, 30, 0, TimeSpan.Zero);
        var time = new ManualTimeProvider(now);
        var graph = await SeedAsync();
        var provider = new RosterSupervisorCapacity(Database.CreateFactory(), time);

        Guid emptyProjectId;
        await using (var db = Database.CreateDbContext())
        {
            db.Agents.Add(new AgentInstance
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                DisplayName = "Temporary boost",
                Initials = "TB",
                Color = "#ffffff",
                DeskIndex = 1,
                TemporaryUntil = now.AddMinutes(5)
            });

            var empty = new Project
            {
                Name = $"empty-{Guid.NewGuid():N}",
                RepoPath = "/tmp/agentatrium-tests",
                DefaultBranch = "dev"
            };
            db.Projects.Add(empty);
            await db.SaveChangesAsync();
            emptyProjectId = empty.Id;
        }

        var capacities = await provider.GetProjectCapacitiesAsync(null);

        Assert.Equal(2, capacities[graph.Project.Id]);
        Assert.Equal(0, capacities[emptyProjectId]);

        // A boost adds one slot only to its own project while active; its expiry is visible on the
        // next read without a process restart.
        time.Advance(TimeSpan.FromMinutes(6));
        capacities = await provider.GetProjectCapacitiesAsync(null);
        Assert.Equal(1, capacities[graph.Project.Id]);
        Assert.Equal(0, capacities[emptyProjectId]);
        Assert.Equal(1, await provider.GetCapacityAsync());
    }

    [Fact]
    public async Task HardwareAwareProjectCapacities_CountActiveDurationAndAutoBoosts()
    {
        var alpha = await SeedProjectWithAgentsAsync("alpha", AlphaId, agentCount: 1, LoopStatus.Running);
        await AddOnlineWorkerAsync(capacity: 8);
        var now = DateTimeOffset.UtcNow;

        await AddBoostAgentAsync(
            alpha.Project.Id,
            alpha.Role.Id,
            TemporaryBoostMode.Duration,
            TemporaryBoostStatus.Active,
            temporaryUntil: now.AddHours(1),
            expiresAt: now.AddHours(1),
            deskIndex: 50);
        await AddBoostAgentAsync(
            alpha.Project.Id,
            alpha.Role.Id,
            TemporaryBoostMode.Auto,
            TemporaryBoostStatus.Active,
            temporaryUntil: now.AddHours(1),
            expiresAt: now.AddHours(1),
            deskIndex: 51);

        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());
        var capacities = await provider.GetProjectCapacitiesAsync([alpha.Project.Id]);

        // The permanent agent plus both live externalists are claimable.
        Assert.Equal(3, capacities[alpha.Project.Id]);
        Assert.Equal(capacities.Values.Sum(), await provider.GetCapacityAsync());

        var roster = new RosterSupervisorCapacity(Database.CreateFactory());
        var rosterCapacities = await roster.GetProjectCapacitiesAsync(null);
        Assert.Equal(3, rosterCapacities[alpha.Project.Id]);
        Assert.Equal(rosterCapacities.Values.Sum(), await roster.GetCapacityAsync());
    }

    [Fact]
    public async Task HardwareAwareProjectCapacities_TaskSetBoostCountsOnlyWhileItsSnapshotHasAnOpenTask()
    {
        var alpha = await SeedProjectWithAgentsAsync("alpha", AlphaId, agentCount: 1, LoopStatus.Running);
        await AddOnlineWorkerAsync(capacity: 8);
        var now = DateTimeOffset.UtcNow;

        Guid snapshotTaskId;
        await using (var db = Database.CreateDbContext())
        {
            var snapshotTask = NewTask(alpha, "in-snapshot", now);
            var outsideTask = NewTask(alpha, "outside-snapshot", now);
            snapshotTaskId = snapshotTask.Id;
            db.TaskItems.AddRange(snapshotTask, outsideTask);
            await db.SaveChangesAsync();
        }

        await AddBoostAgentAsync(
            alpha.Project.Id,
            alpha.Role.Id,
            TemporaryBoostMode.TaskSet,
            TemporaryBoostStatus.Active,
            temporaryUntil: now.AddHours(1),
            taskIds: [snapshotTaskId],
            deskIndex: 50);

        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());
        var capacities = await provider.GetProjectCapacitiesAsync([alpha.Project.Id]);

        // The permanent agent plus the task-set externalist share a claimable snapshot task.
        Assert.Equal(2, capacities[alpha.Project.Id]);

        // The snapshot task becoming terminal removes the externalist's only claim. The Ready task
        // outside the snapshot must not keep the slot alive.
        await using (var db = Database.CreateDbContext())
        {
            await db.TaskItems
                .Where(task => task.Id == snapshotTaskId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(
                    task => task.Status,
                    WorkItemStatus.Done));
        }

        capacities = await provider.GetProjectCapacitiesAsync([alpha.Project.Id]);
        Assert.Equal(1, capacities[alpha.Project.Id]);
        Assert.Equal(capacities.Values.Sum(), await provider.GetCapacityAsync());
    }

    [Fact]
    public void AgentEligibility_TaskSetBoostCoversOnlyItsSnapshotTasks()
    {
        var now = DateTimeOffset.UtcNow;
        var snapshotTaskId = Guid.NewGuid();
        var boost = new TemporaryBoost
        {
            Status = TemporaryBoostStatus.Active,
            Mode = TemporaryBoostMode.TaskSet,
            ExpiresAt = now.AddHours(1),
            TaskSetTaskIds = [snapshotTaskId]
        };
        var agent = new AgentInstance
        {
            TemporaryBoostId = boost.Id,
            TemporaryUntil = now.AddHours(1)
        };

        Assert.True(AgentEligibility.IsEligible(agent, boost, snapshotTaskId, now));
        Assert.False(AgentEligibility.IsEligible(agent, boost, Guid.NewGuid(), now));
        Assert.False(AgentEligibility.IsEligible(agent, boost, taskId: null, now));
    }

    [Fact]
    public async Task HardwareAwareProjectCapacities_TrimOnlyScheduledProjects_SoAPausedProjectDoesNotReduceTheRunningShare()
    {
        var alpha = await SeedProjectWithAgentsAsync("alpha", AlphaId, agentCount: 4, LoopStatus.Running);
        var beta = await SeedProjectWithAgentsAsync("beta", BetaId, agentCount: 4, LoopStatus.Paused);
        await AddOnlineWorkerAsync(capacity: 4);
        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());

        // Only alpha is scheduled. Beta's four agents must not take half of the four session
        // slots: alpha owns the whole cluster room.
        var capacities = await provider.GetProjectCapacitiesAsync([alpha.Project.Id]);

        Assert.Equal(4, capacities[alpha.Project.Id]);
        Assert.Equal(0, capacities[beta.Project.Id]);
        Assert.Equal(4, capacities.Values.Sum());
    }

    [Fact]
    public async Task HardwareAwareProjectCapacities_BothRunning_SplitTheClusterRoomEvenly()
    {
        var alpha = await SeedProjectWithAgentsAsync("alpha", AlphaId, agentCount: 4, LoopStatus.Running);
        var beta = await SeedProjectWithAgentsAsync("beta", BetaId, agentCount: 4, LoopStatus.Running);
        await AddOnlineWorkerAsync(capacity: 4);
        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());

        var capacities = await provider.GetProjectCapacitiesAsync(
            [alpha.Project.Id, beta.Project.Id]);

        Assert.Equal(2, capacities[alpha.Project.Id]);
        Assert.Equal(2, capacities[beta.Project.Id]);
        Assert.Equal(4, capacities.Values.Sum());
    }

    [Fact]
    public async Task HardwareAwareProjectCapacities_CountsASlowHeartbeatWorkerAsOnline()
    {
        var alpha = await SeedProjectWithAgentsAsync("alpha", AlphaId, agentCount: 4, LoopStatus.Running);
        await AddOnlineWorkerAsync(capacity: 2, heartbeatSeconds: 300, ageSeconds: 200);
        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());

        var capacities = await provider.GetProjectCapacitiesAsync([alpha.Project.Id]);

        // The four-agent roster is capped by the worker's two sessions. Without the derived window
        // the 200-second-old worker looked offline and the untrimmed roster of four won.
        Assert.Equal(2, capacities[alpha.Project.Id]);
    }

    [Fact]
    public async Task HardwareAwareProjectCapacities_KeepsTheDefaultWindowWhenTheIntervalIsMissing()
    {
        var alpha = await SeedProjectWithAgentsAsync("alpha", AlphaId, agentCount: 4, LoopStatus.Running);
        await AddOnlineWorkerAsync(capacity: 2, ageSeconds: 200);
        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());

        var capacities = await provider.GetProjectCapacitiesAsync([alpha.Project.Id]);

        // No reported interval keeps the 180-second default, so this worker is offline.
        Assert.Equal(4, capacities[alpha.Project.Id]);
    }

    [Fact]
    public async Task HardwareAwareProjectCapacities_NoScheduledProjects_ReportsNoUsableSlots()
    {
        var alpha = await SeedProjectWithAgentsAsync("alpha", AlphaId, agentCount: 4, LoopStatus.Paused);
        var beta = await SeedProjectWithAgentsAsync("beta", BetaId, agentCount: 4, LoopStatus.Paused);
        await AddOnlineWorkerAsync(capacity: 4);
        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());

        var capacities = await provider.GetProjectCapacitiesAsync([]);

        Assert.Equal(2, capacities.Count);
        Assert.All(capacities.Values, count => Assert.Equal(0, count));
    }

    [Fact]
    public async Task HardwareAwareProjectCapacities_ThirdRunningProject_GetsAFairDeterministicSplit()
    {
        var alpha = await SeedProjectWithAgentsAsync("alpha", AlphaId, agentCount: 4, LoopStatus.Running);
        var beta = await SeedProjectWithAgentsAsync("beta", BetaId, agentCount: 4, LoopStatus.Running);
        var gamma = await SeedProjectWithAgentsAsync("gamma", GammaId, agentCount: 4, LoopStatus.Running);
        await AddOnlineWorkerAsync(capacity: 4);
        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());

        var capacities = await provider.GetProjectCapacitiesAsync(
            [alpha.Project.Id, beta.Project.Id, gamma.Project.Id]);

        // Three equal rosters share four slots: the largest-remainder split gives the spare slot to
        // the lowest project id, so the result is stable across reads and caller order.
        Assert.Equal(2, capacities[alpha.Project.Id]);
        Assert.Equal(1, capacities[beta.Project.Id]);
        Assert.Equal(1, capacities[gamma.Project.Id]);
        Assert.Equal(4, capacities.Values.Sum());

        var reordered = await provider.GetProjectCapacitiesAsync(
            [gamma.Project.Id, alpha.Project.Id, beta.Project.Id]);
        Assert.Equal(capacities[alpha.Project.Id], reordered[alpha.Project.Id]);
        Assert.Equal(capacities[beta.Project.Id], reordered[beta.Project.Id]);
        Assert.Equal(capacities[gamma.Project.Id], reordered[gamma.Project.Id]);
    }

    [Fact]
    public async Task HardwareAwareProjectCapacities_ResumingAProject_RecomputesTheSplit()
    {
        var alpha = await SeedProjectWithAgentsAsync("alpha", AlphaId, agentCount: 4, LoopStatus.Running);
        var beta = await SeedProjectWithAgentsAsync("beta", BetaId, agentCount: 4, LoopStatus.Paused);
        await AddOnlineWorkerAsync(capacity: 4);
        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());

        var before = await provider.GetProjectCapacitiesAsync([alpha.Project.Id]);
        Assert.Equal(4, before[alpha.Project.Id]);
        Assert.Equal(0, before[beta.Project.Id]);

        var loops = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);
        var resumed = await loops.ResumeAsync(
            beta.Project.Id,
            ProjectLoopActors.Human,
            DateTimeOffset.UtcNow);
        Assert.True(resumed.Succeeded, resumed.Outcome.ToString());

        var after = await provider.GetProjectCapacitiesAsync(
            [alpha.Project.Id, beta.Project.Id]);
        Assert.Equal(2, after[alpha.Project.Id]);
        Assert.Equal(2, after[beta.Project.Id]);
    }

    [Fact]
    public async Task HardwareAwareProjectCapacities_HiringIntoAScheduledProject_RecomputesTheSplit()
    {
        var alpha = await SeedProjectWithAgentsAsync("alpha", AlphaId, agentCount: 4, LoopStatus.Running);
        var beta = await SeedProjectWithAgentsAsync("beta", BetaId, agentCount: 4, LoopStatus.Running);
        await AddOnlineWorkerAsync(capacity: 5);
        var provider = new HardwareAwareSupervisorCapacity(Database.CreateFactory());

        var before = await provider.GetProjectCapacitiesAsync(
            [alpha.Project.Id, beta.Project.Id]);
        Assert.Equal(3, before[alpha.Project.Id]);
        Assert.Equal(2, before[beta.Project.Id]);

        await using (var db = Database.CreateDbContext())
        {
            db.Agents.Add(new AgentInstance
            {
                ProjectId = beta.Project.Id,
                RoleId = beta.Role.Id,
                DisplayName = "beta fifth agent",
                Initials = "B",
                Color = "#ffffff",
                DeskIndex = 4
            });
            await db.SaveChangesAsync();
        }

        var after = await provider.GetProjectCapacitiesAsync(
            [alpha.Project.Id, beta.Project.Id]);
        Assert.Equal(2, after[alpha.Project.Id]);
        Assert.Equal(3, after[beta.Project.Id]);
        Assert.Equal(5, after.Values.Sum());
    }

    private async Task<CapacitatedProject> SeedProjectWithAgentsAsync(
        string name,
        Guid projectId,
        int agentCount,
        LoopStatus loopStatus)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = Database.CreateDbContext();
        var project = new Project
        {
            Id = projectId,
            Name = $"{name}-{Guid.NewGuid():N}",
            RepoPath = "/tmp/agentatrium-tests",
            DefaultBranch = "dev",
            CreatedAt = now.AddMinutes(-1)
        };
        var role = new Role
        {
            Name = $"{name}-role-{Guid.NewGuid():N}",
            AgentName = $"{name}-agent",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };

        db.Projects.Add(project);
        db.Roles.Add(role);
        for (var index = 0; index < agentCount; index++)
        {
            db.Agents.Add(new AgentInstance
            {
                Project = project,
                Role = role,
                DisplayName = $"{name} agent {index + 1}",
                Initials = name[..1].ToUpperInvariant(),
                Color = "#ffffff",
                DeskIndex = index
            });
        }

        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = project.Id,
            Status = loopStatus,
            StopReason = loopStatus switch
            {
                LoopStatus.Paused => LoopStopReason.PausedByHuman,
                LoopStatus.Stopped => LoopStopReason.StoppedByHuman,
                _ => null
            },
            StartedAt = now.AddHours(-1),
            DeadlineAt = now.AddHours(1),
            UpdatedAt = now.AddMinutes(-1),
            UpdatedBy = ProjectLoopActors.Human
        });

        await db.SaveChangesAsync();
        return new CapacitatedProject(project, role);
    }

    private async Task AddOnlineWorkerAsync(
        int capacity,
        int? heartbeatSeconds = null,
        int ageSeconds = 0)
    {
        await using var db = Database.CreateDbContext();
        db.Workers.Add(new WorkerNode
        {
            Name = $"capacity-worker-{Guid.NewGuid():N}",
            TokenHash = Guid.NewGuid().ToString("N"),
            EffectiveSessionCapacity = capacity,
            RecommendedSessionCapacity = capacity,
            HeartbeatSeconds = heartbeatSeconds,
            LastSeenAt = DateTimeOffset.UtcNow.AddSeconds(-ageSeconds)
        });
        await db.SaveChangesAsync();
    }

    private async Task AddBoostAgentAsync(
        Guid projectId,
        Guid roleId,
        TemporaryBoostMode mode,
        TemporaryBoostStatus status,
        DateTimeOffset temporaryUntil,
        DateTimeOffset? expiresAt = null,
        IReadOnlyCollection<Guid>? taskIds = null,
        int deskIndex = 50)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = Database.CreateDbContext();
        var boost = new TemporaryBoost
        {
            ProjectId = projectId,
            Mode = mode,
            Status = status,
            RequestedAgents = 1,
            GrantedAgents = 1,
            ExpiresAt = expiresAt,
            TaskSetTaskIds = taskIds?.ToList() ?? [],
            CreatedAt = now.AddMinutes(-1),
            StatusChangedAt = now.AddMinutes(-1)
        };
        db.TemporaryBoosts.Add(boost);
        db.Agents.Add(new AgentInstance
        {
            ProjectId = projectId,
            RoleId = roleId,
            DisplayName = $"Temporary {deskIndex}",
            Initials = "TB",
            Color = "#ffffff",
            DeskIndex = deskIndex,
            TemporaryUntil = temporaryUntil,
            TemporaryBoost = boost
        });
        await db.SaveChangesAsync();
    }

    private static TaskItem NewTask(CapacitatedProject project, string title, DateTimeOffset now) =>
        new()
        {
            ProjectId = project.Project.Id,
            RoleId = project.Role.Id,
            Title = $"{title}-{Guid.NewGuid():N}",
            Description = "test",
            AcceptanceCriteria = "test",
            Status = WorkItemStatus.Ready,
            Priority = 0,
            CreatedAt = now.AddMinutes(-1),
            AvailableAt = now.AddMinutes(-1),
            DependsOnTaskIds = []
        };

    private sealed record CapacitatedProject(Project Project, Role Role);

    private async Task<TaskGraph> SeedAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
    }
}
