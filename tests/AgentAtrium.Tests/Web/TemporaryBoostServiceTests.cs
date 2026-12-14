using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Localization;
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

        // The temporary agents appear only in the read-only temporary list; they never inflate the
        // permanent roster, the role count or the hiring view.
        var during = await ReadSettingsAsync(graph.Project.Id);
        Assert.Equal(1, during.Roles.Single(role => role.Id == graph.Role.Id).AgentsInProject);
        Assert.Single(during.Agents);
        Assert.DoesNotContain(during.Agents, agent => agent.IsTemporary);
        Assert.Equal(2, during.TemporaryAgents!.Count);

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
    public async Task StartAndStop_RecordTheSuppliedActorOnTheBoostAndEveryLifecycleEvent()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now);
        var service = NewService(clock);
        var actor = Guid.NewGuid().ToString("N");

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 1, 30),
            actor);
        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(actor, started.Boost!.CreatedBy);

        var stopped = await service.StopAsync(graph.Project.Id, started.Boost.Id, actor);
        Assert.True(stopped.Succeeded);
        Assert.Equal(actor, stopped.Boosts.Single().CreatedBy);

        await using var db = Database.CreateDbContext();
        var boost = await db.TemporaryBoosts.AsNoTracking()
            .SingleAsync(row => row.Id == started.Boost.Id);
        Assert.Equal(actor, boost.CreatedBy);

        // The lifecycle is unchanged; only the actor now comes from the trusted caller.
        var events = await db.TemporaryBoostEvents.AsNoTracking()
            .Where(row => row.BoostId == boost.Id)
            .ToListAsync();
        Assert.Equal(4, events.Count);
        Assert.All(events, row => Assert.Equal(actor, row.Actor));
        Assert.Equal(
            new[]
            {
                TemporaryBoostEventTypes.Cleaned,
                TemporaryBoostEventTypes.Created,
                TemporaryBoostEventTypes.Started,
                TemporaryBoostEventTypes.Stopped
            },
            events.Select(row => row.Type).OrderBy(type => type, StringComparer.Ordinal).ToArray());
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
        Assert.Single(settings.Agents);
        Assert.Equal(2, settings.TemporaryAgents!.Count);
    }

    [Fact]
    public async Task ActiveBoost_DoesNotChangeThePermanentRosterProjectionOrTheLastAgentGuard()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now);
        var service = NewService(clock);

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 2, 30));
        Assert.True(started.Succeeded, started.Error);

        // The permanent roster administration sees exactly the long-lived agent. The created
        // externalists are a separate read-only list, so the hire projection and role count cannot
        // move while a boost is active.
        var settings = await ReadSettingsAsync(graph.Project.Id);
        var permanent = Assert.Single(settings.Agents);
        Assert.False(permanent.IsTemporary);
        Assert.Equal(1, settings.Roles.Single(role => role.Id == graph.Role.Id).AgentsInProject);
        Assert.Equal(2, settings.TemporaryAgents!.Count);

        // The last-agent guard counts permanent agents only: the sole permanent agent cannot be
        // removed just because a boost temporarily pads the role.
        var permanentLeft = await NewSettingsService().RemoveAgentAsync(
            graph.Project.Id,
            permanent.Id);
        Assert.False(permanentLeft.Succeeded);
        Assert.Equal(UiText.Messages.AgentMinimum, permanentLeft.Error);

        await using (var db = Database.CreateDbContext())
        {
            Assert.True(await db.Agents.AnyAsync(agent =>
                agent.Id == permanent.Id && agent.TemporaryBoostId == null));
            Assert.Equal(
                1,
                await db.Agents.CountAsync(agent =>
                    agent.ProjectId == graph.Project.Id
                    && agent.TemporaryBoostId == null
                    && agent.TemporaryUntil == null));
        }

        // A generated externalist name is not a permanent-hire collision either.
        var hire = await NewSettingsService().HireAgentAsync(
            graph.Project.Id,
            new HireAgentInput
            {
                RoleId = graph.Role.Id,
                DisplayName = "Externist 2",
                Avatar = AgentAvatars.Default.Id
            });
        Assert.True(hire.Succeeded, hire.Error);
        Assert.Equal(2, hire.Settings!.Agents.Count(agent => !agent.IsTemporary));
        Assert.DoesNotContain(hire.Settings.Agents, agent => agent.IsTemporary);
    }

    [Fact]
    public async Task DurationBoost_ClaimsWithATemporaryExternalistWhileThePermanentAgentStaysUntouched()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        // Four physical lanes, one reviewer lane and one permanent agent: the boost may add two.
        // Two Ready tasks let the real queue claim once with the permanent agent and once with the
        // temporary externalist, so the test proves the temporary capacity is genuinely additive.
        var graph = await SeedGraphAsync(now, seedReadyTasks: 2, workerLaneCapacity: 4);
        var service = NewService(clock);

        Guid permanentId;
        await using (var before = Database.CreateDbContext())
        {
            var permanent = await before.Agents.AsNoTracking()
                .SingleAsync(agent => agent.ProjectId == graph.Project.Id);
            permanentId = permanent.Id;
            Assert.Null(permanent.TemporaryBoostId);
        }

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 2, 30));
        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(2, started.Boost!.GrantedAgents);

        Guid[] temporaryIds;
        await using (var db = Database.CreateDbContext())
        {
            temporaryIds = await db.Agents
                .Where(agent => agent.TemporaryBoostId == started.Boost.Id)
                .Select(agent => agent.Id)
                .ToArrayAsync();
        }

        Assert.Equal(2, temporaryIds.Length);

        var queue = new DapperTaskQueue(Database.CreateFactory(), clock);
        // Keep the first claim Running so the permanent agent is busy; the second claim must then
        // use the temporary externalist instead of reusing the permanent agent on the released row.
        var first = await queue.TryClaimAsync(graph.Project.Id, "boost-verifier", TimeSpan.FromMinutes(5));
        Assert.NotNull(first);
        Assert.NotNull(first!.ClaimedAgentId);
        Assert.Equal(permanentId, first.ClaimedAgentId!.Value);

        var second = await queue.TryClaimAsync(graph.Project.Id, "boost-verifier", TimeSpan.FromMinutes(5));
        Assert.NotNull(second);
        Assert.NotNull(second!.ClaimedAgentId);
        Assert.Contains(second.ClaimedAgentId!.Value, temporaryIds);
        Assert.NotEqual(permanentId, second.ClaimedAgentId.Value);

        Assert.True(await queue.ReleaseAsync(second));
        Assert.True(await queue.ReleaseAsync(first));

        var stopped = await service.StopAsync(
            graph.Project.Id,
            started.Boost.Id,
            TemporaryBoostActors.Human);
        Assert.True(stopped.Succeeded);

        await using (var db = Database.CreateDbContext())
        {
            // Stop removes the unstarted externalists and leaves the permanent row exactly as it
            // was: same id, desk and no transient marker.
            var permanent = await db.Agents.AsNoTracking().SingleAsync(agent => agent.Id == permanentId);
            Assert.Equal(0, permanent.DeskIndex);
            Assert.Null(permanent.TemporaryBoostId);
            Assert.Null(permanent.TemporaryUntil);
            Assert.False(await db.Agents.AnyAsync(agent =>
                agent.ProjectId == graph.Project.Id && agent.TemporaryBoostId != null));
            Assert.Equal(
                2,
                await db.TaskItems.CountAsync(task =>
                    task.ProjectId == graph.Project.Id && task.Status == WorkItemStatus.Ready));
        }
    }

    [Fact]
    public async Task RestartRecovery_KeepsAnActiveBoostAndDoesNotDuplicateAgentsOrDesks()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now);
        var firstProcess = NewService(clock);

        var started = await firstProcess.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 1, 60));
        Assert.True(started.Succeeded, started.Error);

        Guid agentId;
        int desk;
        await using (var before = Database.CreateDbContext())
        {
            var agent = await before.Agents.AsNoTracking()
                .SingleAsync(row => row.TemporaryBoostId == started.Boost!.Id);
            agentId = agent.Id;
            desk = agent.DeskIndex;
        }

        // A new service instance is a restarted process: the reaper and supervisor can run again
        // against the persisted rows without an in-memory plan. Two passes prove idempotence.
        var secondProcess = NewService(clock);
        await secondProcess.EvaluateAllAsync(TemporaryBoostActors.Reaper);
        await secondProcess.EvaluateAllAsync(TemporaryBoostActors.Reaper);

        await using (var db = Database.CreateDbContext())
        {
            var boost = await db.TemporaryBoosts.AsNoTracking().SingleAsync();
            Assert.Equal(TemporaryBoostStatus.Active, boost.Status);
            var agents = await db.Agents.AsNoTracking()
                .Where(row => row.ProjectId == graph.Project.Id)
                .ToListAsync();
            var temporary = Assert.Single(agents, row => row.TemporaryBoostId != null);
            Assert.Equal(agentId, temporary.Id);
            Assert.Equal(desk, temporary.DeskIndex);
            Assert.Single(agents, row => row.TemporaryBoostId == null);
        }

        // The same persisted boundary still expires the boost after the restart.
        clock.Advance(TimeSpan.FromMinutes(61));
        var settled = await NewService(clock).EvaluateAllAsync(TemporaryBoostActors.Reaper);
        Assert.Equal(TemporaryBoostStatus.Expired, Assert.Single(settled).Status);

        await using (var db = Database.CreateDbContext())
        {
            Assert.False(await db.Agents.AnyAsync(agent => agent.TemporaryBoostId != null));
            Assert.Equal(
                1,
                await db.Agents.CountAsync(agent =>
                    agent.ProjectId == graph.Project.Id && agent.TemporaryBoostId == null));
        }
    }

    [Fact]
    public async Task TwoProjectsWithDurationBoosts_KeepTheirFairSharesAndTheReviewerLane()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        // Eight physical lanes, one reserved for review/live: seven work lanes for two ready
        // projects. Each project has one permanent agent, so each fair share is three minus one.
        var firstProject = await SeedGraphAsync(now, seedReadyTasks: 2, workerLaneCapacity: 8);
        var secondProject = await SeedProjectSharingWorkerAsync(
            now,
            firstProject.Project.DefaultWorkerId!.Value,
            readyTasks: 2);
        var service = NewService(clock);

        var first = await service.StartAsync(
            firstProject.Project.Id,
            TemporaryBoostStartRequest.Duration(firstProject.Role.Id, 4, 30));
        var second = await service.StartAsync(
            secondProject.Project.Id,
            TemporaryBoostStartRequest.Duration(secondProject.Role.Id, 4, 30));

        Assert.True(first.Succeeded, first.Error);
        Assert.True(second.Succeeded, second.Error);
        Assert.Equal(2, first.Boost!.GrantedAgents);
        Assert.Equal(2, second.Boost!.GrantedAgents);
        Assert.Equal(2, first.Preview.FairShareLimit);
        Assert.Equal(2, second.Preview.FairShareLimit);
        Assert.Equal(TemporaryBoostService.ReviewerReservedLanes, first.Preview.ReviewerReservedLanes);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            2,
            await db.Agents.CountAsync(agent =>
                agent.ProjectId == firstProject.Project.Id && agent.TemporaryBoostId != null));
        Assert.Equal(
            2,
            await db.Agents.CountAsync(agent =>
                agent.ProjectId == secondProject.Project.Id && agent.TemporaryBoostId != null));
        Assert.Equal(
            2,
            await db.Agents.CountAsync(agent =>
                (agent.ProjectId == firstProject.Project.Id || agent.ProjectId == secondProject.Project.Id)
                && agent.TemporaryBoostId == null));
        // Two permanent + four temporary agents occupy six of the seven work lanes. The reserved
        // reviewer/live lane is never handed to either boost.
        Assert.Equal(
            6,
            await db.Agents.CountAsync(agent =>
                (agent.ProjectId == firstProject.Project.Id || agent.ProjectId == secondProject.Project.Id)));
    }

    [Fact]
    public async Task DurationExpiry_StopsClaimsAndCleansUp()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        // Two claimable tasks: after the reservation below is released, the expired externalist is
        // idle and a Ready task still exists, so only the expiry boundary can refuse the claim.
        var graph = await SeedGraphAsync(
            now,
            seedReadyTasks: 2,
            seedPermanentAgent: false);
        var service = NewService(clock);

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 1, 15));
        Assert.True(started.Succeeded, started.Error);

        // Reserve one task with the externalist, then release it, so the agent is idle again and
        // no run history exists. Without the release the claim assertion below would be vacuous:
        // the only task would already be Running and the only agent busy regardless of expiry.
        await using (var db = Database.CreateDbContext())
        {
            var queue = new DapperTaskQueue(Database.CreateFactory(), clock);
            var claim = await queue.TryClaimAsync(graph.Project.Id, "test", TimeSpan.FromMinutes(5));
            Assert.NotNull(claim);
            Assert.NotNull(claim!.ClaimedAgentId);
            Assert.True(await queue.ReleaseAsync(claim));
        }

        clock.Advance(TimeSpan.FromMinutes(16));

        // The queue sees the persisted boundary immediately: two tasks are Ready and the
        // externalist is idle, yet no new claim may be handed to an expired boost.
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
            // No in-flight run, so cleanup removes the temporary rows and releases every desk.
            Assert.False(await db.Agents.AnyAsync(agent => agent.TemporaryBoostId != null));
            Assert.Equal(
                2,
                await db.TaskItems.CountAsync(task =>
                    task.ProjectId == graph.Project.Id && task.Status == WorkItemStatus.Ready));
            var types = await db.TemporaryBoostEvents.AsNoTracking()
                .Select(row => row.Type)
                .ToListAsync();
            Assert.Contains(TemporaryBoostEventTypes.Expired, types);
            Assert.Contains(TemporaryBoostEventTypes.Cleaned, types);
        }
    }

    [Fact]
    public async Task TaskSetSnapshot_DoesNotDeadlockWhenTheDependentSortsBeforeItsPrerequisite()
    {
        // Regression: the snapshot used the same oldest-first scope order as the claim. A
        // dependent whose id sorted before its prerequisite became the scope head, so neither
        // task entered the snapshot and the boost could not start.
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now, seedPermanentAgent: false);
        var root = new TaskItem
        {
            Id = Guid.Parse("00000000-0000-0000-0000-000000000002"),
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = "Root task",
            Description = "The prerequisite.",
            AcceptanceCriteria = "It is done.",
            Status = WorkItemStatus.Ready,
            Priority = 1,
            CreatedAt = now,
            AvailableAt = now,
            WorkScope = "ui-shell"
        };
        var dependent = new TaskItem
        {
            Id = Guid.Parse("00000000-0000-0000-0000-000000000001"),
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = "Dependent task",
            Description = "Waits for the root.",
            AcceptanceCriteria = "It is done.",
            Status = WorkItemStatus.Ready,
            Priority = 1,
            CreatedAt = now,
            AvailableAt = now,
            WorkScope = "ui-shell",
            DependsOnTaskIds = [root.Id]
        };
        await using (var db = Database.CreateDbContext())
        {
            db.TaskItems.AddRange(root, dependent);
            await db.SaveChangesAsync();
        }

        var started = await NewService(clock).StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.TaskSet(graph.Role.Id, 1));

        Assert.True(started.Succeeded, started.Error);
        Assert.NotNull(started.Boost);
        await using (var db = Database.CreateDbContext())
        {
            var boost = await db.TemporaryBoosts.AsNoTracking()
                .SingleAsync(row => row.Id == started.Boost!.Id);
            Assert.Contains(root.Id, boost.TaskSetTaskIds);
            Assert.DoesNotContain(dependent.Id, boost.TaskSetTaskIds);
        }
    }

    [Fact]
    public async Task TaskSet_EndsOnlyWhenTheWholeSnapshotIsTerminal_AndTheQueueNeverClaimsOutsideIt()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now, seedReadyTasks: 2, seedPermanentAgent: false);
        var (first, second) = (graph.Tasks[0], graph.Tasks[1]);
        var service = NewService(clock);

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.TaskSet(graph.Role.Id, 1, [first.Id, second.Id]));
        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(2, started.Boost!.TaskSetSize);

        // A newer, higher-priority Ready task is created after the snapshot. Without the queue
        // guard the claim would take this task first; with the guard it must never be handed to
        // the temporary agent.
        var late = new TaskItem
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = "Late task outside the snapshot",
            Description = "Must not be claimed by the temporary boost.",
            AcceptanceCriteria = "Stays Ready.",
            Status = WorkItemStatus.Ready,
            Priority = 0,
            CreatedAt = now.AddMinutes(1),
            AvailableAt = now
        };
        await using (var db = Database.CreateDbContext())
        {
            db.TaskItems.Add(late);
            await db.SaveChangesAsync();
        }

        await using (var db = Database.CreateDbContext())
        {
            var queue = new DapperTaskQueue(Database.CreateFactory(), clock);
            var claim = await queue.TryClaimAsync(graph.Project.Id, "test", TimeSpan.FromMinutes(5));
            Assert.NotNull(claim);
            Assert.Equal(first.Id, claim!.Task.Id);
            Assert.NotEqual(late.Id, claim.Task.Id);

            // Release and claim again: the guard must keep holding, not merely happen to order
            // the snapshot tasks first once.
            Assert.True(await queue.ReleaseAsync(claim));
            var secondClaim = await queue.TryClaimAsync(graph.Project.Id, "test", TimeSpan.FromMinutes(5));
            Assert.NotNull(secondClaim);
            Assert.Equal(first.Id, secondClaim!.Task.Id);
            Assert.NotEqual(late.Id, secondClaim.Task.Id);
            Assert.True(await queue.ReleaseAsync(secondClaim));
        }

        await using (var db = Database.CreateDbContext())
        {
            await db.TaskItems
                .Where(task => task.Id == first.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.Status, WorkItemStatus.Done));
        }

        // One snapshot task is terminal, so the boost is still active and its remaining count is
        // the rest of the snapshot only.
        var stillActive = Assert.Single(await NewService(clock).EvaluateAllAsync(TemporaryBoostActors.Reaper));
        Assert.Equal(TemporaryBoostStatus.Active, stillActive.Status);
        Assert.Equal(1, stillActive.RemainingTaskSetTasks);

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
                (await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == late.Id)).Status);

            // With the temporary agents gone and no permanent agent in this role, the late task
            // cannot be claimed at all. It never joins the completed snapshot.
            var queue = new DapperTaskQueue(Database.CreateFactory(), clock);
            Assert.Null(await queue.TryClaimAsync(graph.Project.Id, "test", TimeSpan.FromMinutes(5)));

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
    public async Task WorkerLaneCapacity_UsesASlowHeartbeatWorkerThatIsStillOnline()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now);
        await using (var db = Database.CreateDbContext())
        {
            // The slow worker is the newest but its 200-second-old heartbeat is inside its derived
            // 900-second window. The higher-capacity worker is truly offline. Without the derived
            // window the service skipped the online worker and used the offline one's eight lanes.
            db.Workers.AddRange(
                new WorkerNode
                {
                    Name = "slow-online-" + Guid.NewGuid().ToString("N"),
                    TokenHash = Guid.NewGuid().ToString("N"),
                    OpenCodeLaneCapacity = 3,
                    HeartbeatSeconds = 300,
                    LastSeenAt = now.AddSeconds(-200),
                    CreatedAt = now.AddHours(-1)
                },
                new WorkerNode
                {
                    Name = "offline-" + Guid.NewGuid().ToString("N"),
                    TokenHash = Guid.NewGuid().ToString("N"),
                    OpenCodeLaneCapacity = 8,
                    LastSeenAt = now.AddHours(-2),
                    CreatedAt = now.AddHours(-2)
                });
            await db.SaveChangesAsync();
        }

        var service = NewService(clock);

        var preview = await service.PreviewAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 8, 30));

        Assert.Equal(3, preview.WorkerLaneCapacity);
    }

    [Fact]
    public async Task ConcurrentStarts_CannotSpendTheSameWorkerLaneTwice()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        // Three lanes, one reserved for review/live and one held by the permanent agent, leaves
        // exactly one temporary lane. Two starts that race must not both spend it.
        var graph = await SeedGraphAsync(now, workerLaneCapacity: 3);
        var first = NewService(clock);
        var second = NewService(clock);

        var results = await Task.WhenAll(
            first.StartAsync(graph.Project.Id, TemporaryBoostStartRequest.Duration(graph.Role.Id, 2, 30)),
            second.StartAsync(graph.Project.Id, TemporaryBoostStartRequest.Duration(graph.Role.Id, 2, 30)));

        Assert.Single(results, result => result.Succeeded);
        Assert.Single(results, result => !result.Succeeded);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            1,
            await db.Agents.CountAsync(agent =>
                agent.ProjectId == graph.Project.Id && agent.TemporaryBoostId != null));
        Assert.Equal(1, await db.TemporaryBoosts.CountAsync(boost => boost.ProjectId == graph.Project.Id));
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

    [Fact]
    public async Task StopManyAtOnce_ParksRetainedExternalistsOnDistinctDesks()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now, seedReadyTasks: 2);
        var service = NewService(clock);

        var first = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 1, 60));
        var second = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 1, 60));
        Assert.True(first.Succeeded, first.Error);
        Assert.True(second.Succeeded, second.Error);

        // Both externalists own a run, so both must be retained after the boost ends. A single
        // StopAll pass ends them before SaveChanges, which used to hand out the same parked desk.
        await using (var db = Database.CreateDbContext())
        {
            var temporaryAgentIds = await db.Agents
                .Where(agent => agent.TemporaryBoostId != null)
                .Select(agent => agent.Id)
                .ToListAsync();
            Assert.Equal(2, temporaryAgentIds.Count);

            var tasks = await db.TaskItems
                .Where(task => task.ProjectId == graph.Project.Id)
                .OrderBy(task => task.CreatedAt)
                .ToListAsync();
            for (var index = 0; index < temporaryAgentIds.Count; index++)
            {
                db.Runs.Add(new Run
                {
                    TaskId = tasks[index].Id,
                    AgentInstanceId = temporaryAgentIds[index],
                    Status = RunStatus.Succeeded,
                    StartedAt = now,
                    EndedAt = now
                });
            }

            await db.SaveChangesAsync();
        }

        var stopped = await service.StopAsync(graph.Project.Id, null, TemporaryBoostActors.Human);
        Assert.True(stopped.Succeeded);
        Assert.Equal(2, stopped.Boosts.Count);
        Assert.All(stopped.Boosts, boost => Assert.Equal(TemporaryBoostStatus.Stopped, boost.Status));

        await using (var db = Database.CreateDbContext())
        {
            var retained = await db.Agents
                .AsNoTracking()
                .Where(agent => agent.TemporaryBoostId != null)
                .Select(agent => new { agent.Id, agent.DeskIndex })
                .ToListAsync();

            Assert.Equal(2, retained.Count);
            Assert.All(retained, agent => Assert.True(agent.DeskIndex >= 100_000));
            Assert.Equal(2, retained.Select(agent => agent.DeskIndex).Distinct().Count());
            Assert.Equal(
                2,
                await db.TemporaryBoostEvents.CountAsync(row => row.Type == TemporaryBoostEventTypes.Cleaned));
        }
    }

    [Fact]
    public async Task ReaperEndingTwoBoostsAtOnce_ParksEachRetainedExternalistSeparately()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now, seedReadyTasks: 2);
        var service = NewService(clock);

        var first = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 1, 15));
        var second = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 1, 30));
        Assert.True(first.Succeeded, first.Error);
        Assert.True(second.Succeeded, second.Error);

        await using (var db = Database.CreateDbContext())
        {
            var temporaryAgentIds = await db.Agents
                .Where(agent => agent.TemporaryBoostId != null)
                .Select(agent => agent.Id)
                .ToListAsync();
            var tasks = await db.TaskItems
                .Where(task => task.ProjectId == graph.Project.Id)
                .OrderBy(task => task.CreatedAt)
                .ToListAsync();
            for (var index = 0; index < temporaryAgentIds.Count; index++)
            {
                db.Runs.Add(new Run
                {
                    TaskId = tasks[index].Id,
                    AgentInstanceId = temporaryAgentIds[index],
                    Status = RunStatus.Succeeded,
                    StartedAt = now,
                    EndedAt = now
                });
            }

            await db.SaveChangesAsync();
        }

        // Both boundaries pass before a single reaper evaluation: the same failure mode as StopAll.
        clock.Advance(TimeSpan.FromMinutes(31));

        var reaped = await NewService(clock).EvaluateAllAsync(TemporaryBoostActors.Reaper);
        Assert.Equal(2, reaped.Count);
        Assert.All(reaped, boost => Assert.Equal(TemporaryBoostStatus.Expired, boost.Status));

        await using var verifyDb = Database.CreateDbContext();
        var retained = await verifyDb.Agents
            .AsNoTracking()
            .Where(agent => agent.TemporaryBoostId != null)
            .Select(agent => agent.DeskIndex)
            .ToListAsync();
        Assert.Equal(2, retained.Count);
        Assert.All(retained, desk => Assert.True(desk >= 100_000));
        Assert.Equal(2, retained.Distinct().Count());
    }

    [Fact]
    public async Task HireDuringAnActiveBoost_PersistsTheDeskTheDialogPreviews()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var graph = await SeedGraphAsync(now);
        var service = NewService(clock);

        var started = await service.StartAsync(
            graph.Project.Id,
            TemporaryBoostStartRequest.Duration(graph.Role.Id, 2, 30));
        Assert.True(started.Succeeded, started.Error);

        // This is the exact rule the hire dialog uses for its desk preview: permanent agents plus
        // active externalists occupy their desks until the boost ends.
        var settings = await ReadSettingsAsync(graph.Project.Id);
        var occupied = settings.Agents
            .Concat(settings.TemporaryAgents!)
            .Select(agent => agent.DeskIndex)
            .ToHashSet();
        var previewedDesk = 0;
        while (occupied.Contains(previewedDesk))
        {
            previewedDesk++;
        }

        var hire = await NewSettingsService().HireAgentAsync(
            graph.Project.Id,
            new HireAgentInput
            {
                RoleId = graph.Role.Id,
                DisplayName = "Desk Match",
                Avatar = AgentAvatars.Default.Id
            });
        Assert.True(hire.Succeeded, hire.Error);

        var hired = hire.Settings!.Agents.Single(agent => agent.DisplayName == "Desk Match");
        Assert.Equal(previewedDesk, hired.DeskIndex);
        Assert.NotEqual(0, hired.DeskIndex);
    }

    private TemporaryBoostService NewService(TimeProvider clock) =>
        new(
            Database.CreateFactory(),
            new SupervisorSignal(clock),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            clock);

    private ProjectSettingsService NewSettingsService() =>
        new(
            Database.CreateFactory(),
            new SupervisorSignal(TimeProvider.System),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            Options.Create(new SupervisorOptions()),
            TimeProvider.System);

    private async Task<ProjectSettingsView> ReadSettingsAsync(Guid projectId) =>
        (await NewSettingsService().GetAsync(projectId))!;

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

    private async Task<BoostGraph> SeedProjectSharingWorkerAsync(
        DateTimeOffset now,
        Guid workerId,
        int readyTasks)
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = "shared-worker-boost-" + suffix,
            RepoPath = "/tmp/shared-worker-" + suffix,
            DefaultBranch = "dev",
            VerifyCommand = "true",
            CreatedAt = now,
            DefaultWorkerId = workerId
        };
        var role = new Role
        {
            Name = "shared-worker-role-" + suffix,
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
            DisplayName = "Permanent shared " + suffix[..6],
            Initials = "PS",
            Color = "#b8f36b",
            Avatar = AgentAvatars.Default.Id,
            DeskIndex = 0,
            State = AgentState.Idle,
            StateChangedAt = now,
            WorkerId = workerId
        });

        var tasks = new List<TaskItem>();
        for (var index = 0; index < readyTasks; index++)
        {
            var task = new TaskItem
            {
                ProjectId = project.Id,
                RoleId = role.Id,
                Title = $"Shared worker task {index + 1}",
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
