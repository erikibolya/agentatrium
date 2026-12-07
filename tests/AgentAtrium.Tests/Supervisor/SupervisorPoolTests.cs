using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// The bounded supervisor pool. A blocking executor proves that two roster agents let two distinct
/// ready tasks into the pipeline at once, one agent serialises them, the in-flight count never
/// exceeds the roster capacity, each task is claimed once with one review, and a QueueEmpty stop is
/// never written while a pipeline is still in flight. The worker reads the roster on each pool pass.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class SupervisorPoolTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string WorkerId = "pool-worker";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TwoAgents_StartTwoDistinctTasksBeforeEitherReturns()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        var source = new SwitchableWorkSource();
        var first = WorkFor(graph, "first");
        var second = WorkFor(graph, "second");
        source.Add(first, second);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var executor = new GatedRunExecutor();
        var lifecycle = new RecordingRunLifecycle { Result = ReviewPending() };
        var review = new BlockingReviewGate();
        var worker = CreateWorker(
            state,
            time,
            source,
            executor,
            lifecycle,
            review,
            new SupervisorOptions { WorkerId = WorkerId },
            capacity: 2);

        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);

        // Both pipelines are inside the executor before either is released.
        Assert.Equal(2, executor.StartedCount);
        Assert.Equal(2, executor.Claims.Count);
        Assert.Equal(2, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());
        Assert.Equal(2, executor.MaxConcurrent);

        var during = state.Snapshot();
        Assert.Equal(2, during.ActiveCount);
        Assert.Equal(2, during.ActiveTaskIds!.Count);
        Assert.Equal(2, during.Capacity);
        Assert.Equal("running", during.Status);

        await using (var db = Database.CreateDbContext())
        {
            var loop = await db.ProjectLoops.AsNoTracking().SingleAsync();
            Assert.Equal(LoopStatus.Running, loop.Status);
            Assert.Null(loop.StopReason);
        }

        executor.ReleaseAll();
        await review.Started.WaitAsync(WaitTimeout);
        Assert.Equal(1, review.Calls);

        // The first reviewer holds the only reviewer lane; a second session cannot start while it
        // is in flight. Releasing it lets the pool finish.
        review.Complete();
        await pool.WaitAsync(WaitTimeout);

        Assert.Equal(2, executor.Claims.Count);
    }

    [Fact]
    public async Task TwoSameRoleIdleAgents_ClaimEachTaskOnceBeforeEitherReturns()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        var ready = await AddReadyTasksAsync(graph, count: 2);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var factory = Database.CreateFactory();
        var queue = new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time);
        var executor = new GatedRunExecutor();
        var lifecycle = new RecordingRunLifecycle { Result = ReviewPending() };
        var review = new BlockingReviewGate();
        var worker = CreateWorker(
            state,
            time,
            new QueueWorkSource(queue, Options.Create(options)),
            executor,
            lifecycle,
            review,
            options,
            capacity: 2);

        var pool = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);

        Assert.Equal(2, executor.Claims.Count);
        Assert.Equal(2, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());

        // Two tasks of the same role overlap only because they use two distinct idle agents.
        Assert.Equal(2, executor.Claims.Select(claim => claim.ClaimedAgentId).Distinct().Count());
        Assert.All(executor.Claims, claim => Assert.NotNull(claim.ClaimedAgentId));
        Assert.All(
            executor.Claims,
            claim => Assert.Contains(ready, task => task.Id == claim.TaskId));

        await using (var db = Database.CreateDbContext())
        {
            var claimed = await db.TaskItems
                .AsNoTracking()
                .Where(task => ready.Select(row => row.Id).Contains(task.Id))
                .ToListAsync();

            Assert.Equal(2, claimed.Count);
            Assert.All(claimed, task =>
            {
                Assert.Equal(WorkItemStatus.Running, task.Status);
                Assert.Equal(1, task.Attempts);
                Assert.Equal(WorkerId, task.LeaseOwner);
                Assert.True(task.LeaseUntil > Now);
            });
        }

        executor.ReleaseAll();
        await review.Started.WaitAsync(WaitTimeout);
        Assert.Equal(1, review.Calls);
        review.Complete();
        await pool.WaitAsync(WaitTimeout);

        Assert.Equal(2, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());
    }

    [Fact]
    public async Task TwoAgents_WithAReviewCandidate_StartsTheReviewerWhileBothBuildersRun()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        await AddReadyTasksAsync(graph, count: 2);
        await AddReviewTaskAsync(graph);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var factory = Database.CreateFactory();
        var queue = new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time);
        var executor = new GatedRunExecutor();
        var lifecycle = new RecordingRunLifecycle { Result = ReviewPending() };
        var review = new BlockingReviewGate();
        var worker = CreateWorker(
            state,
            time,
            new QueueWorkSource(queue, Options.Create(options)),
            executor,
            lifecycle,
            review,
            options,
            capacity: 2);

        var pool = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        await review.Started.WaitAsync(WaitTimeout);

        Assert.Equal(2, executor.Claims.Count);
        Assert.Equal(1, review.Calls);

        executor.ReleaseAll();
        review.Complete();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task ReviewerInFlight_DoesNotStopAFreedBuilderSlotFromRefilling()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        await AddReviewTaskAsync(graph);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var executor = new GatedRunExecutor();
        var review = new BlockingReviewGate();
        var source = new SwitchableWorkSource();
        source.Add(WorkFor(graph, "one"), WorkFor(graph, "two"), WorkFor(graph, "three"));
        var worker = CreateWorker(
            state,
            time,
            source,
            executor,
            new RecordingRunLifecycle { Result = ReviewPending() },
            review,
            options,
            capacity: 2);

        var pool = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        await review.Started.WaitAsync(WaitTimeout);
        Assert.Equal(1, review.Calls);

        // The reviewer holds the reserved lane while both builder slots run. Releasing one builder
        // must refill a builder slot, not stay idle because the reviewer counts as in flight.
        executor.ReleaseNext();
        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);

        Assert.Equal(3, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());
        Assert.Equal(1, review.Calls);

        executor.ReleaseAll();
        review.Complete();
        await pool.WaitAsync(WaitTimeout);

        Assert.Equal(3, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());
    }

    [Fact]
    public async Task SingleAgent_SerialisesTwoReadyTasks()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        var source = new SwitchableWorkSource();
        source.Add(WorkFor(graph, "first"), WorkFor(graph, "second"));

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var executor = new GatedRunExecutor();
        var worker = CreateWorker(
            state,
            time,
            source,
            executor,
            new RecordingRunLifecycle { Result = ReviewPending() },
            new RecordingReviewGate(),
            new SupervisorOptions { WorkerId = WorkerId });

        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);
        await Task.Delay(100);
        Assert.Equal(1, executor.StartedCount);
        Assert.Equal(1, executor.MaxConcurrent);
        Assert.Equal(1, state.Snapshot().ActiveCount);

        executor.ReleaseNext();
        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        Assert.Equal(1, executor.MaxConcurrent);
        await Task.Delay(100);
        Assert.Equal(2, executor.StartedCount);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);

        Assert.Equal(1, executor.MaxConcurrent);
        Assert.Equal(2, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());
    }

    [Fact]
    public async Task ThreeReadyTasks_NeverExceedTheTwoAgentCapacity_AndEachRunsOnce()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        var source = new SwitchableWorkSource();
        source.Add(
            WorkFor(graph, "one"),
            WorkFor(graph, "two"),
            WorkFor(graph, "three"));

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var executor = new GatedRunExecutor();
        var lifecycle = new RecordingRunLifecycle { Result = ReviewPending() };
        var review = new RecordingReviewGate();
        var worker = CreateWorker(
            state,
            time,
            source,
            executor,
            lifecycle,
            review,
            new SupervisorOptions { WorkerId = WorkerId },
            capacity: 2);

        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        Assert.Equal(2, state.Snapshot().ActiveCount);
        Assert.True(executor.MaxConcurrent <= 2);

        executor.ReleaseNext();
        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);

        Assert.True(executor.MaxConcurrent <= 2);
        Assert.Equal(3, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());
        Assert.Equal(3, executor.Claims.Count);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);

        Assert.True(executor.MaxConcurrent <= 2);
        Assert.Equal(3, lifecycle.Calls.Count);
        Assert.Equal(3, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());
    }

    [Fact]
    public async Task NoQueueEmptyStop_WhileAPipelineIsInFlight()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        var source = new SwitchableWorkSource();
        source.Add(WorkFor(graph, "only"));

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var executor = new GatedRunExecutor();
        var worker = CreateWorker(
            state,
            time,
            source,
            executor,
            new RecordingRunLifecycle { Result = ReviewPending() },
            new RecordingReviewGate(),
            new SupervisorOptions { WorkerId = WorkerId },
            capacity: 2);

        var pool = worker.RunPoolOnceAsync();

        await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);

        // The second initial pipeline has already seen an empty claim source; the first pipeline
        // is still in flight, so the loop must stay Running instead of writing QueueEmpty.
        await using (var db = Database.CreateDbContext())
        {
            var loop = await db.ProjectLoops.AsNoTracking().SingleAsync();
            Assert.Equal(LoopStatus.Running, loop.Status);
            Assert.Null(loop.StopReason);
        }

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);

        await using var verify = Database.CreateDbContext();
        var stopped = await verify.ProjectLoops.AsNoTracking().SingleAsync();
        Assert.Equal(LoopStatus.Stopped, stopped.Status);
        Assert.Equal(LoopStopReason.QueueEmpty, stopped.StopReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PauseOrStop_LetsAnInFlightRunFinishWithoutASecondClaim(bool stop)
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        var source = new SwitchableWorkSource();
        source.Add(WorkFor(graph, "in-flight"));

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var executor = new GatedRunExecutor();
        var lifecycle = new RecordingRunLifecycle { Result = ReviewPending() };
        var review = new RecordingReviewGate();
        var worker = CreateWorker(
            state,
            time,
            source,
            executor,
            lifecycle,
            review,
            new SupervisorOptions { WorkerId = WorkerId },
            capacity: 2);

        var pool = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);

        var store = new ProjectLoopStore(Database.CreateFactory(), time);
        var change = stop
            ? await store.StopAsync(graph.Project.Id, ProjectLoopActors.Human, "test stop.", Now)
            : await store.PauseAsync(graph.Project.Id, ProjectLoopActors.Human, Now);
        Assert.True(change.Succeeded, change.Outcome.ToString());

        // Releasing the in-flight pipeline after the human action must not cancel it; it runs the
        // lifecycle and review against the same lease, and the worker does not claim again.
        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);

        Assert.Single(executor.Claims);
        Assert.Single(lifecycle.Calls);
        Assert.Single(review.Calls);
        Assert.Equal(Now.AddMinutes(10), executor.Claims[0].LeaseUntil);

        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.AsNoTracking().SingleAsync();
        Assert.Equal(stop ? LoopStatus.Stopped : LoopStatus.Paused, loop.Status);
    }

    [Fact]
    public async Task Worker_ReadsTheRosterCapacityOnEveryPoolPass_WithoutARestart()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        var source = new SwitchableWorkSource();
        source.Add(WorkFor(graph, "first"), WorkFor(graph, "second"));

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var capacity = new FixedSupervisorCapacity(1);
        var executor = new GatedRunExecutor();
        var worker = CreateWorker(
            state,
            time,
            source,
            executor,
            new RecordingRunLifecycle { Result = ReviewPending() },
            new RecordingReviewGate(),
            new SupervisorOptions { WorkerId = WorkerId },
            capacitySource: capacity);

        var firstPass = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);
        await Task.Delay(100);
        Assert.Equal(1, executor.StartedCount);
        executor.ReleaseAll();
        await firstPass.WaitAsync(WaitTimeout);

        // Hire another agent: the same worker/provider reads the wider roster on the next wake.
        capacity.Capacity = 2;
        var loopStore = new ProjectLoopStore(Database.CreateFactory(), time);
        var restarted = await loopStore.StartAsync(graph.Project.Id, ProjectLoopActors.Human, time.GetUtcNow());
        Assert.True(restarted.Succeeded, restarted.Outcome.ToString());

        executor.Hold();
        executor.ResetConcurrencyObservation();
        source.Add(WorkFor(graph, "third"), WorkFor(graph, "fourth"));
        var secondPass = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);
        await executor.WaitForStartedAsync(4).WaitAsync(WaitTimeout);

        Assert.Equal(2, executor.MaxConcurrent);
        Assert.Equal(2, state.Snapshot().Capacity);
        executor.ReleaseAll();
        await secondPass.WaitAsync(WaitTimeout);
    }

    private SupervisorWorker CreateWorker(
        SupervisorState state,
        TimeProvider time,
        IWorkSource source,
        IRunExecutor executor,
        IRunLifecycle lifecycle,
        IReviewGate reviewGate,
        SupervisorOptions options,
        int capacity = 1,
        FixedSupervisorCapacity? capacitySource = null)
    {
        var factory = Database.CreateFactory();
        var supervisorOptions = Options.Create(options);
        var coordinator = new SupervisorRunCoordinator(state);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var queue = new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time);
        var loop = new SupervisorLoop(
            factory,
            new ProjectLoopStore(factory, time),
            queue,
            source,
            executor,
            lifecycle,
            reviewGate,
            state,
            supervisorOptions,
            time,
            NullLogger<SupervisorLoop>.Instance,
            coordinator);
        var recovery = new SupervisorRecovery(
            factory,
            queue,
            state,
            events,
            time,
            NullLogger<SupervisorRecovery>.Instance);
        var keepAlive = new SupervisorKeepAlive(
            factory,
            new ProjectLoopStore(factory, time),
            time,
            NullLogger<SupervisorKeepAlive>.Instance);

        return new SupervisorWorker(
            loop,
            recovery,
            keepAlive,
            state,
            new SupervisorSignal(time),
            events,
            factory,
            new AgentStateReconciler(factory, time, NullLogger<AgentStateReconciler>.Instance),
            supervisorOptions,
            time,
            NullLogger<SupervisorWorker>.Instance,
            capacitySource ?? new FixedSupervisorCapacity(capacity));
    }

    private static RunLifecycleResult ReviewPending() => new()
    {
        Action = RunLifecycleAction.ReviewPending,
        FromStatus = WorkItemStatus.Running,
        ToStatus = WorkItemStatus.Review
    };

    private static WorkItem WorkFor(TaskGraph graph, string title)
    {
        var task = new TaskItem
        {
            Id = Guid.NewGuid(),
            ProjectId = graph.Project.Id,
            Title = $"pool {title}",
            Status = WorkItemStatus.Running
        };

        return new WorkItem(
            task.Id,
            graph.Project.Id,
            task.Title,
            new TaskClaim(task, 1, WorkerId, Now.AddMinutes(10)));
    }

    private async Task<TaskGraph> SeedGraphAsync(LoopStatus status)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Task.Status = WorkItemStatus.Done;

        // Pool tests use two slots; the real queue reserves one agent per claim.
        db.Agents.Add(new AgentInstance
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            DisplayName = "Pool Spare",
            Initials = "PS",
            Color = "#ffffff",
            DeskIndex = 1
        });

        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = graph.Project.Id,
            Status = status,
            StartedAt = Now.AddHours(-1),
            DeadlineAt = Now.AddHours(1),
            UpdatedAt = Now.AddMinutes(-1),
            UpdatedBy = ProjectLoopActors.Human
        });

        await db.SaveChangesAsync();
        return graph;
    }

    private async Task<IReadOnlyList<TaskItem>> AddReadyTasksAsync(TaskGraph graph, int count)
    {
        await using var db = Database.CreateDbContext();
        var tasks = new List<TaskItem>();

        for (var index = 0; index < count; index++)
        {
            tasks.Add(new TaskItem
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                Title = $"ready-pool-{index}",
                Description = "pool test",
                AcceptanceCriteria = "pool test",
                Status = WorkItemStatus.Ready,
                Attempts = 0,
                MaxAttempts = 3,
                AvailableAt = Now.AddMinutes(-5),
                CreatedAt = Now.AddMinutes(-5).AddSeconds(index)
            });
        }

        db.TaskItems.AddRange(tasks);
        await db.SaveChangesAsync();
        return tasks;
    }

    private async Task AddReviewTaskAsync(TaskGraph graph)
    {
        await using var db = Database.CreateDbContext();
        var task = new TaskItem
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = "review-pool",
            Description = "pool review test",
            AcceptanceCriteria = "pool review test",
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
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            StartedAt = Now.AddMinutes(-10),
            EndedAt = Now.AddMinutes(-9)
        });
        await db.SaveChangesAsync();
    }

    private sealed class SwitchableWorkSource : IWorkSource
    {
        private readonly object _gate = new();
        private readonly Queue<WorkItem> _items = new();
        private int _calls;

        public void Add(params WorkItem[] items)
        {
            lock (_gate)
            {
                foreach (var item in items)
                {
                    _items.Enqueue(item);
                }
            }
        }

        public Task<WorkItem?> TryGetNextAsync(
            Guid projectId,
            string workerId,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);

            lock (_gate)
            {
                return Task.FromResult(_items.Count > 0 ? _items.Dequeue() : null);
            }
        }
    }
}
