using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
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
[Collection(DatabaseCollectionB.Name)]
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
        var lifecycle = new ReviewPendingLifecycle(factory);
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
    public async Task DueReviewsInTwoProjects_RotateTheSingleReviewerLane()
    {
        var alpha = await SeedGraphAsync(
            LoopStatus.Running,
            spareAgents: 0,
            createdAt: Now.AddMinutes(-3));
        var beta = await SeedGraphAsync(
            LoopStatus.Running,
            spareAgents: 0,
            createdAt: Now.AddMinutes(-2));
        var alphaFirst = await AddReviewTaskAsync(
            alpha,
            "alpha-review-1",
            createdAt: Now.AddMinutes(-10));
        var alphaSecond = await AddReviewTaskAsync(
            alpha,
            "alpha-review-2",
            createdAt: Now.AddMinutes(-9));
        var betaReview = await AddReviewTaskAsync(
            beta,
            "beta-review",
            createdAt: Now.AddMinutes(-8));

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var review = new BlockingReviewGate();
        var worker = CreateWorker(
            state,
            time,
            new SwitchableWorkSource(),
            new GatedRunExecutor(),
            new RecordingRunLifecycle { Result = ReviewPending() },
            review,
            new SupervisorOptions { WorkerId = WorkerId });

        var pool = worker.RunPoolOnceAsync();

        // Alpha is the oldest project and has the oldest review, so it takes the first slot.
        await review.Started.WaitAsync(WaitTimeout);
        Assert.Equal(alphaFirst.Id, Assert.Single(review.StartedTaskIds));

        // Release the lane. Alpha still has a second due review, but the rotation must serve beta
        // before alpha reviews again; otherwise alpha's backlog owns the only reviewer forever.
        review.Complete();
        await pool.WaitAsync(WaitTimeout);

        var started = review.StartedTaskIds;
        Assert.True(started.Count >= 2, "The reviewer lane did not serve a second review.");
        Assert.Equal(alphaFirst.Id, started[0]);
        Assert.Equal(betaReview.Id, started[1]);
        Assert.DoesNotContain(alphaSecond.Id, started);

        // The fake gate records no decision, so both alpha rows are still due: beta was served
        // while alpha stayed backlogged, not because alpha had nothing left to review.
        await using var db = Database.CreateDbContext();
        Assert.Equal(
            2,
            await db.TaskItems.AsNoTracking().CountAsync(task =>
                (task.Id == alphaFirst.Id || task.Id == alphaSecond.Id) &&
                task.Status == WorkItemStatus.Review));
    }

    [Fact]
    public async Task PendingReviewFromTheLastProject_DoesNotStarveAnotherProjectsDueReview()
    {
        var alpha = await SeedGraphAsync(
            LoopStatus.Running,
            spareAgents: 1,
            createdAt: Now.AddMinutes(-3));
        var beta = await SeedGraphAsync(
            LoopStatus.Running,
            spareAgents: 0,
            createdAt: Now.AddMinutes(-2));
        var betaReview = await AddReviewTaskAsync(
            beta,
            "beta-due-review",
            createdAt: Now.AddMinutes(-8));
        var ready = await AddReadyTasksAsync(alpha, count: 2);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var factory = Database.CreateFactory();
        var queue = new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time);
        var executor = new GatedRunExecutor();
        var bothBuildersApplied = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = 0;
        var lifecycle = new ReviewPendingLifecycle(
            factory,
            _ =>
            {
                if (Interlocked.Increment(ref applied) >= 2)
                {
                    bothBuildersApplied.TrySetResult();
                }
            });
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

        // Beta has no builders, so its due review takes the free lane while alpha's two builders
        // run. Only one reviewer session may be in flight.
        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        await review.Started.WaitAsync(WaitTimeout);
        Assert.Equal(betaReview.Id, Assert.Single(review.StartedTaskIds));

        // Both alpha builders complete while beta's review still holds the lane, so their completed
        // runs queue behind the busy reviewer. The queued project is now the one that reviewed
        // last (beta), which is exactly the monopoly the rotation must break.
        executor.ReleaseAll();
        await bothBuildersApplied.Task.WaitAsync(WaitTimeout);

        review.Complete();
        await pool.WaitAsync(WaitTimeout);

        var started = review.StartedTaskIds;
        Assert.Equal(betaReview.Id, started[0]);

        var alphaTaskIds = ready.Select(task => task.Id).ToHashSet();
        var alphaPositions = Enumerable.Range(0, started.Count)
            .Where(index => alphaTaskIds.Contains(started[index]))
            .Take(2)
            .ToArray();
        Assert.Equal(2, alphaPositions.Length);

        // A beta review is served between alpha's two queued reviews: the project that reviewed
        // last cannot drain its own backlog while another running project is due.
        var between = started
            .Skip(alphaPositions[0] + 1)
            .Take(alphaPositions[1] - alphaPositions[0] - 1);
        Assert.Contains(betaReview.Id, between);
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
    public async Task LongRun_DoesNotExcludeProjectFromRefillingAFreedSlot()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        var longWork = WorkFor(graph, "long");
        var nextWork = WorkFor(graph, "next");
        var calls = 0;
        var source = new ScriptedWorkSource(_ => Interlocked.Increment(ref calls) switch
        {
            1 => longWork,
            3 => nextWork,
            _ => null
        });

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var executor = new GatedRunExecutor();
        var lifecycle = new RecordingRunLifecycle();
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

        // The first pipeline is the long run and blocks in the executor. The second source call
        // returns null (NoWork) and completes while the long run is still in flight. The freed
        // slot must probe again and start `next` before the long run is released.
        await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);
        await source.WaitForCallsAsync(3).WaitAsync(WaitTimeout);
        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);

        Assert.Equal(2, executor.StartedCount);
        Assert.Contains(executor.Claims, claim => claim.TaskId == longWork.TaskId);
        Assert.Contains(executor.Claims, claim => claim.TaskId == nextWork.TaskId);
        Assert.Equal(2, executor.MaxConcurrent);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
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

    [Fact]
    public async Task EmptyProject_StopsQueueEmpty_WhileAnotherProjectsRunIsInFlight()
    {
        // Regression for S20: the empty project must stop on its own empty queue even when another
        // project's pipeline is still in flight. The global count is the pool/status count only;
        // the QueueEmpty decision is scoped to the project that made it.
        var empty = await SeedGraphAsync(LoopStatus.Running, spareAgents: 0);
        var busy = await SeedGraphAsync(LoopStatus.Running, spareAgents: 0);
        var ready = Assert.Single(await AddReadyTasksAsync(busy, count: 1));

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var factory = Database.CreateFactory();
        var queue = new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time);
        var coordinator = new SupervisorRunCoordinator(state);

        // Register the busy project's claim before the pass, exactly as a pipeline that is already
        // in flight would hold it. The worker's own claim for the same attempt is the same exact
        // identity, so its registration is idempotent.
        coordinator.Register(TestClaim.For(ready, owner: WorkerId));

        var executor = new GatedRunExecutor();
        var worker = CreateWorker(
            state,
            time,
            new QueueWorkSource(queue, Options.Create(options)),
            executor,
            new RecordingRunLifecycle { Result = ReviewPending() },
            new RecordingReviewGate(),
            options,
            capacity: 2,
            coordinator: coordinator);

        var pool = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);

        Assert.Equal(1, coordinator.ActiveCount(busy.Project.Id));
        Assert.Equal(0, coordinator.ActiveCount(empty.Project.Id));
        Assert.Equal(1, coordinator.ActiveCount());

        // The busy project is blocked; let the empty project's parallel tick finish and write its
        // own stop without waiting for the busy run to end.
        await WaitForLoopStatusAsync(empty.Project.Id, LoopStatus.Stopped);

        await using (var db = Database.CreateDbContext())
        {
            var emptyLoop = await db.ProjectLoops.AsNoTracking()
                .SingleAsync(row => row.ProjectId == empty.Project.Id);
            Assert.Equal(LoopStatus.Stopped, emptyLoop.Status);
            Assert.Equal(LoopStopReason.QueueEmpty, emptyLoop.StopReason);

            var busyLoop = await db.ProjectLoops.AsNoTracking()
                .SingleAsync(row => row.ProjectId == busy.Project.Id);
            Assert.Equal(LoopStatus.Running, busyLoop.Status);
            Assert.Null(busyLoop.StopReason);
        }

        Assert.Equal(1, executor.StartedCount);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
        Assert.Equal(0, coordinator.ActiveCount());
    }

    [Fact]
    public async Task LeaseExpiredAndRequeuedWhileTheOldPipelineRuns_KeepsTheNewClaimActiveAndNeverStopsQueueEmpty()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        var ready = await AddReadyTasksAsync(graph, count: 1);
        var task = Assert.Single(ready);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var factory = Database.CreateFactory();
        var queue = new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time);
        var executor = new GatedRunExecutor();
        var coordinator = new SupervisorRunCoordinator(state);
        var loop = new SupervisorLoop(
            factory,
            new ProjectLoopStore(factory, time),
            queue,
            new QueueWorkSource(queue, Options.Create(options)),
            executor,
            new RecordingRunLifecycle
            {
                Result = new RunLifecycleResult
                {
                    Action = RunLifecycleAction.Completed,
                    FromStatus = WorkItemStatus.Running,
                    ToStatus = WorkItemStatus.Done
                }
            },
            new NoOpReviewGate(),
            state,
            Options.Create(options),
            time,
            NullLogger<SupervisorLoop>.Instance,
            coordinator);

        // The pool may hold both the old and the new pipeline while the recovery window is open.
        coordinator.SetCapacity(3);

        // The first pipeline claims attempt 1 and blocks inside the executor. It is still alive when
        // the lease expires.
        var oldPipeline = loop.ExecuteBuilderOnceAsync(graph.Project.Id);
        await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);
        var oldClaim = Assert.Single(executor.Claims);
        Assert.Equal(1, oldClaim.Attempt);

        // Force the real lease-expiry path: recovery requeues the task with the infrastructure
        // backoff while the old pipeline still holds the old claim.
        time.Advance(TimeSpan.FromMinutes(6));
        var recovered = await queue.RecoverExpiredAsync(graph.Project.Id, time.GetUtcNow());
        Assert.Equal(1, recovered);
        time.Advance(TimeSpan.FromSeconds(31));

        // The queue reclaims the same task as attempt 2. Both pipelines are now registered.
        var newPipeline = loop.ExecuteBuilderOnceAsync(graph.Project.Id);
        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        var newClaim = executor.Claims.Single(claim => claim.Attempt == 2);
        Assert.Equal(task.Id, newClaim.TaskId);
        Assert.Equal(2, coordinator.ActiveCount());

        // Release only the old pipeline. Its completion removes the old claim; the new claim must
        // stay registered and keep the task in the state projection.
        executor.ReleaseNext();
        await oldPipeline.WaitAsync(WaitTimeout);

        Assert.Equal(1, coordinator.ActiveCount());
        Assert.True(coordinator.HasInFlight());
        Assert.Equal(task.Id, Assert.Single(coordinator.ActiveTaskIds));
        var active = state.Snapshot();
        Assert.Equal(1, active.ActiveCount);
        Assert.Equal("running", active.Status);

        // A no-work tick now runs while the new pipeline is still alive. It must report a wait and
        // keep the loop Running. Keyed by the task id, the old completion removed the shared entry
        // and this tick wrote a premature QueueEmpty stop.
        var noWork = await loop.ExecuteBuilderOnceAsync(graph.Project.Id);
        Assert.Equal(LoopOutcomeKind.NoWork, noWork.Kind);

        await using (var db = Database.CreateDbContext())
        {
            var loopRow = await db.ProjectLoops.AsNoTracking().SingleAsync();
            Assert.Equal(LoopStatus.Running, loopRow.Status);
            Assert.Null(loopRow.StopReason);
            Assert.Null(loopRow.StopDetail);
        }

        executor.ReleaseAll();
        await newPipeline.WaitAsync(WaitTimeout);

        Assert.Equal(0, coordinator.ActiveCount());
        Assert.False(coordinator.HasInFlight());
        Assert.Equal(0, state.Snapshot().ActiveCount);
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

    [Fact]
    public async Task HireDuringAPass_StartsAThirdSameRoleClaimWhileTwoBuildersRun()
    {
        // Three same-role agents, but the pool starts with the two-agent width. The hire below
        // widens the running pass; it must not wait for one of the two builders to finish.
        var graph = await SeedGraphAsync(LoopStatus.Running, spareAgents: 2);
        var ready = await AddReadyTasksAsync(graph, count: 3);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var factory = Database.CreateFactory();
        var queue = new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time);
        var executor = new GatedRunExecutor();
        var capacity = new FixedSupervisorCapacity(2);
        var worker = CreateWorker(
            state,
            time,
            new QueueWorkSource(queue, Options.Create(options)),
            executor,
            new RecordingRunLifecycle { Result = ReviewPending() },
            new RecordingReviewGate(),
            options,
            capacitySource: capacity);

        var pool = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        Assert.Equal(2, executor.MaxConcurrent);
        Assert.Equal(2, state.Snapshot().Capacity);

        // The hire persists a third agent. While the pool is busy it re-reads the roster on the
        // refresh interval, so the third slot opens in the same pass rather than after a builder
        // finally returns.
        capacity.Capacity = 3;
        await time.WaitForTimersAsync(1).WaitAsync(WaitTimeout);
        time.Advance(SupervisorWorker.CapacityRefreshInterval);

        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);

        Assert.Equal(3, executor.MaxConcurrent);
        Assert.Equal(3, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());
        Assert.Equal(3, executor.Claims.Select(claim => claim.ClaimedAgentId).Distinct().Count());
        Assert.All(executor.Claims, claim => Assert.Contains(ready, task => task.Id == claim.TaskId));
        Assert.Equal(3, state.Snapshot().Capacity);
        Assert.Equal(3, state.Snapshot().ActiveCount);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task HireThroughTheSettingsService_WidensTheRunningPoolWithinTheSamePass()
    {
        // One agent, one running task. The hire below goes through the real settings service, so
        // the persisted roster row and the signal are exactly what the UI produces.
        var graph = await SeedGraphAsync(LoopStatus.Running, spareAgents: 0);
        var ready = await AddReadyTasksAsync(graph, count: 2);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var factory = Database.CreateFactory();
        var queue = new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time);
        var executor = new GatedRunExecutor();
        var signal = new SupervisorSignal(time);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var worker = CreateWorker(
            state,
            time,
            new QueueWorkSource(queue, Options.Create(options)),
            executor,
            new RecordingRunLifecycle { Result = ReviewPending() },
            new RecordingReviewGate(),
            options,
            capacitySource: new RosterSupervisorCapacity(factory),
            signal: signal);

        var pool = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);
        Assert.Equal(1, executor.MaxConcurrent);
        Assert.Equal(1, state.Snapshot().Capacity);

        var settings = new ProjectSettingsService(
            factory,
            signal,
            events,
            Options.Create(options),
            time);
        var hired = await settings.HireAgentAsync(
            graph.Project.Id,
            new HireAgentInput
            {
                RoleId = graph.Role.Id,
                DisplayName = "Second Builder",
                Avatar = "ember"
            });

        Assert.True(hired.Succeeded, hired.Error);
        Assert.Equal(2, hired.Settings!.Agents.Count);

        // The same worker pass re-reads the roster on the refresh interval, claims the second task
        // with the new agent and overlaps the two runs. Nothing restarts and no concurrency
        // setting is written.
        await time.WaitForTimersAsync(1).WaitAsync(WaitTimeout);
        time.Advance(SupervisorWorker.CapacityRefreshInterval);
        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);

        Assert.Equal(2, executor.MaxConcurrent);
        Assert.Equal(2, state.Snapshot().Capacity);
        Assert.Equal(2, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());
        Assert.Equal(2, executor.Claims.Select(claim => claim.ClaimedAgentId).Distinct().Count());
        Assert.All(executor.Claims, claim => Assert.Contains(ready, task => task.Id == claim.TaskId));

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task ZeroAgentRunningProject_ReportsWaitingForRoleWithoutClaiming_AndAHireMakesTheTaskClaimable()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running, spareAgents: 0);
        var ready = Assert.Single(await AddReadyTasksAsync(graph, count: 1));
        await RemoveAgentsAsync(graph);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var factory = Database.CreateFactory();
        var queue = new CountingTaskQueue(new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time));
        var executor = new RecordingRunExecutor();
        var worker = CreateWorker(
            state,
            time,
            new QueueWorkSource(queue, Options.Create(options)),
            executor,
            new RecordingRunLifecycle(),
            new RecordingReviewGate(),
            options,
            capacitySource: new RosterSupervisorCapacity(factory),
            queue: queue);

        // The roster has no usable agent, so the normal builder allocation is zero and no pipeline
        // would run. The dry diagnostic still evaluates the loop and reports the missing role.
        await worker.RunPoolOnceAsync();

        Assert.Empty(executor.Claims);
        Assert.Equal(1, queue.UnstaffedCalls);
        var waiting = state.Snapshot();
        Assert.Equal("waiting for role", waiting.Status);
        Assert.Equal(0, waiting.ActiveCount);

        await using (var db = Database.CreateDbContext())
        {
            var loop = await db.ProjectLoops.AsNoTracking().SingleAsync();
            Assert.Equal(LoopStatus.Running, loop.Status);
            Assert.Null(loop.StopReason);

            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == ready.Id);
            Assert.Equal(WorkItemStatus.Ready, task.Status);
            Assert.Equal(0, task.Attempts);
            Assert.Null(task.LeaseOwner);
        }

        // A hire turns the project's usable capacity positive. The next pass uses the normal builder
        // lane and claims the same Ready task; no restart or signal is required in this test.
        await HireAgentAsync(graph);
        await worker.RunPoolOnceAsync();

        var claim = Assert.Single(executor.Claims);
        Assert.Equal(ready.Id, claim.TaskId);
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == ready.Id);
            Assert.Equal(WorkItemStatus.Running, task.Status);
            Assert.Equal(1, task.Attempts);
            Assert.Equal(WorkerId, task.LeaseOwner);
        }
    }

    [Fact]
    public async Task ZeroAgentRunningProject_WithAnExpiredDeadline_StopsTheLoopWithoutClaiming()
    {
        var graph = await SeedGraphAsync(
            LoopStatus.Running,
            spareAgents: 0,
            deadlineAt: Now.AddMinutes(-1));
        var ready = Assert.Single(await AddReadyTasksAsync(graph, count: 1));
        await RemoveAgentsAsync(graph);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var factory = Database.CreateFactory();
        var queue = new CountingTaskQueue(new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time));
        var source = new RecordingWorkSource
        {
            // Would produce RanTask if the diagnostic wrongly claimed work.
            Next = new WorkItem(ready.Id, graph.Project.Id, ready.Title)
        };
        var executor = new RecordingRunExecutor();
        var worker = CreateWorker(
            state,
            time,
            source,
            executor,
            new RecordingRunLifecycle(),
            new RecordingReviewGate(),
            options,
            capacitySource: new RosterSupervisorCapacity(factory),
            queue: queue);

        await worker.RunPoolOnceAsync();

        Assert.Equal(0, source.Calls);
        Assert.Empty(executor.Claims);
        Assert.Equal(0, queue.UnstaffedCalls);

        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.AsNoTracking().SingleAsync();
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.Equal(LoopStopReason.Deadline, loop.StopReason);

        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == ready.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(0, task.Attempts);
        Assert.Null(task.LeaseOwner);
        Assert.StartsWith("stopped", state.Snapshot().Status);
    }

    [Fact]
    public async Task ZeroAgentDiagnostic_IsRateLimitedBetweenPoolPasses()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running, spareAgents: 0);
        await AddReadyTasksAsync(graph, count: 1);
        await RemoveAgentsAsync(graph);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var factory = Database.CreateFactory();
        var queue = new CountingTaskQueue(new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time));
        var worker = CreateWorker(
            state,
            time,
            new QueueWorkSource(queue, Options.Create(options)),
            new RecordingRunExecutor(),
            new RecordingRunLifecycle(),
            new RecordingReviewGate(),
            options,
            capacitySource: new RosterSupervisorCapacity(factory),
            queue: queue);

        await worker.RunPoolOnceAsync();
        Assert.Equal(1, queue.UnstaffedCalls);
        Assert.Equal("waiting for role", state.Snapshot().Status);

        // A second wake inside the interval must neither repeat the stop-gate/unstaffed query nor
        // overwrite the waiting-for-role status with idle.
        await worker.RunPoolOnceAsync();
        Assert.Equal(1, queue.UnstaffedCalls);
        Assert.Equal("waiting for role", state.Snapshot().Status);

        // Once the interval elapses the diagnostic runs again and refreshes the same typed wait.
        time.Advance(SupervisorWorker.StaffingDiagnosticInterval);
        await worker.RunPoolOnceAsync();
        Assert.Equal(2, queue.UnstaffedCalls);
        Assert.Equal("waiting for role", state.Snapshot().Status);
    }

    [Fact]
    public async Task RunningProjectWithAnAgent_StillUsesTheNormalBuilderLane()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running, spareAgents: 0);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var factory = Database.CreateFactory();
        var queue = new CountingTaskQueue(new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time));
        var source = new RecordingWorkSource();
        var executor = new RecordingRunExecutor();
        var worker = CreateWorker(
            state,
            time,
            source,
            executor,
            new RecordingRunLifecycle(),
            new RecordingReviewGate(),
            options,
            capacitySource: new RosterSupervisorCapacity(factory),
            queue: queue);

        // With one usable agent the builder pipeline owns the pass. It asks the work source once
        // and writes the normal QueueEmpty stop; no dry diagnostic substitutes for it.
        await worker.RunPoolOnceAsync();

        Assert.Equal(1, source.Calls);
        Assert.Empty(executor.Claims);

        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.AsNoTracking().SingleAsync();
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.Equal(LoopStopReason.QueueEmpty, loop.StopReason);
        Assert.Equal("stopped (QueueEmpty)", state.Snapshot().Status);
    }

    [Fact]
    public async Task ReviewPending_ReleasesTheBuilderSlotBeforeTheReviewBlocks()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        await AddReadyTasksAsync(graph, count: 3);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var factory = Database.CreateFactory();
        var queue = new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time);
        var executor = new GatedRunExecutor();
        var lifecycle = new ReviewPendingLifecycle(factory);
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

        // Two builders start; the third Ready task waits for a builder slot.
        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        Assert.Equal(2, executor.Claims.Count);
        Assert.Equal(2, executor.MaxConcurrent);

        // Complete one builder. Its lifecycle leaves the task in Review, and the reviewer starts
        // in the reserved lane rather than inside the builder pipeline.
        executor.ReleaseNext();
        await review.Started.WaitAsync(WaitTimeout);
        Assert.Equal(1, review.Calls);

        // The freed builder slot is refilled while the review is still blocked. With capacity 2 an
        // inline reviewer would leave only one builder running and this third task would wait; the
        // reviewer must not consume a builder slot.
        await executor.WaitForStartedAsync(3).WaitAsync(WaitTimeout);

        Assert.Equal(1, review.Calls);
        Assert.Equal(3, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());
        Assert.Equal(2, executor.MaxConcurrent);
        Assert.Equal(3, executor.StartedCount);

        // Releasing the review lets the reviewer and the remaining builders finish.
        review.Complete();
        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);

        // Every completed builder run reached Review exactly once and was reviewed exactly once;
        // no builder was re-claimed to run its own reviewer.
        var reviewed = review.Reviews;
        Assert.Equal(3, reviewed.Count);
        Assert.Equal(3, reviewed.Select(entry => entry.RunId).Distinct().Count());
        Assert.Equal(3, reviewed.Select(entry => entry.TaskId).Distinct().Count());
        Assert.All(reviewed, entry => Assert.NotNull(entry.Result.ApprovalId));
        Assert.Equal(3, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            3,
            await db.TaskItems.AsNoTracking().CountAsync(task =>
                task.ProjectId == graph.Project.Id && task.Status == WorkItemStatus.Review));
    }

    [Fact]
    public async Task LastBuilderCompletion_StillRunsTheReviewWhenThePoolWouldEnd()
    {
        var graph = await SeedGraphAsync(LoopStatus.Running);
        await AddReadyTasksAsync(graph, count: 1);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var factory = Database.CreateFactory();
        var queue = new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time);
        var executor = new GatedRunExecutor();
        var lifecycle = new ReviewPendingLifecycle(factory);
        var review = new BlockingReviewGate();
        var worker = CreateWorker(
            state,
            time,
            new QueueWorkSource(queue, Options.Create(options)),
            executor,
            lifecycle,
            review,
            options,
            capacity: 1);

        var pool = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);

        // The only builder completes. The pool has no builder left and no other queued work, so
        // this is the last pipeline; the queued review must still start before the pass returns.
        executor.ReleaseNext();
        await review.Started.WaitAsync(WaitTimeout);

        Assert.Equal(1, review.Calls);

        review.Complete();
        await pool.WaitAsync(WaitTimeout);

        var reviewed = Assert.Single(review.Reviews);
        Assert.NotNull(reviewed.Result.ApprovalId);
        Assert.Equal(1, executor.Claims.Select(claim => claim.TaskId).Distinct().Count());

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            1,
            await db.TaskItems.AsNoTracking().CountAsync(task =>
                task.ProjectId == graph.Project.Id && task.Status == WorkItemStatus.Review));
    }


    [Fact]
    public async Task FailingPipelineWhileAnotherIsInFlight_EndsTheDrainedPassInError()
    {
        // S19: the failing pipeline finishes while the other project's pipeline still owns a
        // registered claim, so the failure cannot project "error" immediately. The final projection
        // after the pool drains must still report the error, not leave "running" behind.
        var scenario = await StartFailingPipelineAlongsideGatedOneAsync();

        Assert.Equal("running", scenario.State.Snapshot().Status);

        Assert.True(scenario.Executor.ReleaseProject(scenario.GatedProjectId));
        await scenario.Pool.WaitAsync(WaitTimeout);

        var final = scenario.State.Snapshot();
        Assert.Equal(0, final.ActiveCount);
        Assert.Equal("error", final.Status);
        Assert.NotEqual("running", final.Status);
    }

    [Fact]
    public async Task CleanPassAfterAFailedPass_ClearsTheErrorAndEndsIdle()
    {
        // The pass-level error flag must not pin the board to "error" forever: the next pass with
        // nothing failing projects its own idle result and clears it.
        var scenario = await StartFailingPipelineAlongsideGatedOneAsync();

        Assert.True(scenario.Executor.ReleaseProject(scenario.GatedProjectId));
        await scenario.Pool.WaitAsync(WaitTimeout);
        Assert.Equal("error", scenario.State.Snapshot().Status);

        await scenario.Worker.RunPoolOnceAsync();

        var cleared = scenario.State.Snapshot();
        Assert.Equal(0, cleared.ActiveCount);
        Assert.Equal("idle", cleared.Status);
    }

    [Fact]
    public async Task PassWithNoFailures_EndsIdle()
    {
        // A clean pass with no running loop still projects its final status instead of keeping the
        // previous "running" (or a previous error) on the board.
        await SeedGraphAsync(LoopStatus.Stopped);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        state.SetStatus("running", Guid.NewGuid());
        var worker = CreateWorker(
            state,
            time,
            new SwitchableWorkSource(),
            new RecordingRunExecutor(),
            new RecordingRunLifecycle(),
            new RecordingReviewGate(),
            new SupervisorOptions { WorkerId = WorkerId });

        await worker.RunPoolOnceAsync();

        var final = state.Snapshot();
        Assert.Equal(0, final.ActiveCount);
        Assert.Equal("idle", final.Status);
    }

    /// <summary>
    /// Starts one pool pass with two Running projects that own one agent each, so both builder
    /// slots open. The oldest project's executor throws after release, while the second project's
    /// pipeline stays blocked in its executor. The helper returns only after the failed pipeline has
    /// removed its claim and the gated pipeline is still in flight, which is the exact interleaving
    /// S19 describes. The caller releases the gated project and awaits the pool.
    /// </summary>
    private async Task<FailingPipelineScenario> StartFailingPipelineAlongsideGatedOneAsync()
    {
        var failing = await SeedGraphAsync(
            LoopStatus.Running,
            spareAgents: 0,
            createdAt: Now.AddMinutes(-3));
        var gated = await SeedGraphAsync(
            LoopStatus.Running,
            spareAgents: 0,
            createdAt: Now.AddMinutes(-2));
        var failingWork = WorkFor(failing, "failing");
        var gatedWork = WorkFor(gated, "gated");
        var source = new OneShotProjectWorkSource(
            (failing.Project.Id, failingWork),
            (gated.Project.Id, gatedWork));

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var executor = new GatedRunExecutor
        {
            OutcomeFactory = claim =>
            {
                if (claim.TaskId == failingWork.TaskId)
                {
                    throw new InvalidOperationException("The failing pipeline failed on purpose.");
                }

                return new RunOutcome
                {
                    RunId = Guid.NewGuid(),
                    Status = RunStatus.Succeeded,
                    WorktreePath = $"/worktrees/{claim.TaskId:N}",
                    BranchName = $"atrium/{claim.TaskId:N}"
                };
            }
        };
        var worker = CreateWorker(
            state,
            time,
            source,
            executor,
            new RecordingRunLifecycle(),
            new RecordingReviewGate(),
            new SupervisorOptions { WorkerId = WorkerId },
            capacity: 2);

        var pool = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);
        Assert.Equal(2, state.Snapshot().ActiveCount);

        Assert.True(executor.ReleaseProject(failing.Project.Id));
        await WaitForActiveCountAsync(state, 1);

        return new FailingPipelineScenario(
            worker,
            state,
            executor,
            pool,
            gated.Project.Id);
    }

    private static async Task WaitForActiveCountAsync(SupervisorState state, int count)
    {
        var deadline = DateTime.UtcNow + WaitTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (state.Snapshot().ActiveCount == count)
            {
                return;
            }


            await Task.Delay(10);
        }

        Assert.Equal(count, state.Snapshot().ActiveCount);
    }

    private sealed record FailingPipelineScenario(
        SupervisorWorker Worker,
        SupervisorState State,
        GatedRunExecutor Executor,
        Task Pool,
        Guid GatedProjectId);

    private async Task WaitForLoopStatusAsync(Guid projectId, LoopStatus expected)
    {
        var deadline = DateTimeOffset.UtcNow + WaitTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var db = Database.CreateDbContext();
            var status = await db.ProjectLoops
                .AsNoTracking()
                .Where(row => row.ProjectId == projectId)
                .Select(row => row.Status)
                .SingleAsync();

            if (status == expected)
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail($"Project {projectId} did not reach loop status {expected} within {WaitTimeout}.");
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
        ISupervisorCapacity? capacitySource = null,
        SupervisorSignal? signal = null,
        ITaskQueue? queue = null,
        SupervisorRunCoordinator? coordinator = null,
        ITaskQueue? supervisorQueue = null)
    {
        var factory = Database.CreateFactory();
        var supervisorOptions = Options.Create(options);
        coordinator ??= new SupervisorRunCoordinator(state);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var taskQueue = queue ?? new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time);
        var loop = new SupervisorLoop(
            factory,
            new ProjectLoopStore(factory, time),
            taskQueue,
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
            taskQueue,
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
            signal ?? new SupervisorSignal(time),
            events,
            factory,
            new AgentStateReconciler(factory, time, NullLogger<AgentStateReconciler>.Instance),
            supervisorOptions,
            time,
            NullLogger<SupervisorWorker>.Instance,
            capacitySource ?? new FixedSupervisorCapacity(capacity),
            queue: supervisorQueue);
    }

    private static RunLifecycleResult ReviewPending() => new()
    {
        Action = RunLifecycleAction.ReviewPending,
        FromStatus = WorkItemStatus.Running,
        ToStatus = WorkItemStatus.Review
    };

    /// <summary>
    /// Lifecycle double for pool tests that need the builder's task to leave Running and free its
    /// agent so the next Ready task can claim the freed slot. It leaves the task in Review like the
    /// real ReviewPending lifecycle. It intentionally does not insert a run row: the pool's
    /// pending-review seam carries the executor's exact claim and outcome, so the test isolates the
    /// builder-slot behaviour without relying on the durable review scheduler. The one-review-per-run
    /// assertions use <see cref="BlockingReviewGate.Reviews"/>.
    /// </summary>
    private sealed class ReviewPendingLifecycle(
        IDbContextFactory<AtriumDbContext> factory,
        Action<RunOutcome>? applied = null) : IRunLifecycle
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
            var agentId = task.ClaimedAgentId ?? claim.ClaimedAgentId;

            task.Status = WorkItemStatus.Review;
            task.ClaimedAgentId = null;
            task.LeaseOwner = null;
            task.LeaseUntil = null;

            if (agentId is { } id)
            {
                var agent = await db.Agents.SingleOrDefaultAsync(
                    candidate => candidate.Id == id,
                    cancellationToken);
                if (agent is not null)
                {
                    agent.State = AgentState.Idle;
                    agent.CurrentTask = null;
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            applied?.Invoke(outcome);

            return new RunLifecycleResult
            {
                Action = RunLifecycleAction.ReviewPending,
                FromStatus = WorkItemStatus.Running,
                ToStatus = WorkItemStatus.Review,
                RunId = outcome.RunId
            };
        }
    }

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

    [Fact]
    public async Task NewClaimableWorkDuringALongPipeline_RefillsTheSamePassWithoutWaitingForTheRun()
    {
        // The pass starts one long programmer pipeline and two short no-work pipelines. The
        // designer is idle, but the design task is a Backlog draft, so nothing is claimable for
        // that slot. Approving the brief later must be usable before the programmer finishes.
        var graph = await SeedGraphAsync(LoopStatus.Running, spareAgents: 1);
        await AddReadyTasksAsync(graph, count: 1);
        var design = await AddBacklogDesignTaskAsync(graph);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var factory = Database.CreateFactory();
        var queue = new CountingTaskQueue(
            new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time));
        var executor = new GatedRunExecutor();
        var worker = CreateWorker(
            state,
            time,
            new QueueWorkSource(queue, Options.Create(options)),
            executor,
            new ReviewPendingLifecycle(factory),
            new RecordingReviewGate(),
            options,
            capacitySource: new RosterSupervisorCapacity(factory, time),
            queue: queue,
            supervisorQueue: queue);

        var pool = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);
        Assert.Equal(1, executor.StartedCount);

        // Wait until every short no-work lane has drained and the pool is genuinely waiting on the
        // long programmer pipeline. Otherwise a no-op completion would allocate the design slot
        // before the probe is exercised.
        await WaitForPoolToSettleAsync(time);

        // The brief was approved (the design task became Ready) while the programmer pipeline is
        // still blocked. The worker's next refresh must probe the claim predicate instead of
        // waiting only for capacity to change.
        await ApproveDesignBriefAsync(design);
        time.Advance(SupervisorWorker.CapacityRefreshInterval);

        await executor.WaitForStartedAsync(2).WaitAsync(WaitTimeout);

        Assert.Contains(executor.Claims, claim => claim.TaskId == design.Id);
        Assert.True(queue.ClaimableProbeCalls > 0);
        Assert.Equal(2, state.Snapshot().ActiveCount);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task NewClaimableWork_IsNotProbedWhileEveryBuilderSlotIsBusy()
    {
        // Two same-role agents and two Ready tasks, but the pool width is one. The second task is
        // claimable under the queue predicate (its agent is idle) yet no builder slot is free, so
        // the probe must not run or start a second pipeline.
        var graph = await SeedGraphAsync(LoopStatus.Running, spareAgents: 1);
        await AddReadyTasksAsync(graph, count: 2);

        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var factory = Database.CreateFactory();
        var queue = new CountingTaskQueue(
            new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time));
        var executor = new GatedRunExecutor();
        var worker = CreateWorker(
            state,
            time,
            new QueueWorkSource(queue, Options.Create(options)),
            executor,
            new ReviewPendingLifecycle(factory),
            new RecordingReviewGate(),
            options,
            capacity: 1,
            queue: queue,
            supervisorQueue: queue);

        var pool = worker.RunPoolOnceAsync();
        await executor.WaitForStartedAsync(1).WaitAsync(WaitTimeout);
        await time.WaitForTimersAsync(1).WaitAsync(WaitTimeout);
        time.Advance(SupervisorWorker.CapacityRefreshInterval);
        await Task.Delay(150);

        Assert.Equal(0, queue.ClaimableProbeCalls);
        Assert.Equal(1, executor.StartedCount);

        executor.ReleaseAll();
        await pool.WaitAsync(WaitTimeout);
    }

    /// <summary>
    /// Waits until the pool's no-work lanes stop cycling. A short no-work pipeline can complete
    /// after the gated pipeline starts and immediately reopen the allocation, which would race the
    /// new-work probe. The wait-delay timer count only changes when the pool enters another wait,
    /// so a quiet window proves the pass is parked on the long pipeline.
    /// </summary>
    private static async Task WaitForPoolToSettleAsync(ManualTimeProvider time)
    {
        var lastCount = time.TimerCount;
        var stableSince = DateTimeOffset.UtcNow;
        var deadline = DateTimeOffset.UtcNow + WaitTimeout;

        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(25);
            var current = time.TimerCount;
            if (current != lastCount)
            {
                lastCount = current;
                stableSince = DateTimeOffset.UtcNow;
                continue;
            }

            if (DateTimeOffset.UtcNow - stableSince >= TimeSpan.FromMilliseconds(500) && current > 0)
            {
                return;
            }
        }

        Assert.Fail("The pool did not settle on the long in-flight pipeline in time.");
    }

    /// <summary>
    /// Adds a Backlog design task with a Draft study and a dedicated idle Designer agent. The task
    /// only becomes claimable after <see cref="ApproveDesignBriefAsync"/>.
    /// </summary>
    private async Task<TaskItem> AddBacklogDesignTaskAsync(TaskGraph graph)
    {
        await using var db = Database.CreateDbContext();
        var role = new Role
        {
            Name = "Designer-" + Guid.NewGuid().ToString("N"),
            AgentName = "nova",
            SystemPrompt = "design",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            ProjectId = graph.Project.Id,
            RoleId = role.Id,
            DisplayName = "Nova",
            Initials = "NV",
            Color = "#c084fc",
            DeskIndex = 2
        };
        var task = new TaskItem
        {
            ProjectId = graph.Project.Id,
            RoleId = role.Id,
            Kind = TaskKind.DesignStudy,
            Title = "compact board study",
            Description = "a denser board",
            AcceptanceCriteria = "three variants",
            Status = WorkItemStatus.Backlog,
            Priority = 2,
            Attempts = 0,
            MaxAttempts = 5,
            CreatedAt = Now.AddMinutes(-5),
            AvailableAt = Now.AddMinutes(-5)
        };
        var study = new DesignStudy
        {
            ProjectId = graph.Project.Id,
            TaskId = task.Id,
            Title = task.Title,
            Brief = task.Description,
            Status = DesignStudyStatus.Draft,
            Round = 1,
            MaxRounds = 3,
            VariantCount = 3,
            AdapterKey = "blazor-static",
            CreatedAt = Now.AddMinutes(-5),
            UpdatedAt = Now.AddMinutes(-5)
        };

        db.Roles.Add(role);
        db.Agents.Add(agent);
        db.TaskItems.Add(task);
        db.DesignStudies.Add(study);
        await db.SaveChangesAsync();
        return task;
    }

    /// <summary>Moves the seeded draft to the claimable state a human brief approval produces.</summary>
    private async Task ApproveDesignBriefAsync(TaskItem task)
    {
        await using var db = Database.CreateDbContext();
        var now = Now.AddMinutes(-1);
        await db.TaskItems
            .Where(row => row.Id == task.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Status, WorkItemStatus.Ready)
                .SetProperty(row => row.AvailableAt, now));
        await db.DesignStudies
            .Where(row => row.TaskId == task.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Status, DesignStudyStatus.BriefApproved)
                .SetProperty(row => row.BriefApprovedAt, now)
                .SetProperty(row => row.UpdatedAt, now));
    }

    private async Task<TaskGraph> SeedGraphAsync(
        LoopStatus status,
        int spareAgents = 1,
        DateTimeOffset? createdAt = null,
        DateTimeOffset? deadlineAt = null)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Task.Status = WorkItemStatus.Done;

        if (createdAt is { } projectCreatedAt)
        {
            graph.Project.CreatedAt = projectCreatedAt;
        }

        // Pool tests use several slots; the real queue reserves one agent per claim. The base
        // graph already carries one agent, so the default gives the two-agent floor these tests
        // expect. A hire test starts from one agent and grows the roster itself.
        for (var index = 0; index < spareAgents; index++)
        {
            db.Agents.Add(new AgentInstance
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                DisplayName = $"Pool Spare {index + 1}",
                Initials = $"P{index + 1}",
                Color = "#ffffff",
                DeskIndex = index + 1
            });
        }

        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = graph.Project.Id,
            Status = status,
            StartedAt = Now.AddHours(-1),
            DeadlineAt = deadlineAt ?? Now.AddHours(1),
            UpdatedAt = Now.AddMinutes(-1),
            UpdatedBy = ProjectLoopActors.Human
        });

        await db.SaveChangesAsync();
        return graph;
    }

    /// <summary>Removes every agent from a project so the allocation has zero usable builder slots.</summary>
    private async Task RemoveAgentsAsync(TaskGraph graph)
    {
        await using var db = Database.CreateDbContext();
        var agents = await db.Agents
            .Where(agent => agent.ProjectId == graph.Project.Id)
            .ToListAsync();
        db.Agents.RemoveRange(agents);
        await db.SaveChangesAsync();
    }

    /// <summary>Hires one same-role agent, the user-visible action that opens the zero-capacity role.</summary>
    private async Task HireAgentAsync(TaskGraph graph)
    {
        await using var db = Database.CreateDbContext();
        db.Agents.Add(new AgentInstance
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            DisplayName = "Rehired Builder",
            Initials = "RB",
            Color = "#ffffff",
            DeskIndex = 1
        });
        await db.SaveChangesAsync();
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

    private async Task<TaskItem> AddReviewTaskAsync(
        TaskGraph graph,
        string title = "review-pool",
        int priority = 3,
        DateTimeOffset? createdAt = null,
        DateTimeOffset? availableAt = null)
    {
        await using var db = Database.CreateDbContext();
        var task = new TaskItem
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = title,
            Description = "pool review test",
            AcceptanceCriteria = "pool review test",
            Status = WorkItemStatus.Review,
            Priority = priority,
            Attempts = 1,
            MaxAttempts = 3,
            AvailableAt = availableAt ?? Now.AddMinutes(-5),
            CreatedAt = createdAt ?? Now.AddMinutes(-5)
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

    /// <summary>
    /// Returns one claim for the named project and nothing afterwards. The two-project failure
    /// test must answer the project the pipeline asked for, not the global call order.
    /// </summary>
    private sealed class OneShotProjectWorkSource : IWorkSource
    {
        private readonly object _gate = new();
        private readonly Dictionary<Guid, WorkItem> _items;

        public OneShotProjectWorkSource(params (Guid ProjectId, WorkItem Work)[] items)
        {
            _items = items.ToDictionary(item => item.ProjectId, item => item.Work);
        }

        public Task<WorkItem?> TryGetNextAsync(
            Guid projectId,
            string workerId,
            CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (_items.Remove(projectId, out var work))
                {
                    return Task.FromResult<WorkItem?>(work);
                }
            }

            return Task.FromResult<WorkItem?>(null);
        }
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
