using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Duration and task-set temporary capacity. The tests drive the service's real persisted path and
/// the real PostgreSQL claim, so expiry/terminal-set cleanup, the worker cap, fairness and the
/// permanent-roster boundary are proven against durable state rather than an in-memory fake.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class TemporaryBoostServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task StartDuration_CreatesTemporaryAgentsAndStopRemovesThemWithoutTouchingThePermanentRoster()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now);
        var service = NewService(clock);

        var before = await ReadSettingsAsync(graph.Project.Id);
        Assert.Equal(1, before.Roles.Single(role => role.Id == graph.Role.Id).AgentsInProject);

        var result = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 2, 30));

        Assert.True(result.Succeeded, result.Error);
        Assert.NotNull(result.Boost);
        Assert.Equal(2, result.Boost!.GrantedAgents);
        Assert.Equal(TemporaryBoostMode.Duration, result.Boost.Mode);
        Assert.Equal(now.AddMinutes(30), result.Boost.ExpiresAt);

        await using (var db = Database.CreateDbContext())
        {
            var agents = await db.Agents.AsNoTracking()
                .Where(agent => agent.ProjectId == graph.Project.Id)
                .ToListAsync();
            Assert.Equal(3, agents.Count);
            Assert.Equal(2, agents.Count(agent => agent.TemporaryBoostId == result.Boost.Id));
            Assert.All(
                agents.Where(agent => agent.TemporaryBoostId == result.Boost.Id),
                agent => Assert.True(agent.TemporaryUntil > now));
            var boost = await db.TemporaryBoosts.AsNoTracking().SingleAsync();
            Assert.Equal(TemporaryBoostStatus.Active, boost.Status);
            Assert.Equal(2, boost.GrantedAgents);
        }

        // The temporary agents appear beside the roster but never inflate the permanent hiring view.
        var during = await ReadSettingsAsync(graph.Project.Id);
        Assert.Equal(1, during.Roles.Single(role => role.Id == graph.Role.Id).AgentsInProject);
        Assert.Equal(2, during.Agents.Count(agent => agent.IsTemporary));

        var stopped = await service.StopAsync(
            graph.Project.Id,
            result.Boost.Id,
            TemporaryBoostActors.Human);

        Assert.True(stopped.Succeeded);
        Assert.Single(stopped.Boosts);
        Assert.Equal(TemporaryBoostStatus.Stopped, stopped.Boosts[0].Status);

        await using (var db = Database.CreateDbContext())
        {
            // No run history, so cleanup removes the rows and releases the desks.
            Assert.Equal(
                1,
                await db.Agents.CountAsync(agent => agent.ProjectId == graph.Project.Id));
            Assert.Equal(
                TemporaryBoostStatus.Stopped,
                (await db.TemporaryBoosts.AsNoTracking().SingleAsync()).Status);
            Assert.Equal(
                1,
                await db.Agents.CountAsync(agent =>
                    agent.ProjectId == graph.Project.Id && agent.TemporaryBoostId == null));

            var audit = await db.TemporaryBoostEvents.AsNoTracking()
                .OrderBy(row => row.CreatedAt)
                .Select(row => row.Type)
                .ToListAsync();
            Assert.Contains(TemporaryBoostEventTypes.Created, audit);
            Assert.Contains(TemporaryBoostEventTypes.Started, audit);
            Assert.Contains(TemporaryBoostEventTypes.Stopped, audit);
            Assert.Contains(TemporaryBoostEventTypes.Cleaned, audit);
        }

        var after = await ReadSettingsAsync(graph.Project.Id);
        Assert.Equal(1, after.Roles.Single(role => role.Id == graph.Role.Id).AgentsInProject);
        Assert.DoesNotContain(after.Agents, agent => agent.IsTemporary);
    }

    [Fact]
    public async Task RoleCapacity_CountsTemporaryExternalistsButKeepsThePermanentRoleCountSeparate()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now);
        var service = NewService(clock);

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 2, 30));
        Assert.True(started.Succeeded, started.Error);

        await using var db = Database.CreateDbContext();
        var capacity = Assert.Single(
            await ProjectRoleCapacity.ReadAsync(db, graph.Project.Id));
        Assert.Equal(3, capacity.Agents);
        Assert.Equal(2, capacity.TemporaryAgents);
        Assert.Equal(1, capacity.PermanentAgents);
        Assert.Equal(3, capacity.Available);

        // The permanent hiring projection still sees one agent, not three.
        var settings = await ReadSettingsAsync(graph.Project.Id);
        Assert.Equal(1, settings.Roles.Single(role => role.Id == graph.Role.Id).AgentsInProject);
        Assert.Equal(2, settings.Agents.Count(agent => agent.IsTemporary));
    }

    [Fact]
    public async Task DurationExpiry_StopsClaimsAndCleansUp()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now, seedReadyTask: true, seedPermanentAgent: false);
        var service = NewService(clock);

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 1, 15));
        Assert.True(started.Succeeded, started.Error);

        await using (var db = Database.CreateDbContext())
        {
            var queue = new DapperTaskQueue(Database.CreateFactory(), clock);
            var claim = await queue.TryClaimAsync(graph.Project.Id, "test", TimeSpan.FromMinutes(5));
            Assert.NotNull(claim);
            Assert.NotNull(claim!.ClaimedAgentId);
        }

        clock.Advance(TimeSpan.FromMinutes(16));

        // The queue sees the persisted boundary immediately: no new claim after expiry.
        await using (var db = Database.CreateDbContext())
        {
            var queue = new DapperTaskQueue(Database.CreateFactory(), clock);
            Assert.Null(await queue.TryClaimAsync(graph.Project.Id, "test", TimeSpan.FromMinutes(5)));
        }

        var settled = await NewService(clock).EvaluateAllAsync(TemporaryBoostActors.Reaper);
        var boost = Assert.Single(settled);
        Assert.Equal(TemporaryBoostStatus.Expired, boost.Status);
        Assert.False(boost.IsActive);

        await using (var db = Database.CreateDbContext())
        {
            // The claim from before the boundary is still live, so its agent row is retained for
            // the in-flight run (the run history needs it) but deactivated and moved off the
            // permanent desk range. It must never be claimable again.
            var retained = await db.Agents
                .AsNoTracking()
                .SingleAsync(agent => agent.TemporaryBoostId != null);
            Assert.True(retained.TemporaryUntil <= clock.GetUtcNow());
            Assert.True(retained.DeskIndex >= 100_000);
            Assert.Equal(0, await db.Agents.CountAsync(agent =>
                agent.TemporaryBoostId != null
                && (agent.TemporaryUntil == null || agent.TemporaryUntil > clock.GetUtcNow())));
            var types = await db.TemporaryBoostEvents.AsNoTracking()
                .Select(row => row.Type)
                .ToListAsync();
            Assert.Contains(TemporaryBoostEventTypes.Expired, types);
            Assert.Contains(TemporaryBoostEventTypes.Cleaned, types);
        }
    }

    [Fact]
    public async Task TaskSet_EndsOnlyWhenTheWholeSnapshotIsTerminal_AndNeverClaimsANewTask()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now, seedReadyTasks: 3, seedPermanentAgent: false);
        var (first, second, outside) = (graph.Tasks[0], graph.Tasks[1], graph.Tasks[2]);
        var service = NewService(clock);

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.TaskSet(graph.Role.Id, 1, [first.Id, second.Id]));
        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(2, started.Boost!.TaskSetSize);

        await using (var db = Database.CreateDbContext())
        {
            await db.TaskItems
                .Where(task => task.Id == first.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.Status, WorkItemStatus.Done));
        }

        var stillActive = Assert.Single(await NewService(clock).EvaluateAllAsync(TemporaryBoostActors.Reaper));
        Assert.Equal(TemporaryBoostStatus.Active, stillActive.Status);
        Assert.Equal(1, stillActive.RemainingTaskSetTasks);

        // The boost's agent may claim only a snapshotted task. The third Ready task is outside
        // the snapshot and must never be handed to the temporary agent.
        await using (var db = Database.CreateDbContext())
        {
            var queue = new DapperTaskQueue(Database.CreateFactory(), clock);
            var claim = await queue.TryClaimAsync(graph.Project.Id, "test", TimeSpan.FromMinutes(5));
            Assert.NotNull(claim);
            Assert.Equal(second.Id, claim!.Task.Id);
            Assert.NotEqual(outside.Id, claim.Task.Id);
        }

        await using (var db = Database.CreateDbContext())
        {
            await db.TaskItems
                .Where(task => task.Id == second.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.Status, WorkItemStatus.Done));
        }

        var completed = Assert.Single(await NewService(clock).EvaluateAllAsync(TemporaryBoostActors.Reaper));
        Assert.Equal(TemporaryBoostStatus.Completed, completed.Status);
        Assert.Equal(0, completed.RemainingTaskSetTasks);

        await using (var db = Database.CreateDbContext())
        {
            Assert.False(await db.Agents.AnyAsync(agent => agent.TemporaryBoostId != null));
            Assert.Equal(
                WorkItemStatus.Ready,
                (await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == outside.Id)).Status);
            var types = await db.TemporaryBoostEvents.AsNoTracking()
                .Select(row => row.Type)
                .ToListAsync();
            Assert.Contains(TemporaryBoostEventTypes.Completed, types);
            Assert.Contains(TemporaryBoostEventTypes.Cleaned, types);
        }
    }

    [Fact]
    public async Task WorkerLaneCapacity_CapsTheBoostWithAVisibleWarning()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now, workerLaneCapacity: 3);
        var service = NewService(clock);

        var preview = await service.PreviewAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 8, 30));

        Assert.True(preview.CanStart);
        Assert.Equal(1, preview.GrantedAgents);
        Assert.Equal(3, preview.WorkerLaneCapacity);
        Assert.Equal(TemporaryBoostService.ReviewerReservedLanes, preview.ReviewerReservedLanes);
        Assert.True(preview.Capped);
        Assert.NotNull(preview.Warning);
        Assert.Contains("Capped at 1 of 8", preview.Warning);

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 8, 30));

        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(1, started.Boost!.GrantedAgents);
        Assert.NotNull(started.Boost.Warning);
        Assert.Equal(1, started.Boost.Roles.Sum(role => role.Agents));

        await using var db = Database.CreateDbContext();
        Assert.Equal(1, await db.Agents.CountAsync(agent => agent.TemporaryBoostId != null));
        Assert.Equal(
            1,
            await db.TemporaryBoostEvents.CountAsync(row => row.Type == TemporaryBoostEventTypes.Capped));
    }

    [Fact]
    public async Task FairShare_KeepsCapacityForAnotherReadyProject_AndReviewerLaneIsNeverConsumed()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now, workerLaneCapacity: 6);
        await SeedOtherReadyProjectAsync(now, graph.Role.Id);
        var service = NewService(clock);

        var fair = await service.PreviewAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 4, 30));
        Assert.Equal(1, fair.GrantedAgents);
        Assert.Equal(1, fair.OtherReadyProjects);
        Assert.Equal(1, fair.FairShareLimit);
        Assert.True(fair.Capped);

        // With one work lane and the reviewer lane reserved there is nothing safe to grant.
        await using (var db = Database.CreateDbContext())
        {
            await db.Projects
                .Where(project => project.Id == graph.Project.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(project => project.DefaultWorkerId, (Guid?)null));
            await db.Workers.ExecuteUpdateAsync(setters =>
                setters.SetProperty(worker => worker.OpenCodeLaneCapacity, 1));
        }

        var noLane = await service.PreviewAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 1, 30));
        Assert.False(noLane.CanStart);
        Assert.Equal(0, noLane.GrantedAgents);
        Assert.Equal(TemporaryBoostService.ReviewerReservedLanes, noLane.ReviewerReservedLanes);
        Assert.NotNull(noLane.Error);
    }

    [Fact]
    public async Task RestartRecovery_CompletesAnExpiredDurationBoostFromPersistedState()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now);
        var firstProcess = NewService(clock);

        var started = await firstProcess.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 1, 15));
        Assert.True(started.Succeeded, started.Error);

        clock.Advance(TimeSpan.FromMinutes(20));

        // A new service instance represents a restarted process; no in-memory state is required.
        var secondProcess = NewService(clock);
        var recovered = Assert.Single(await secondProcess.EvaluateAllAsync(TemporaryBoostActors.Reaper));
        Assert.Equal(TemporaryBoostStatus.Expired, recovered.Status);
        Assert.Null(await secondProcess.GetActiveAsync(graph.Project.Id));

        await using var db = Database.CreateDbContext();
        Assert.False(await db.Agents.AnyAsync(agent => agent.TemporaryBoostId != null));
        Assert.Equal(TemporaryBoostStatus.Expired, (await db.TemporaryBoosts.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task StopNow_IsAudited_AndAnInFlightRunKeepsItsAgentRow()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now, seedReadyTask: true);
        var service = NewService(clock);

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 1, 60));
        Assert.True(started.Succeeded, started.Error);

        Guid agentId;
        Guid taskId;
        await using (var db = Database.CreateDbContext())
        {
            agentId = await db.Agents
                .Where(agent => agent.TemporaryBoostId == started.Boost!.Id)
                .Select(agent => agent.Id)
                .SingleAsync();
            taskId = graph.Tasks[0].Id;

            // Simulate the claim and one in-flight run. The agent must be retained after stop.
            db.Runs.Add(new Run
            {
                TaskId = taskId,
                AgentInstanceId = agentId,
                Status = RunStatus.Running,
                StartedAt = now
            });
            await db.TaskItems
                .Where(task => task.Id == taskId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(task => task.Status, WorkItemStatus.Running)
                    .SetProperty(task => task.ClaimedAgentId, agentId));
            await db.SaveChangesAsync();
        }

        var stopped = await service.StopAsync(
            graph.Project.Id,
            started.Boost!.Id,
            TemporaryBoostActors.Human);
        Assert.True(stopped.Succeeded);

        await using (var db = Database.CreateDbContext())
        {
            var retained = await db.Agents.AsNoTracking().SingleAsync(agent => agent.Id == agentId);
            Assert.NotNull(retained.TemporaryUntil);
            Assert.True(retained.DeskIndex > 100);
            Assert.Equal(
                1,
                await db.TemporaryBoostEvents.CountAsync(row =>
                    row.BoostId == started.Boost.Id && row.Type == TemporaryBoostEventTypes.Stopped));
        }
    }

    private TemporaryBoostService NewService(TimeProvider clock) =>
        new(
            Database.CreateFactory(),
            new SupervisorSignal(clock),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            clock);

    private async Task<ProjectSettingsView> ReadSettingsAsync(Guid projectId)
    {
        var settings = new ProjectSettingsService(
            Database.CreateFactory(),
            new SupervisorSignal(TimeProvider.System),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            Options.Create(new SupervisorOptions()),
            TimeProvider.System);
        return (await settings.GetAsync(projectId))!;
    }

    private async Task<BoostGraph> SeedGraphAsync(
        DateTimeOffset now,
        bool seedReadyTask = false,
        int seedReadyTasks = 0,
        int workerLaneCapacity = 0,
        bool seedPermanentAgent = true)
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = "boost-project-" + suffix,
            RepoPath = "/tmp/boost-" + suffix,
            DefaultBranch = "dev",
            VerifyCommand = "true",
            CreatedAt = now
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

        WorkerNode? worker = null;
        if (workerLaneCapacity > 0)
        {
            worker = new WorkerNode
            {
                Name = "boost-worker-" + suffix,
                TokenHash = Guid.NewGuid().ToString("N"),
                OpenCodeLaneCapacity = workerLaneCapacity,
                LastSeenAt = now,
                CreatedAt = now
            };
            db.Workers.Add(worker);
            project.DefaultWorkerId = worker.Id;
            await db.SaveChangesAsync();
        }

        // One permanent roster agent, so the tests can prove a boost never edits it. Tests that
        // isolate the temporary claim disable it, otherwise the permanent agent would claim the
        // same Ready work and hide the temporary guard.
        if (seedPermanentAgent)
        {
            db.Agents.Add(new AgentInstance
            {
                ProjectId = project.Id,
                RoleId = role.Id,
                DisplayName = "Permanent " + suffix[..6],
                Initials = "PM",
                Color = "#b8f36b",
                Avatar = AgentAvatars.Default.Id,
                DeskIndex = 0,
                State = AgentState.Idle,
                StateChangedAt = now,
                WorkerId = worker?.Id
            });
        }

        var taskCount = Math.Max(seedReadyTask ? 1 : 0, seedReadyTasks);
        var tasks = new List<TaskItem>();
        for (var index = 0; index < taskCount; index++)
        {
            var task = new TaskItem
            {
                ProjectId = project.Id,
                RoleId = role.Id,
                Title = $"Boost task {index + 1}",
                Description = "Do the work.",
                AcceptanceCriteria = "It is done.",
                Status = WorkItemStatus.Ready,
                Priority = 1,
                CreatedAt = now.AddSeconds(index),
                AvailableAt = now
            };
            tasks.Add(task);
            db.TaskItems.Add(task);
        }

        await db.SaveChangesAsync();
        return new BoostGraph(project, role, tasks);
    }

    private async Task SeedOtherReadyProjectAsync(DateTimeOffset now, Guid roleId)
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = "other-ready-" + suffix,
            RepoPath = "/tmp/other-" + suffix,
            DefaultBranch = "dev",
            CreatedAt = now.AddSeconds(-1)
        };
        var role = new Role
        {
            Name = "other-role-" + suffix,
            AgentName = "build",
            Model = "fake/fake-model",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        db.Add(project);
        db.Add(role);
        await db.SaveChangesAsync();
        db.Agents.Add(new AgentInstance
        {
            ProjectId = project.Id,
            RoleId = role.Id,
            DisplayName = "Other worker",
            Initials = "OW",
            Color = "#38bdf8",
            Avatar = AgentAvatars.Default.Id,
            DeskIndex = 0,
            State = AgentState.Idle,
            StateChangedAt = now
        });
        db.TaskItems.Add(new TaskItem
        {
            ProjectId = project.Id,
            RoleId = role.Id,
            Title = "Other ready work",
            Description = "Do it.",
            AcceptanceCriteria = "Done.",
            Status = WorkItemStatus.Ready,
            Priority = 1,
            CreatedAt = now,
            AvailableAt = now
        });
        await db.SaveChangesAsync();
    }

    private sealed record BoostGraph(Project Project, Role Role, IReadOnlyList<TaskItem> Tasks);
}
