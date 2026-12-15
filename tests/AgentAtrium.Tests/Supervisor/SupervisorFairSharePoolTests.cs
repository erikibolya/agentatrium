using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// Cross-project fairness for the bounded supervisor pool. The pool must never let one project
/// occupy every builder slot while another project with claimable work waits, a lone project may
/// use all spare slots, and a capacity change or a pause/stop reallocates the freed share without
/// interrupting runs already in flight. The reviewer lane is independent of the builder slots.
/// </summary>
[Collection(DatabaseCollectionD.Name)]
public sealed class SupervisorFairSharePoolTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string WorkerId = "fair-share-worker";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TwoProjectsWithReadyWork_CapacityTwo_ClaimOneEach()
    {
        // Two agents on the older project: the pre-fix pool started both pipelines against the
        // oldest project, so it could claim two alpha tasks and leave beta with none. One agent
        // per project would let the old pool pass this test by accident.
        var alpha = await SeedProjectAsync(
            "alpha",
            readyCount: 3,
            createdAt: Now.AddMinutes(-2),
            agentCount: 2);
        var beta = await SeedProjectAsync("beta", readyCount: 3, createdAt: Now.AddMinutes(-1));

        var (worker, state, executor, _) = CreatePool(capacity: 2);
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);

        // The regression: the first project used to take both pipelines and the second project
        // never received a claim, so it looked like it had no active runs.
        Assert.Equal(2, executor.MaxConcurrent);
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.Equal(2, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());

        var snapshot = state.Snapshot();
        Assert.Equal(2, snapshot.Loads.Count);
        Assert.All(snapshot.Loads, load => Assert.Equal(1, load.Slots));
        Assert.All(snapshot.Loads, load => Assert.Equal(1, load.Active));
        Assert.Empty(snapshot.WaitingProjects);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task TwoProjectsWithReadyWork_CapacityThree_BothProgress()
    {
        var alpha = await SeedProjectAsync("alpha", readyCount: 3, createdAt: Now.AddMinutes(-2), agentCount: 2);
        var beta = await SeedProjectAsync("beta", readyCount: 3, createdAt: Now.AddMinutes(-1));

        var (worker, state, executor, _) = CreatePool(capacity: 3);
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);
        Assert.Equal(3, executor.MaxConcurrent);

        // The spare third slot goes to the older project, but the newer one still progresses.
        Assert.Equal(2, executor.Claims.Count(claim => claim.ProjectId == alpha.Project.Id));
        Assert.Equal(1, executor.Claims.Count(claim => claim.ProjectId == beta.Project.Id));

        var snapshot = state.Snapshot();
        Assert.Equal(
            2,
            snapshot.Loads.Single(load => load.ProjectId == alpha.Project.Id).Slots);
        Assert.Equal(
            1,
            snapshot.Loads.Single(load => load.ProjectId == beta.Project.Id).Slots);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task ASingleProject_UsesEverySpareSlot()
    {
        var alpha = await SeedProjectAsync("alpha", readyCount: 3, createdAt: Now.AddMinutes(-2), agentCount: 3);

        var (worker, state, executor, _) = CreatePool(capacity: 3);
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);

        Assert.Equal(3, executor.MaxConcurrent);
        Assert.All(executor.Claims, claim => Assert.Equal(alpha.Project.Id, claim.ProjectId));
        Assert.Equal(3, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());

        var snapshot = state.Snapshot();
        var load = Assert.Single(snapshot.Loads);
        Assert.Equal(3, load.Slots);
        Assert.Equal(3, load.Active);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PauseOrStop_ReleasesTheShareToTheOtherProject(bool stop)
    {
        var alpha = await SeedProjectAsync("alpha", readyCount: 3, createdAt: Now.AddMinutes(-2), agentCount: 2);
        var beta = await SeedProjectAsync("beta", readyCount: 1, createdAt: Now.AddMinutes(-1));

        var (worker, state, executor, _) = CreatePool(capacity: 2);
        var pool = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);

        var loops = new ProjectLoopStore(Database.CreateFactory(), new ManualTimeProvider(Now));
        var change = stop
            ? await loops.StopAsync(beta.Project.Id, ProjectLoopActors.Human, "fair-share test stop.", Now)
            : await loops.PauseAsync(beta.Project.Id, ProjectLoopActors.Human, Now);
        Assert.True(change.Succeeded, change.Outcome.ToString());

        // Releasing one pipeline frees a builder slot. The paused/stopped project must not receive
        // it; the ready project takes the released share and runs a second task.
        Assert.True(executor.ReleaseProject(alpha.Project.Id));
        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);

        Assert.Equal(2, executor.Claims.Count(claim => claim.ProjectId == alpha.Project.Id));
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.Equal(2, executor.MaxConcurrent);

        // While beta's pipeline is still draining it keeps one slot reserved: the status reports
        // it as ineligible rather than silently hiding the slot, and alpha may only use the
        // remaining one.
        var draining = state.Snapshot();
        var betaLoad = draining.Loads.Single(load => load.ProjectId == beta.Project.Id);
        Assert.False(betaLoad.Eligible);
        Assert.Equal(0, betaLoad.Slots);
        Assert.Equal(1, betaLoad.Active);
        Assert.False(betaLoad.Waiting);
        var alphaLoad = draining.Loads.Single(load => load.ProjectId == alpha.Project.Id);
        Assert.True(alphaLoad.Eligible);
        Assert.Equal(1, alphaLoad.Slots);

        // When beta's run finally returns, the slot is released to alpha, which now holds the whole
        // pool width; beta receives no new claim.
        Assert.True(executor.ReleaseProject(beta.Project.Id));
        await executor.WaitForStartedAsync(4).WaitAsync(WaitTimeout);

        var released = state.Snapshot();
        Assert.Single(released.Loads);
        Assert.Equal(alpha.Project.Id, released.Loads[0].ProjectId);
        Assert.Equal(2, released.Loads[0].Slots);
        Assert.Equal(2, released.Loads[0].Active);
        Assert.Equal(3, executor.Claims.Count(claim => claim.ProjectId == alpha.Project.Id));

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task PausedProjectHoldingARun_DoesNotTakeTheNewerProjectsShare()
    {
        // Three projects at capacity 3 start one pipeline each. Gamma is paused while its run is
        // still in flight; that run keeps one slot reserved. After alpha and beta each finish a
        // run, the old policy would let alpha (older) take every remaining free slot because it
        // split the full capacity across the eligible projects only. The ready beta must receive
        // its own share instead. Two agents on alpha make the starvation observable.
        var alpha = await SeedProjectAsync("alpha", readyCount: 3, createdAt: Now.AddMinutes(-3), agentCount: 2);
        var beta = await SeedProjectAsync("beta", readyCount: 3, createdAt: Now.AddMinutes(-2));
        var gamma = await SeedProjectAsync("gamma", readyCount: 3, createdAt: Now.AddMinutes(-1));

        var (worker, _, executor, _) = CreatePool(capacity: 3);
        var pool = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == gamma.Project.Id);

        var loops = new ProjectLoopStore(Database.CreateFactory(), new ManualTimeProvider(Now));
        var change = await loops.PauseAsync(gamma.Project.Id, ProjectLoopActors.Human, Now);
        Assert.True(change.Succeeded, change.Outcome.ToString());

        // Alpha's run returns and its freed slot is reallocated. Both policies give it to alpha
        // (it is below its share); the difference appears after beta's run also returns.
        Assert.True(executor.ReleaseProject(alpha.Project.Id));
        await executor.WaitForStartedAsync(4).WaitAsync(WaitTimeout);

        // Beta's run returns. The paused gamma still holds one slot, so the eligible budget is
        // two: alpha already holds one, and the remaining slot belongs to beta, not to alpha.
        Assert.True(executor.ReleaseProject(beta.Project.Id));
        await executor.WaitForStartedAsync(5).WaitAsync(WaitTimeout);

        Assert.Equal(2, executor.Claims.Count(claim => claim.ProjectId == alpha.Project.Id));
        Assert.Equal(2, executor.Claims.Count(claim => claim.ProjectId == beta.Project.Id));
        Assert.Single(executor.Claims, claim => claim.ProjectId == gamma.Project.Id);
        Assert.Equal(3, executor.MaxConcurrent);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task PreExistingMonopoly_WhenOneRunEnds_TheWaitingProjectGetsTheSlot()
    {
        // The exact regression: alpha filled both slots while it was the only Running project
        // (two agents on alpha, so the pre-fix pool could claim both). Beta then becomes Running
        // with ready work. Alpha's second run is not killed, but when the first one ends the freed
        // slot must go to beta rather than back to the oldest project.
        var alpha = await SeedProjectAsync("alpha", readyCount: 3, createdAt: Now.AddMinutes(-2), agentCount: 2);
        var beta = await SeedProjectAsync("beta", readyCount: 2, createdAt: Now.AddMinutes(-1));

        var loops = new ProjectLoopStore(Database.CreateFactory(), new ManualTimeProvider(Now));
        var paused = await loops.PauseAsync(beta.Project.Id, ProjectLoopActors.Human, Now);
        Assert.True(paused.Succeeded, paused.Outcome.ToString());

        var (worker, state, executor, _) = CreatePool(capacity: 2);
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        Assert.Equal(2, executor.Claims.Count(claim => claim.ProjectId == alpha.Project.Id));
        Assert.DoesNotContain(executor.Claims, claim => claim.ProjectId == beta.Project.Id);

        // Beta starts while alpha still holds every slot. No run is cancelled: the decision is
        // deferred until a slot frees, then the waiting project receives it.
        var resumed = await loops.ResumeAsync(beta.Project.Id, ProjectLoopActors.Human, Now);
        Assert.True(resumed.Succeeded, resumed.Outcome.ToString());

        Assert.True(executor.ReleaseProject(alpha.Project.Id));
        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);

        Assert.Equal(2, executor.Claims.Count(claim => claim.ProjectId == alpha.Project.Id));
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.Equal(2, executor.MaxConcurrent);

        var snapshot = state.Snapshot();
        var alphaLoad = snapshot.Loads.Single(load => load.ProjectId == alpha.Project.Id);
        var betaLoad = snapshot.Loads.Single(load => load.ProjectId == beta.Project.Id);
        Assert.False(alphaLoad.OverShare);
        Assert.Equal(1, alphaLoad.Active);
        Assert.Equal(1, betaLoad.Active);
        Assert.False(betaLoad.Waiting);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task CapacityIncrease_StartsTheWaitingProject_WithoutInterruptingTheActiveRun()
    {
        var alpha = await SeedProjectAsync("alpha", readyCount: 2, createdAt: Now.AddMinutes(-2));
        var beta = await SeedProjectAsync("beta", readyCount: 2, createdAt: Now.AddMinutes(-1));

        var time = new ManualTimeProvider(Now);
        var capacity = new FixedSupervisorCapacity(1);
        var (worker, state, executor, _) = CreatePool(
            capacity: 1,
            time: time,
            capacitySource: capacity);
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);
        Assert.Single(executor.Claims);
        Assert.Equal(alpha.Project.Id, executor.Claims[0].ProjectId);
        Assert.DoesNotContain(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.False(pool.IsCompleted);

        // A durable capacity change (a hire raises the roster) is visible on the next scheduling
        // decision while the alpha run is still in flight. The run is not cancelled or restarted.
        capacity.Capacity = 2;
        await time.WaitForTimersAsync(1).WaitAsync(WaitTimeout);
        time.Advance(SupervisorWorker.CapacityRefreshInterval);

        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);

        Assert.Equal(2, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.Equal(2, executor.MaxConcurrent);
        Assert.False(pool.IsCompleted);
        Assert.Equal(2, state.Snapshot().Capacity);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task CapacityIncrease_WithThreeProjects_GivesTheNewSlotToTheWaitingProject()
    {
        // Capacity 2 with three ready projects: alpha and beta hold the slots and gamma waits. The
        // new third slot must go to gamma, the project that received no slot, not to the oldest
        // project that already holds one. Neither active run is cancelled or restarted.
        var alpha = await SeedProjectAsync("alpha", readyCount: 2, createdAt: Now.AddMinutes(-3), agentCount: 2);
        var beta = await SeedProjectAsync("beta", readyCount: 2, createdAt: Now.AddMinutes(-2));
        var gamma = await SeedProjectAsync("gamma", readyCount: 2, createdAt: Now.AddMinutes(-1));

        var time = new ManualTimeProvider(Now);
        var capacity = new FixedSupervisorCapacity(2);
        var (worker, state, executor, _) = CreatePool(
            capacity: 2,
            time: time,
            capacitySource: capacity);
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.DoesNotContain(executor.Claims, claim => claim.ProjectId == gamma.Project.Id);
        Assert.Contains(gamma.Project.Id, state.Snapshot().WaitingProjects);
        Assert.False(pool.IsCompleted);

        // The durable capacity change is visible on the next scheduling decision while alpha and
        // beta are still in flight.
        capacity.Capacity = 3;
        await time.WaitForTimersAsync(1).WaitAsync(WaitTimeout);
        time.Advance(SupervisorWorker.CapacityRefreshInterval);

        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);

        Assert.Equal(3, executor.MaxConcurrent);
        Assert.Equal(3, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == gamma.Project.Id);
        Assert.Equal(3, state.Snapshot().Capacity);
        Assert.False(pool.IsCompleted);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task DurableRosterHire_StartsTheWaitingProject_WhileTheActiveRunKeepsGoing()
    {
        // alpha holds the only agent, so the real RosterSupervisorCapacity is 1 and beta waits
        // behind alpha even though its ready work is claimable once it has an agent. Inserting a
        // real AgentInstance (the row the hire flow persists) raises the roster to 2 on the next
        // scheduling decision, so beta starts while alpha's run is still in flight. This exercises
        // the durable roster path rather than mutating the in-memory capacity double.
        var alpha = await SeedProjectAsync("alpha", readyCount: 2, createdAt: Now.AddMinutes(-2));
        var beta = await SeedProjectAsync(
            "beta",
            readyCount: 2,
            createdAt: Now.AddMinutes(-1),
            agentCount: 0);

        var time = new ManualTimeProvider(Now);
        var (worker, state, executor, _) = CreatePool(
            capacity: 1,
            time: time,
            capacitySource: new RosterSupervisorCapacity(Database.CreateFactory()));
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);
        Assert.Single(executor.Claims);
        Assert.Equal(alpha.Project.Id, executor.Claims[0].ProjectId);
        Assert.DoesNotContain(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.False(pool.IsCompleted);
        Assert.Equal(1, state.Snapshot().Capacity);

        // Persist the hire while alpha's run is still going.
        await using (var db = Database.CreateDbContext())
        {
            db.Agents.Add(new AgentInstance
            {
                ProjectId = beta.Project.Id,
                RoleId = beta.Role.Id,
                DisplayName = "beta builder",
                Initials = "B",
                Color = "#ffffff",
                DeskIndex = 0
            });
            await db.SaveChangesAsync();
        }

        await time.WaitForTimersAsync(1).WaitAsync(WaitTimeout);
        time.Advance(SupervisorWorker.CapacityRefreshInterval);

        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);

        Assert.Equal(2, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.Equal(2, executor.MaxConcurrent);
        Assert.Equal(2, state.Snapshot().Capacity);
        Assert.False(pool.IsCompleted);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task StoppedProject_ContributesNoSlots_AndEachEligibleShareStaysInsideItsOwnAgents()
    {
        // The reported profile: Atrium has 2 agents, voice-pilot 1 and the stopped test project 5.
        // The old global pool counted 8 and could show the stopped project's agents as spare
        // capacity for the other projects. Only the 3 agents of the running projects are usable.
        var alpha = await SeedProjectAsync(
            "alpha",
            readyCount: 3,
            createdAt: Now.AddMinutes(-3),
            agentCount: 2);
        var beta = await SeedProjectAsync(
            "beta",
            readyCount: 3,
            createdAt: Now.AddMinutes(-2),
            agentCount: 1);
        var stopped = await SeedProjectAsync(
            "stopped",
            readyCount: 3,
            createdAt: Now.AddMinutes(-1),
            agentCount: 5,
            loopStatus: LoopStatus.Stopped);

        var time = new ManualTimeProvider(Now);
        var (worker, state, executor, _) = CreatePool(
            capacity: 1,
            time: time,
            capacitySource: new RosterSupervisorCapacity(Database.CreateFactory(), time));
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);

        Assert.Equal(3, executor.MaxConcurrent);
        Assert.True(
            executor.Claims.Count(claim => claim.ProjectId == alpha.Project.Id) == 2,
            $"alpha={alpha.Project.Id}; beta={beta.Project.Id}; stopped={stopped.Project.Id}; claims={string.Join(";", executor.Claims.Select(claim => claim.ProjectId))}");
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.DoesNotContain(executor.Claims, claim => claim.ProjectId == stopped.Project.Id);

        var snapshot = state.Snapshot();
        Assert.Equal(3, snapshot.Capacity);
        Assert.DoesNotContain(snapshot.Loads, load => load.ProjectId == stopped.Project.Id);
        Assert.Equal(2, snapshot.Loads.Single(load => load.ProjectId == alpha.Project.Id).Slots);
        Assert.Equal(1, snapshot.Loads.Single(load => load.ProjectId == beta.Project.Id).Slots);
        Assert.Equal(3, snapshot.Loads.Where(load => load.Eligible).Sum(load => load.Slots));

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task ResumingAProject_AddsItsOwnAgentsOnTheNextRefresh()
    {
        var alpha = await SeedProjectAsync(
            "alpha",
            readyCount: 4,
            createdAt: Now.AddMinutes(-2),
            agentCount: 1);
        var paused = await SeedProjectAsync(
            "paused",
            readyCount: 4,
            createdAt: Now.AddMinutes(-1),
            agentCount: 3,
            loopStatus: LoopStatus.Paused);

        var time = new ManualTimeProvider(Now);
        var (worker, state, executor, _) = CreatePool(
            capacity: 1,
            time: time,
            capacitySource: new RosterSupervisorCapacity(Database.CreateFactory(), time));
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);
        Assert.Equal(alpha.Project.Id, executor.Claims[0].ProjectId);
        Assert.Equal(1, state.Snapshot().Capacity);
        Assert.DoesNotContain(state.Snapshot().Loads, load => load.ProjectId == paused.Project.Id);

        var loops = new ProjectLoopStore(Database.CreateFactory(), time);
        var resumed = await loops.ResumeAsync(paused.Project.Id, ProjectLoopActors.Human, Now);
        Assert.True(resumed.Succeeded, resumed.Outcome.ToString());

        await time.WaitForTimersAsync(1).WaitAsync(WaitTimeout);
        time.Advance(SupervisorWorker.CapacityRefreshInterval);

        await executor.WaitForStartedAsync(4).WaitAsync(WaitTimeout);

        var snapshot = state.Snapshot();
        Assert.Equal(4, snapshot.Capacity);
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Equal(3, executor.Claims.Count(claim => claim.ProjectId == paused.Project.Id));
        Assert.Equal(1, snapshot.Loads.Single(load => load.ProjectId == alpha.Project.Id).Slots);
        Assert.Equal(3, snapshot.Loads.Single(load => load.ProjectId == paused.Project.Id).Slots);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task HardwareAwarePool_PausedProjectDoesNotConsumeTheRunningProjectsWorkerCapacity()
    {
        // The S13 regression: alpha and beta both have four agents, the cluster has four session
        // slots, and only alpha is running. The whole non-archived roster used to be trimmed, so
        // alpha received two slots and beta's paused share was never claimable.
        var alpha = await SeedProjectAsync(
            "alpha",
            readyCount: 6,
            createdAt: Now.AddMinutes(-2),
            agentCount: 4);
        var beta = await SeedProjectAsync(
            "beta",
            readyCount: 6,
            createdAt: Now.AddMinutes(-1),
            agentCount: 4,
            loopStatus: LoopStatus.Paused);

        var workerNode = await AddOnlineWorkerAsync(capacity: 4);
        await AssignDefaultWorkerAsync(alpha.Project.Id, workerNode.Id);

        var time = new ManualTimeProvider(Now);
        var (worker, state, executor, _) = CreatePool(
            capacity: 4,
            time: time,
            capacitySource: new HardwareAwareSupervisorCapacity(Database.CreateFactory()));
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(4).WaitAsync(WaitTimeout);

        Assert.Equal(4, executor.MaxConcurrent);
        Assert.Equal(4, executor.Claims.Count(claim => claim.ProjectId == alpha.Project.Id));
        Assert.DoesNotContain(executor.Claims, claim => claim.ProjectId == beta.Project.Id);

        var snapshot = state.Snapshot();
        Assert.Equal(4, snapshot.Capacity);
        Assert.Equal(4, snapshot.Loads.Single(load => load.ProjectId == alpha.Project.Id).Slots);
        Assert.DoesNotContain(snapshot.Loads, load => load.ProjectId == beta.Project.Id);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task HardwareAwarePool_NoRunningProjectClaimsNothing()
    {
        var alpha = await SeedProjectAsync(
            "alpha",
            readyCount: 2,
            createdAt: Now.AddMinutes(-2),
            agentCount: 4,
            loopStatus: LoopStatus.Paused);
        var beta = await SeedProjectAsync(
            "beta",
            readyCount: 2,
            createdAt: Now.AddMinutes(-1),
            agentCount: 4,
            loopStatus: LoopStatus.Paused);

        await AddOnlineWorkerAsync(capacity: 4);

        var time = new ManualTimeProvider(Now);
        var (worker, state, executor, _) = CreatePool(
            capacity: 4,
            time: time,
            capacitySource: new HardwareAwareSupervisorCapacity(Database.CreateFactory()));

        await worker.RunPoolOnceAsync().WaitAsync(WaitTimeout);

        Assert.Empty(executor.Claims);
        Assert.Equal(0, executor.StartedCount);
        Assert.Equal(0, state.Snapshot().ActiveCount);
        Assert.Empty(state.Snapshot().Loads);
    }

    [Fact]
    public async Task PauseThenResume_WhileALongRunIsInFlight_RefillsFreeCapacityWithoutWaitingForTheRun()
    {
        // The regression: a Pause while one builder pipeline is long-running makes a sibling
        // pipeline return Idle and the old pass excluded the whole project. Resuming the loop left
        // that exclusion stale, so the pool reported only the draining long run and never claimed
        // the Ready task in the free second worker slot until the long run finished.
        var project = await SeedProjectAsync(
            "alpha",
            readyCount: 2,
            createdAt: Now.AddMinutes(-2),
            agentCount: 2);
        var workerNode = await AddOnlineWorkerAsync(capacity: 2);
        await AssignDefaultWorkerAsync(project.Project.Id, workerNode.Id);

        var time = new ManualTimeProvider(Now);
        var loops = new ProjectLoopStore(Database.CreateFactory(), time);
        var queue = new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(
            Database.CreateFactory(),
            time);
        var supervisorOptions = Options.Create(new SupervisorOptions { WorkerId = WorkerId });
        var source = new PauseOnFirstClaimWorkSource(
            new QueueWorkSource(queue, supervisorOptions),
            async () =>
            {
                var change = await loops.PauseAsync(project.Project.Id, ProjectLoopActors.Human, Now);
                Assert.True(change.Succeeded, change.Outcome.ToString());
            });

        var (worker, state, executor, _) = CreatePool(
            capacity: 2,
            time: time,
            capacitySource: new HardwareAwareSupervisorCapacity(Database.CreateFactory()),
            workSource: source,
            workerQueue: queue);

        var pool = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);

        // The sibling pipeline observed the Paused loop and returned Idle while the long run stayed
        // blocked in the executor. The second timer proves the pass re-entered the wait after
        // recording that Idle outcome.
        await time.WaitForTimersAsync(2).WaitAsync(WaitTimeout);
        Assert.Equal(1, executor.StartedCount);
        Assert.Single(executor.Claims);

        var resumed = await loops.ResumeAsync(project.Project.Id, ProjectLoopActors.Human, Now);
        Assert.True(resumed.Succeeded, resumed.Outcome.ToString());

        // The refresh sees the loop Running again and must clear the stale exclusion, re-publish
        // the project's usable share, and claim the Ready task before the long run is released.
        time.Advance(SupervisorWorker.CapacityRefreshInterval);
        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);

        Assert.Equal(2, executor.StartedCount);
        Assert.Equal(2, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());
        Assert.Equal(2, executor.MaxConcurrent);
        Assert.All(executor.Claims, claim => Assert.Equal(project.Project.Id, claim.ProjectId));
        Assert.False(pool.IsCompleted);

        var snapshot = state.Snapshot();
        Assert.Equal(2, snapshot.Capacity);
        var load = Assert.Single(snapshot.Loads);
        Assert.True(load.Eligible);
        Assert.Equal(2, load.Slots);
        Assert.Equal(2, load.Active);
        Assert.DoesNotContain(snapshot.Loads, row => !row.Eligible);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task HardwareAwarePool_ResumingAProject_RecomputesTheSplitForTheNextFreedSlot()
    {
        var alpha = await SeedProjectAsync(
            "alpha",
            readyCount: 6,
            createdAt: Now.AddMinutes(-2),
            agentCount: 4);
        var beta = await SeedProjectAsync(
            "beta",
            readyCount: 6,
            createdAt: Now.AddMinutes(-1),
            agentCount: 4,
            loopStatus: LoopStatus.Paused);

        var workerNode = await AddOnlineWorkerAsync(capacity: 4);
        await AssignDefaultWorkerAsync(alpha.Project.Id, workerNode.Id);

        var time = new ManualTimeProvider(Now);
        var (worker, state, executor, _) = CreatePool(
            capacity: 4,
            time: time,
            capacitySource: new HardwareAwareSupervisorCapacity(Database.CreateFactory()));
        var pool = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(4).WaitAsync(WaitTimeout);
        Assert.All(executor.Claims, claim => Assert.Equal(alpha.Project.Id, claim.ProjectId));

        var loops = new ProjectLoopStore(Database.CreateFactory(), time);
        var resumed = await loops.ResumeAsync(beta.Project.Id, ProjectLoopActors.Human, Now);
        Assert.True(resumed.Succeeded, resumed.Outcome.ToString());

        // Alpha is over its new two-slot share, so the next freed slot goes to the resumed project.
        Assert.True(executor.ReleaseProject(alpha.Project.Id));
        await executor.WaitForStartedAsync(5).WaitAsync(WaitTimeout);

        var resumedClaim = executor.Claims[4];
        Assert.Equal(beta.Project.Id, resumedClaim.ProjectId);
        Assert.Equal(4, executor.MaxConcurrent);

        var snapshot = state.Snapshot();
        var alphaLoad = snapshot.Loads.Single(load => load.ProjectId == alpha.Project.Id);
        var betaLoad = snapshot.Loads.Single(load => load.ProjectId == beta.Project.Id);
        Assert.Equal(2, alphaLoad.Slots);
        Assert.Equal(2, betaLoad.Slots);
        Assert.True(alphaLoad.OverShare);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task TemporaryBoost_AddsSlotsOnlyToItsOwnProject_AndEndingTheBoostRemovesThem()
    {
        var alpha = await SeedProjectAsync(
            "alpha",
            readyCount: 3,
            createdAt: Now.AddMinutes(-2),
            agentCount: 1);
        var beta = await SeedProjectAsync(
            "beta",
            readyCount: 3,
            createdAt: Now.AddMinutes(-1),
            agentCount: 1);

        var time = new ManualTimeProvider(Now);
        var (worker, state, executor, _) = CreatePool(
            capacity: 2,
            time: time,
            capacitySource: new RosterSupervisorCapacity(Database.CreateFactory(), time));
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.Equal(2, state.Snapshot().Capacity);

        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var boost = new TemporaryBoostService(
            Database.CreateFactory(),
            new SupervisorSignal(time),
            events,
            time);
        var started = await boost.StartAsync(beta.Project.Id, beta.Role.Id, count: 1, durationMinutes: 30);
        Assert.True(started.Succeeded, started.Error);

        await time.WaitForTimersAsync(1).WaitAsync(WaitTimeout);
        time.Advance(SupervisorWorker.CapacityRefreshInterval);
        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);

        var boosted = state.Snapshot();
        Assert.Equal(3, boosted.Capacity);
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Equal(2, executor.Claims.Count(claim => claim.ProjectId == beta.Project.Id));
        Assert.Equal(1, boosted.Loads.Single(load => load.ProjectId == alpha.Project.Id).Slots);
        Assert.Equal(2, boosted.Loads.Single(load => load.ProjectId == beta.Project.Id).Slots);

        // Ending the boost is the same roster change as an expiry: the extra slot belongs to beta
        // and disappears on the next refresh without cancelling beta's in-flight runs.
        var ended = await boost.StopAsync(beta.Project.Id);
        Assert.True(ended.Succeeded, ended.Error);
        Assert.NotEmpty(ended.Boosts);

        await time.WaitForTimersAsync(2).WaitAsync(WaitTimeout);
        time.Advance(SupervisorWorker.CapacityRefreshInterval);
        await time.WaitForTimersAsync(3).WaitAsync(WaitTimeout);

        var afterBoost = state.Snapshot();
        Assert.Equal(2, afterBoost.Capacity);
        Assert.Equal(1, afterBoost.Loads.Single(load => load.ProjectId == alpha.Project.Id).Slots);
        Assert.Equal(1, afterBoost.Loads.Single(load => load.ProjectId == beta.Project.Id).Slots);
        Assert.True(afterBoost.Loads.Single(load => load.ProjectId == beta.Project.Id).OverShare);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task ReviewLane_StillRunsWhileBuildersFromBothProjectsOccupyThePool()
    {
        var alpha = await SeedProjectAsync("alpha", readyCount: 1, createdAt: Now.AddMinutes(-3));
        var beta = await SeedProjectAsync("beta", readyCount: 1, createdAt: Now.AddMinutes(-2));
        var gamma = await SeedProjectAsync("gamma", readyCount: 0, createdAt: Now.AddMinutes(-1));
        await AddReviewTaskAsync(gamma);

        var review = new BlockingReviewGate();
        var (worker, _, executor, _) = CreatePool(capacity: 2, reviewGate: review);
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        await review.Started.WaitAsync(WaitTimeout);

        // Both builder slots stay occupied by the two projects while the reserved reviewer lane
        // advances the third project's review: a review is never blocked behind builders from
        // another project.
        Assert.Equal(2, executor.MaxConcurrent);
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.Equal(1, review.Calls);

        executor.ReleaseAll();
        review.Complete();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task MoreProjectsThanSlots_TheWaitingProjectGetsTheNextFreedSlot()
    {
        // Capacity 2 with three ready projects: alpha and beta receive the first slots and gamma
        // waits. When alpha's run ends, the scheduling decision rotates, so gamma (the newest
        // project) receives the freed slot instead of alpha taking it straight back.
        var alpha = await SeedProjectAsync("alpha", readyCount: 2, createdAt: Now.AddMinutes(-3), agentCount: 2);
        var beta = await SeedProjectAsync("beta", readyCount: 2, createdAt: Now.AddMinutes(-2));
        var gamma = await SeedProjectAsync("gamma", readyCount: 2, createdAt: Now.AddMinutes(-1));

        var (worker, state, executor, _) = CreatePool(capacity: 2);
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        Assert.DoesNotContain(executor.Claims, claim => claim.ProjectId == gamma.Project.Id);

        var beforeRelease = state.Snapshot();
        var waiting = beforeRelease.Loads.Single(load => load.ProjectId == gamma.Project.Id);
        Assert.True(waiting.Waiting);
        Assert.Equal(0, waiting.Slots);

        Assert.True(executor.ReleaseProject(alpha.Project.Id));
        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);

        Assert.Single(executor.Claims, claim => claim.ProjectId == gamma.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Equal(2, executor.MaxConcurrent);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task MiddleProjectFinishesFirst_TheNewestWaitingProjectGetsTheSlot()
    {
        // Capacity 2 with three ready projects: alpha and beta start and gamma waits. Beta is the
        // middle project, so when its run ends the rotation must serve gamma (the project that
        // waited), not hand the freed slot straight back to beta because it is older than gamma.
        var alpha = await SeedProjectAsync("alpha", readyCount: 2, createdAt: Now.AddMinutes(-3), agentCount: 2);
        var beta = await SeedProjectAsync("beta", readyCount: 2, createdAt: Now.AddMinutes(-2), agentCount: 2);
        var gamma = await SeedProjectAsync("gamma", readyCount: 2, createdAt: Now.AddMinutes(-1));

        var (worker, state, executor, _) = CreatePool(capacity: 2);
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        Assert.Single(executor.Claims, claim => claim.ProjectId == alpha.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.DoesNotContain(executor.Claims, claim => claim.ProjectId == gamma.Project.Id);

        Assert.True(executor.ReleaseProject(beta.Project.Id));
        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);

        Assert.Single(executor.Claims, claim => claim.ProjectId == gamma.Project.Id);
        Assert.Single(executor.Claims, claim => claim.ProjectId == beta.Project.Id);
        Assert.Equal(2, executor.MaxConcurrent);

        // The fake executor reports the start from inside the newly started pipeline, before the
        // worker publishes the post-fill share plan. Wait for that publication so the snapshot
        // assertions do not race the worker under a loaded full-suite run.
        var snapshot = state.Snapshot();
        var betaLoad = snapshot.Loads.Single(load => load.ProjectId == beta.Project.Id);
        var gammaLoad = snapshot.Loads.Single(load => load.ProjectId == gamma.Project.Id);
        var deadline = Environment.TickCount64 + (long)WaitTimeout.TotalMilliseconds;
        while ((gammaLoad.Active != 1 || betaLoad.Active != 0) &&
               Environment.TickCount64 < deadline)
        {
            await Task.Delay(10);
            snapshot = state.Snapshot();
            betaLoad = snapshot.Loads.Single(load => load.ProjectId == beta.Project.Id);
            gammaLoad = snapshot.Loads.Single(load => load.ProjectId == gamma.Project.Id);
        }

        Assert.Equal(0, betaLoad.Slots);
        Assert.True(betaLoad.Waiting);
        Assert.Equal(1, gammaLoad.Slots);
        Assert.Equal(1, gammaLoad.Active);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task FourProjects_CapacityTwo_EveryProjectGetsItsTurnAcrossCompletions()
    {
        // The sustained fairness regression: four ready projects, two slots, and one completion per
        // scheduling decision. A cursor that stays at the head of a two-project window re-serves the
        // same two projects while the others stay at zero (the old policy produced 6/1/6/0 over 120
        // completions). Every ready project must receive its own turn, and no project may renew its
        // slot more than one extra time.
        var alpha = await SeedProjectAsync("alpha", readyCount: 6, createdAt: Now.AddMinutes(-4));
        var beta = await SeedProjectAsync("beta", readyCount: 6, createdAt: Now.AddMinutes(-3));
        var gamma = await SeedProjectAsync("gamma", readyCount: 6, createdAt: Now.AddMinutes(-2));
        var delta = await SeedProjectAsync("delta", readyCount: 6, createdAt: Now.AddMinutes(-1));
        var projects = new[] { alpha, beta, gamma, delta };

        var (worker, state, executor, _) = CreatePool(capacity: 2);
        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        Assert.Equal(2, executor.MaxConcurrent);

        // Two projects hold the slots and the other two are visibly waiting. The plan is published
        // with in-flight counts after the fill, so the zero-slot projects stay marked waiting in
        // both publications.
        var waiting = state.Snapshot().WaitingProjects;
        Assert.Contains(gamma.Project.Id, waiting);
        Assert.Contains(delta.Project.Id, waiting);

        // One completion per decision, oldest pipeline first. The freed slot must rotate through the
        // waiting projects instead of going back to the two that already ran.
        const int completions = 16;
        for (var step = 1; step <= completions; step++)
        {
            executor.ReleaseNext();
            await executor.WaitForStartedAsync(2 + step).WaitAsync(WaitTimeout);
        }

        var claims = executor.Claims;
        Assert.Equal(2 + completions, claims.Count);
        Assert.Equal(2, executor.MaxConcurrent);

        var counts = projects
            .Select(project => claims.Count(claim => claim.ProjectId == project.Project.Id))
            .ToArray();

        Assert.All(
            counts,
            count => Assert.True(count > 0, "Every ready project must receive a builder slot."));
        Assert.InRange(counts.Max() - counts.Min(), 0, 1);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    private (SupervisorWorker Worker, SupervisorState State, GatedRunExecutor Executor, SupervisorRunCoordinator Coordinator)
        CreatePool(
            int capacity,
            TimeProvider? time = null,
            ISupervisorCapacity? capacitySource = null,
            IReviewGate? reviewGate = null,
            IWorkSource? workSource = null,
            ITaskQueue? workerQueue = null)
    {
        var clock = time ?? new ManualTimeProvider(Now);
        var state = new SupervisorState(clock);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var supervisorOptions = Options.Create(options);
        var factory = Database.CreateFactory();
        var queue = new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, clock);
        var executor = new GatedRunExecutor();
        var coordinator = new SupervisorRunCoordinator(state);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var loop = new SupervisorLoop(
            factory,
            new ProjectLoopStore(factory, clock),
            queue,
            workSource ?? new QueueWorkSource(queue, supervisorOptions),
            executor,
            // Finish builder tasks and free their agent, like the real lifecycle does. The plain
            // recording double leaves the task Running and the agent reserved, so the real queue
            // would never grant a project a second concurrent slot in these tests.
            new CompletingRunLifecycle(factory),
            reviewGate ?? new RecordingReviewGate(),
            state,
            supervisorOptions,
            clock,
            NullLogger<SupervisorLoop>.Instance,
            coordinator);
        var worker = new SupervisorWorker(
            loop,
            new SupervisorRecovery(
                factory,
                queue,
                state,
                events,
                clock,
                NullLogger<SupervisorRecovery>.Instance),
            new SupervisorKeepAlive(
                factory,
                new ProjectLoopStore(factory, clock),
                clock,
                NullLogger<SupervisorKeepAlive>.Instance),
            state,
            new SupervisorSignal(clock),
            events,
            factory,
            new AgentStateReconciler(factory, clock, NullLogger<AgentStateReconciler>.Instance),
            supervisorOptions,
            clock,
            NullLogger<SupervisorWorker>.Instance,
            capacitySource ?? new FixedSupervisorCapacity(capacity),
            queue: workerQueue);

        return (worker, state, executor, coordinator);
    }

    /// <summary>
    /// Minimal terminal lifecycle for pool tests: marks the claimed task Done and frees the agent
    /// the queue reserved. Without that write the next claim for the same role would see the agent
    /// as busy and the pool would be unable to exercise a second concurrent slot.
    /// </summary>
    private sealed class CompletingRunLifecycle(IDbContextFactory<AtriumDbContext> factory) : IRunLifecycle
    {
        public async Task<RunLifecycleResult> ApplyAsync(
            RunOutcome outcome,
            TaskClaim claim,
            CancellationToken cancellationToken = default)
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);

            var task = await db.TaskItems.SingleAsync(
                candidate => candidate.Id == claim.TaskId,
                cancellationToken);
            task.Status = WorkItemStatus.Done;
            task.ClaimedAgentId = null;
            task.LeaseOwner = null;
            task.LeaseUntil = null;

            if (claim.ClaimedAgentId is { } agentId)
            {
                var agent = await db.Agents.SingleOrDefaultAsync(
                    candidate => candidate.Id == agentId,
                    cancellationToken);
                if (agent is not null)
                {
                    agent.State = AgentState.Idle;
                    agent.CurrentTask = null;
                }
            }

            await db.SaveChangesAsync(cancellationToken);

            return new RunLifecycleResult
            {
                Action = RunLifecycleAction.Completed,
                FromStatus = WorkItemStatus.Running,
                ToStatus = WorkItemStatus.Done
            };
        }
    }

    private async Task<SeededProject> SeedProjectAsync(
        string name,
        int readyCount,
        DateTimeOffset createdAt,
        int agentCount = 1,
        LoopStatus loopStatus = LoopStatus.Running)
    {
        await using var db = Database.CreateDbContext();
        var project = new Project
        {
            Name = $"{name}-{Guid.NewGuid():N}",
            RepoPath = $"/tmp/{name}",
            DefaultBranch = "dev",
            CreatedAt = createdAt
        };
        var role = new Role
        {
            Name = $"{name}-builder",
            AgentName = $"{name}-agent",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };

        db.AddRange(project, role);

        AgentInstance? agent = null;
        for (var index = 0; index < agentCount; index++)
        {
            var created = new AgentInstance
            {
                Project = project,
                Role = role,
                DisplayName = index == 0 ? $"{name} builder" : $"{name} builder {index + 1}",
                Initials = name[..1].ToUpperInvariant(),
                Color = "#ffffff",
                DeskIndex = index
            };
            db.Agents.Add(created);
            agent ??= created;
        }

        for (var index = 0; index < readyCount; index++)
        {
            db.TaskItems.Add(new TaskItem
            {
                Project = project,
                Role = role,
                Title = $"{name}-ready-{index}",
                Description = "fair-share test",
                AcceptanceCriteria = "fair-share test",
                Status = WorkItemStatus.Ready,
                Attempts = 0,
                MaxAttempts = 3,
                AvailableAt = Now.AddMinutes(-5),
                CreatedAt = Now.AddMinutes(-5).AddSeconds(index)
            });
        }

        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = project.Id,
            Status = loopStatus,
            // A human stop/pause must stay stopped; the keep-alive only restarts a Stopped loop
            // whose stop reason is QueueEmpty or absent (a fresh project).
            StopReason = loopStatus switch
            {
                LoopStatus.Stopped => LoopStopReason.StoppedByHuman,
                LoopStatus.Paused => LoopStopReason.PausedByHuman,
                _ => null
            },
            StartedAt = Now.AddHours(-1),
            DeadlineAt = Now.AddHours(1),
            UpdatedAt = Now.AddMinutes(-1),
            UpdatedBy = ProjectLoopActors.Human
        });

        await db.SaveChangesAsync();
        return new SeededProject(project, role, agent);
    }

    private async Task<WorkerNode> AddOnlineWorkerAsync(int capacity)
    {
        await using var db = Database.CreateDbContext();
        var worker = new WorkerNode
        {
            Name = $"fair-share-worker-{Guid.NewGuid():N}",
            TokenHash = Guid.NewGuid().ToString("N"),
            EffectiveSessionCapacity = capacity,
            RecommendedSessionCapacity = capacity,
            LastSeenAt = DateTimeOffset.UtcNow
        };
        db.Workers.Add(worker);
        await db.SaveChangesAsync();
        return worker;
    }

    private async Task AssignDefaultWorkerAsync(Guid projectId, Guid workerId)
    {
        await using var db = Database.CreateDbContext();
        var project = await db.Projects.SingleAsync(row => row.Id == projectId);
        project.DefaultWorkerId = workerId;
        await db.SaveChangesAsync();
    }

    private async Task AddReviewTaskAsync(SeededProject project)
    {
        await using var db = Database.CreateDbContext();
        var task = new TaskItem
        {
            ProjectId = project.Project.Id,
            RoleId = project.Role.Id,
            Title = "fair-share-review",
            Description = "fair-share review",
            AcceptanceCriteria = "fair-share review",
            Status = WorkItemStatus.Review,
            Attempts = 1,
            MaxAttempts = 3,
            AvailableAt = Now.AddMinutes(-5),
            CreatedAt = Now.AddMinutes(-5)
        };
        db.TaskItems.Add(task);
        await db.SaveChangesAsync();

        db.Runs.Add(new Run
        {
            TaskId = task.Id,
            AgentInstanceId = project.Agent!.Id,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            StartedAt = Now.AddMinutes(-10),
            EndedAt = Now.AddMinutes(-9)
        });
        await db.SaveChangesAsync();
    }

    private sealed record SeededProject(Project Project, Role Role, AgentInstance? Agent);

    /// <summary>
    /// Pauses the loop while the first claim is still inside the claim gate. A sibling pipeline
    /// waiting on that gate then observes the Paused loop and returns Idle while the first claim's
    /// long run is in flight, reproducing the pause/Idle exclusion deterministically.
    /// </summary>
    private sealed class PauseOnFirstClaimWorkSource(IWorkSource inner, Func<Task> onFirstClaim) : IWorkSource
    {
        private int _calls;

        public async Task<WorkItem?> TryGetNextAsync(
            Guid projectId,
            string workerId,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                await onFirstClaim();
            }

            return await inner.TryGetNextAsync(projectId, workerId, cancellationToken);
        }
    }
}
