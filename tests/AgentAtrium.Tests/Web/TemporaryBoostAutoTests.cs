using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Elastic auto temporary capacity. The scheduler is driven through the real persisted service and
/// the real PostgreSQL claim predicate, so two-role demand, the worker cap, fair share, deadline,
/// stop and restart recovery are proven against durable rows rather than an in-memory fake.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class TemporaryBoostAutoTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task AutoStart_TwoWaitingRoles_CreatesOnlyTheNeededAgentsAndReusesThem()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedAutoGraphAsync(
            now,
            workerLaneCapacity: 6,
            roles: [("Build", 2), ("Design", 1)]);
        var service = NewService(clock);

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Auto(minutes: 30, ceiling: 4));

        Assert.True(started.Succeeded, started.Error);
        Assert.NotNull(started.Boost);
        Assert.Equal(TemporaryBoostMode.Auto, started.Boost!.Mode);
        Assert.Equal(4, started.Boost.Ceiling);
        Assert.Equal(TemporaryBoostStatus.Active, started.Boost.Status);
        Assert.Equal(3, started.Boost.GrantedAgents);
        Assert.Equal(2, started.Boost.Roles.Single(role => role.Role == "Build").Agents);
        Assert.Equal(1, started.Boost.Roles.Single(role => role.Role == "Design").Agents);

        await using (var db = Database.CreateDbContext())
        {
            var agents = await db.Agents.AsNoTracking()
                .Where(agent => agent.ProjectId == graph.Project.Id)
                .ToListAsync();
            Assert.Equal(3, agents.Count);
            Assert.All(agents, agent => Assert.NotNull(agent.TemporaryBoostId));
            Assert.Equal(2, agents.Count(agent => agent.RoleId == graph.Roles["Build"].Id));
            Assert.Equal(1, agents.Count(agent => agent.RoleId == graph.Roles["Design"].Id));
            Assert.Equal(
                0,
                await db.Agents.CountAsync(agent =>
                    agent.ProjectId == graph.Project.Id && agent.TemporaryBoostId == null));
        }

        // A second pass sees the three idle externalists and adds nobody. Reuse is the default; the
        // scheduler never creates a duplicate for a role that already has an available agent.
        var second = await NewService(clock).ReconcileAutoAsync(TemporaryBoostActors.Supervisor);
        Assert.Empty(second);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(3, await db.Agents.CountAsync(agent => agent.TemporaryBoostId != null));
            Assert.Equal(
                TemporaryBoostEventTypes.Expanded,
                await db.TemporaryBoostEvents.AsNoTracking()
                    .Where(row => row.Type == TemporaryBoostEventTypes.Expanded)
                    .Select(row => row.Type)
                    .FirstAsync());
        }
    }

    [Fact]
    public async Task AutoStart_RecordsTheAccountOnCreationAndTheSupervisorLabelOnInternalExpansion()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedAutoGraphAsync(
            now,
            workerLaneCapacity: 6,
            roles: [("Build", 2)]);
        var service = NewService(clock);
        var accountId = Guid.NewGuid().ToString("N");

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Auto(minutes: 30, ceiling: 4),
            accountId);
        Assert.True(started.Succeeded, started.Error);

        await using var db = Database.CreateDbContext();
        var boost = await db.TemporaryBoosts.AsNoTracking()
            .SingleAsync(row => row.Id == started.Boost!.Id);
        Assert.Equal(accountId, boost.CreatedBy);

        var events = await db.TemporaryBoostEvents.AsNoTracking()
            .Where(row => row.BoostId == boost.Id)
            .ToListAsync();
        Assert.Equal(
            accountId,
            Assert.Single(events, row => row.Type == TemporaryBoostEventTypes.Created).Actor);
        Assert.Equal(
            accountId,
            Assert.Single(events, row => row.Type == TemporaryBoostEventTypes.Started).Actor);

        // The first capacity pass is internal: it keeps its supervisor label even though the boost
        // itself was started by the account.
        Assert.Equal(
            TemporaryBoostActors.Supervisor,
            Assert.Single(events, row => row.Type == TemporaryBoostEventTypes.Expanded).Actor);
    }

    [Fact]
    public async Task AutoStart_WithNoReadyWork_CreatesNoneAndCompletes()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedAutoGraphAsync(now, workerLaneCapacity: 6, roles: []);
        var service = NewService(clock);

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Auto(minutes: 30, ceiling: 4));
        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(0, started.Boost!.GrantedAgents);

        await NewService(clock).ReconcileAutoAsync(TemporaryBoostActors.Supervisor);

        await using (var db = Database.CreateDbContext())
        {
            Assert.False(await db.Agents.AnyAsync(agent => agent.TemporaryBoostId != null));
        }

        // With no claimable work and no in-flight externalist the durable row completes and the
        // cleanup path leaves no temporary capacity behind.
        var settled = await NewService(clock).EvaluateAllAsync(TemporaryBoostActors.Reaper);
        Assert.Equal(TemporaryBoostStatus.Completed, Assert.Single(settled).Status);
        Assert.Null(await NewService(clock).GetActiveAsync(graph.Project.Id));

        await using (var verify = Database.CreateDbContext())
        {
            Assert.Equal(
                TemporaryBoostStatus.Completed,
                (await verify.TemporaryBoosts.AsNoTracking().SingleAsync()).Status);
            Assert.False(await verify.Agents.AnyAsync(agent => agent.TemporaryBoostId != null));
        }
    }

    [Fact]
    public async Task AutoReconcile_WorkerCapPreventsOversubscription()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        // Three physical lanes, one reserved for the reviewer/live session: two work lanes.
        var graph = await SeedAutoGraphAsync(
            now,
            workerLaneCapacity: 3,
            roles: [("Build", 2), ("Design", 2)]);
        var service = NewService(clock);

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Auto(minutes: 30, ceiling: 8));

        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(2, started.Boost!.GrantedAgents);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                2,
                await db.Agents.CountAsync(agent => agent.ProjectId == graph.Project.Id));
        }

        // The worker is full; another pass must add nothing even though both roles still wait.
        await NewService(clock).ReconcileAutoAsync(TemporaryBoostActors.Supervisor);
        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                2,
                await db.Agents.CountAsync(agent => agent.ProjectId == graph.Project.Id));
        }
    }

    [Fact]
    public async Task AutoReconcile_KeepsTheReviewerLaneAndOtherReadyProjectsShare()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        // Six lanes, one reviewer reserved: five work lanes. The other ready project keeps half the
        // work lanes; this project already has one permanent agent, so only one extra is fair.
        var graph = await SeedAutoGraphAsync(
            now,
            workerLaneCapacity: 6,
            roles: [("Build", 4)],
            permanentAgents: 1);
        await SeedOtherReadyProjectAsync(now);

        var preview = await NewService(clock).PreviewAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Auto(minutes: 30, ceiling: 4));

        Assert.True(preview.CanStart, preview.Error);
        Assert.Equal(1, preview.ReviewerReservedLanes);
        Assert.Equal(1, preview.OtherReadyProjects);
        Assert.Equal(1, preview.FairShareLimit);
        Assert.Equal(1, preview.GrantedAgents);
        Assert.True(preview.Capped);

        var started = await NewService(clock).StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Auto(minutes: 30, ceiling: 4));
        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(1, started.Boost!.GrantedAgents);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            2,
            await db.Agents.CountAsync(agent => agent.ProjectId == graph.Project.Id));
        Assert.Equal(
            1,
            await db.Agents.CountAsync(agent =>
                agent.ProjectId == graph.Project.Id && agent.TemporaryBoostId != null));
        Assert.Equal(
            1,
            await db.Agents.CountAsync(agent =>
                agent.ProjectId == graph.Project.Id && agent.TemporaryBoostId == null));
    }

    [Fact]
    public async Task AutoReconcile_TwoActiveBoosts_ShareTheSameWorkLanesAcrossRestart()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        // Three physical lanes, one reserved for the reviewer/live session: two work lanes. Two
        // persisted Active auto boosts and two waiting tasks in two roles are the regression case:
        // planning each boost from the same pre-pass snapshot opened four externalists.
        var graph = await SeedAutoGraphAsync(
            now,
            workerLaneCapacity: 3,
            roles: [("Build", 1), ("Design", 1)]);
        await SeedActiveAutoBoostAsync(graph.Project.Id, ceiling: 4, minutes: 60, now);
        await SeedActiveAutoBoostAsync(graph.Project.Id, ceiling: 4, minutes: 60, now);

        await NewService(clock).ReconcileAutoAsync(TemporaryBoostActors.Supervisor);
        await AssertLiveExternalistsAsync(graph.Project.Id, expected: 2);

        // A restarted process reads the persisted boosts and agents and must reach the same cap.
        await NewService(clock).ReconcileAutoAsync(TemporaryBoostActors.Supervisor);
        await AssertLiveExternalistsAsync(graph.Project.Id, expected: 2);
    }

    [Fact]
    public async Task AutoBoost_StopsAtDeadlineAndCleansUp()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedAutoGraphAsync(
            now,
            workerLaneCapacity: 6,
            roles: [("Build", 2)]);
        var service = NewService(clock);

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Auto(minutes: 15, ceiling: 4));
        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(2, started.Boost!.GrantedAgents);

        clock.Advance(TimeSpan.FromMinutes(16));

        // The boundary is persisted, so the scheduler must not add capacity even before the reaper
        // writes the expired status.
        await NewService(clock).ReconcileAutoAsync(TemporaryBoostActors.Supervisor);
        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(2, await db.Agents.CountAsync(agent => agent.TemporaryBoostId != null));
        }

        var settled = await NewService(clock).EvaluateAllAsync(TemporaryBoostActors.Reaper);
        Assert.Equal(TemporaryBoostStatus.Expired, Assert.Single(settled).Status);

        await using (var verify = Database.CreateDbContext())
        {
            Assert.False(await verify.Agents.AnyAsync(agent => agent.TemporaryBoostId != null));
        }
    }

    [Fact]
    public async Task AutoBoost_WithAClaimedButNotYetRunningTask_StaysActiveAndKeepsItsAgent()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedAutoGraphAsync(
            now,
            workerLaneCapacity: 6,
            roles: [("Build", 1)]);
        var service = NewService(clock);
        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Auto(minutes: 30, ceiling: 4));
        Assert.True(started.Succeeded, started.Error);

        // The claim exists before the executor inserts the run row. The demand read is now empty,
        // but the externalist is already working for the boost and must not be cleaned up.
        await using (var db = Database.CreateDbContext())
        {
            var queue = new DapperTaskQueue(Database.CreateFactory(), clock);
            var claim = await queue.TryClaimAsync(graph.Project.Id, "auto-test", TimeSpan.FromMinutes(5));
            Assert.NotNull(claim);
            Assert.NotNull(claim!.ClaimedAgentId);
        }

        var settled = Assert.Single(await NewService(clock).EvaluateAllAsync(TemporaryBoostActors.Reaper));
        Assert.Equal(TemporaryBoostStatus.Active, settled.Status);

        await using (var verify = Database.CreateDbContext())
        {
            Assert.Equal(1, await verify.Agents.CountAsync(agent => agent.TemporaryBoostId != null));
        }
    }

    [Fact]
    public async Task AutoBoost_StopStopsCreatingAndRemovesTheExternalists()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedAutoGraphAsync(
            now,
            workerLaneCapacity: 6,
            roles: [("Build", 1)]);
        var service = NewService(clock);

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Auto(minutes: 60, ceiling: 4));
        Assert.True(started.Succeeded, started.Error);
        var stopped = await service.StopAsync(
            graph.Project.Id,
            started.Boost!.Id,
            TemporaryBoostActors.Human);
        Assert.True(stopped.Succeeded);

        // New waiting work after the stop must not revive the stopped boost.
        await SeedReadyTaskAsync(graph.Project.Id, graph.Roles["Build"].Id, "Late work", now);
        await NewService(clock).ReconcileAutoAsync(TemporaryBoostActors.Supervisor);

        await using var db = Database.CreateDbContext();
        Assert.Equal(TemporaryBoostStatus.Stopped, (await db.TemporaryBoosts.AsNoTracking().SingleAsync()).Status);
        Assert.False(await db.Agents.AnyAsync(agent => agent.TemporaryBoostId != null));
    }

    [Fact]
    public async Task RestartRecovery_ResumesThePersistedAutoBoostAndReusesItsAgents()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedAutoGraphAsync(
            now,
            workerLaneCapacity: 6,
            roles: [("Build", 1)]);
        var firstProcess = NewService(clock);

        var started = await firstProcess.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Auto(minutes: 60, ceiling: 5));
        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(1, started.Boost!.GrantedAgents);

        // Work arrives for the existing role and a second role; a fresh process (no memory) must
        // staff exactly the extra demand, reusing the persisted externalist.
        await SeedReadyTaskAsync(graph.Project.Id, graph.Roles["Build"].Id, "Second build", now);
        await SeedRoleWithTasksAsync(graph.Project.Id, "Design", 2, now);

        var secondProcess = NewService(clock);
        await secondProcess.ReconcileAutoAsync(TemporaryBoostActors.Supervisor);

        await using var db = Database.CreateDbContext();
        var agents = await db.Agents.AsNoTracking()
            .Where(agent => agent.ProjectId == graph.Project.Id && agent.TemporaryBoostId != null)
            .Include(agent => agent.Role)
            .ToListAsync();
        Assert.Equal(4, agents.Count);
        Assert.Equal(2, agents.Count(agent => agent.Role.Name == "Build"));
        Assert.Equal(2, agents.Count(agent => agent.Role.Name == "Design"));

        var boost = await db.TemporaryBoosts.AsNoTracking().SingleAsync();
        Assert.Equal(TemporaryBoostStatus.Active, boost.Status);
        Assert.Equal(4, boost.GrantedAgents);
    }

    [Fact]
    public async Task AutoBoost_LeavesThePermanentRosterUntouched()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedAutoGraphAsync(
            now,
            workerLaneCapacity: 6,
            roles: [("Build", 2)],
            permanentAgents: 1);
        var service = NewService(clock);

        Guid permanentId;
        await using (var db = Database.CreateDbContext())
        {
            permanentId = await db.Agents
                .Where(agent => agent.ProjectId == graph.Project.Id && agent.TemporaryBoostId == null)
                .Select(agent => agent.Id)
                .SingleAsync();
        }

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Auto(minutes: 30, ceiling: 4));
        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(1, started.Boost!.GrantedAgents);

        await service.StopAsync(graph.Project.Id, started.Boost.Id, TemporaryBoostActors.Human);

        await using (var db = Database.CreateDbContext())
        {
            var permanent = await db.Agents.AsNoTracking().SingleAsync(agent => agent.Id == permanentId);
            Assert.Null(permanent.TemporaryBoostId);
            Assert.Null(permanent.TemporaryUntil);
            Assert.Equal(0, permanent.DeskIndex);
            Assert.Equal(
                1,
                await db.Agents.CountAsync(agent => agent.ProjectId == graph.Project.Id));
        }
    }

    [Fact]
    public async Task AutoStart_WithOnlyTheReviewerLane_StartsEmptyAndStaffsOnALaterWake()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        // One lane: the reviewer/live reserve, so no work lane exists yet.
        var graph = await SeedAutoGraphAsync(
            now,
            workerLaneCapacity: 1,
            roles: [("Build", 1)]);
        var service = NewService(clock);

        var preview = await service.PreviewAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Auto(minutes: 30, ceiling: 4));
        Assert.True(preview.CanStart, preview.Error);
        Assert.Equal(0, preview.GrantedAgents);
        Assert.NotNull(preview.Warning);

        // The elastic boost is allowed to start empty and wait: refusing it would force a human to
        // sit by the dialog until a lane frees.
        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Auto(minutes: 30, ceiling: 4));
        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(0, started.Boost!.GrantedAgents);
        Assert.Equal(TemporaryBoostStatus.Active, started.Boost.Status);

        await using (var db = Database.CreateDbContext())
        {
            Assert.False(await db.Agents.AnyAsync(agent => agent.ProjectId == graph.Project.Id));
        }

        // The worker later reports a wider session limit; the next wake staffs the waiting role.
        await using (var db = Database.CreateDbContext())
        {
            await db.Workers.ExecuteUpdateAsync(setters =>
                setters.SetProperty(worker => worker.OpenCodeLaneCapacity, 3));
        }

        await NewService(clock).ReconcileAutoAsync(TemporaryBoostActors.Supervisor);

        await using (var db = Database.CreateDbContext())
        {
            var agents = await db.Agents.AsNoTracking()
                .Where(agent => agent.ProjectId == graph.Project.Id && agent.TemporaryBoostId != null)
                .ToListAsync();
            Assert.Single(agents);
            Assert.Equal(graph.Roles["Build"].Id, agents[0].RoleId);
            var boost = await db.TemporaryBoosts.AsNoTracking().SingleAsync();
            Assert.Equal(TemporaryBoostStatus.Active, boost.Status);
            Assert.Equal(1, boost.GrantedAgents);
        }
    }

    [Fact]
    public async Task AutoReconcile_DoesNotCountATaskSetExternalistForWorkOutsideItsSnapshot()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedAutoGraphAsync(
            now,
            workerLaneCapacity: 6,
            roles: [("Build", 1)]);

        // Snapshot the one Ready task; this creates an idle TaskSet externalist that may only claim
        // that snapshot task.
        var taskSet = await NewService(clock).StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.TaskSet(graph.Roles["Build"].Id, count: 1));
        Assert.True(taskSet.Succeeded, taskSet.Error);
        Assert.Equal(1, taskSet.Boost!.GrantedAgents);

        // The snapshotted task is held back by its retry backoff, so it is not claimable now. A new
        // Ready task outside the snapshot is the only claimable work.
        await using (var db = Database.CreateDbContext())
        {
            await db.TaskItems.ExecuteUpdateAsync(setters => setters
                .SetProperty(task => task.AvailableAt, now.AddHours(1)));
        }

        await SeedReadyTaskAsync(graph.Project.Id, graph.Roles["Build"].Id, "Outside the snapshot", now);

        // The idle TaskSet externalist cannot claim the new task, so the auto boost must still add a
        // general externalist. Counting it as available would leave the role with waiting work and
        // no agent that can take it.
        var auto = await NewService(clock).StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Auto(minutes: 30, ceiling: 4));

        Assert.True(auto.Succeeded, auto.Error);
        Assert.Equal(1, auto.Boost!.GrantedAgents);
        var role = Assert.Single(auto.Boost.Roles);
        Assert.Equal("Build", role.Role);
        Assert.Equal(1, role.Agents);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                2,
                await db.Agents.CountAsync(agent =>
                    agent.ProjectId == graph.Project.Id
                    && agent.RoleId == graph.Roles["Build"].Id
                    && agent.TemporaryBoostId != null));
            Assert.Equal(
                1,
                await db.Agents.CountAsync(agent =>
                    agent.ProjectId == graph.Project.Id
                    && agent.TemporaryBoostId == auto.Boost.Id));
        }
    }

    [Fact]
    public async Task DurationStart_RacingAnAutoPassAcrossProjectsSharingAWorker_NeverOversubscribes()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        // Three physical lanes, one reviewer reserved: two work lanes shared by both projects.
        // Project A asks a human duration boost for one externalist while project B's auto pass
        // wants two for its waiting tasks. Reading the same free lanes without a shared lock would
        // let both write and open three temporary sessions on a two-lane worker.
        var durationProject = await SeedAutoGraphAsync(
            now,
            workerLaneCapacity: 3,
            roles: [("Duration", 0)]);
        var workerId = durationProject.Project.DefaultWorkerId!.Value;
        var autoProject = await SeedSharedProjectAsync(
            workerId,
            now,
            roleName: "AutoBuild",
            readyTasks: 2);
        await SeedActiveAutoBoostAsync(autoProject.Project.Id, ceiling: 4, minutes: 60, now);

        await Task.WhenAll(
            NewService(clock).StartAsync(
                durationProject.Project.Id,
                TemporaryBoostStartRequest.Duration(durationProject.Roles["Duration"].Id, 1, 30)),
            NewService(clock).ReconcileAutoAsync(
                autoProject.Project.Id,
                TemporaryBoostActors.Supervisor));

        await using var db = Database.CreateDbContext();
        var live = await db.Agents.CountAsync(agent =>
            (agent.ProjectId == durationProject.Project.Id || agent.ProjectId == autoProject.Project.Id)
            && agent.TemporaryBoostId != null);
        Assert.Equal(2, live);
    }

    private TemporaryBoostService NewService(TimeProvider clock) =>
        new(
            Database.CreateFactory(),
            new SupervisorSignal(clock),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            clock,
            access: null,
            queue: new DapperTaskQueue(Database.CreateFactory(), clock));

    private async Task<AutoGraph> SeedAutoGraphAsync(
        DateTimeOffset now,
        int workerLaneCapacity,
        IReadOnlyList<(string Name, int Tasks)> roles,
        int permanentAgents = 0)
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = "auto-boost-" + suffix,
            RepoPath = "/tmp/auto-boost-" + suffix,
            DefaultBranch = "dev",
            CreatedAt = now
        };
        db.Add(project);
        await db.SaveChangesAsync();

        var worker = new WorkerNode
        {
            Name = "auto-worker-" + suffix,
            TokenHash = Guid.NewGuid().ToString("N"),
            OpenCodeLaneCapacity = workerLaneCapacity,
            LastSeenAt = now,
            CreatedAt = now
        };
        db.Workers.Add(worker);
        project.DefaultWorkerId = worker.Id;
        await db.SaveChangesAsync();

        var roleMap = new Dictionary<string, Role>(StringComparer.Ordinal);
        foreach (var (name, tasks) in roles)
        {
            var role = new Role
            {
                Name = name,
                AgentName = name.ToLowerInvariant(),
                Model = "fake/fake-model",
                SystemPrompt = "test",
                PermissionsJson = "{}"
            };
            db.Roles.Add(role);
            await db.SaveChangesAsync();
            roleMap[name] = role;

            for (var index = 0; index < tasks; index++)
            {
                db.TaskItems.Add(new TaskItem
                {
                    ProjectId = project.Id,
                    RoleId = role.Id,
                    Title = $"{name} task {index + 1}",
                    Description = "Do the work.",
                    AcceptanceCriteria = "It is done.",
                    Status = WorkItemStatus.Ready,
                    Priority = 1,
                    CreatedAt = now.AddSeconds(index),
                    AvailableAt = now
                });
            }
        }

        for (var index = 0; index < permanentAgents; index++)
        {
            var role = roleMap.Values.FirstOrDefault() ?? new Role
            {
                Name = "fallback",
                AgentName = "fallback",
                Model = "fake/fake-model",
                SystemPrompt = "test",
                PermissionsJson = "{}"
            };
            if (role.Id == Guid.Empty)
            {
                db.Roles.Add(role);
                await db.SaveChangesAsync();
            }

            db.Agents.Add(new AgentInstance
            {
                ProjectId = project.Id,
                RoleId = role.Id,
                DisplayName = "Permanent " + suffix[..6],
                Initials = "PM",
                Color = "#b8f36b",
                Avatar = AgentAvatars.Default.Id,
                DeskIndex = index,
                State = AgentState.Idle,
                StateChangedAt = now,
                WorkerId = worker.Id
            });
        }

        await db.SaveChangesAsync();
        return new AutoGraph(project, roleMap);
    }

    private async Task AssertLiveExternalistsAsync(Guid projectId, int expected)
    {
        await using var db = Database.CreateDbContext();
        var agents = await db.Agents.AsNoTracking()
            .Where(agent => agent.ProjectId == projectId
                && agent.TemporaryBoostId != null
                && (agent.TemporaryUntil == null || agent.TemporaryUntil > DateTimeOffset.UtcNow))
            .Include(agent => agent.Role)
            .ToListAsync();
        Assert.Equal(expected, agents.Count);
        Assert.All(agents, agent => Assert.NotNull(agent.TemporaryBoostId));
    }

    private async Task SeedActiveAutoBoostAsync(
        Guid projectId,
        int ceiling,
        int minutes,
        DateTimeOffset now)
    {
        await using var db = Database.CreateDbContext();
        db.TemporaryBoosts.Add(new TemporaryBoost
        {
            ProjectId = projectId,
            Mode = TemporaryBoostMode.Auto,
            Status = TemporaryBoostStatus.Active,
            RequestedAgents = 0,
            GrantedAgents = 0,
            Ceiling = ceiling,
            Roles = [],
            TaskSetTaskIds = [],
            CreatedBy = TemporaryBoostActors.Human,
            CreatedAt = now,
            StatusChangedAt = now,
            ExpiresAt = now.AddMinutes(minutes)
        });
        await db.SaveChangesAsync();
    }

    private async Task SeedReadyTaskAsync(Guid projectId, Guid roleId, string title, DateTimeOffset now)
    {
        await using var db = Database.CreateDbContext();
        db.TaskItems.Add(new TaskItem
        {
            ProjectId = projectId,
            RoleId = roleId,
            Title = title,
            Description = "Do it.",
            AcceptanceCriteria = "Done.",
            Status = WorkItemStatus.Ready,
            Priority = 1,
            CreatedAt = now.AddSeconds(30),
            AvailableAt = now
        });
        await db.SaveChangesAsync();
    }

    private async Task SeedRoleWithTasksAsync(Guid projectId, string name, int tasks, DateTimeOffset now)
    {
        await using var db = Database.CreateDbContext();
        var role = new Role
        {
            Name = name,
            AgentName = name.ToLowerInvariant(),
            Model = "fake/fake-model",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        for (var index = 0; index < tasks; index++)
        {
            db.TaskItems.Add(new TaskItem
            {
                ProjectId = projectId,
                RoleId = role.Id,
                Title = $"{name} late task {index + 1}",
                Description = "Do the work.",
                AcceptanceCriteria = "It is done.",
                Status = WorkItemStatus.Ready,
                Priority = 1,
                CreatedAt = now.AddSeconds(40 + index),
                AvailableAt = now
            });
        }

        await db.SaveChangesAsync();
    }

    private async Task<AutoGraph> SeedSharedProjectAsync(
        Guid workerId,
        DateTimeOffset now,
        string roleName,
        int readyTasks)
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = "shared-auto-" + suffix,
            RepoPath = "/tmp/shared-auto-" + suffix,
            DefaultBranch = "dev",
            DefaultWorkerId = workerId,
            CreatedAt = now.AddSeconds(-1)
        };
        var role = new Role
        {
            Name = roleName,
            AgentName = roleName.ToLowerInvariant(),
            Model = "fake/fake-model",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        db.Add(project);
        db.Add(role);
        await db.SaveChangesAsync();

        for (var index = 0; index < readyTasks; index++)
        {
            db.TaskItems.Add(new TaskItem
            {
                ProjectId = project.Id,
                RoleId = role.Id,
                Title = $"{roleName} task {index + 1}",
                Description = "Do the work.",
                AcceptanceCriteria = "It is done.",
                Status = WorkItemStatus.Ready,
                Priority = 1,
                CreatedAt = now.AddSeconds(index),
                AvailableAt = now
            });
        }

        await db.SaveChangesAsync();
        return new AutoGraph(
            project,
            new Dictionary<string, Role>(StringComparer.Ordinal) { [roleName] = role });
    }

    private async Task SeedOtherReadyProjectAsync(DateTimeOffset now)
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = "other-auto-ready-" + suffix,
            RepoPath = "/tmp/other-auto-" + suffix,
            DefaultBranch = "dev",
            CreatedAt = now.AddSeconds(-1)
        };
        var role = new Role
        {
            Name = "other-auto-role-" + suffix,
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
            DisplayName = "Other permanent",
            Initials = "OP",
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

    private sealed record AutoGraph(Project Project, IReadOnlyDictionary<string, Role> Roles);
}
