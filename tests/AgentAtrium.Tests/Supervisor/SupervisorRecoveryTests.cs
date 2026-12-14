using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// Expired-lease recovery is wired into the worker: once before the first claim and then on its own
/// interval, independent of the project loop status. These tests use the real PostgreSQL queue and
/// a manual clock so a crash/restart is simulated without sleeping.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class SupervisorRecoveryTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string WorkerId = "recovery-worker";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task RecoverAsync_ReclaimsOnlyTheExpiredLeaseAndWritesTheRunEvidence()
    {
        var time = new ManualTimeProvider(Now);
        var graph = await SeedGraphAsync(LoopStatus.Running);
        var (expiredTask, expiredRun) = await AddRunningTaskAsync(
            graph,
            "expired",
            leaseOwner: "dead-worker",
            leaseUntil: Now.AddMinutes(-1),
            withRun: true,
            withPendingApproval: true);
        var (liveTask, liveRun) = await AddRunningTaskAsync(
            graph,
            "live",
            leaseOwner: "live-worker",
            leaseUntil: Now.AddMinutes(5),
            withRun: true);
        var (unleasedTask, unleasedRun) = await AddRunningTaskAsync(
            graph,
            "unleased",
            leaseOwner: null,
            leaseUntil: null,
            withRun: true);

        var state = new SupervisorState(time);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var recovery = CreateRecovery(time, state, events);

        var recovered = await recovery.RecoverAsync();

        Assert.Equal(1, recovered);
        Assert.Equal(1, state.Snapshot().LastRecoveredCount);
        Assert.Equal(Now, state.Snapshot().LastRecoveryAt);
        Assert.Null(state.Snapshot().LastRecoveryError);
        Assert.Equal("idle", state.Snapshot().Status);

        await using var db = Database.CreateDbContext();

        var reclaimed = await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == expiredTask);
        Assert.Equal(WorkItemStatus.Ready, reclaimed.Status);
        Assert.Null(reclaimed.LeaseOwner);
        Assert.Null(reclaimed.LeaseUntil);
        Assert.Null(reclaimed.StartedAt);
        Assert.Equal(Now + DapperTaskQueue.RecoveryBackoff, reclaimed.AvailableAt);

        var failedRun = await db.Runs.AsNoTracking().SingleAsync(run => run.Id == expiredRun);
        Assert.Equal(RunStatus.Failed, failedRun.Status);
        Assert.Equal(RunFailureReason.LeaseExpired.ToString(), failedRun.FailureReason);
        Assert.Equal(Now, failedRun.EndedAt);
        Assert.Contains("lease expired", failedRun.Summary, StringComparison.OrdinalIgnoreCase);

        var approval = await db.Approvals.AsNoTracking().SingleAsync(row => row.RunId == expiredRun);
        Assert.Equal(ApprovalStatus.Expired, approval.Status);
        Assert.Equal(Now, approval.DecidedAt);

        var runEvent = await db.RunEvents.AsNoTracking().SingleAsync(row => row.RunId == expiredRun);
        Assert.Equal("run.failed", runEvent.Type);
        using (var payload = JsonDocument.Parse(runEvent.PayloadJson))
        {
            Assert.Equal("LeaseExpired", payload.RootElement.GetProperty("reason").GetString());
            Assert.True(payload.RootElement.GetProperty("recovered").GetBoolean());
            Assert.Equal(expiredTask, payload.RootElement.GetProperty("taskId").GetGuid());
        }

        // A live lease and a Running row without any lease (demo data) are never stolen.
        var live = await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == liveTask);
        Assert.Equal(WorkItemStatus.Running, live.Status);
        Assert.Equal("live-worker", live.LeaseOwner);
        Assert.Equal(Now.AddMinutes(5), live.LeaseUntil);
        Assert.Equal(RunStatus.Running, (await db.Runs.AsNoTracking().SingleAsync(run => run.Id == liveRun)).Status);

        var unleased = await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == unleasedTask);
        Assert.Equal(WorkItemStatus.Running, unleased.Status);
        Assert.Null(unleased.LeaseOwner);
        Assert.Null(unleased.LeaseUntil);
        Assert.Equal(RunStatus.Running, (await db.Runs.AsNoTracking().SingleAsync(run => run.Id == unleasedRun)).Status);
        Assert.Equal(1, await db.RunEvents.CountAsync());

        // The recovered task is claimable after the queue's recovery backoff, as a new attempt.
        time.Advance(DapperTaskQueue.RecoveryBackoff + TimeSpan.FromSeconds(1));
        var queue = new DapperTaskQueue(Database.CreateFactory(), time);
        var claim = await queue.TryClaimAsync(graph.Project.Id, "next-worker", TimeSpan.FromMinutes(5));
        Assert.NotNull(claim);
        Assert.Equal(expiredTask, claim.TaskId);
        Assert.Equal(2, claim.Attempt);
    }

    [Fact]
    public async Task RecoverAsync_WithoutAProject_IsANoOp()
    {
        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var recovery = CreateRecovery(time, state);

        Assert.Equal(0, await recovery.RecoverAsync());

        var snapshot = state.Snapshot();
        Assert.Equal(0, snapshot.LastRecoveredCount);
        Assert.Equal(Now, snapshot.LastRecoveryAt);
        Assert.Null(snapshot.LastRecoveryError);
        Assert.Equal("idle", snapshot.Status);
    }

    [Fact]
    public async Task RecoverAsync_RecoversAnExpiredLeaseInAStoppedProject()
    {
        var graph = await SeedGraphAsync(LoopStatus.Stopped);
        var (taskId, runId) = await AddRunningTaskAsync(
            graph,
            "stopped-expired",
            leaseOwner: "dead-worker",
            leaseUntil: Now.AddMinutes(-1),
            withRun: true);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var recovery = CreateRecovery(time, state);

        Assert.Equal(1, await recovery.RecoverAsync());
        Assert.Equal(1, state.Snapshot().LastRecoveredCount);
        await AssertRecoveredAsync(taskId, runId);

        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.AsNoTracking().SingleAsync();
        Assert.Equal(LoopStatus.Stopped, loop.Status);
    }

    [Fact]
    public async Task RecoverAsync_WithNoExpiredLease_IsANoOp()
    {
        var time = new ManualTimeProvider(Now);
        var graph = await SeedGraphAsync(LoopStatus.Running);
        var (liveTask, liveRun) = await AddRunningTaskAsync(
            graph,
            "live",
            leaseOwner: "live-worker",
            leaseUntil: Now.AddMinutes(5),
            withRun: true);

        var state = new SupervisorState(time);
        var recovery = CreateRecovery(time, state);

        Assert.Equal(0, await recovery.RecoverAsync());
        Assert.Equal(0, await recovery.RecoverAsync());

        Assert.Equal(0, state.Snapshot().LastRecoveredCount);
        Assert.NotNull(state.Snapshot().LastRecoveryAt);
        Assert.Null(state.Snapshot().LastRecoveryError);

        await using var db = Database.CreateDbContext();
        var live = await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == liveTask);
        Assert.Equal(WorkItemStatus.Running, live.Status);
        Assert.Equal("live-worker", live.LeaseOwner);
        Assert.Equal(RunStatus.Running, (await db.Runs.AsNoTracking().SingleAsync(run => run.Id == liveRun)).Status);
        Assert.Equal(0, await db.RunEvents.CountAsync());
    }

    [Fact]
    public async Task ExecuteAsync_OnStartup_RecoversBeforeTheFirstClaimAndTheNextTickClaimsIt()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        var (taskId, runId) = await AddRunningTaskAsync(
            graph,
            "startup-expired",
            leaseOwner: "dead-worker",
            leaseUntil: Now.AddMinutes(-1),
            withRun: true,
            withPendingApproval: true);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var options = Options.Create(new SupervisorOptions
        {
            WorkerId = WorkerId,
            PollIntervalSeconds = 3600,
            RecoveryIntervalSeconds = 3600,
            LeaseSeconds = 300
        });
        var factory = Database.CreateFactory();
        var queue = new DapperTaskQueue(factory, time);
        var executor = new RecordingRunExecutor();
        var worker = CreateWorker(state, time, new QueueWorkSource(queue, options), queue, options, events, executor);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            // No poll or recovery interval fires; only the startup recovery can change state.
            await WaitForSnapshotAsync(events, state, snapshot => snapshot.LastRecoveryAt == Now);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        await AssertRecoveredAsync(taskId, runId);

        var beforeClaim = state.Snapshot();
        Assert.False(beforeClaim.IsAlive);
        Assert.Equal(1, beforeClaim.LastRecoveredCount);

        // The startup recovery ran before any claim; the loop never asked for work.
        Assert.Empty(executor.Claims);

        time.Advance(DapperTaskQueue.RecoveryBackoff + TimeSpan.FromSeconds(1));
        var outcome = await worker.TickAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        var claim = Assert.Single(executor.Claims);
        Assert.Equal(taskId, claim.TaskId);
        Assert.Equal(2, claim.Attempt);

        await using var db = Database.CreateDbContext();
        var claimed = await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == taskId);
        Assert.Equal(WorkItemStatus.Running, claimed.Status);
        Assert.Equal(2, claimed.Attempts);
        Assert.Equal(WorkerId, claimed.LeaseOwner);

        // The failed orphan run is still the only run; no duplicate was started by the claim.
        Assert.Equal(1, await db.Runs.CountAsync(run => run.TaskId == taskId));
    }

    [Fact]
    public async Task ExecuteAsync_RecoversOnTheIntervalAndNotBefore()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        var (taskId, runId) = await AddRunningTaskAsync(
            graph,
            "periodic",
            leaseOwner: "live-worker",
            leaseUntil: Now.AddMinutes(5),
            withRun: true);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var options = Options.Create(new SupervisorOptions
        {
            WorkerId = WorkerId,
            PollIntervalSeconds = 3600,
            RecoveryIntervalSeconds = 10
        });
        var factory = Database.CreateFactory();
        var realQueue = new DapperTaskQueue(factory, time);
        var queue = new CountingTaskQueue(realQueue);
        var source = new ScriptedWorkSource(_ => null);
        var recovery = CreateRecovery(time, state, events, queue);
        var timer = CreateRecoveryTimer(recovery, options, time);
        var worker = CreateWorker(state, time, source, queue, options, events, recovery: recovery);

        await timer.StartAsync(CancellationToken.None);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            // Startup recovery is a no-op: the lease is live at Now.
            await WaitForSnapshotAsync(events, state, snapshot => snapshot.LastRecoveryAt == Now);
            await time.WaitForTimersAsync(2).WaitAsync(WaitTimeout);
            Assert.Equal(1, queue.RecoveryCalls);
            Assert.Equal(0, state.Snapshot().LastRecoveredCount);

            // The process that owned the lease is gone after startup; the clock alone has not
            // reached the recovery interval yet, so nothing may be reclaimed.
            await ExpireLeaseAsync(taskId, Now.AddSeconds(-1));
            time.Advance(TimeSpan.FromSeconds(9));
            await Task.Delay(100);
            Assert.Equal(1, queue.RecoveryCalls);
            Assert.Equal(Now, state.Snapshot().LastRecoveryAt);

            time.Advance(TimeSpan.FromSeconds(1));
            await WaitForSnapshotAsync(events, state, snapshot =>
                snapshot.LastRecoveryAt == Now.AddSeconds(10) && snapshot.LastRecoveredCount == 1);

            Assert.Equal(2, queue.RecoveryCalls);
            await AssertRecoveredAsync(taskId, runId);

            // The recovery timer fires once per interval; it does not spin the worker.
            await Task.Delay(150);
            Assert.Equal(2, queue.RecoveryCalls);
            Assert.Equal(0, source.Calls);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await timer.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ExecuteAsync_WhenTheLoopIsStopped_StillRecoversOnTheIntervalButNeverClaims()
    {
        var graph = await SeedGraphAsync(LoopStatus.Stopped);
        var (taskId, runId) = await AddRunningTaskAsync(
            graph,
            "stopped-expired",
            leaseOwner: "live-worker",
            leaseUntil: Now.AddMinutes(5),
            withRun: true);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var options = Options.Create(new SupervisorOptions
        {
            WorkerId = WorkerId,
            PollIntervalSeconds = 2,
            RecoveryIntervalSeconds = 10
        });
        var factory = Database.CreateFactory();
        var realQueue = new DapperTaskQueue(factory, time);
        var queue = new CountingTaskQueue(realQueue);
        var source = new ScriptedWorkSource(_ => throw new InvalidOperationException(
            "A stopped loop must not ask for work."));
        var recovery = CreateRecovery(time, state, events, queue);
        var timer = CreateRecoveryTimer(recovery, options, time);
        var worker = CreateWorker(state, time, source, queue, options, events, recovery: recovery);

        await timer.StartAsync(CancellationToken.None);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            // Startup recovery is a no-op while the seeded lease is live.
            await WaitForSnapshotAsync(events, state, snapshot => snapshot.LastRecoveryAt == Now);
            await time.WaitForTimersAsync(2).WaitAsync(WaitTimeout);
            Assert.Equal(0, state.Snapshot().LastRecoveredCount);

            // The lease expires after startup while the loop is Stopped. The hosted recovery
            // timer still reclaims it; the status row does not gate recovery.
            await ExpireLeaseAsync(taskId, Now.AddSeconds(-1));
            time.Advance(TimeSpan.FromSeconds(10));
            await WaitForSnapshotAsync(events, state, snapshot =>
                snapshot.LastRecoveryAt == Now.AddSeconds(10) && snapshot.LastRecoveredCount == 1);
            await AssertRecoveredAsync(taskId, runId);
            Assert.Equal(2, queue.RecoveryCalls);

            // A poll tick still reaches the loop, but a Stopped loop returns before the work
            // source, so the recovered Ready task is not claimed.
            time.Advance(TimeSpan.FromSeconds(2));
            await WaitForSnapshotAsync(events, state, snapshot => snapshot.LastTick == Now.AddSeconds(12));
            Assert.Equal(0, source.Calls);

            await using var db = Database.CreateDbContext();
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == taskId);
            Assert.Equal(WorkItemStatus.Ready, task.Status);
            Assert.Equal(1, task.Attempts);
            Assert.Null(task.LeaseOwner);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await timer.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ExecuteAsync_WhenRecoveryThrows_KeepsTheWorkerAliveAndRetries()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        var (taskId, runId) = await AddRunningTaskAsync(
            graph,
            "retry",
            leaseOwner: "dead-worker",
            leaseUntil: Now.AddMinutes(-1),
            withRun: true);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var options = Options.Create(new SupervisorOptions
        {
            WorkerId = WorkerId,
            PollIntervalSeconds = 3600,
            RecoveryIntervalSeconds = 10
        });
        var factory = Database.CreateFactory();
        var realQueue = new DapperTaskQueue(factory, time);
        var queue = new CountingTaskQueue(realQueue) { FailuresRemaining = 1 };
        var recovery = CreateRecovery(time, state, events, queue);
        var timer = CreateRecoveryTimer(recovery, options, time);
        var worker = CreateWorker(state, time, new ScriptedWorkSource(_ => null), queue, options, events, recovery: recovery);

        await timer.StartAsync(CancellationToken.None);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            var failed = await WaitForSnapshotAsync(events, state, snapshot =>
                snapshot.LastRecoveryError is not null);

            Assert.True(failed.IsAlive);
            Assert.Equal(1, queue.RecoveryCalls);
            Assert.Equal(0, failed.LastRecoveredCount ?? 0);

            // The failure did not touch the queue: the task is still Running until the retry.
            await using (var db = Database.CreateDbContext())
            {
                Assert.Equal(
                    WorkItemStatus.Running,
                    (await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == taskId)).Status);
            }

            await time.WaitForTimersAsync(2).WaitAsync(WaitTimeout);
            time.Advance(TimeSpan.FromSeconds(10));
            var retried = await WaitForSnapshotAsync(events, state, snapshot =>
                snapshot.LastRecoveryError is null && snapshot.LastRecoveredCount == 1);

            Assert.True(retried.IsAlive);
            Assert.Equal(2, queue.RecoveryCalls);
            await AssertRecoveredAsync(taskId, runId);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await timer.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RecoveryTimer_RunsWhileAPoolPassIsStillWaitingForAGatedRun()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.Status = WorkItemStatus.Ready;
            task.AvailableAt = Now.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var options = Options.Create(new SupervisorOptions
        {
            WorkerId = WorkerId,
            PollIntervalSeconds = 3600,
            RecoveryIntervalSeconds = 10
        });
        var factory = Database.CreateFactory();
        var queue = new CountingTaskQueue(new DapperTaskQueue(factory, time));
        var executor = new GatedRunExecutor();
        var signal = new SupervisorSignal(time);
        var recovery = CreateRecovery(time, state, events, queue);
        var timer = CreateRecoveryTimer(recovery, options, time);
        var worker = CreateWorker(
            state,
            time,
            new QueueWorkSource(queue, options),
            queue,
            options,
            events,
            executor,
            recovery,
            signal: signal);

        await timer.StartAsync(CancellationToken.None);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            // No clock advance spawns a pool pass: the control signal wakes the worker immediately
            // and the gated executor then holds the only run inside that pass.
            signal.Signal();
            await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);

            // Startup recovery ran before the claim and the gated executor now holds the only run.
            Assert.Equal(1, queue.RecoveryCalls);
            Assert.Equal(Now, state.Snapshot().LastRecoveryAt);
            Assert.Equal(1, state.Snapshot().ActiveCount);

            // The worker is still inside RunPoolOnceAsync waiting for the gated run, so its own
            // loop cannot process a recovery timer. The independent hosted timer must fire anyway.
            time.Advance(TimeSpan.FromSeconds(10));
            var snapshot = await WaitForSnapshotAsync(events, state, candidate =>
                candidate.LastRecoveryAt == Now.AddSeconds(10));

            Assert.Equal(2, queue.RecoveryCalls);
            Assert.Equal(1, executor.StartedCount);
            Assert.Equal(1, snapshot.ActiveCount);
            Assert.Contains(graph.Task.Id, snapshot.ActiveTasks);

            executor.ReleaseAll();
            await WaitForSnapshotAsync(events, state, candidate => candidate.ActiveCount == 0);
        }
        finally
        {
            executor.ReleaseAll();
            await worker.StopAsync(CancellationToken.None);
            await timer.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RecoveryTimer_PassiveLease_DoesNotRecover_AndTheOwnerDoes()
    {
        var time = new ManualTimeProvider(Now);
        var graph = await SeedGraphAsync(LoopStatus.Running);
        var (taskId, runId) = await AddRunningTaskAsync(
            graph,
            "expired-passive",
            leaseOwner: "dead-worker",
            leaseUntil: Now.AddMinutes(-1),
            withRun: true);

        var state = new SupervisorState(time);
        var options = Options.Create(new SupervisorOptions
        {
            WorkerId = WorkerId,
            SupervisorLeaseSeconds = 60,
            SupervisorLeaseRenewSeconds = 10
        });
        var lease = new SupervisorLeaseService(
            Database.CreateFactory(),
            options,
            new AtriumInstance(time, "recovery-passive-instance"),
            new SupervisorSignal(time),
            state,
            time,
            NullLogger<SupervisorLeaseService>.Instance);
        var timer = CreateRecoveryTimer(
            CreateRecovery(time, state),
            options,
            time,
            lease);

        await timer.RunOnceAsync();

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                WorkItemStatus.Running,
                (await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == taskId)).Status);
            Assert.Equal(
                RunStatus.Running,
                (await db.Runs.AsNoTracking().SingleAsync(run => run.Id == runId)).Status);
        }

        Assert.True(await lease.TryAcquireAsync());
        await timer.RunOnceAsync();

        await using var verify = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Ready,
            (await verify.TaskItems.AsNoTracking().SingleAsync(task => task.Id == taskId)).Status);
        Assert.Equal(
            RunStatus.Failed,
            (await verify.Runs.AsNoTracking().SingleAsync(run => run.Id == runId)).Status);
    }

    private SupervisorRecovery CreateRecovery(
        TimeProvider time,
        SupervisorState state,
        SupervisorEvents? events = null,
        ITaskQueue? queue = null) =>
        new(
            Database.CreateFactory(),
            queue ?? new DapperTaskQueue(Database.CreateFactory(), time),
            state,
            events ?? new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            time,
            NullLogger<SupervisorRecovery>.Instance);

    private static SupervisorRecoveryTimer CreateRecoveryTimer(
        SupervisorRecovery recovery,
        IOptions<SupervisorOptions> options,
        TimeProvider time,
        SupervisorLeaseService? lease = null) =>
        new(
            recovery,
            options,
            time,
            NullLogger<SupervisorRecoveryTimer>.Instance,
            lease: lease);

    private SupervisorWorker CreateWorker(
        SupervisorState state,
        ManualTimeProvider time,
        IWorkSource source,
        ITaskQueue queue,
        IOptions<SupervisorOptions> options,
        SupervisorEvents events,
        IRunExecutor? executor = null,
        SupervisorRecovery? recovery = null,
        int capacity = 1,
        SupervisorSignal? signal = null)
    {
        var factory = Database.CreateFactory();
        var loopStore = new ProjectLoopStore(factory, time);
        var loop = new SupervisorLoop(
            factory,
            loopStore,
            queue,
            source,
            executor ?? new RecordingRunExecutor(),
            new RecordingRunLifecycle(),
            new NoOpReviewGate(),
            state,
            options,
            time,
            NullLogger<SupervisorLoop>.Instance);
        var recoveryService = recovery ?? new SupervisorRecovery(
            factory,
            queue,
            state,
            events,
            time,
            NullLogger<SupervisorRecovery>.Instance);

        return new SupervisorWorker(
            loop,
            recoveryService,
            new SupervisorKeepAlive(factory, loopStore, time, NullLogger<SupervisorKeepAlive>.Instance),
            state,
            signal ?? new SupervisorSignal(time),
            events,
            factory,
            new AgentStateReconciler(factory, time, NullLogger<AgentStateReconciler>.Instance),
            options,
            time,
            NullLogger<SupervisorWorker>.Instance,
            new FixedSupervisorCapacity(capacity));
    }

    private async Task<TaskGraph> SeedGraphAsync(LoopStatus status)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);

        var seedTask = await db.TaskItems.SingleAsync(task => task.Id == graph.Task.Id);
        seedTask.Status = WorkItemStatus.Done;

        // The expired lease's task must be claimable after recovery while the live/unleased runs
        // still occupy the first agent. Add one idle agent for that next claim.
        db.Agents.Add(new AgentInstance
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            DisplayName = "Recovery Spare",
            Initials = "RS",
            Color = "#ffffff",
            DeskIndex = 1
        });

        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = graph.Project.Id,
            Status = status,
            StopReason = status == LoopStatus.Stopped ? LoopStopReason.StoppedByHuman : null,
            StartedAt = status is LoopStatus.Running or LoopStatus.Paused ? Now.AddHours(-1) : null,
            DeadlineAt = status is LoopStatus.Running or LoopStatus.Paused ? Now.AddHours(7) : null,
            UpdatedAt = Now.AddMinutes(-1),
            UpdatedBy = ProjectLoopActors.Human
        });

        await db.SaveChangesAsync();
        return graph;
    }

    private async Task<(Guid TaskId, Guid RunId)> AddRunningTaskAsync(
        TaskGraph graph,
        string title,
        string? leaseOwner,
        DateTimeOffset? leaseUntil,
        bool withRun,
        bool withPendingApproval = false)
    {
        await using var db = Database.CreateDbContext();
        var task = new TaskItem
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = title,
            Description = "test",
            AcceptanceCriteria = "test",
            Status = WorkItemStatus.Running,
            Attempts = 1,
            MaxAttempts = 3,
            AvailableAt = Now.AddMinutes(-10),
            CreatedAt = Now.AddMinutes(-10),
            StartedAt = Now.AddMinutes(-9),
            LeaseOwner = leaseOwner,
            LeaseUntil = leaseUntil
        };
        db.TaskItems.Add(task);

        Run? run = null;
        if (withRun)
        {
            run = new Run
            {
                TaskId = task.Id,
                AgentInstanceId = graph.Agent.Id,
                OpenCodeSessionId = $"ses_recovery_{Guid.NewGuid():N}",
                Status = RunStatus.Running,
                Attempt = 1,
                WorktreePath = "/tmp/agentatrium-tests/recovery",
                BranchName = $"atrium/{task.Id:N}",
                StartedAt = Now.AddMinutes(-9)
            };
            db.Runs.Add(run);
        }

        await db.SaveChangesAsync();

        if (run is not null && withPendingApproval)
        {
            db.Approvals.Add(new Approval
            {
                RunId = run.Id,
                Status = ApprovalStatus.Pending,
                CreatedAt = Now.AddMinutes(-8)
            });
            await db.SaveChangesAsync();
        }

        return (task.Id, run?.Id ?? Guid.Empty);
    }

    private async Task AssertRecoveredAsync(Guid taskId, Guid runId)
    {
        await using var db = Database.CreateDbContext();

        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == taskId);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);
        Assert.Null(task.StartedAt);

        var run = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == runId);
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(RunFailureReason.LeaseExpired.ToString(), run.FailureReason);
        Assert.NotNull(run.EndedAt);
        Assert.Contains("lease expired", run.Summary, StringComparison.OrdinalIgnoreCase);

        var runEvent = await db.RunEvents.AsNoTracking().SingleAsync(row => row.RunId == runId);
        Assert.Equal("run.failed", runEvent.Type);
        Assert.Contains("LeaseExpired", runEvent.PayloadJson, StringComparison.Ordinal);
    }

    private async Task ExpireLeaseAsync(Guid taskId, DateTimeOffset leaseUntil)
    {
        await using var db = Database.CreateDbContext();
        await db.TaskItems
            .Where(task => task.Id == taskId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.LeaseUntil, leaseUntil));
    }

    private static async Task<SupervisorSnapshot> WaitForSnapshotAsync(
        SupervisorEvents events,
        SupervisorState state,
        Func<SupervisorSnapshot, bool> predicate)
    {
        var completion = new TaskCompletionSource<SupervisorSnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnChanged()
        {
            var snapshot = state.Snapshot();
            if (predicate(snapshot))
            {
                completion.TrySetResult(snapshot);
            }
        }

        events.Changed += OnChanged;

        try
        {
            OnChanged();
            return await completion.Task.WaitAsync(WaitTimeout);
        }
        finally
        {
            events.Changed -= OnChanged;
        }
    }
}
