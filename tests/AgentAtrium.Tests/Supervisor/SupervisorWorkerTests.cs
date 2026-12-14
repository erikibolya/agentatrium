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

[Collection(DatabaseCollection.Name)]
public sealed class SupervisorWorkerTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string WorkerId = "worker-7";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task TickAsync_ReconcilesAGoalWhoseLastChildIsDone()
    {
        var project = TestData.NewProject($"worker-goal-{Guid.NewGuid():N}");
        var goal = TestData.NewTask(project, "goal", status: WorkItemStatus.Backlog);
        var first = TestData.NewTask(project, "first", status: WorkItemStatus.Done);
        var open = TestData.NewTask(project, "open", status: WorkItemStatus.Ready);
        first.ParentTaskId = goal.Id;
        open.ParentTaskId = goal.Id;

        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            db.TaskItems.AddRange(goal, first, open);
            await db.SaveChangesAsync();
        }

        var time = new ManualTimeProvider(Now);
        var worker = CreateWorker(new SupervisorState(time), time, new RecordingWorkSource());

        // The first tick leaves the parent open because one child is still Ready.
        await worker.TickAsync();
        Assert.Equal(WorkItemStatus.Backlog, (await ReadTaskAsync(goal.Id)).Status);

        await using (var db = Database.CreateDbContext())
        {
            await db.TaskItems
                .Where(task => task.Id == open.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.Status, WorkItemStatus.Done));
        }

        // The second tick sweeps the parent-goal projection before it claims anything.
        await worker.TickAsync();

        var parent = await ReadTaskAsync(goal.Id);
        Assert.Equal(WorkItemStatus.Done, parent.Status);
        Assert.Equal(Now, parent.CompletedAt);

        // A third tick is a no-op: the goal already agrees with its children.
        await worker.TickAsync();
        Assert.Equal(WorkItemStatus.Done, (await ReadTaskAsync(goal.Id)).Status);
    }

    private async Task<TaskItem> ReadTaskAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == taskId);
    }

    [Fact]
    public async Task TickAsync_RunsThePipelineAndClearsTheActiveTaskAfterwards()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running);
        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var executor = new RecordingRunExecutor();
        var lifecycle = new RecordingRunLifecycle();
        var worker = CreateWorker(
            state,
            time,
            new RecordingWorkSource { Next = ClaimedWork(graph) },
            executor: executor,
            lifecycle: lifecycle);

        var outcome = await worker.TickAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Single(executor.Claims);
        Assert.Single(lifecycle.Calls);

        var snapshot = state.Snapshot();
        Assert.True(snapshot.IsAlive);
        Assert.Equal(WorkerId, snapshot.WorkerId);
        Assert.Equal(Now, snapshot.LastTick);
        Assert.Equal("running", snapshot.Status);
        Assert.Null(snapshot.ActiveTaskId);
    }

    [Fact]
    public async Task TickAsync_SchedulesEveryRunningProjectAndSkipsStoppedOnes()
    {
        var first = await SeedProjectWithLoopAsync(LoopStatus.Running);
        var stopped = await SeedProjectWithLoopAsync(LoopStatus.Stopped);
        var second = await SeedProjectWithLoopAsync(LoopStatus.Running);
        var firstWork = ClaimedWork(first);
        var secondWork = ClaimedWork(second);

        await using (var db = Database.CreateDbContext())
        {
            (await db.Projects.SingleAsync(project => project.Id == first.Project.Id)).CreatedAt =
                Now.AddMinutes(-2);
            (await db.Projects.SingleAsync(project => project.Id == second.Project.Id)).CreatedAt =
                Now.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var source = new ProjectWorkSource(
            (first.Project.Id, firstWork),
            (second.Project.Id, secondWork));
        var executor = new RecordingRunExecutor();
        var worker = CreateWorker(state, time, source, executor: executor);

        var outcome = await worker.TickAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Equal([first.Project.Id, second.Project.Id], source.Calls.ToArray());
        Assert.Equal(
            [first.Task.Id, second.Task.Id],
            executor.Claims.Select(claim => claim.Task.Id).ToArray());
        Assert.DoesNotContain(executor.Claims, claim => claim.Task.Id == stopped.Task.Id);
    }

    [Fact]
    public async Task TickAsync_StartsAStoppedLoopWhenWorkAppears()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Stopped,
            taskStatus: WorkItemStatus.Ready);
        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var source = new RecordingWorkSource { Next = ClaimedWork(graph) };
        var executor = new RecordingRunExecutor();
        var worker = CreateWorker(state, time, source, executor: executor);

        var outcome = await worker.TickAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Single(executor.Claims);
        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.AsNoTracking().SingleAsync();
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.Null(loop.StopReason);
    }

    [Fact]
    public async Task TickAsync_WhenTheLoopIsIdle_ClearsTheActiveTask()
    {
        await SeedProjectWithLoopAsync(LoopStatus.Stopped);
        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        state.SetStatus("running", Guid.NewGuid());
        var worker = CreateWorker(state, time, new RecordingWorkSource());

        var outcome = await worker.TickAsync();

        Assert.Equal(LoopOutcomeKind.Idle, outcome.Kind);

        var snapshot = state.Snapshot();
        Assert.True(snapshot.IsAlive);
        Assert.Equal(WorkerId, snapshot.WorkerId);
        Assert.Equal(Now, snapshot.LastTick);
        Assert.Equal("idle", snapshot.Status);
        Assert.Null(snapshot.ActiveTaskId);
    }

    [Fact]
    public async Task ExecuteAsync_TicksOnThePollIntervalAndMarksStoppedOnCancellation()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, withActiveRun: true);
        var time = new ManualTimeProvider(Now);
        var source = new ScriptedWorkSource(_ => null);
        var state = new SupervisorState(time);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var worker = CreateWorker(state, time, source, events: events);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            await time.WaitForTimerAsync().WaitAsync(TimeSpan.FromSeconds(10));

            // The first tick only happens when the manual clock reaches the poll interval.
            Assert.Equal(0, source.Calls);
            time.Advance(TimeSpan.FromSeconds(2));
            await source.WaitForCallsAsync(1).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(graph.Project.Id, source.LastProjectId);
            Assert.Equal(WorkerId, source.LastWorkerId);

            // A second call proves the first tick finished and the timer fired again.
            time.Advance(TimeSpan.FromSeconds(2));
            await source.WaitForCallsAsync(2).WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForStatusAsync(events, state, "waiting");

            var during = state.Snapshot();
            Assert.True(during.IsAlive);
            Assert.Equal("waiting", during.Status);
            Assert.Null(during.ActiveTaskId);
            Assert.Equal(Now.AddSeconds(4), during.LastTick);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        var after = state.Snapshot();
        Assert.False(after.IsAlive);
        Assert.Equal("stopped", after.Status);
        Assert.Null(after.ActiveTaskId);
        Assert.Equal(Now.AddSeconds(4), after.LastTick);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
    }

    [Fact]
    public async Task ExecuteAsync_AfterARanTask_TicksAgainImmediatelyUntilTheQueueIsEmpty()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running);
        var time = new ManualTimeProvider(Now);
        var source = new ScriptedWorkSource(call => call <= 3 ? ClaimedWork(graph) : null);
        var state = new SupervisorState(time);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var executor = new RecordingRunExecutor();
        var worker = CreateWorker(state, time, source, events: events, executor: executor);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            await time.WaitForTimerAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, source.Calls);

            // One poll interval is the only clock advance; the other ticks must be immediate.
            time.Advance(TimeSpan.FromSeconds(2));
            await source.WaitForCallsAsync(4).WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForStatusAsync(events, state, "stopped (QueueEmpty)");

            Assert.Equal(4, source.Calls);
            Assert.Equal(3, executor.Claims.Count);

            var snapshot = state.Snapshot();
            Assert.Equal("stopped (QueueEmpty)", snapshot.Status);
            Assert.Null(snapshot.ActiveTaskId);
            Assert.Equal(Now.AddSeconds(2), snapshot.LastTick);

            // A stopped loop is not ticked again without a poll or signal.
            await Task.Delay(100);
            Assert.Equal(4, source.Calls);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ExecuteAsync_WhenNoWorkAndAnActiveRunRemains_DoesNotSpin()
    {
        await SeedProjectWithLoopAsync(LoopStatus.Running, withActiveRun: true);
        var time = new ManualTimeProvider(Now);
        var source = new ScriptedWorkSource(_ => null);
        var state = new SupervisorState(time);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var worker = CreateWorker(state, time, source, events: events);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            await time.WaitForTimerAsync().WaitAsync(TimeSpan.FromSeconds(10));

            time.Advance(TimeSpan.FromSeconds(2));
            await source.WaitForCallsAsync(1).WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForStatusAsync(events, state, "waiting");

            // NoWork must wait for the next poll instead of re-ticking in a loop.
            await Task.Delay(100);
            Assert.Equal(1, source.Calls);

            time.Advance(TimeSpan.FromSeconds(2));
            await source.WaitForCallsAsync(2).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ExecuteAsync_WhenATaskWaitsForRetryBackoff_KeepsRunningAndStillWakesOnPollAndSignal()
    {
        await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddSeconds(30));
        var time = new ManualTimeProvider(Now);
        var source = new ScriptedWorkSource(_ => null);
        var state = new SupervisorState(time);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var signal = new SupervisorSignal(time);
        var worker = CreateWorker(state, time, source, signal, events);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            await time.WaitForTimerAsync().WaitAsync(TimeSpan.FromSeconds(10));

            time.Advance(TimeSpan.FromSeconds(2));
            await source.WaitForCallsAsync(1).WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForStatusAsync(events, state, "waiting for retry");

            // The backoff wait is not a stop and does not spin; the next poll asks again.
            await using (var db = Database.CreateDbContext())
            {
                var row = await db.ProjectLoops.SingleAsync();
                Assert.Equal(LoopStatus.Running, row.Status);
                Assert.Null(row.StopReason);
            }

            await Task.Delay(100);
            Assert.Equal(1, source.Calls);

            time.Advance(TimeSpan.FromSeconds(2));
            await source.WaitForCallsAsync(2).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("waiting for retry", state.Snapshot().Status);

            // The control signal still wakes the worker while it waits for the backoff.
            signal.Signal();
            await source.WaitForCallsAsync(3).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("waiting for retry", state.Snapshot().Status);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        await using var verify = Database.CreateDbContext();
        var loop = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.Null(loop.StopReason);
    }

    [Fact]
    public async Task RunPoolOnceAsync_WhenOnlyAReviewWaitRemains_ReportsWaitingForReview()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running);
        var review = await SeedReviewTaskAsync(graph, availableAt: Now.AddMinutes(2));

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var reviewGate = new RecordingReviewGate();
        var worker = CreateWorker(
            state,
            time,
            new ScriptedWorkSource(_ => null),
            reviewGate: reviewGate);

        await worker.RunPoolOnceAsync();

        // The builder lane saw the Review row and left it for the review lane. The review is not
        // due yet, so no reviewer pipeline started and the pass ended on the review wait itself.
        // This is not a retry backoff: the loop is waiting for the review lane or the human.
        Assert.Empty(reviewGate.Calls);
        var snapshot = state.Snapshot();
        Assert.Equal("waiting for review", snapshot.Status);
        Assert.Equal(0, snapshot.ActiveCount);

        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.AsNoTracking().SingleAsync();
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.Null(loop.StopReason);
        Assert.Equal(
            WorkItemStatus.Review,
            (await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == review.Id)).Status);
    }

    [Fact]
    public void StatusFor_ReviewWait_ReportsWaitingForReviewInsteadOfRetry()
    {
        Assert.Equal(
            "waiting for review",
            SupervisorWorker.StatusFor(LoopOutcome.WaitingForReview("A review is due.")));
        Assert.Equal(
            "waiting for review",
            SupervisorWorker.StatusFor(LoopOutcome.Reviewed(
                ReviewGateResult.Skipped,
                "The review gate advanced the task; polling again.")));
    }

    [Fact]
    public void StatusFor_KeepsTheRetryRoleCapacityAndDependencyLabels()
    {
        Assert.Equal(
            "waiting for retry",
            SupervisorWorker.StatusFor(LoopOutcome.WaitingForRetry("Waiting for retry backoff until 10:00 UTC.")));
        Assert.Equal(
            "waiting for role",
            SupervisorWorker.StatusFor(LoopOutcome.WaitingForRole("Hire one agent of role 'Builder'.")));
        Assert.Equal(
            "waiting for worker lane",
            SupervisorWorker.StatusFor(LoopOutcome.WaitingForWorkerLane("The worker lane is full.")));

        // Dependency waits still use the pre-existing generic NoWorkDetail fallback. This fix only
        // separates review from retry, so the dependency projection is deliberately unchanged.
        Assert.Equal(
            "waiting for retry",
            SupervisorWorker.StatusFor(LoopOutcome.WaitingForDependency("A dependency is unfinished.")));
    }

    [Fact]
    public async Task ExecuteAsync_StopsTheImmediateBurstAtTheBound()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running);
        var time = new ManualTimeProvider(Now);
        var source = new ScriptedWorkSource(_ => ClaimedWork(graph));
        var state = new SupervisorState(time);
        var worker = CreateWorker(state, time, source);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            await time.WaitForTimerAsync().WaitAsync(TimeSpan.FromSeconds(10));

            time.Advance(TimeSpan.FromSeconds(2));
            await source.WaitForCallsAsync(SupervisorWorker.MaxTicksPerWake)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(SupervisorWorker.MaxTicksPerWake, source.Calls);

            // The bounded burst yields to the poll timer instead of spinning forever.
            await Task.Delay(100);
            Assert.Equal(SupervisorWorker.MaxTicksPerWake, source.Calls);

            time.Advance(TimeSpan.FromSeconds(2));
            await source.WaitForCallsAsync(SupervisorWorker.MaxTicksPerWake * 2)
                .WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ExecuteAsync_WhenATickThrows_RecordsErrorAndKeepsPolling()
    {
        await SeedProjectWithLoopAsync(LoopStatus.Running);
        var time = new ManualTimeProvider(Now);
        var source = new GatedWorkSource { FailFirstCall = true };
        var state = new SupervisorState(time);
        var worker = CreateWorker(state, time, source);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            await time.WaitForTimerAsync().WaitAsync(TimeSpan.FromSeconds(10));

            time.Advance(TimeSpan.FromSeconds(2));
            var failed = await source.NextCallAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEqual(Guid.Empty, failed.ProjectId);

            // The second call only happens because the worker survived the first failure.
            time.Advance(TimeSpan.FromSeconds(2));
            await source.NextCallAsync().WaitAsync(TimeSpan.FromSeconds(10));

            var during = state.Snapshot();
            Assert.True(during.IsAlive);
            Assert.Equal("error", during.Status);
            Assert.Equal(Now.AddSeconds(4), during.LastTick);
            Assert.Null(during.ActiveTaskId);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.Equal("stopped", state.Snapshot().Status);
    }

    [Fact]
    public async Task ExecuteAsync_SignalWakesTheWorkerImmediately()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running);
        var time = new ManualTimeProvider(Now);
        var source = new ScriptedWorkSource(_ => null);
        var state = new SupervisorState(time);
        var signal = new SupervisorSignal(time);
        var worker = CreateWorker(state, time, source, signal);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            await time.WaitForTimerAsync().WaitAsync(TimeSpan.FromSeconds(10));

            // No clock advance: only the control signal can produce this tick.
            Assert.Equal(0, source.Calls);
            signal.Signal();

            await source.WaitForCallsAsync(1).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(graph.Project.Id, source.LastProjectId);
            Assert.Equal(WorkerId, source.LastWorkerId);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private static async Task WaitForStatusAsync(
        SupervisorEvents events,
        SupervisorState state,
        string status)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnChanged()
        {
            if (string.Equals(state.Snapshot().Status, status, StringComparison.Ordinal))
            {
                completion.TrySetResult();
            }
        }

        events.Changed += OnChanged;

        try
        {
            OnChanged();
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            events.Changed -= OnChanged;
        }
    }

    [Fact]
    public async Task TickAsync_ClearsAStaleErrorAgentWithoutAnActiveRun()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Stopped);
        await SetAgentErrorAsync(graph.Agent.Id, "A blocked task");
        var time = new ManualTimeProvider(Now);
        var worker = CreateWorker(new SupervisorState(time), time, new RecordingWorkSource());

        await worker.TickAsync();

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Equal(Now, agent.StateChangedAt);
    }

    [Fact]
    public async Task RunStartupAsync_ClearsAStaleErrorAgentBeforeTheFirstClaim()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Stopped);
        await SetAgentErrorAsync(graph.Agent.Id, "A blocked task");
        var time = new ManualTimeProvider(Now);
        var worker = CreateWorker(new SupervisorState(time), time, new RecordingWorkSource());

        await worker.RunStartupAsync();

        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Idle, agent.State);
        Assert.Null(agent.CurrentTask);
        Assert.Equal(Now, agent.StateChangedAt);
    }

    [Fact]
    public async Task RunPoolOnceAsync_DuringADeploymentDrain_ReportsDrainingWithoutWritesOrClaims()
    {
        // The pool path used to bypass the maintenance gate: it reconciled agent state, restarted
        // a queue-empty stopped loop and projected "idle" while a deploy was already draining.
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Stopped,
            taskStatus: WorkItemStatus.Ready);
        await SetAgentErrorAsync(graph.Agent.Id, "A blocked task");
        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var source = new RecordingWorkSource { Next = ClaimedWork(graph) };
        var executor = new RecordingRunExecutor();
        var gate = new MaintenanceGate();
        gate.BlockClaims();
        var worker = CreateWorker(
            state,
            time,
            source,
            executor: executor,
            maintenanceGate: gate);

        await worker.RunPoolOnceAsync();

        Assert.Equal("draining", state.Snapshot().Status);
        Assert.Equal(0, source.Calls);
        Assert.Empty(executor.Claims);

        // Reconciliation writes are skipped: the stale Error and its task are untouched.
        var agent = await ReadAgentAsync(graph.Agent.Id);
        Assert.Equal(AgentState.Error, agent.State);
        Assert.Equal("A blocked task", agent.CurrentTask);

        // Keep-alive does not override the deploy pause: the stopped loop stays stopped.
        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.AsNoTracking().SingleAsync();
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.Null(loop.StopReason);
    }

    [Fact]
    public async Task RunPoolOnceAsync_WakesTheElasticCapacitySchedulerBeforeTheRosterIsRead()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running);
        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var scheduler = new RecordingAutoBoostScheduler();
        var worker = CreateWorker(
            state,
            time,
            new RecordingWorkSource { Next = ClaimedWork(graph) },
            autoBoost: scheduler);

        await worker.RunPoolOnceAsync();

        // The pool pass is a supervisor wake: elastic roles must be staffed before the roster is
        // read, otherwise the newly claimable task waits for the next tick.
        Assert.Equal(1, scheduler.Calls);
    }

    [Fact]
    public async Task TickAsync_WakesTheElasticCapacityScheduler()
    {
        await SeedProjectWithLoopAsync(LoopStatus.Running);
        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var scheduler = new RecordingAutoBoostScheduler();
        var worker = CreateWorker(
            state,
            time,
            new RecordingWorkSource(),
            autoBoost: scheduler);

        await worker.TickAsync();

        Assert.Equal(1, scheduler.Calls);
    }

    [Fact]
    public async Task RunPoolOnceAsync_WithTheLease_ClaimsLikeASingleInstance()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running);
        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var lease = CreateLease(state, time, "single-instance");
        Assert.True(await lease.TryAcquireAsync());

        var source = new ScriptedWorkSource(call => call == 1 ? ClaimedWork(graph) : null);
        var executor = new RecordingRunExecutor();
        var worker = CreateWorker(state, time, source, executor: executor, lease: lease);

        await worker.RunPoolOnceAsync();

        Assert.Single(executor.Claims);
        Assert.Equal(graph.Task.Id, executor.Claims[0].Task.Id);
        Assert.True(state.Snapshot().Lease?.IsOwner);
    }

    [Fact]
    public async Task RunPoolOnceAsync_WithTheLease_SchedulesTheDueReview()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running);
        await SeedReviewTaskAsync(graph, Now.AddMinutes(-1));
        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var lease = CreateLease(state, time, "review-owner");
        Assert.True(await lease.TryAcquireAsync());

        var reviewGate = new NoOpReviewGate();
        var worker = CreateWorker(
            state,
            time,
            new ScriptedWorkSource(_ => null),
            reviewGate: reviewGate,
            lease: lease);

        await worker.RunPoolOnceAsync();

        Assert.True(reviewGate.Calls > 0);
    }

    [Fact]
    public async Task RunPoolOnceAsync_PassiveInstance_DoesNotClaimOrStopTheLoop()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running);
        var time = new ManualTimeProvider(Now);
        var ownerState = new SupervisorState(time);
        var passiveState = new SupervisorState(time);
        var ownerLease = CreateLease(ownerState, time, "owner-instance");
        var passiveLease = CreateLease(passiveState, time, "passive-instance");
        Assert.True(await ownerLease.TryAcquireAsync());
        Assert.False(await passiveLease.TryAcquireAsync());

        // A due review is present as well; the passive instance must not start that reviewer.
        await SeedReviewTaskAsync(graph, Now.AddMinutes(-1));
        var reviewGate = new NoOpReviewGate();
        var source = new ScriptedWorkSource(_ => ClaimedWork(graph));
        var executor = new RecordingRunExecutor();
        var worker = CreateWorker(
            passiveState,
            time,
            source,
            executor: executor,
            reviewGate: reviewGate,
            lease: passiveLease);

        await worker.RunPoolOnceAsync();

        Assert.Equal(0, source.Calls);
        Assert.Empty(executor.Claims);
        Assert.Equal(0, reviewGate.Calls);
        Assert.Equal("passive", passiveState.Snapshot().Status);
        Assert.False(passiveState.Snapshot().Lease?.IsOwner);
        Assert.Equal("owner-instance", passiveState.Snapshot().Lease?.OwnerId);

        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.AsNoTracking().SingleAsync();
        Assert.Equal(LoopStatus.Running, loop.Status);
    }

    [Fact]
    public async Task ExpiredLease_NewOwnerClaims_AndTheOldOwnerStopsScheduling()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running);
        var time = new ManualTimeProvider(Now);
        var oldState = new SupervisorState(time);
        var newState = new SupervisorState(time);
        var oldLease = CreateLease(oldState, time, "old-instance");
        var newLease = CreateLease(newState, time, "new-instance");
        Assert.True(await oldLease.TryAcquireAsync());

        await using (var db = Database.CreateDbContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "SupervisorLeases"
                SET "LeaseExpiresAt" = now() - interval '1 second'
                WHERE "Id" = {SupervisorLease.SingletonId}
                """);
        }

        Assert.False(await oldLease.RenewAsync());
        Assert.True(await newLease.TryAcquireAsync());

        var oldSource = new ScriptedWorkSource(_ => ClaimedWork(graph));
        var oldWorker = CreateWorker(
            oldState,
            time,
            oldSource,
            executor: new RecordingRunExecutor(),
            lease: oldLease);
        await oldWorker.RunPoolOnceAsync();
        Assert.Equal(0, oldSource.Calls);

        var newSource = new ScriptedWorkSource(call => call == 1 ? ClaimedWork(graph) : null);
        var newExecutor = new RecordingRunExecutor();
        var newWorker = CreateWorker(newState, time, newSource, executor: newExecutor, lease: newLease);
        await newWorker.RunPoolOnceAsync();

        Assert.Single(newExecutor.Claims);
        Assert.Equal(graph.Task.Id, newExecutor.Claims[0].Task.Id);
    }

    private SupervisorLeaseService CreateLease(
        SupervisorState state,
        TimeProvider time,
        string instanceId)
    {
        var options = Options.Create(new SupervisorOptions
        {
            WorkerId = WorkerId,
            SupervisorLeaseSeconds = 60,
            SupervisorLeaseRenewSeconds = 10
        });

        return new SupervisorLeaseService(
            Database.CreateFactory(),
            options,
            new AtriumInstance(time, instanceId),
            new SupervisorSignal(time),
            state,
            time,
            NullLogger<SupervisorLeaseService>.Instance);
    }

    private async Task SetAgentErrorAsync(Guid agentId, string currentTask)
    {
        await using var db = Database.CreateDbContext();
        var agent = await db.Agents.SingleAsync(candidate => candidate.Id == agentId);
        agent.State = AgentState.Error;
        agent.CurrentTask = currentTask;
        agent.StateChangedAt = Now.AddHours(-1);
        await db.SaveChangesAsync();
    }

    private async Task<AgentInstance> ReadAgentAsync(Guid agentId)
    {
        await using var db = Database.CreateDbContext();
        return await db.Agents.AsNoTracking().SingleAsync(agent => agent.Id == agentId);
    }

    private SupervisorWorker CreateWorker(
        SupervisorState state,
        TimeProvider time,
        IWorkSource source,
        SupervisorSignal? signal = null,
        SupervisorEvents? events = null,
        RecordingRunExecutor? executor = null,
        RecordingRunLifecycle? lifecycle = null,
        ITaskQueue? queue = null,
        SupervisorOptions? options = null,
        int capacity = 1,
        MaintenanceGate? maintenanceGate = null,
        IAutoBoostScheduler? autoBoost = null,
        IReviewGate? reviewGate = null,
        SupervisorLeaseService? lease = null)
    {
        var factory = Database.CreateFactory();
        // Existing burst tests assert the sequential one-shot behaviour; concurrency is covered
        // explicitly by SupervisorPoolTests and the roster-capacity tests.
        var supervisorOptions = Options.Create(options ?? new SupervisorOptions { WorkerId = WorkerId });
        var taskQueue = queue ?? new DapperTaskQueue(factory, time);
        var supervisorSignal = signal ?? new SupervisorSignal(time);
        var supervisorEvents = events ?? new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var loopStore = new ProjectLoopStore(factory, time);
        var loop = new SupervisorLoop(
            factory,
            loopStore,
            taskQueue,
            source,
            executor ?? new RecordingRunExecutor(),
            lifecycle ?? new RecordingRunLifecycle(),
            reviewGate ?? new NoOpReviewGate(),
            state,
            supervisorOptions,
            time,
            NullLogger<SupervisorLoop>.Instance,
            lease: lease);
        var recovery = new SupervisorRecovery(
            factory,
            taskQueue,
            state,
            supervisorEvents,
            time,
            NullLogger<SupervisorRecovery>.Instance);

        return new SupervisorWorker(
            loop,
            recovery,
            new SupervisorKeepAlive(factory, loopStore, time, NullLogger<SupervisorKeepAlive>.Instance),
            state,
            supervisorSignal,
            supervisorEvents,
            factory,
            new AgentStateReconciler(factory, time, NullLogger<AgentStateReconciler>.Instance),
            supervisorOptions,
            time,
            NullLogger<SupervisorWorker>.Instance,
            new FixedSupervisorCapacity(capacity),
            maintenanceGate,
            autoBoost: autoBoost,
            lease: lease);
    }

    private static WorkItem ClaimedWork(TaskGraph graph) =>
        new(graph.Task.Id, graph.Project.Id, graph.Task.Title, TestClaim.For(graph.Task));

    /// <summary>Returns one claim per project, so a multi-project tick is deterministic.</summary>
    private sealed class ProjectWorkSource(params (Guid ProjectId, WorkItem Work)[] items) : IWorkSource
    {
        public List<Guid> Calls { get; } = [];

        public Task<WorkItem?> TryGetNextAsync(
            Guid projectId,
            string workerId,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(projectId);
            var match = items.FirstOrDefault(item => item.ProjectId == projectId);
            return Task.FromResult<WorkItem?>(match.Work);
        }
    }

    private async Task<TaskGraph> SeedProjectWithLoopAsync(
        LoopStatus status,
        bool withActiveRun = false,
        WorkItemStatus taskStatus = WorkItemStatus.Done,
        DateTimeOffset? availableAt = null)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Task.Status = taskStatus;
        // The worker tests use a fixed manual clock; the row must be due on that clock, not wall time.
        graph.Task.CreatedAt = Now.AddMinutes(-5);
        graph.Task.AvailableAt = availableAt ?? Now.AddMinutes(-5);

        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = graph.Project.Id,
            Status = status,
            UpdatedAt = Now.AddHours(-1),
            UpdatedBy = ProjectLoopActors.Human
        });

        if (withActiveRun)
        {
            db.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running,
                StartedAt = Now.AddMinutes(-1)
            });
        }

        await db.SaveChangesAsync();
        return graph;
    }

    /// <summary>
    /// Seeds a Review task whose latest run succeeded. A future <paramref name="availableAt"/>
    /// makes the builder lane report the review wait without the review lane advancing it yet.
    /// </summary>
    private async Task<TaskItem> SeedReviewTaskAsync(TaskGraph graph, DateTimeOffset availableAt)
    {
        await using var db = Database.CreateDbContext();
        var task = new TaskItem
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = "review wait",
            Description = "review wait",
            AcceptanceCriteria = "review wait",
            Status = WorkItemStatus.Review,
            Priority = 1,
            Attempts = 1,
            MaxAttempts = 3,
            AvailableAt = availableAt,
            CreatedAt = Now.AddMinutes(-5)
        };
        db.TaskItems.Add(task);
        await db.SaveChangesAsync();

        db.Runs.Add(new Run
        {
            TaskId = task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            StartedAt = Now.AddMinutes(-10),
            EndedAt = Now.AddMinutes(-9)
        });
        await db.SaveChangesAsync();
        return task;
    }

    /// <summary>Counts the elastic-capacity passes a supervisor wake requests.</summary>
    private sealed class RecordingAutoBoostScheduler : IAutoBoostScheduler
    {
        public int Calls { get; private set; }

        public Task ReconcileAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }
}
