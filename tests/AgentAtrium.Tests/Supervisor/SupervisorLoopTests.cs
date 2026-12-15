using System.Globalization;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

[Collection(DatabaseCollection.Name)]
public sealed class SupervisorLoopTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string WorkerId = "test-worker";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task ExecuteOnce_WithoutAProject_ReturnsIdle()
    {
        var source = new RecordingWorkSource();

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Idle, outcome.Kind);
        Assert.Equal(0, source.Calls);
    }

    [Theory]
    [InlineData(LoopStatus.Stopped, LoopStopReason.QueueEmpty)]
    [InlineData(LoopStatus.Paused, LoopStopReason.PausedByHuman)]
    public async Task ExecuteOnce_WhenTheLoopIsStoppedOrPaused_ReturnsIdleWithoutAskingForWork(
        LoopStatus status,
        LoopStopReason reason)
    {
        var graph = await SeedProjectWithLoopAsync(status, reason, "a human owns this loop");
        var source = new RecordingWorkSource
        {
            // Would produce RanTask if the supervisor wrongly claimed on a non-running loop.
            Next = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title)
        };

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Idle, outcome.Kind);
        Assert.Equal(0, source.Calls);

        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.SingleAsync();
        Assert.Equal(status, loop.Status);
        Assert.Equal(reason, loop.StopReason);
        Assert.Equal("a human owns this loop", loop.StopDetail);
        Assert.Equal(ProjectLoopActors.Human, loop.UpdatedBy);
    }

    [Fact]
    public async Task ExecuteOnce_WithARunningLoopAndNoWork_StopsWithQueueEmpty()
    {
        await SeedProjectWithLoopAsync(LoopStatus.Running, null, null);
        var source = new RecordingWorkSource();
        var loop = CreateLoop(source, new ManualTimeProvider(Now));

        var outcome = await loop.ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.QueueEmpty, outcome.StopReason);
        Assert.False(string.IsNullOrWhiteSpace(outcome.StopDetail));
        Assert.Contains(WorkerId, outcome.StopDetail);
        Assert.Equal(1, source.Calls);
        Assert.Equal(WorkerId, source.LastWorkerId);

        await using (var db = Database.CreateDbContext())
        {
            var row = await db.ProjectLoops.SingleAsync();
            Assert.Equal(LoopStatus.Stopped, row.Status);
            Assert.Equal(LoopStopReason.QueueEmpty, row.StopReason);
            Assert.Equal(outcome.StopDetail, row.StopDetail);
            Assert.Equal(ProjectLoopActors.Supervisor, row.UpdatedBy);
            Assert.Equal(Now, row.UpdatedAt);
        }

        // The next tick sees a stopped loop and never asks for work again.
        var second = await loop.ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Idle, second.Kind);
        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public async Task ExecuteBuilderOnce_WhenAnotherProjectHasAnInFlightRun_StopsTheEmptyProjectWithQueueEmpty()
    {
        // Regression for S20: the no-work guard used the global active count, so this empty project
        // waited for the other project's long run instead of writing its own QueueEmpty stop.
        var empty = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null);
        var busy = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Running,
            attempts: 1);
        var busyClaim = TestClaim.For(busy.Task);
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(busy.Task.Id, busy.Project.Id, busy.Task.Title, busyClaim)
        };
        var executor = new GatedRunExecutor();
        var loop = CreateLoop(source, new ManualTimeProvider(Now), executor);
        loop.Coordinator.SetCapacity(2);

        var busyPipeline = loop.ExecuteBuilderOnceAsync(busy.Project.Id);
        await executor.WaitForStartedAsync(1).WaitAsync(TimeSpan.FromSeconds(10));

        // The busy project holds a real claim and blocks inside the executor. The empty project has
        // no work, no active run and no pipeline of its own.
        Assert.Equal(1, loop.Coordinator.ActiveCount(busy.Project.Id));
        Assert.Equal(0, loop.Coordinator.ActiveCount(empty.Project.Id));
        Assert.Equal(1, loop.Coordinator.ActiveCount());

        source.Next = null;
        var outcome = await loop.ExecuteBuilderOnceAsync(empty.Project.Id)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.QueueEmpty, outcome.StopReason);
        Assert.Equal(1, executor.StartedCount);

        await using (var db = Database.CreateDbContext())
        {
            var emptyLoop = await db.ProjectLoops.AsNoTracking()
                .SingleAsync(row => row.ProjectId == empty.Project.Id);
            Assert.Equal(LoopStatus.Stopped, emptyLoop.Status);
            Assert.Equal(LoopStopReason.QueueEmpty, emptyLoop.StopReason);

            // The other project's pipeline and loop are untouched and still running.
            var busyLoop = await db.ProjectLoops.AsNoTracking()
                .SingleAsync(row => row.ProjectId == busy.Project.Id);
            Assert.Equal(LoopStatus.Running, busyLoop.Status);
            Assert.Null(busyLoop.StopReason);
        }

        executor.ReleaseAll();
        var busyOutcome = await busyPipeline.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(LoopOutcomeKind.RanTask, busyOutcome.Kind);
        Assert.Equal(0, loop.Coordinator.ActiveCount());
    }

    [Fact]
    public async Task ExecuteBuilderOnce_WhenTheSameProjectHasAnInFlightRun_DoesNotWriteQueueEmpty()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Running,
            attempts: 1);
        var claim = TestClaim.For(graph.Task);
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title, claim)
        };
        var executor = new GatedRunExecutor();
        var loop = CreateLoop(source, new ManualTimeProvider(Now), executor);
        loop.Coordinator.SetCapacity(2);

        var firstPipeline = loop.ExecuteBuilderOnceAsync(graph.Project.Id);
        await executor.WaitForStartedAsync(1).WaitAsync(TimeSpan.FromSeconds(10));

        // A second tick for the same project sees no work, but the first pipeline is registered
        // under the claim gate. It must wait and leave the loop Running, not stop QueueEmpty.
        source.Next = null;
        var outcome = await loop.ExecuteBuilderOnceAsync(graph.Project.Id)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.True(loop.Coordinator.HasInFlight(graph.Project.Id));

        await using (var db = Database.CreateDbContext())
        {
            var loopRow = await db.ProjectLoops.AsNoTracking()
                .SingleAsync(row => row.ProjectId == graph.Project.Id);
            Assert.Equal(LoopStatus.Running, loopRow.Status);
            Assert.Null(loopRow.StopReason);
        }

        executor.ReleaseAll();
        var firstOutcome = await firstPipeline.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(LoopOutcomeKind.RanTask, firstOutcome.Kind);
        Assert.False(loop.Coordinator.HasInFlight(graph.Project.Id));
    }

    [Fact]
    public async Task ExecuteBuilderOnce_ClaimRegisteredUnderTheGate_StillPreventsAQueueEmptyStop()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Running,
            attempts: 1);
        var loop = CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now));
        loop.Coordinator.SetCapacity(2);

        // Hold the gate exactly as a claiming pipeline does, start this project's no-work tick,
        // register this project's claim, then release the gate. The tick must observe the claim and
        // wait; it may not write QueueEmpty while a pipeline for the same project can still claim.
        await loop.Coordinator.EnterClaimGateAsync();
        var tick = loop.ExecuteBuilderOnceAsync(graph.Project.Id);
        var registration = loop.Coordinator.Register(TestClaim.For(graph.Task));
        loop.Coordinator.ExitClaimGate();

        var outcome = await tick.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.True(loop.Coordinator.HasInFlight(graph.Project.Id));

        await using (var db = Database.CreateDbContext())
        {
            var loopRow = await db.ProjectLoops.AsNoTracking()
                .SingleAsync(row => row.ProjectId == graph.Project.Id);
            Assert.Equal(LoopStatus.Running, loopRow.Status);
            Assert.Null(loopRow.StopReason);
        }

        loop.Coordinator.Complete(registration);
        var stopped = await loop.ExecuteBuilderOnceAsync(graph.Project.Id)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(LoopOutcomeKind.Stopped, stopped.Kind);
        Assert.Equal(LoopStopReason.QueueEmpty, stopped.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithReadyWorkForAnUnstaffedRole_WaitsAndNamesTheRoleInsteadOfStopping()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddMinutes(-5));

        // The task's role exists but the project has no agent for it, so the claim can never match.
        await using (var db = Database.CreateDbContext())
        {
            var agent = await db.Agents.SingleAsync(row => row.Id == graph.Agent.Id);
            db.Agents.Remove(agent);
            await db.SaveChangesAsync();
        }

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now))
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.Equal(LoopWaitKind.RoleStaffing, outcome.WaitKind);
        Assert.NotNull(outcome.NoWorkDetail);
        Assert.Contains(graph.Role.Name, outcome.NoWorkDetail);
        Assert.Contains("Hire one", outcome.NoWorkDetail);

        // The loop stays Running: the queued work is real and a hire (which signals) can start it.
        await using var verify = Database.CreateDbContext();
        var loop = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.Null(loop.StopReason);
    }

    [Fact]
    public async Task ExecuteStaffingDiagnostic_WithReadyWorkForAnUnstaffedRole_ReturnsWaitingForRoleWithoutClaiming()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddMinutes(-5));

        await using (var db = Database.CreateDbContext())
        {
            var agent = await db.Agents.SingleAsync(row => row.Id == graph.Agent.Id);
            db.Agents.Remove(agent);
            await db.SaveChangesAsync();
        }

        var source = new RecordingWorkSource
        {
            // Would produce RanTask if the dry diagnostic wrongly asked for work.
            Next = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title)
        };
        var executor = new RecordingRunExecutor();
        var loop = CreateLoop(source, new ManualTimeProvider(Now), executor: executor);

        var outcome = await loop.ExecuteStaffingDiagnosticAsync(graph.Project.Id);

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.Equal(LoopWaitKind.RoleStaffing, outcome.WaitKind);
        Assert.NotNull(outcome.NoWorkDetail);
        Assert.Contains(graph.Role.Name, outcome.NoWorkDetail);
        Assert.Equal(0, source.Calls);
        Assert.Empty(executor.Claims);

        await using var verify = Database.CreateDbContext();
        var loopRow = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, loopRow.Status);
        Assert.Null(loopRow.StopReason);

        var task = await verify.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(0, task.Attempts);
        Assert.Null(task.LeaseOwner);
    }

    [Fact]
    public async Task ExecuteStaffingDiagnostic_WithAnExpiredDeadline_StopsTheLoopWithoutClaiming()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddMinutes(-5),
            deadlineAt: Now.AddMinutes(-1));

        await using (var db = Database.CreateDbContext())
        {
            var agent = await db.Agents.SingleAsync(row => row.Id == graph.Agent.Id);
            db.Agents.Remove(agent);
            await db.SaveChangesAsync();
        }

        var source = new RecordingWorkSource
        {
            Next = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title)
        };
        var executor = new RecordingRunExecutor();
        var loop = CreateLoop(source, new ManualTimeProvider(Now), executor: executor);

        var outcome = await loop.ExecuteStaffingDiagnosticAsync(graph.Project.Id);

        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.Deadline, outcome.StopReason);
        Assert.Equal(0, source.Calls);
        Assert.Empty(executor.Claims);

        await using var verify = Database.CreateDbContext();
        var loopRow = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, loopRow.Status);
        Assert.Equal(LoopStopReason.Deadline, loopRow.StopReason);
        Assert.Equal(outcome.StopDetail, loopRow.StopDetail);

        var task = await verify.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(0, task.Attempts);
        Assert.Null(task.LeaseOwner);
    }

    [Fact]
    public async Task ExecuteOnce_WithAReadyTaskOnAFullWorker_WaitsForTheWorkerLaneInsteadOfStartingASession()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddMinutes(-5));

        string workerName;
        await using (var db = Database.CreateDbContext())
        {
            var worker = new WorkerNode
            {
                Name = $"full-worker-{Guid.NewGuid():N}",
                TokenHash = Guid.NewGuid().ToString("N"),
                EffectiveSessionCapacity = 1,
                RecommendedSessionCapacity = 1,
                LastSeenAt = Now
            };
            db.Workers.Add(worker);
            workerName = worker.Name;

            var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
            project.DefaultWorkerId = worker.Id;

            // A real Running task on the worker's only agent fills its effective capacity. The
            // claim must not create a second session for the Ready task.
            var runningTask = new TaskItem
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                Title = "already-running",
                Description = "test",
                AcceptanceCriteria = "test",
                Status = WorkItemStatus.Running,
                Priority = 0,
                CreatedAt = Now.AddMinutes(-20),
                AvailableAt = Now.AddMinutes(-20),
                StartedAt = Now.AddMinutes(-1),
                LeaseOwner = WorkerId,
                LeaseUntil = Now.AddMinutes(10),
                ClaimedAgentId = graph.Agent.Id
            };
            db.TaskItems.Add(runningTask);
            db.Runs.Add(new Run
            {
                TaskId = runningTask.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = Now.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        var time = new ManualTimeProvider(Now);
        var options = new SupervisorOptions { WorkerId = WorkerId };
        var queue = new DapperTaskQueue(Database.CreateFactory(), time);
        var source = new QueueWorkSource(queue, Options.Create(options));
        var loop = CreateLoop(source, time, queue: queue, options: options);

        var outcome = await loop.ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.Equal(LoopWaitKind.WorkerCapacity, outcome.WaitKind);
        Assert.NotNull(outcome.NoWorkDetail);
        Assert.Contains(workerName, outcome.NoWorkDetail);
        Assert.Contains("effective session capacity of 1", outcome.NoWorkDetail);

        // A second tick must keep waiting, not turn the full lane into a retry/timeout storm.
        var second = await loop.ExecuteOnceAsync();
        Assert.Equal(LoopWaitKind.WorkerCapacity, second.WaitKind);

        await using var verify = Database.CreateDbContext();
        Assert.Equal(
            WorkItemStatus.Ready,
            (await verify.TaskItems.AsNoTracking().SingleAsync(task => task.Id == graph.Task.Id)).Status);
        // Only the pre-seeded active run exists; no run or worker command was created for the
        // waiting task.
        Assert.Equal(1, await verify.Runs.CountAsync());
        Assert.Equal(0, await verify.WorkerCommands.CountAsync());
        Assert.Equal(
            LoopStatus.Running,
            (await verify.ProjectLoops.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task ExecuteOnce_WithARunningLoopAndWork_RunsTheExecutorThenTheLifecycle()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null);
        var claim = TestClaim.For(graph.Task);
        var work = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title, claim);
        var source = new RecordingWorkSource { Next = work };
        var trace = new List<string>();
        var runOutcome = new RunOutcome { RunId = Guid.NewGuid(), Status = RunStatus.Succeeded };
        var lifecycleResult = new RunLifecycleResult
        {
            Action = RunLifecycleAction.Completed,
            FromStatus = WorkItemStatus.Review,
            ToStatus = WorkItemStatus.Done
        };
        var executor = new RecordingRunExecutor
        {
            Handler = (_, _) =>
            {
                trace.Add("execute");
                return Task.FromResult(runOutcome);
            }
        };
        var lifecycle = new RecordingRunLifecycle
        {
            Handler = (outcome, receivedClaim, _) =>
            {
                trace.Add("lifecycle");
                Assert.Same(runOutcome, outcome);
                Assert.Same(claim, receivedClaim);
                return Task.FromResult(lifecycleResult);
            }
        };

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now), executor, lifecycle)
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Equal(work, outcome.Work);
        Assert.Same(runOutcome, outcome.RunOutcome);
        Assert.Same(lifecycleResult, outcome.LifecycleResult);
        Assert.Null(outcome.StopReason);
        Assert.Equal(["execute", "lifecycle"], trace);
        Assert.Same(claim, Assert.Single(executor.Claims));
        Assert.Same(claim, Assert.Single(lifecycle.Calls).Claim);
        Assert.Equal(1, source.Calls);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Null(row.StopReason);
        Assert.Equal(ProjectLoopActors.Human, row.UpdatedBy);
    }

    [Fact]
    public async Task ExecuteOnce_WithWorkButNoClaim_LogsAndReturnsIdleWithoutExecuting()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null);
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title)
        };
        var executor = new RecordingRunExecutor();
        var lifecycle = new RecordingRunLifecycle();

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now), executor, lifecycle)
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Idle, outcome.Kind);
        Assert.Empty(executor.Claims);
        Assert.Empty(lifecycle.Calls);
        Assert.Equal(1, source.Calls);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Null(row.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WhileTheExecutorRuns_ReportsTheActiveTaskAndClearsItAfter()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null);
        var claim = TestClaim.For(graph.Task);
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title, claim)
        };
        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        SupervisorSnapshot? during = null;
        SupervisorSnapshot? duringLifecycle = null;
        var executor = new RecordingRunExecutor
        {
            Handler = (_, _) =>
            {
                during = state.Snapshot();
                return Task.FromResult(new RunOutcome
                {
                    RunId = Guid.NewGuid(),
                    Status = RunStatus.Succeeded
                });
            }
        };
        var lifecycle = new RecordingRunLifecycle
        {
            Handler = (_, _, _) =>
            {
                duringLifecycle = state.Snapshot();
                return Task.FromResult(new RunLifecycleResult
                {
                    Action = RunLifecycleAction.Completed,
                    FromStatus = WorkItemStatus.Review,
                    ToStatus = WorkItemStatus.Done
                });
            }
        };

        var outcome = await CreateLoop(source, time, executor, lifecycle, state).ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.NotNull(during);
        Assert.Equal("running", during!.Status);
        Assert.Equal(graph.Task.Id, during.ActiveTaskId);
        Assert.NotNull(duringLifecycle);
        Assert.Equal("running", duringLifecycle!.Status);
        Assert.Equal(graph.Task.Id, duringLifecycle.ActiveTaskId);

        var after = state.Snapshot();
        Assert.Equal("idle", after.Status);
        Assert.Null(after.ActiveTaskId);
    }

    [Theory]
    [InlineData(RunStatus.Starting)]
    [InlineData(RunStatus.Running)]
    [InlineData(RunStatus.WaitingForApproval)]
    public async Task ExecuteOnce_WithAnActiveRunAndNoWork_ReturnsNoWorkAndKeepsRunning(RunStatus status)
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null);
        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = status,
                StartedAt = Now
            });
            await db.SaveChangesAsync();
        }

        var source = new RecordingWorkSource();

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.Equal(1, source.Calls);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Null(row.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithWorkAndAnActiveRun_ReturnsRanTask()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null);
        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running,
                StartedAt = Now
            });
            await db.SaveChangesAsync();
        }

        var claim = TestClaim.For(graph.Task);
        var work = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title, claim);
        var source = new RecordingWorkSource { Next = work };

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        // Runs are serialized per task, not per project: a claimable task wins over the wait.
        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Equal(work, outcome.Work);
        Assert.Equal(1, source.Calls);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
    }

    [Fact]
    public async Task ExecuteOnce_WhenTheSourceReturnsWorkForAnotherProject_IgnoresIt()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null);
        var otherProject = Guid.NewGuid();
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(Guid.NewGuid(), otherProject, "another project's task")
        };

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Idle, outcome.Kind);
        Assert.Null(outcome.Work);
        Assert.Equal(1, source.Calls);
        Assert.Equal(graph.Project.Id, source.LastProjectId);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Null(row.StopReason);
        Assert.Equal(ProjectLoopActors.Human, row.UpdatedBy);
    }

    [Fact]
    public async Task ExecuteOnce_WithAProjectAndNoLoopRow_CreatesAStoppedRowAndReturnsIdle()
    {
        await using (var db = Database.CreateDbContext())
        {
            await TestData.SeedTaskGraphAsync(db);
        }

        var source = new RecordingWorkSource();
        var time = new ManualTimeProvider(Now);

        var outcome = await CreateLoop(source, time).ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Idle, outcome.Kind);
        Assert.Equal(0, source.Calls);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, row.Status);
        Assert.Null(row.StopReason);
        Assert.Equal(ProjectLoopActors.Supervisor, row.UpdatedBy);
        Assert.Equal(Now, row.UpdatedAt);
    }

    [Fact]
    public async Task ExecuteOnce_WithOnlyFinishedRuns_StillStopsWithQueueEmpty()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null);
        await using (var db = Database.CreateDbContext())
        {
            db.Runs.AddRange(
                new Run
                {
                    TaskId = graph.Task.Id,
                    AgentInstanceId = graph.Agent.Id,
                    Status = RunStatus.Succeeded,
                    Attempt = 1,
                    StartedAt = Now.AddMinutes(-10),
                    EndedAt = Now.AddMinutes(-5)
                },
                new Run
                {
                    TaskId = graph.Task.Id,
                    AgentInstanceId = graph.Agent.Id,
                    Status = RunStatus.Failed,
                    Attempt = 2,
                    StartedAt = Now.AddMinutes(-20),
                    EndedAt = Now.AddMinutes(-15)
                });
            await db.SaveChangesAsync();
        }

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now))
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.QueueEmpty, outcome.StopReason);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, row.Status);
    }

    [Fact]
    public async Task ExecuteOnce_WithOnlyARetryBackoffTask_ReturnsNoWorkAndKeepsTheLoopRunning()
    {
        await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddSeconds(30));
        var source = new RecordingWorkSource();
        var loop = CreateLoop(source, new ManualTimeProvider(Now));

        var outcome = await loop.ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.Null(outcome.StopReason);
        Assert.NotNull(outcome.NoWorkDetail);
        Assert.Contains("retry backoff until 2026-12-01 09:30:30 UTC", outcome.NoWorkDetail);
        Assert.Equal(1, source.Calls);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Null(row.StopReason);
        Assert.Equal(ProjectLoopActors.Human, row.UpdatedBy);
    }

    [Fact]
    public async Task ExecuteOnce_AfterTheRetryBackoffElapses_RunsTheRetryInsteadOfStopping()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddSeconds(30));
        var time = new ManualTimeProvider(Now);
        var source = new RecordingWorkSource();
        var executor = new RecordingRunExecutor();
        var lifecycle = new RecordingRunLifecycle();
        var loop = CreateLoop(source, time, executor, lifecycle);

        var waiting = await loop.ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.NoWork, waiting.Kind);
        Assert.NotNull(waiting.NoWorkDetail);
        Assert.Empty(executor.Claims);

        await using (var db = Database.CreateDbContext())
        {
            var row = await db.ProjectLoops.SingleAsync();
            Assert.Equal(LoopStatus.Running, row.Status);
            Assert.Null(row.StopReason);
        }

        // The loop must not have stopped on the backoff; after AvailableAt the same task runs.
        time.UtcNow = Now.AddSeconds(31);
        source.Next = new WorkItem(
            graph.Task.Id,
            graph.Project.Id,
            graph.Task.Title,
            TestClaim.For(graph.Task));

        var ran = await loop.ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, ran.Kind);
        Assert.Equal(source.Next, ran.Work);
        Assert.Single(executor.Claims);
        Assert.Single(lifecycle.Calls);
    }

    [Fact]
    public async Task ExecuteOnce_WhenAReadyTaskIsAlreadyDueButNotClaimed_ReturnsNoWorkInsteadOfStopping()
    {
        await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddMinutes(-1));
        var source = new RecordingWorkSource();

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        // A due Ready row that the source did not claim means another claimant or a race, not an
        // empty queue. The loop must keep polling instead of stopping the project.
        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.Null(outcome.NoWorkDetail);
        Assert.Null(outcome.StopReason);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Null(row.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithOnlyAnExhaustedReadyTask_StopsWithQueueEmpty()
    {
        // The M2 migration lifts Attempts to the highest run attempt. A legacy Ready row at its
        // limit is not claimable, so it must not look like a retry backoff that never arrives.
        await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddMinutes(-1),
            attempts: 3,
            maxAttempts: 3);
        var source = new RecordingWorkSource();

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.QueueEmpty, outcome.StopReason);
        Assert.Equal(1, source.Calls);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, row.Status);
        Assert.Equal(LoopStopReason.QueueEmpty, row.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WhenTheDeadlinePassed_StopsWithDeadlineBeforeAskingForWork()
    {
        await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            deadlineAt: Now.AddMinutes(-1));
        var source = new RecordingWorkSource();

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.Deadline, outcome.StopReason);
        Assert.Contains("2026-12-01 09:29:00 UTC", outcome.StopDetail);
        Assert.Equal(0, source.Calls);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, row.Status);
        Assert.Equal(LoopStopReason.Deadline, row.StopReason);
        Assert.Equal(outcome.StopDetail, row.StopDetail);
        Assert.Equal(ProjectLoopActors.Supervisor, row.UpdatedBy);
        Assert.Equal(Now, row.UpdatedAt);
    }

    [Fact]
    public async Task ExecuteOnce_WhenTheDeadlineIsInTheFuture_DoesNotStop()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            deadlineAt: Now.AddHours(1));
        var claim = TestClaim.For(graph.Task);
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title, claim)
        };

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Null(row.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithoutADeadline_DoesNotInventOne()
    {
        await SeedProjectWithLoopAsync(LoopStatus.Running, null, null);
        var source = new RecordingWorkSource();

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        // The queue-empty stop is the only reason; a missing deadline is never a deadline stop.
        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.QueueEmpty, outcome.StopReason);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Null(row.DeadlineAt);
        Assert.Equal(LoopStopReason.QueueEmpty, row.StopReason);
    }

    [Theory]
    [InlineData("9.99", false)]
    [InlineData("10.00", true)]
    [InlineData("10.01", true)]
    public async Task ExecuteOnce_ProjectBudgetGate_StopsAtAndAboveTheLimit(string totalSpent, bool stops)
    {
        var spent = decimal.Parse(totalSpent, CultureInfo.InvariantCulture);
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            budgetUsd: 10m,
            addActiveRun: true);
        await AddRunAsync(graph, RunStatus.Succeeded, 4m, Now.AddMinutes(-20), attempt: 1);
        await AddRunAsync(graph, RunStatus.Failed, spent - 4m, Now.AddMinutes(-10), attempt: 2);

        var source = new RecordingWorkSource();
        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        if (stops)
        {
            Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
            Assert.Equal(LoopStopReason.BudgetExhausted, outcome.StopReason);
            Assert.Contains("project budget", outcome.StopDetail);
            Assert.Equal(0, source.Calls);

            await using var db = Database.CreateDbContext();
            var row = await db.ProjectLoops.SingleAsync();
            Assert.Equal(LoopStatus.Stopped, row.Status);
            Assert.Equal(LoopStopReason.BudgetExhausted, row.StopReason);
            Assert.Equal(outcome.StopDetail, row.StopDetail);
            Assert.Equal(ProjectLoopActors.Supervisor, row.UpdatedBy);
            Assert.Equal(Now, row.UpdatedAt);
        }
        else
        {
            Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
            Assert.Equal(1, source.Calls);

            await using var db = Database.CreateDbContext();
            var row = await db.ProjectLoops.SingleAsync();
            Assert.Equal(LoopStatus.Running, row.Status);
            Assert.Null(row.StopReason);
        }
    }

    [Fact]
    public async Task ExecuteOnce_ProjectBudgetGate_IncludesReviewerCostOnTerminalRuns()
    {
        // S9: reviewer spend is part of the run's cost even though it is persisted separately.
        // A builder + reviewer total at the project limit must stop before claiming new work.
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            budgetUsd: 10m);
        await AddRunAsync(
            graph,
            RunStatus.Succeeded,
            costUsd: 9.50m,
            Now.AddMinutes(-10),
            attempt: 1,
            reviewCostUsd: 0.50m);

        var source = new RecordingWorkSource();
        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.BudgetExhausted, outcome.StopReason);
        Assert.Contains("project budget", outcome.StopDetail, StringComparison.Ordinal);
        Assert.Contains("$10.00", outcome.StopDetail, StringComparison.Ordinal);
        Assert.Equal(0, source.Calls);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, row.Status);
        Assert.Equal(LoopStopReason.BudgetExhausted, row.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_DailyBudgetGate_IncludesReviewerCostOnTodaysRuns()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            budgetUsd: 100m,
            dailyBudgetUsd: 10m);
        await AddRunAsync(
            graph,
            RunStatus.Succeeded,
            costUsd: 9.50m,
            Now.AddMinutes(-10),
            attempt: 1,
            reviewCostUsd: 0.50m);

        var source = new RecordingWorkSource();
        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.BudgetExhausted, outcome.StopReason);
        Assert.Contains("daily budget", outcome.StopDetail, StringComparison.Ordinal);
        Assert.Contains("$10.00", outcome.StopDetail, StringComparison.Ordinal);
        Assert.Equal(0, source.Calls);
    }

    [Fact]
    public async Task ExecuteOnce_ClaimedTaskAtItsOwnBudget_CountsReviewerCostFromTerminalRuns()
    {
        // A completed reviewer session can be what pushes a task over its own cap. The claim-time
        // gate must see it and block the task instead of starting another builder run.
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Running,
            budgetUsd: 100m,
            attempts: 2);
        await AddRunAsync(
            graph,
            RunStatus.Succeeded,
            costUsd: 1.50m,
            Now.AddMinutes(-20),
            attempt: 1,
            reviewCostUsd: 0.50m);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.BudgetUsd = 2.00m;
            task.LeaseOwner = WorkerId;
            task.LeaseUntil = Now.AddMinutes(10);
            await db.SaveChangesAsync();

            graph.Task.BudgetUsd = 2.00m;
            graph.Task.LeaseOwner = WorkerId;
            graph.Task.LeaseUntil = Now.AddMinutes(10);
        }

        var claim = TestClaim.For(graph.Task, attempt: 2);
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title, claim)
        };
        var executor = new RecordingRunExecutor();
        var time = new ManualTimeProvider(Now);

        var outcome = await CreateLoop(
                source,
                time,
                executor,
                CreateRealLifecycle(time))
            .ExecuteOnceAsync();

        Assert.Empty(executor.Claims);
        Assert.Equal(RunFailureReason.BudgetExhausted, outcome.RunOutcome!.FailureReason);
        Assert.Equal(TaskStopReason.BudgetExhausted, outcome.LifecycleResult!.StopReason);

        await using var verify = Database.CreateDbContext();
        var blocked = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, blocked.Status);
        Assert.Equal(TaskStopReason.BudgetExhausted, blocked.StopReason);
        Assert.Contains("$2.00", blocked.StopDetail, StringComparison.Ordinal);
        Assert.Contains("task budget", blocked.StopDetail, StringComparison.Ordinal);

        var loop = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.Null(loop.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_ClaimedTaskAtItsOwnBudget_BlocksWithoutExecutingAndKeepsTheLoopRunning()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Running,
            budgetUsd: 100m,
            attempts: 2);
        await AddRunAsync(graph, RunStatus.Succeeded, 2.00m, Now.AddMinutes(-20), attempt: 1);

        TaskItem secondTask;
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.BudgetUsd = 2.00m;
            task.LeaseOwner = WorkerId;
            task.LeaseUntil = Now.AddMinutes(10);

            // A second task in the same project proves that the budget-blocked claim released the
            // in-memory pool slot and that the next tick can still claim and execute work.
            secondTask = new TaskItem
            {
                ProjectId = graph.Project.Id,
                Title = "Second task",
                Status = WorkItemStatus.Running,
                Attempts = 1,
                AgentAttempts = 1,
                LeaseOwner = WorkerId,
                LeaseUntil = Now.AddMinutes(10),
                AvailableAt = Now
            };
            db.TaskItems.Add(secondTask);
            await db.SaveChangesAsync();

            graph.Task.BudgetUsd = 2.00m;
            graph.Task.LeaseOwner = WorkerId;
            graph.Task.LeaseUntil = Now.AddMinutes(10);
        }

        var claim = TestClaim.For(graph.Task, attempt: 2);
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title, claim)
        };
        var executor = new RecordingRunExecutor();
        var time = new ManualTimeProvider(Now);

        // The first tick needs the real lifecycle to persist the block; the second task only needs a
        // scripted result, so the double dispatches by task id.
        var realLifecycle = CreateRealLifecycle(time);
        var lifecycle = new RecordingRunLifecycle
        {
            Handler = (runOutcome, taskClaim, token) =>
                taskClaim.TaskId == graph.Task.Id
                    ? realLifecycle.ApplyAsync(runOutcome, taskClaim, token)
                    : Task.FromResult(new RunLifecycleResult
                    {
                        Action = RunLifecycleAction.ReviewPending,
                        FromStatus = WorkItemStatus.Running,
                        ToStatus = WorkItemStatus.Review
                    })
        };
        var state = new SupervisorState(time);
        var supervisorLoop = CreateLoop(source, time, executor, lifecycle, state);

        var outcome = await supervisorLoop.ExecuteOnceAsync();

        Assert.Empty(executor.Claims);
        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.NotNull(outcome.RunOutcome);
        Assert.Null(outcome.RunOutcome!.RunId);
        Assert.Equal(RunFailureReason.BudgetExhausted, outcome.RunOutcome.FailureReason);
        Assert.Equal(RunLifecycleAction.Blocked, outcome.LifecycleResult!.Action);
        Assert.Equal(TaskStopReason.BudgetExhausted, outcome.LifecycleResult.StopReason);

        // Regression: the early claim-time budget return used to skip Coordinator.Complete, leaking
        // an in-flight slot forever. The block must leave the pool and state idle, and the next
        // tick must still be able to claim and execute a different task.
        Assert.Equal(0, supervisorLoop.Coordinator.ActiveCount());
        Assert.False(supervisorLoop.Coordinator.HasInFlight());
        var idle = state.Snapshot();
        Assert.Equal(0, idle.ActiveCount);
        Assert.Equal("idle", idle.Status);

        await using (var verify = Database.CreateDbContext())
        {
            var blocked = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == graph.Task.Id);
            Assert.Equal(WorkItemStatus.Blocked, blocked.Status);
            Assert.Equal(TaskStopReason.BudgetExhausted, blocked.StopReason);
            Assert.Contains("$2.00", blocked.StopDetail, StringComparison.Ordinal);
            Assert.Contains("task budget", blocked.StopDetail, StringComparison.Ordinal);
            Assert.Null(blocked.LeaseOwner);
            Assert.False(await verify.Runs.AnyAsync(row => row.Attempt == 2 && row.TaskId == graph.Task.Id));

            var loop = await verify.ProjectLoops.SingleAsync();
            Assert.Equal(LoopStatus.Running, loop.Status);
            Assert.Null(loop.StopReason);
        }

        source.Next = new WorkItem(
            secondTask.Id,
            graph.Project.Id,
            secondTask.Title,
            TestClaim.For(secondTask, attempt: 1));
        var secondOutcome = await supervisorLoop.ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, secondOutcome.Kind);
        Assert.Equal(RunLifecycleAction.ReviewPending, secondOutcome.LifecycleResult!.Action);
        var executed = Assert.Single(executor.Claims);
        Assert.Equal(secondTask.Id, executed.TaskId);
        Assert.Equal(0, supervisorLoop.Coordinator.ActiveCount());
        Assert.False(supervisorLoop.Coordinator.HasInFlight());
        Assert.Equal(0, state.Snapshot().ActiveCount);
    }

    [Fact]
    public async Task ExecuteOnce_WhenTheLifecycleBlocksForATaskOnlyBudget_LeavesTheLoopRunning()
    {
        // The lifecycle reports BudgetExhausted for a task's own cap and for a project/daily
        // overspend alike, so a post-run block is not by itself a project stop. A scripted block
        // with an open project gate proves the task-only cap leaves the loop Running (S1).
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null);
        var claim = TestClaim.For(graph.Task);
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title, claim)
        };
        var runId = Guid.NewGuid();
        var executor = new RecordingRunExecutor
        {
            Outcome = new RunOutcome
            {
                RunId = runId,
                Status = RunStatus.Failed,
                FailureReason = RunFailureReason.BudgetExhausted,
                Feedback = "The task budget of $1.00 is exhausted: $1.00 spent by terminal runs."
            }
        };
        const string detail = "Attempt 1 of 3 ended Failed (BudgetExhausted); the task is blocked and is not retried because a retry would keep spending. The task budget of $1.00 is exhausted: $1.00 spent by terminal runs.";
        var lifecycle = new RecordingRunLifecycle
        {
            Result = new RunLifecycleResult
            {
                Action = RunLifecycleAction.Blocked,
                FromStatus = WorkItemStatus.Running,
                ToStatus = WorkItemStatus.Blocked,
                StopReason = TaskStopReason.BudgetExhausted,
                Detail = detail,
                RunId = runId
            }
        };

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now), executor, lifecycle)
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Equal(RunFailureReason.BudgetExhausted, outcome.RunOutcome!.FailureReason);
        Assert.Equal(TaskStopReason.BudgetExhausted, outcome.LifecycleResult!.StopReason);

        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.Null(loop.StopReason);
        Assert.Null(loop.StopDetail);
    }

    [Fact]
    public async Task ExecuteOnce_AfterAPostRunTaskBudgetBlock_ClaimsTheNextTaskAndKeepsTheLoopRunning()
    {
        // Regression for S1: a task that blocks on its own cap after the run must not stop the
        // project loop. The real lifecycle blocks the task; the project gate stays open, so the
        // next tick must claim and execute a different task in the same project.
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Running,
            budgetUsd: 100m,
            attempts: 1);

        TaskItem secondTask;
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.BudgetUsd = 2.00m;
            task.LeaseOwner = WorkerId;
            task.LeaseUntil = Now.AddMinutes(10);

            secondTask = new TaskItem
            {
                ProjectId = graph.Project.Id,
                Title = "Second task",
                Status = WorkItemStatus.Running,
                Attempts = 1,
                AgentAttempts = 1,
                LeaseOwner = WorkerId,
                LeaseUntil = Now.AddMinutes(10),
                AvailableAt = Now
            };
            db.TaskItems.Add(secondTask);
            await db.SaveChangesAsync();

            graph.Task.BudgetUsd = 2.00m;
            graph.Task.LeaseOwner = WorkerId;
            graph.Task.LeaseUntil = Now.AddMinutes(10);
        }

        var source = new RecordingWorkSource
        {
            Next = new WorkItem(
                graph.Task.Id,
                graph.Project.Id,
                graph.Task.Title,
                TestClaim.For(graph.Task, attempt: 1))
        };

        // The executor persists the failed run that reaches the task's own cap; the real lifecycle
        // then blocks only that task. The project spend ($2.00 of $100.00) stays below the gate.
        var executor = new RecordingRunExecutor
        {
            Handler = async (claim, token) =>
            {
                if (claim.TaskId != graph.Task.Id)
                {
                    return new RunOutcome
                    {
                        RunId = Guid.NewGuid(),
                        Status = RunStatus.Succeeded
                    };
                }

                var runId = Guid.NewGuid();
                await using (var runDb = Database.CreateDbContext())
                {
                    runDb.Runs.Add(new Run
                    {
                        Id = runId,
                        TaskId = graph.Task.Id,
                        AgentInstanceId = graph.Agent.Id,
                        Status = RunStatus.Failed,
                        FailureReason = RunFailureReason.BudgetExhausted.ToString(),
                        Attempt = 1,
                        StartedAt = Now.AddMinutes(-1),
                        EndedAt = Now,
                        CostUsd = 2.00m
                    });
                    await runDb.SaveChangesAsync(token);
                }

                return new RunOutcome
                {
                    RunId = runId,
                    Status = RunStatus.Failed,
                    FailureReason = RunFailureReason.BudgetExhausted,
                    Feedback = "The task budget of $2.00 is exhausted: $2.00 spent by terminal runs."
                };
            }
        };

        var time = new ManualTimeProvider(Now);
        var realLifecycle = CreateRealLifecycle(time);
        var lifecycle = new RecordingRunLifecycle
        {
            Handler = (runOutcome, taskClaim, token) =>
                taskClaim.TaskId == graph.Task.Id
                    ? realLifecycle.ApplyAsync(runOutcome, taskClaim, token)
                    : Task.FromResult(new RunLifecycleResult
                    {
                        Action = RunLifecycleAction.ReviewPending,
                        FromStatus = WorkItemStatus.Running,
                        ToStatus = WorkItemStatus.Review
                    })
        };
        var state = new SupervisorState(time);
        var supervisorLoop = CreateLoop(source, time, executor, lifecycle, state);

        var firstOutcome = await supervisorLoop.ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, firstOutcome.Kind);
        Assert.Equal(RunLifecycleAction.Blocked, firstOutcome.LifecycleResult!.Action);
        Assert.Equal(TaskStopReason.BudgetExhausted, firstOutcome.LifecycleResult.StopReason);
        var firstClaim = Assert.Single(executor.Claims);
        Assert.Equal(graph.Task.Id, firstClaim.TaskId);

        await using (var verify = Database.CreateDbContext())
        {
            var blocked = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == graph.Task.Id);
            Assert.Equal(WorkItemStatus.Blocked, blocked.Status);
            Assert.Equal(TaskStopReason.BudgetExhausted, blocked.StopReason);
            Assert.Null(blocked.LeaseOwner);

            var loop = await verify.ProjectLoops.SingleAsync();
            Assert.Equal(LoopStatus.Running, loop.Status);
            Assert.Null(loop.StopReason);
            Assert.Null(loop.StopDetail);
        }

        Assert.Equal(0, supervisorLoop.Coordinator.ActiveCount());
        Assert.False(supervisorLoop.Coordinator.HasInFlight());
        Assert.Equal(0, state.Snapshot().ActiveCount);

        source.Next = new WorkItem(
            secondTask.Id,
            graph.Project.Id,
            secondTask.Title,
            TestClaim.For(secondTask, attempt: 1));
        var secondOutcome = await supervisorLoop.ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, secondOutcome.Kind);
        Assert.Equal(RunLifecycleAction.ReviewPending, secondOutcome.LifecycleResult!.Action);
        Assert.Equal(2, executor.Claims.Count);
        Assert.Equal(secondTask.Id, executor.Claims[^1].TaskId);
        Assert.Equal(0, supervisorLoop.Coordinator.ActiveCount());
        Assert.False(supervisorLoop.Coordinator.HasInFlight());
        Assert.Equal(0, state.Snapshot().ActiveCount);

        await using (var verify = Database.CreateDbContext())
        {
            var loop = await verify.ProjectLoops.SingleAsync();
            Assert.Equal(LoopStatus.Running, loop.Status);
            Assert.Null(loop.StopReason);
        }
    }

    [Fact]
    public async Task ExecuteOnce_WhenTheRunExhaustsTheProjectBudget_StopsTheLoopWithTheProjectDetail()
    {
        // The stop gate was open at claim time; the run itself crosses the project cap. The post-run
        // re-read must still persist the project stop with the calculator detail, not the task's.
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null, budgetUsd: 5m);
        var claim = TestClaim.For(graph.Task);
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title, claim)
        };
        var runId = Guid.NewGuid();
        var executor = new RecordingRunExecutor
        {
            Handler = async (_, _) =>
            {
                await AddRunAsync(graph, RunStatus.Failed, 5m, Now.AddMinutes(-1), attempt: 1);
                return new RunOutcome
                {
                    RunId = runId,
                    Status = RunStatus.Failed,
                    FailureReason = RunFailureReason.BudgetExhausted,
                    Feedback = "The project budget of $5.00 is exhausted: $5.00 spent by terminal runs."
                };
            }
        };
        const string lifecycleDetail = "Attempt 1 of 3 ended Failed (BudgetExhausted); the task is blocked and is not retried because a retry would keep spending.";
        var lifecycle = new RecordingRunLifecycle
        {
            Result = new RunLifecycleResult
            {
                Action = RunLifecycleAction.Blocked,
                FromStatus = WorkItemStatus.Running,
                ToStatus = WorkItemStatus.Blocked,
                StopReason = TaskStopReason.BudgetExhausted,
                Detail = lifecycleDetail,
                RunId = runId
            }
        };

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now), executor, lifecycle)
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Equal(TaskStopReason.BudgetExhausted, outcome.LifecycleResult!.StopReason);

        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.Equal(LoopStopReason.BudgetExhausted, loop.StopReason);
        Assert.Contains("project budget", loop.StopDetail, StringComparison.Ordinal);
        Assert.Contains("$5.00", loop.StopDetail, StringComparison.Ordinal);
        Assert.Equal(ProjectLoopActors.Supervisor, loop.UpdatedBy);
        Assert.Equal(Now, loop.UpdatedAt);
    }


    [Fact]
    public async Task ExecuteOnce_WithANegativeProjectBudget_StopsWithAnInvalidBudgetDetail()
    {
        await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            budgetUsd: -1m);
        var source = new RecordingWorkSource();

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.BudgetExhausted, outcome.StopReason);
        Assert.Contains("invalid (negative)", outcome.StopDetail);
        Assert.Equal(0, source.Calls);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, row.Status);
        Assert.Equal(LoopStopReason.BudgetExhausted, row.StopReason);
        Assert.Equal(outcome.StopDetail, row.StopDetail);
    }

    [Theory]
    [InlineData("4.99", false)]
    [InlineData("5.00", true)]
    [InlineData("5.01", true)]
    public async Task ExecuteOnce_DailyBudgetGate_StopsAtAndAboveTheLimit(string spentToday, bool stops)
    {
        var spent = decimal.Parse(spentToday, CultureInfo.InvariantCulture);
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            budgetUsd: 100m,
            dailyBudgetUsd: 5m,
            addActiveRun: true);
        await AddRunAsync(graph, RunStatus.Succeeded, spent, Now.AddHours(-2), attempt: 1);

        var source = new RecordingWorkSource();
        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        if (stops)
        {
            Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
            Assert.Equal(LoopStopReason.BudgetExhausted, outcome.StopReason);
            Assert.Contains("daily budget", outcome.StopDetail);
            Assert.Contains("today (UTC)", outcome.StopDetail);
            Assert.Equal(0, source.Calls);
        }
        else
        {
            Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
            Assert.Equal(1, source.Calls);
        }

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(stops ? LoopStatus.Stopped : LoopStatus.Running, row.Status);
        Assert.Equal(stops ? LoopStopReason.BudgetExhausted : null, row.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_DailyBudgetGate_CountsOnlyRunsStartedTodayUtc()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            budgetUsd: 100m,
            dailyBudgetUsd: 5m,
            addActiveRun: true);
        await AddRunAsync(graph, RunStatus.Succeeded, 10m, Now.AddDays(-1), attempt: 1);
        await AddRunAsync(graph, RunStatus.Succeeded, 1m, Now.AddMinutes(-10), attempt: 2);

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now))
            .ExecuteOnceAsync();

        // Yesterday's $10 is project spend but not today's; only the $1 started today counts.
        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
    }

    [Fact]
    public async Task ExecuteOnce_WithNoDailyBudget_IgnoresTodayCost()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            budgetUsd: 100m,
            dailyBudgetUsd: null,
            addActiveRun: true);
        await AddRunAsync(graph, RunStatus.Succeeded, 50m, Now.AddHours(-2), attempt: 1);

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now))
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
    }

    [Fact]
    public async Task ExecuteOnce_BudgetGate_CountsOnlyTerminalRuns()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            budgetUsd: 10m);
        await AddRunAsync(graph, RunStatus.Running, 100m, Now.AddMinutes(-1), attempt: 1);

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now))
            .ExecuteOnceAsync();

        // The expensive run has not ended, so it is not budget spend; the active run also keeps
        // the queue-empty stop away until it finishes.
        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
    }

    [Fact]
    public async Task ExecuteOnce_IgnoresAnotherProjectsSpendAndFailures()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            budgetUsd: 10m,
            addActiveRun: true);

        TaskGraph other;
        await using (var db = Database.CreateDbContext())
        {
            await db.Projects
                .Where(project => project.Id == graph.Project.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(
                    project => project.CreatedAt,
                    Now.AddHours(-2)));

            other = await TestData.SeedTaskGraphAsync(db);
            other.Project.CreatedAt = Now.AddHours(-1);
            await db.SaveChangesAsync();
        }

        // The other project is expensive and its last three terminal runs all failed. None of it
        // may trigger this project's budget or repeated-failure gate.
        await AddRunAsync(other, RunStatus.Failed, 100m, Now.AddMinutes(-30), attempt: 1);
        await AddRunAsync(other, RunStatus.Failed, 100m, Now.AddMinutes(-20), attempt: 2);
        await AddRunAsync(other, RunStatus.Failed, 100m, Now.AddMinutes(-10), attempt: 3);

        var source = new RecordingWorkSource();
        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.Equal(1, source.Calls);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync(loopRow => loopRow.ProjectId == graph.Project.Id);
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Null(row.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithThreeLatestFailures_StopsWithRepeatedFailure()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null);
        await AddRunsAsync(graph, RunStatus.Succeeded, RunStatus.Failed, RunStatus.Failed, RunStatus.Failed);
        var source = new RecordingWorkSource();

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now)).ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.RepeatedFailure, outcome.StopReason);
        Assert.Contains("last 3 terminal runs", outcome.StopDetail);
        Assert.Equal(0, source.Calls);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, row.Status);
        Assert.Equal(LoopStopReason.RepeatedFailure, row.StopReason);
        Assert.Equal(outcome.StopDetail, row.StopDetail);
        Assert.Equal(ProjectLoopActors.Supervisor, row.UpdatedBy);
        Assert.Equal(Now, row.UpdatedAt);
    }

    [Theory]
    [InlineData(RunFailureReason.LeaseExpired)]
    [InlineData(RunFailureReason.LeaseLost)]
    public async Task ExecuteOnce_WithThreeLeaseInfrastructureFailures_KeepsTheLoopRunning(
        RunFailureReason reason)
    {
        // A worker outage leaves three recovered leases behind while the loop still has an active
        // run. Lease expiry/loss is infrastructure, so it must not consume the repeated-failure
        // streak and stop the project; the task infrastructure budget owns the retry.
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            addActiveRun: true);
        await AddFailedRunsAsync(graph, reason, count: 3);

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now))
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.NotEqual(LoopStopReason.RepeatedFailure, outcome.StopReason);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Null(row.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithInfrastructureOnlyFailureStreak_KeepsTheLoopRunning()
    {
        // Infrastructure-shaped failures (worker offline, worktree repair, locked worktree DLL,
        // timeout, lease expiry/loss) are retried on the task infrastructure budget. A streak made
        // only of them must not stop the project loop as a repeated agent failure.
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            addActiveRun: true);
        await using (var db = Database.CreateDbContext())
        {
            var failures = new (RunFailureReason Reason, string? Feedback)[]
            {
                (RunFailureReason.Infrastructure, "worker offline"),
                (RunFailureReason.Timeout, "run deadline"),
                (RunFailureReason.LeaseExpired, null),
                (RunFailureReason.LeaseLost, null),
                // The newest three include worktree repair and a legacy locked-DLL VerifyFailed,
                // which the old gate counted as task failures and stopped on.
                (RunFailureReason.WorktreeFailed, "worktree repair failed"),
                (RunFailureReason.WorktreeFailed, "worktree reuse failed"),
                (RunFailureReason.VerifyFailed, "error MSB3026: Could not copy a worktree DLL; the file is being used by another process.")
            };

            for (var index = 0; index < failures.Length; index++)
            {
                var startedAt = Now.AddMinutes(-(failures.Length - index + 1));
                db.Runs.Add(new Run
                {
                    TaskId = graph.Task.Id,
                    AgentInstanceId = graph.Agent.Id,
                    Status = RunStatus.Failed,
                    FailureReason = failures[index].Reason.ToString(),
                    Feedback = failures[index].Feedback,
                    Attempt = index + 1,
                    StartedAt = startedAt,
                    EndedAt = startedAt.AddSeconds(30)
                });
            }

            await db.SaveChangesAsync();
        }

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now))
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.NotEqual(LoopStopReason.RepeatedFailure, outcome.StopReason);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Null(row.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithLegacyLockedDllVerifyFailureStreak_KeepsTheLoopRunning()
    {
        // Older workers persisted a locked worktree DLL as VerifyFailed with the MSBuild code in
        // the feedback. The loop gate must still recognize that shape as infrastructure, while a
        // real VerifyFailed streak below still stops it.
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            addActiveRun: true);
        await using (var db = Database.CreateDbContext())
        {
            for (var index = 0; index < 3; index++)
            {
                var startedAt = Now.AddMinutes(-(3 - index + 1));
                db.Runs.Add(new Run
                {
                    TaskId = graph.Task.Id,
                    AgentInstanceId = graph.Agent.Id,
                    Status = RunStatus.Failed,
                    FailureReason = RunFailureReason.VerifyFailed.ToString(),
                    Feedback = "error msb3027: Could not copy the file because another process is using it.",
                    Attempt = index + 1,
                    StartedAt = startedAt,
                    EndedAt = startedAt.AddSeconds(30)
                });
            }

            await db.SaveChangesAsync();
        }

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now))
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.NotEqual(LoopStopReason.RepeatedFailure, outcome.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithThreeGenuineAgentFailures_StopsWithRepeatedFailure()
    {
        // The infrastructure exclusion must not widen: a task-attributable failure such as a
        // failed verify still stops the loop after the configured streak.
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null);
        await AddFailedRunsAsync(graph, RunFailureReason.VerifyFailed, count: 3);

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now))
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.RepeatedFailure, outcome.StopReason);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, row.Status);
        Assert.Equal(LoopStopReason.RepeatedFailure, row.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_TwoFailuresThenSuccessThenTwoFailures_DoesNotStop()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null, addActiveRun: true);
        await AddRunsAsync(
            graph,
            RunStatus.Failed,
            RunStatus.Failed,
            RunStatus.Succeeded,
            RunStatus.Failed,
            RunStatus.Failed);

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now))
            .ExecuteOnceAsync();

        // The latest three terminal runs are Succeeded, Failed, Failed: the success resets the
        // streak, so this is not a repeated failure.
        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Null(row.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithFewerFailuresThanTheMaximum_DoesNotStop()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null, addActiveRun: true);
        await AddRunsAsync(graph, RunStatus.Failed, RunStatus.Failed);

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now))
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
    }

    [Fact]
    public async Task ExecuteOnce_WithANonTerminalRunAfterTheFailures_SkipsItAndStops()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null, addActiveRun: true);
        await AddRunsAsync(graph, RunStatus.Failed, RunStatus.Failed, RunStatus.Failed);

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now))
            .ExecuteOnceAsync();

        // The active run is newer than the three failures but is not terminal, so it is skipped
        // and the failure streak still stops the loop.
        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.RepeatedFailure, outcome.StopReason);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStopReason.RepeatedFailure, row.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithASuccessAfterTheFailures_ResetsTheStreak()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null, addActiveRun: true);
        await AddRunsAsync(graph, RunStatus.Failed, RunStatus.Failed, RunStatus.Failed, RunStatus.Succeeded);

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now))
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
    }

    [Theory]
    [InlineData(RunStatus.Failed)]
    [InlineData(RunStatus.TimedOut)]
    [InlineData(RunStatus.Cancelled)]
    public async Task ExecuteOnce_EveryFailureStatusCountsTowardTheStreak(RunStatus status)
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null);
        await AddRunsAsync(graph, status, status, status);

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now))
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.RepeatedFailure, outcome.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithTheMaximumSetToOne_StopsAfterOneFailure()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null);
        await AddRunsAsync(graph, RunStatus.Failed);
        var options = new SupervisorOptions
        {
            WorkerId = WorkerId,
            MaxConsecutiveFailures = 1
        };

        var outcome = await CreateLoop(
                new RecordingWorkSource(),
                new ManualTimeProvider(Now),
                options: options)
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.RepeatedFailure, outcome.StopReason);
        Assert.Contains("last 1 terminal runs", outcome.StopDetail);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ExecuteOnce_WithANonPositiveMaximum_DisablesTheFailureGateInsteadOfStopping(
        int maxConsecutiveFailures)
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null, addActiveRun: true);
        await AddRunsAsync(graph, RunStatus.Failed, RunStatus.Failed, RunStatus.Failed);
        var options = new SupervisorOptions
        {
            WorkerId = WorkerId,
            MaxConsecutiveFailures = maxConsecutiveFailures
        };

        var outcome = await CreateLoop(
                new RecordingWorkSource(),
                new ManualTimeProvider(Now),
                options: options)
            .ExecuteOnceAsync();

        // Options validation rejects this in the host, but a direct Options.Create must not turn
        // an empty Take(0) streak into an immediate RepeatedFailure stop.
        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.NotEqual(LoopStopReason.RepeatedFailure, outcome.StopReason);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Null(row.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithWorkButNoDoneInsideTheWindow_StopsWithNoProgress()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddMinutes(-5),
            startedAt: Now.AddHours(-5));
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(
                graph.Task.Id,
                graph.Project.Id,
                graph.Task.Title,
                TestClaim.For(graph.Task))
        };
        var options = new SupervisorOptions
        {
            WorkerId = WorkerId,
            NoProgressWindowMinutes = 60
        };

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now), options: options)
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.NoProgress, outcome.StopReason);
        Assert.Contains("No task reached Done", outcome.StopDetail);
        Assert.Contains("1 Ready", outcome.StopDetail);
        Assert.Equal(0, source.Calls);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, row.Status);
        Assert.Equal(LoopStopReason.NoProgress, row.StopReason);
        Assert.Equal(outcome.StopDetail, row.StopDetail);
    }

    [Fact]
    public async Task ExecuteOnce_WithARecentDoneInsideTheWindow_DoesNotStopAndClaimsWork()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddMinutes(-5),
            startedAt: Now.AddHours(-5));

        await using (var db = Database.CreateDbContext())
        {
            db.TaskItems.Add(new TaskItem
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                Title = "already completed",
                Description = "done inside the window",
                AcceptanceCriteria = "done",
                Status = WorkItemStatus.Done,
                CompletedAt = Now.AddMinutes(-10),
                CreatedAt = Now.AddHours(-6)
            });
            await db.SaveChangesAsync();
        }

        var source = new RecordingWorkSource
        {
            Next = new WorkItem(
                graph.Task.Id,
                graph.Project.Id,
                graph.Task.Title,
                TestClaim.For(graph.Task))
        };
        var options = new SupervisorOptions
        {
            WorkerId = WorkerId,
            NoProgressWindowMinutes = 60
        };

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now), options: options)
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Equal(1, source.Calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ExecuteOnce_WithNoProgressDisabled_ClaimsWork(int windowMinutes)
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddMinutes(-5),
            startedAt: Now.AddHours(-5));
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(
                graph.Task.Id,
                graph.Project.Id,
                graph.Task.Title,
                TestClaim.For(graph.Task))
        };
        var options = new SupervisorOptions
        {
            WorkerId = WorkerId,
            NoProgressWindowMinutes = windowMinutes
        };

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now), options: options)
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public async Task ExecuteOnce_WithNoProgressAndTheRepeatedFailureGateDisabled_StillStopsWithNoProgress()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddMinutes(-5),
            startedAt: Now.AddHours(-5));
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(
                graph.Task.Id,
                graph.Project.Id,
                graph.Task.Title,
                TestClaim.For(graph.Task))
        };
        var options = new SupervisorOptions
        {
            WorkerId = WorkerId,
            NoProgressWindowMinutes = 60,
            MaxConsecutiveFailures = 0
        };

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now), options: options)
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.NoProgress, outcome.StopReason);
        Assert.Equal(0, source.Calls);
    }

    [Theory]
    [InlineData(WorkItemStatus.Running)]
    [InlineData(WorkItemStatus.Blocked)]
    [InlineData(WorkItemStatus.Review)]
    [InlineData(WorkItemStatus.Cancelled)]
    public async Task ExecuteOnce_WithAReadyTaskBlockedByADependency_DoesNotStopWithNoProgress(
        WorkItemStatus dependencyStatus)
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddMinutes(-5),
            startedAt: Now.AddHours(-5));

        await using (var db = Database.CreateDbContext())
        {
            var dependency = new TaskItem
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                Title = "unfinished dependency",
                Description = "test",
                AcceptanceCriteria = "test",
                Status = dependencyStatus,
                Priority = 0,
                CreatedAt = Now.AddHours(-6),
                AvailableAt = Now.AddHours(-6)
            };
            db.TaskItems.Add(dependency);

            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.DependsOnTaskIds = [dependency.Id];
            await db.SaveChangesAsync();
        }

        var options = new SupervisorOptions
        {
            WorkerId = WorkerId,
            NoProgressWindowMinutes = 60
        };

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now), options: options)
            .ExecuteOnceAsync();

        // The Ready row is real queued work, but the claim predicate cannot take it until the
        // dependency is Done. That is a wait, not retry churn.
        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.Equal(LoopWaitKind.Dependency, outcome.WaitKind);
        Assert.NotNull(outcome.NoWorkDetail);
        Assert.Contains("dependency", outcome.NoWorkDetail);

        await using var verify = Database.CreateDbContext();
        var loop = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.Null(loop.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithAReadyTaskInRetryBackoff_DoesNotStopWithNoProgress()
    {
        await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddMinutes(10),
            startedAt: Now.AddHours(-5));

        var options = new SupervisorOptions
        {
            WorkerId = WorkerId,
            NoProgressWindowMinutes = 60
        };

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now), options: options)
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.Equal(LoopWaitKind.Retry, outcome.WaitKind);
        Assert.NotNull(outcome.NoWorkDetail);
        Assert.Contains("backoff", outcome.NoWorkDetail);

        await using var verify = Database.CreateDbContext();
        var loop = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.Null(loop.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithAReadyTaskForAnUnstaffedRole_DoesNotStopWithNoProgress()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddMinutes(-5),
            startedAt: Now.AddHours(-5));

        // The role exists but the project has no agent for it, so the claim can never match.
        await using (var db = Database.CreateDbContext())
        {
            var agent = await db.Agents.SingleAsync(row => row.Id == graph.Agent.Id);
            db.Agents.Remove(agent);
            await db.SaveChangesAsync();
        }

        var options = new SupervisorOptions
        {
            WorkerId = WorkerId,
            NoProgressWindowMinutes = 60
        };

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now), options: options)
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.Equal(LoopWaitKind.RoleStaffing, outcome.WaitKind);
        Assert.NotNull(outcome.NoWorkDetail);
        Assert.Contains(graph.Role.Name, outcome.NoWorkDetail);

        await using var verify = Database.CreateDbContext();
        var loop = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.Null(loop.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithAReadyTaskOnAFullWorker_DoesNotStopWithNoProgress()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Ready,
            availableAt: Now.AddMinutes(-5),
            startedAt: Now.AddHours(-5));

        string workerName;
        await using (var db = Database.CreateDbContext())
        {
            var worker = new WorkerNode
            {
                Name = $"full-worker-{Guid.NewGuid():N}",
                TokenHash = Guid.NewGuid().ToString("N"),
                EffectiveSessionCapacity = 1,
                RecommendedSessionCapacity = 1,
                LastSeenAt = Now
            };
            db.Workers.Add(worker);
            workerName = worker.Name;

            var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
            project.DefaultWorkerId = worker.Id;

            // A claimed task fills the worker's only lane. No run row is needed: the capacity
            // predicate counts the Running task, and the missing run keeps this test independent
            // of the active-run wait.
            var runningTask = new TaskItem
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                Title = "already-running",
                Description = "test",
                AcceptanceCriteria = "test",
                Status = WorkItemStatus.Running,
                Priority = 0,
                CreatedAt = Now.AddMinutes(-20),
                AvailableAt = Now.AddMinutes(-20),
                StartedAt = Now.AddMinutes(-1),
                LeaseOwner = WorkerId,
                LeaseUntil = Now.AddMinutes(10),
                ClaimedAgentId = graph.Agent.Id
            };
            db.TaskItems.Add(runningTask);
            await db.SaveChangesAsync();
        }

        var options = new SupervisorOptions
        {
            WorkerId = WorkerId,
            NoProgressWindowMinutes = 60
        };

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now), options: options)
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.Equal(LoopWaitKind.WorkerCapacity, outcome.WaitKind);
        Assert.NotNull(outcome.NoWorkDetail);
        Assert.Contains(workerName, outcome.NoWorkDetail);

        await using var verify = Database.CreateDbContext();
        var loop = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.Null(loop.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithAnActiveRunOlderThanTheNoProgressWindow_KeepsRunning()
    {
        await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            startedAt: Now.AddHours(-5),
            addActiveRun: true);

        var source = new RecordingWorkSource();
        var options = new SupervisorOptions
        {
            WorkerId = WorkerId,
            NoProgressWindowMinutes = 60
        };

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now), options: options)
            .ExecuteOnceAsync();

        // A run that is still executing is progress in flight, not retry churn. A hung run is
        // bounded by its own deadline and lease recovery, not by stopping the project.
        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.Null(outcome.StopReason);
        Assert.Equal(1, source.Calls);

        await using var verify = Database.CreateDbContext();
        var loop = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.Null(loop.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WithAStalledRunningClaimAndNoActiveRun_StopsWithNoProgress()
    {
        // A Running row with no run and no live pipeline is a claim that cannot finish on its own.
        // It is the "active" half of the real-stall case: the supervisor must still stop instead of
        // waiting forever for a run that does not exist.
        await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Running,
            startedAt: Now.AddHours(-5));

        var source = new RecordingWorkSource();
        var options = new SupervisorOptions
        {
            WorkerId = WorkerId,
            NoProgressWindowMinutes = 60
        };

        var outcome = await CreateLoop(source, new ManualTimeProvider(Now), options: options)
            .ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Stopped, outcome.Kind);
        Assert.Equal(LoopStopReason.NoProgress, outcome.StopReason);
        Assert.Contains("1 Running", outcome.StopDetail);
        Assert.Equal(0, source.Calls);

        await using var verify = Database.CreateDbContext();
        var loop = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.Equal(LoopStopReason.NoProgress, loop.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_AfterRepeatedFailureAndHumanRestart_DoesNotStopOnTheOldStreak()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            startedAt: Now.AddHours(-1));
        await AddRunsAsync(graph, RunStatus.Failed, RunStatus.Failed, RunStatus.Failed);

        var time = new ManualTimeProvider(Now);
        var factory = Database.CreateFactory();
        var store = new ProjectLoopStore(factory, time);
        var source = new RecordingWorkSource();
        var loop = CreateLoop(source, time);

        var stopped = await loop.ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Stopped, stopped.Kind);
        Assert.Equal(LoopStopReason.RepeatedFailure, stopped.StopReason);
        Assert.Equal(0, source.Calls);

        // A human restart sets a new StartedAt. The old failures remain durable history but are
        // before the new marker, so the restarted loop must be allowed to claim work.
        var restartAt = Now.AddMinutes(10);
        var restarted = await store.StartAsync(graph.Project.Id, ProjectLoopActors.Human, restartAt);
        Assert.True(restarted.Succeeded);
        Assert.Equal(restartAt, restarted.Loop.StartedAt);

        time.UtcNow = restartAt;
        source.Next = new WorkItem(
            graph.Task.Id,
            graph.Project.Id,
            graph.Task.Title,
            TestClaim.For(graph.Task));

        var outcome = await loop.ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Equal(1, source.Calls);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Null(row.StopReason);
        Assert.Equal(restartAt, row.StartedAt);
        Assert.Equal(
            3,
            await db.Runs.CountAsync(run => run.Task.ProjectId == graph.Project.Id && run.StartedAt < restartAt));
    }

    [Fact]
    public async Task ExecuteOnce_StopGates_DeadlineWinsOverBudgetAndFailures()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            deadlineAt: Now.AddMinutes(-1),
            budgetUsd: 1m);
        await AddRunsAsync(graph, RunStatus.Failed, RunStatus.Failed, RunStatus.Failed);
        await using (var db = Database.CreateDbContext())
        {
            await db.Runs
                .Where(run => run.TaskId == graph.Task.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(run => run.CostUsd, 1m));
        }

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now))
            .ExecuteOnceAsync();

        Assert.Equal(LoopStopReason.Deadline, outcome.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_StopGates_BudgetWinsOverRepeatedFailures()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            deadlineAt: Now.AddHours(1),
            budgetUsd: 1m);
        await AddRunsAsync(graph, RunStatus.Failed, RunStatus.Failed, RunStatus.Failed);
        await using (var db = Database.CreateDbContext())
        {
            await db.Runs
                .Where(run => run.TaskId == graph.Task.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(run => run.CostUsd, 1m));
        }

        var outcome = await CreateLoop(new RecordingWorkSource(), new ManualTimeProvider(Now))
            .ExecuteOnceAsync();

        Assert.Equal(LoopStopReason.BudgetExhausted, outcome.StopReason);
    }

    [Fact]
    public async Task ExecuteOnce_WhenTheStopLosesToAHumanPause_ReturnsIdleAndKeepsThePausedRow()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running, null, null);
        var factory = Database.CreateFactory();
        var time = new ManualTimeProvider(Now);
        var store = new ProjectLoopStore(factory, time);
        var source = new CallbackWorkSource(async () =>
        {
            // A human pauses after the loop read the Running row but before it decides to stop.
            var paused = await store.PauseAsync(graph.Project.Id, ProjectLoopActors.Human, Now.AddSeconds(1));
            Assert.True(paused.Succeeded);
            return null;
        });

        var outcome = await CreateLoop(source, time).ExecuteOnceAsync();

        Assert.Equal(LoopOutcomeKind.Idle, outcome.Kind);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Paused, row.Status);
        Assert.Equal(LoopStopReason.PausedByHuman, row.StopReason);
        Assert.Equal("Paused by human.", row.StopDetail);
        Assert.Equal(ProjectLoopActors.Human, row.UpdatedBy);
    }

    private RunLifecycle CreateRealLifecycle(TimeProvider time)
    {
        var factory = Database.CreateFactory();
        return new RunLifecycle(
            factory,
            new DapperTaskQueue(factory, time),
            new RunEventStore(factory, time),
            Options.Create(new SupervisorOptions
            {
                WorkerId = WorkerId,
                RetryBackoffSeconds = 0
            }),
            time,
            NullLogger<RunLifecycle>.Instance);
    }

    [Fact]
    public async Task ExecuteOnce_WithAReviewInFlight_DoesNotBlockAQueueEmptyTickOrStartASecondReviewer()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Review,
            availableAt: Now.AddMinutes(-1));
        await AddRunsAsync(graph, RunStatus.Succeeded);

        var reviewGate = new BlockingReviewGate();
        var loop = CreateLoop(
            new RecordingWorkSource(),
            new ManualTimeProvider(Now),
            reviewGate: reviewGate);

        var first = loop.ExecuteOnceAsync();
        await reviewGate.Started.WaitAsync(TimeSpan.FromSeconds(10));

        // The first tick is waiting on the reviewer outside the claim gate. A queue-empty tick must
        // finish instead of blocking on the gate, and it must not start a duplicate reviewer.
        var second = await loop.ExecuteOnceAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(LoopOutcomeKind.NoWork, second.Kind);
        Assert.Equal(1, reviewGate.Calls);

        reviewGate.Complete();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ExecuteBuilderOnce_ReviewPending_ReleasesTheSlotAndLeavesTheReviewToTheLane()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Review,
            availableAt: Now.AddMinutes(-1),
            attempts: 1);
        var work = new WorkItem(
            graph.Task.Id,
            graph.Project.Id,
            graph.Task.Title,
            TestClaim.For(graph.Task));
        var source = new RecordingWorkSource { Next = work };
        var executor = new RecordingRunExecutor();
        var lifecycle = new RecordingRunLifecycle
        {
            Result = new RunLifecycleResult
            {
                Action = RunLifecycleAction.ReviewPending,
                FromStatus = WorkItemStatus.Running,
                ToStatus = WorkItemStatus.Review
            }
        };
        var reviewGate = new RecordingReviewGate();
        var loop = CreateLoop(
            source,
            new ManualTimeProvider(Now),
            executor,
            lifecycle,
            reviewGate: reviewGate);

        var builder = await loop.ExecuteBuilderOnceAsync(graph.Project.Id);

        // The builder pipeline reports the run and leaves the reviewer to its own lane: the
        // in-flight slot is already released and no reviewer session was started.
        Assert.Equal(LoopOutcomeKind.RanTask, builder.Kind);
        Assert.Equal(RunLifecycleAction.ReviewPending, builder.LifecycleResult!.Action);
        Assert.Equal(ReviewGateOutcome.Skipped, builder.Review!.Outcome);
        Assert.Empty(reviewGate.Calls);
        Assert.False(loop.Coordinator.HasInFlight());
        Assert.Equal(0, loop.Coordinator.ActiveCount());

        var reviewed = await loop.ReviewPendingRunAsync(
            builder.Work!.Claim!,
            builder.RunOutcome!);

        Assert.Equal(LoopOutcomeKind.NoWork, reviewed.Kind);
        Assert.Equal(LoopWaitKind.Review, reviewed.WaitKind);
        Assert.Equal(ReviewGateOutcome.Approved, reviewed.Review!.Outcome);
        Assert.Single(reviewGate.Calls);
        Assert.NotNull(reviewed.Review.ApprovalId);
        Assert.False(loop.Coordinator.ReviewInFlight);
    }

    [Fact]
    public async Task ExecuteBuilderOnce_WithADueReview_DoesNotStopQueueEmptyAndLeavesItForTheLane()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Review,
            availableAt: Now.AddMinutes(-1));
        await AddRunsAsync(graph, RunStatus.Succeeded);

        var reviewGate = new RecordingReviewGate();
        var loop = CreateLoop(
            new RecordingWorkSource(),
            new ManualTimeProvider(Now),
            reviewGate: reviewGate);

        var builder = await loop.ExecuteBuilderOnceAsync(graph.Project.Id);

        // No builder work is claimable, but a due review is not an empty queue: the builder lane
        // reports the wait and never starts the reviewer itself.
        Assert.Equal(LoopOutcomeKind.NoWork, builder.Kind);
        Assert.Equal(LoopWaitKind.Review, builder.WaitKind);
        Assert.Empty(reviewGate.Calls);

        await using (var db = Database.CreateDbContext())
        {
            var row = await db.ProjectLoops.SingleAsync();
            Assert.Equal(LoopStatus.Running, row.Status);
            Assert.Null(row.StopReason);
        }

        var advanced = await loop.ExecuteReviewOnceAsync(graph.Project.Id);

        Assert.Equal(LoopOutcomeKind.NoWork, advanced.Kind);
        Assert.Equal(ReviewGateOutcome.Approved, advanced.Review!.Outcome);
        Assert.Single(reviewGate.Calls);
        Assert.Contains("review gate advanced", advanced.NoWorkDetail, StringComparison.OrdinalIgnoreCase);
        Assert.False(loop.Coordinator.ReviewInFlight);
    }

    [Fact]
    public async Task ExecuteReviewOnce_WithCompetingDueReviews_SelectsPriorityThenOldestDeterministically()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Review,
            availableAt: Now.AddMinutes(-5));
        await AddRunsAsync(graph, RunStatus.Succeeded);

        Guid expectedTaskId;
        await using (var db = Database.CreateDbContext())
        {
            // The seeded row is the oldest but has the worst human priority. Two later rows share
            // the urgent priority; the older one must win the tie. Before the explicit ORDER BY
            // the query returned physical/insertion order, so the lane could review the old row
            // (or flip between ticks) instead of the urgent one.
            var seeded = await db.TaskItems.SingleAsync(task => task.Id == graph.Task.Id);
            seeded.Priority = 5;
            seeded.CreatedAt = Now.AddMinutes(-30);

            var olderUrgent = new TaskItem
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                Title = "urgent review older",
                Description = "test",
                AcceptanceCriteria = "test",
                Status = WorkItemStatus.Review,
                Priority = 1,
                Attempts = 1,
                MaxAttempts = 3,
                AvailableAt = Now.AddMinutes(-5),
                CreatedAt = Now.AddMinutes(-20)
            };
            var newerUrgent = new TaskItem
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                Title = "urgent review newer",
                Description = "test",
                AcceptanceCriteria = "test",
                Status = WorkItemStatus.Review,
                Priority = 1,
                Attempts = 1,
                MaxAttempts = 3,
                AvailableAt = Now.AddMinutes(-5),
                CreatedAt = Now.AddMinutes(-1)
            };
            db.TaskItems.AddRange(olderUrgent, newerUrgent);
            await db.SaveChangesAsync();

            foreach (var taskId in new[] { olderUrgent.Id, newerUrgent.Id })
            {
                db.Runs.Add(new Run
                {
                    TaskId = taskId,
                    AgentInstanceId = graph.Agent.Id,
                    Status = RunStatus.Succeeded,
                    Attempt = 1,
                    StartedAt = Now.AddMinutes(-10),
                    EndedAt = Now.AddMinutes(-9)
                });
            }

            await db.SaveChangesAsync();
            expectedTaskId = olderUrgent.Id;
        }

        var reviewGate = new RecordingReviewGate();
        var loop = CreateLoop(
            new RecordingWorkSource(),
            new ManualTimeProvider(Now),
            reviewGate: reviewGate);

        var outcome = await loop.ExecuteReviewOnceAsync(graph.Project.Id);

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.Equal(ReviewGateOutcome.Approved, outcome.Review!.Outcome);
        var call = Assert.Single(reviewGate.Calls);
        Assert.Equal(expectedTaskId, call.TaskId);
    }

    [Fact]
    public async Task ExecuteReviewOnce_WithACorruptPayloadAndAHealthyReview_SelectsTheHealthyReviewFirst()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Review,
            availableAt: Now.AddMinutes(-5));

        Guid healthyTaskId;
        await using (var db = Database.CreateDbContext())
        {
            // The corrupt row is the oldest but has the worst human priority. Without the explicit
            // ORDER BY the query was free to return it first on every tick, starving the healthy
            // review even though the corrupt row could never produce a verdict.
            var corrupt = await db.TaskItems.SingleAsync(task => task.Id == graph.Task.Id);
            corrupt.Priority = 5;
            corrupt.CreatedAt = Now.AddMinutes(-30);
            corrupt.Attempts = 1;
            corrupt.AgentAttempts = 1;

            var corruptRun = new Run
            {
                Id = Guid.CreateVersion7(),
                TaskId = corrupt.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = Now.AddMinutes(-10),
                EndedAt = Now.AddMinutes(-9)
            };
            db.Runs.Add(corruptRun);
            db.Approvals.Add(new Approval
            {
                RunId = corruptRun.Id,
                Kind = ReviewSchema.ReviewKind,
                PayloadJson = "\"unreadable-review-payload\"",
                Status = ApprovalStatus.Approved,
                CreatedAt = Now.AddMinutes(-9),
                DecidedAt = Now.AddMinutes(-9)
            });

            var healthy = new TaskItem
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                Title = "healthy review",
                Description = "test",
                AcceptanceCriteria = "test",
                Status = WorkItemStatus.Review,
                Priority = 1,
                Attempts = 1,
                AgentAttempts = 1,
                MaxAttempts = 3,
                AvailableAt = Now.AddMinutes(-5),
                CreatedAt = Now.AddMinutes(-20)
            };
            db.TaskItems.Add(healthy);
            await db.SaveChangesAsync();

            var healthyRun = new Run
            {
                Id = Guid.CreateVersion7(),
                TaskId = healthy.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = Now.AddMinutes(-10),
                EndedAt = Now.AddMinutes(-9)
            };
            db.Runs.Add(healthyRun);
            db.Approvals.Add(new Approval
            {
                RunId = healthyRun.Id,
                Kind = ReviewSchema.ReviewKind,
                PayloadJson = ReviewJson.Serialize(new ReviewApprovalPayload
                {
                    TaskId = healthy.Id,
                    RunId = healthyRun.Id,
                    Attempt = 1,
                    Verdict = ReviewVerdict.Reject,
                    Summary = "The change needs another test.",
                    Feedback = "Add the missing regression test.",
                    CreatedAt = Now.AddMinutes(-9)
                }),
                Status = ApprovalStatus.Rejected,
                CreatedAt = Now.AddMinutes(-9),
                DecidedAt = Now.AddMinutes(-9)
            });
            await db.SaveChangesAsync();

            healthyTaskId = healthy.Id;
        }

        var reviewGate = new RecordingReviewGate();
        var loop = CreateLoop(
            new RecordingWorkSource(),
            new ManualTimeProvider(Now),
            reviewGate: reviewGate);

        var outcome = await loop.ExecuteReviewOnceAsync(graph.Project.Id);

        Assert.Equal(LoopOutcomeKind.NoWork, outcome.Kind);
        Assert.NotNull(outcome.Review);
        var call = Assert.Single(reviewGate.Calls);
        Assert.Equal(healthyTaskId, call.TaskId);
    }

    [Fact]
    public async Task ExecuteBuilderOnce_WithBudgetForOneRun_StartsTheSingleRunAndReservesIt()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Running,
            attempts: 1,
            budgetUsd: 1m);
        await SetClaimLeaseAsync(graph.Task);
        var claim = TestClaim.For(graph.Task);
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title, claim)
        };
        var executor = new GatedRunExecutor();
        var loop = CreateLoop(source, new ManualTimeProvider(Now), executor);
        loop.Coordinator.SetCapacity(2);

        var tick = loop.ExecuteBuilderOnceAsync(graph.Project.Id);
        await executor.WaitForStartedAsync(1).WaitAsync(TimeSpan.FromSeconds(10));
        executor.ReleaseAll();
        var outcome = await tick.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        var executed = Assert.Single(executor.Claims);
        Assert.Equal(graph.Task.Id, executed.TaskId);

        await using var db = Database.CreateDbContext();
        var reservation = await db.BudgetReservations.AsNoTracking().SingleAsync();
        Assert.Equal(graph.Project.Id, reservation.ProjectId);
        Assert.Equal(graph.Task.Id, reservation.TaskId);
        Assert.Equal(1, reservation.Attempt);
        Assert.Equal(1m, reservation.AmountUsd);
        Assert.Null(reservation.ExpiresAt);
    }

    [Fact]
    public async Task ExecuteBuilderOnce_WithTwoConcurrentClaimsAndBudgetForOne_StartsOnlyOneRun()
    {
        // S23: both ticks could pass the terminal-spend gate before either run cost was persisted.
        // The first claim reserves the whole budget, so the second tick must wait, not claim.
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Running,
            attempts: 1,
            budgetUsd: 1m);
        await SetClaimLeaseAsync(graph.Task);
        var secondTask = await AddRunningTaskAsync(graph, "Second concurrent task");
        var firstClaim = TestClaim.For(graph.Task);
        var secondClaim = TestClaim.For(secondTask);
        var pending = new Queue<WorkItem>(
        [
            new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title, firstClaim),
            new WorkItem(secondTask.Id, graph.Project.Id, secondTask.Title, secondClaim)
        ]);
        var source = new CallbackWorkSource(() =>
            Task.FromResult(pending.Count > 0 ? pending.Dequeue() : null));
        var executor = new GatedRunExecutor();
        var loop = CreateLoop(source, new ManualTimeProvider(Now), executor);
        loop.Coordinator.SetCapacity(2);

        var first = loop.ExecuteBuilderOnceAsync(graph.Project.Id);
        await executor.WaitForStartedAsync(1).WaitAsync(TimeSpan.FromSeconds(10));

        var second = await loop.ExecuteBuilderOnceAsync(graph.Project.Id)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(LoopOutcomeKind.NoWork, second.Kind);
        Assert.Equal(LoopWaitKind.Budget, second.WaitKind);
        Assert.Contains("project budget", second.NoWorkDetail, StringComparison.Ordinal);
        Assert.Equal(1, executor.StartedCount);
        Assert.Equal(1, executor.MaxConcurrent);
        Assert.DoesNotContain(executor.Claims, claim => claim.TaskId == secondTask.Id);

        await using (var db = Database.CreateDbContext())
        {
            // One reservation fills the $1 budget; the second task was never claimed or run.
            var reservation = await db.BudgetReservations.AsNoTracking().SingleAsync();
            Assert.Equal(graph.Task.Id, reservation.TaskId);
            Assert.Equal(1, reservation.Attempt);
            Assert.Equal(1m, reservation.AmountUsd);

            var loopRow = await db.ProjectLoops.AsNoTracking().SingleAsync();
            Assert.Equal(LoopStatus.Running, loopRow.Status);
            Assert.Null(loopRow.StopReason);
            Assert.False(await db.Runs.AnyAsync(run => run.TaskId == secondTask.Id));
        }

        executor.ReleaseAll();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, executor.StartedCount);
    }

    [Fact]
    public async Task ExecuteBuilderOnce_WithTwoConcurrentClaimsAndDailyBudgetForOne_WaitsOnTheDailyReservation()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Running,
            attempts: 1,
            budgetUsd: 100m,
            dailyBudgetUsd: 1m);
        await SetClaimLeaseAsync(graph.Task);
        var secondTask = await AddRunningTaskAsync(graph, "Second daily-budget task");
        var pending = new Queue<WorkItem>(
        [
            new WorkItem(
                graph.Task.Id,
                graph.Project.Id,
                graph.Task.Title,
                TestClaim.For(graph.Task)),
            new WorkItem(
                secondTask.Id,
                graph.Project.Id,
                secondTask.Title,
                TestClaim.For(secondTask))
        ]);
        var source = new CallbackWorkSource(() =>
            Task.FromResult(pending.Count > 0 ? pending.Dequeue() : null));
        var executor = new GatedRunExecutor();
        var loop = CreateLoop(source, new ManualTimeProvider(Now), executor);
        loop.Coordinator.SetCapacity(2);

        var first = loop.ExecuteBuilderOnceAsync(graph.Project.Id);
        await executor.WaitForStartedAsync(1).WaitAsync(TimeSpan.FromSeconds(10));

        var second = await loop.ExecuteBuilderOnceAsync(graph.Project.Id)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(LoopOutcomeKind.NoWork, second.Kind);
        Assert.Equal(LoopWaitKind.Budget, second.WaitKind);
        Assert.Contains("daily budget", second.NoWorkDetail, StringComparison.Ordinal);
        Assert.Equal(1, executor.StartedCount);

        await using var db = Database.CreateDbContext();
        var reservation = await db.BudgetReservations.AsNoTracking().SingleAsync();
        Assert.Equal(graph.Task.Id, reservation.TaskId);
        Assert.Equal(1m, reservation.AmountUsd);
        Assert.Equal(LoopStatus.Running, (await db.ProjectLoops.AsNoTracking().SingleAsync()).Status);

        executor.ReleaseAll();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(RunStatus.Succeeded)]
    [InlineData(RunStatus.Failed)]
    [InlineData(RunStatus.Cancelled)]
    public async Task ExecuteOnce_WhenTheRunEndsTerminal_ReleasesItsBudgetReservation(RunStatus status)
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Running,
            attempts: 1,
            budgetUsd: 1m);
        await SetClaimLeaseAsync(graph.Task);
        var claim = TestClaim.For(graph.Task);
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title, claim)
        };
        using var started = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var startedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new TerminalRunGatedExecutor(
            Database.CreateFactory(),
            graph.Agent.Id,
            status,
            1m,
            startedSignal,
            releaseSignal);
        var time = new ManualTimeProvider(Now);
        var loop = CreateLoop(source, time, executor, CreateRealLifecycle(time));

        var tick = loop.ExecuteBuilderOnceAsync(graph.Project.Id);
        await startedSignal.Task.WaitAsync(started.Token);
        releaseSignal.TrySetResult();
        var outcome = await tick.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Equal(status, outcome.RunOutcome!.Status);

        await using var db = Database.CreateDbContext();
        Assert.False(await db.BudgetReservations.AnyAsync());
        var run = await db.Runs.AsNoTracking().SingleAsync();
        Assert.Equal(status, run.Status);
        Assert.Equal(1m, run.CostUsd);
        var spent = await db.Runs.AsNoTracking().SumAsync(row => row.CostUsd + row.ReviewCostUsd);
        Assert.Equal(1m, spent);
    }

    [Fact]
    public async Task ExecuteOnce_WhenShutdownCancelsTheExecutor_AppliesTheTerminalLifecycleWithANonCancelledWriteToken()
    {
        // R10: the executor classifies its own shutdown cancellation as infrastructure, and the
        // loop must still apply that terminal outcome even though the caller token is cancelled.
        // Otherwise the run is terminal while the task stays Running until lease recovery and the
        // S23 reservation stays held.
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Running,
            attempts: 1,
            budgetUsd: 1m);
        await SetClaimLeaseAsync(graph.Task);
        var claim = TestClaim.For(graph.Task);
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title, claim)
        };

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new ShutdownSimulatingExecutor(
            Database.CreateFactory(),
            graph.Agent.Id,
            1m,
            started);
        var time = new ManualTimeProvider(Now);
        var realLifecycle = CreateRealLifecycle(time);
        CancellationToken? lifecycleToken = null;
        var lifecycle = new RecordingRunLifecycle
        {
            Handler = (runOutcome, taskClaim, token) =>
            {
                lifecycleToken = token;
                return realLifecycle.ApplyAsync(runOutcome, taskClaim, token);
            }
        };
        var loop = CreateLoop(source, time, executor, lifecycle);

        var tick = loop.ExecuteBuilderOnceAsync(graph.Project.Id, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        var outcome = await tick.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);
        Assert.Equal(RunFailureReason.Infrastructure, outcome.RunOutcome!.FailureReason);
        Assert.NotEqual(RunFailureReason.Unexpected, outcome.RunOutcome.FailureReason);
        Assert.Equal(RunLifecycleAction.Retried, outcome.LifecycleResult!.Action);

        // The terminal lifecycle write must not inherit the cancelled caller token.
        Assert.NotNull(lifecycleToken);
        Assert.Equal(CancellationToken.None, lifecycleToken.Value);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Null(task.LeaseOwner);
        Assert.Null(task.LeaseUntil);
        Assert.Equal(0, task.AgentAttempts);
        Assert.Equal(1, task.InfrastructureAttempts);
        Assert.False(await db.BudgetReservations.AnyAsync());

        var run = await db.Runs.AsNoTracking().SingleAsync(row => row.Id == outcome.RunOutcome.RunId);
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(RunFailureReason.Infrastructure.ToString(), run.FailureReason);
        Assert.Equal(1m, run.CostUsd);

        Assert.Equal(LoopStatus.Running, (await db.ProjectLoops.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task ExecuteOnce_WhenATaskCapBlocksTheClaim_ReleasesTheBuilderReservation()
    {
        var graph = await SeedProjectWithLoopAsync(
            LoopStatus.Running,
            null,
            null,
            taskStatus: WorkItemStatus.Running,
            attempts: 2,
            budgetUsd: 100m);
        await AddRunAsync(graph, RunStatus.Succeeded, 2m, Now.AddMinutes(-20), attempt: 1);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.BudgetUsd = 2m;
            task.LeaseOwner = WorkerId;
            task.LeaseUntil = Now.AddMinutes(10);
            await db.SaveChangesAsync();

            graph.Task.BudgetUsd = 2m;
            graph.Task.LeaseOwner = WorkerId;
            graph.Task.LeaseUntil = Now.AddMinutes(10);
        }

        var claim = TestClaim.For(graph.Task, attempt: 2);
        var source = new RecordingWorkSource
        {
            Next = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title, claim)
        };
        var executor = new RecordingRunExecutor();
        var time = new ManualTimeProvider(Now);

        var outcome = await CreateLoop(source, time, executor, CreateRealLifecycle(time))
            .ExecuteOnceAsync();

        Assert.Empty(executor.Claims);
        Assert.Equal(RunFailureReason.BudgetExhausted, outcome.RunOutcome!.FailureReason);
        Assert.Equal(TaskStopReason.BudgetExhausted, outcome.LifecycleResult!.StopReason);

        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.BudgetReservations.AnyAsync());
        var blocked = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, blocked.Status);
        Assert.Equal(TaskStopReason.BudgetExhausted, blocked.StopReason);
        Assert.Equal(LoopStatus.Running, (await verify.ProjectLoops.AsNoTracking().SingleAsync()).Status);
    }

    private async Task SetClaimLeaseAsync(TaskItem task)
    {
        await using var db = Database.CreateDbContext();
        var row = await db.TaskItems.SingleAsync(item => item.Id == task.Id);
        row.LeaseOwner = WorkerId;
        row.LeaseUntil = Now.AddMinutes(10);
        await db.SaveChangesAsync();

        task.LeaseOwner = WorkerId;
        task.LeaseUntil = Now.AddMinutes(10);
    }

    private async Task<TaskItem> AddRunningTaskAsync(TaskGraph graph, string title)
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
            Priority = 3,
            Attempts = 1,
            AgentAttempts = 1,
            MaxAttempts = 3,
            AvailableAt = Now,
            LeaseOwner = WorkerId,
            LeaseUntil = Now.AddMinutes(10)
        };

        db.TaskItems.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    /// <summary>
    /// A gated executor that persists one terminal run row, like the real executor does before it
    /// returns. The gate proves the reservation exists while the run is in flight.
    /// </summary>
    private sealed class TerminalRunGatedExecutor(
        IDbContextFactory<AtriumDbContext> factory,
        Guid agentId,
        RunStatus status,
        decimal costUsd,
        TaskCompletionSource started,
        TaskCompletionSource release) : IRunExecutor
    {
        public async Task<RunOutcome> ExecuteAsync(
            TaskClaim claim,
            CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);

            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var endedAt = DateTimeOffset.UtcNow;
            var run = new Run
            {
                TaskId = claim.TaskId,
                AgentInstanceId = agentId,
                Status = status,
                Attempt = claim.Attempt,
                StartedAt = endedAt.AddMinutes(-1),
                EndedAt = endedAt,
                CostUsd = costUsd,
                FailureReason = status == RunStatus.Failed
                    ? RunFailureReason.OpenCodeFailed.ToString()
                    : null
            };
            db.Runs.Add(run);
            await db.SaveChangesAsync(cancellationToken);

            return RunOutcome.FromRun(run);
        }
    }

    /// <summary>
    /// Simulates the fixed executor during a graceful shutdown: it observes the caller
    /// cancellation, persists the terminal infrastructure run with None, and returns that outcome
    /// instead of throwing. The loop must then apply the lifecycle with a non-cancelled token.
    /// </summary>
    private sealed class ShutdownSimulatingExecutor(
        IDbContextFactory<AtriumDbContext> factory,
        Guid agentId,
        decimal costUsd,
        TaskCompletionSource started) : IRunExecutor
    {
        public async Task<RunOutcome> ExecuteAsync(
            TaskClaim claim,
            CancellationToken cancellationToken = default)
        {
            started.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Graceful shutdown: the real executor now terminalizes on this path.
            }

            await using var db = await factory.CreateDbContextAsync(CancellationToken.None);
            var endedAt = DateTimeOffset.UtcNow;
            var run = new Run
            {
                TaskId = claim.TaskId,
                AgentInstanceId = agentId,
                Status = RunStatus.Failed,
                FailureReason = RunFailureReason.Infrastructure.ToString(),
                Feedback = RunExecutor.ShutdownFeedback,
                Attempt = claim.Attempt,
                StartedAt = endedAt.AddMinutes(-1),
                EndedAt = endedAt,
                CostUsd = costUsd
            };
            db.Runs.Add(run);
            await db.SaveChangesAsync(CancellationToken.None);

            return RunOutcome.FromRun(run);
        }
    }

    private SupervisorLoop CreateLoop(
        IWorkSource source,
        TimeProvider time,
        IRunExecutor? executor = null,
        IRunLifecycle? lifecycle = null,
        SupervisorState? state = null,
        SupervisorOptions? options = null,
        ITaskQueue? queue = null,
        IReviewGate? reviewGate = null)
    {
        var factory = Database.CreateFactory();
        var supervisorOptions = options ?? new SupervisorOptions();
        supervisorOptions.WorkerId = WorkerId;

        return new SupervisorLoop(
            factory,
            new ProjectLoopStore(factory, time),
            queue ?? new DapperTaskQueue(factory, time),
            source,
            executor ?? new RecordingRunExecutor(),
            lifecycle ?? new RecordingRunLifecycle(),
            reviewGate ?? new NoOpReviewGate(),
            state ?? new SupervisorState(time),
            Options.Create(supervisorOptions),
            time,
            NullLogger<SupervisorLoop>.Instance);
    }

    private async Task<TaskGraph> SeedProjectWithLoopAsync(
        LoopStatus status,
        LoopStopReason? reason,
        string? detail,
        WorkItemStatus taskStatus = WorkItemStatus.Backlog,
        DateTimeOffset? availableAt = null,
        DateTimeOffset? deadlineAt = null,
        decimal? budgetUsd = null,
        decimal? dailyBudgetUsd = null,
        bool addActiveRun = false,
        DateTimeOffset? startedAt = null,
        int attempts = 0,
        int maxAttempts = 3)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Task.Status = taskStatus;
        graph.Task.Attempts = attempts;
        graph.Task.AgentAttempts = attempts;
        graph.Task.MaxAttempts = maxAttempts;
        if (availableAt is { } available)
        {
            graph.Task.AvailableAt = available;
        }

        if (budgetUsd is { } budget)
        {
            graph.Project.BudgetUsd = budget;
        }

        if (dailyBudgetUsd is { } daily)
        {
            graph.Project.DailyBudgetUsd = daily;
        }

        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = graph.Project.Id,
            Status = status,
            StopReason = reason,
            StopDetail = detail,
            StartedAt = startedAt
                ?? (status is LoopStatus.Running or LoopStatus.Paused ? Now.AddHours(-1) : null),
            DeadlineAt = deadlineAt,
            UpdatedAt = Now.AddHours(-1),
            UpdatedBy = ProjectLoopActors.Human
        });

        if (addActiveRun)
        {
            // A non-terminal run is skipped by the terminal-run queries. Attempt 100 keeps it out
            // of the attempt sequence the test helpers use.
            db.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 100,
                StartedAt = Now.AddSeconds(-1)
            });
        }

        await db.SaveChangesAsync();
        return graph;
    }

    /// <summary>Adds terminal or active runs in the given oldest-to-newest order.</summary>
    private async Task AddRunsAsync(TaskGraph graph, params RunStatus[] statuses)
    {
        await using var db = Database.CreateDbContext();

        for (var index = 0; index < statuses.Length; index++)
        {
            var status = statuses[index];
            var startedAt = Now.AddMinutes(-(statuses.Length - index + 1));

            db.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = status,
                Attempt = index + 1,
                StartedAt = startedAt,
                EndedAt = IsTerminal(status) ? startedAt.AddSeconds(30) : null
            });
        }

        await db.SaveChangesAsync();
    }

    /// <summary>Adds failed runs with one persisted failure reason in oldest-to-newest order.</summary>
    private async Task AddFailedRunsAsync(
        TaskGraph graph,
        RunFailureReason reason,
        int count)
    {
        await using var db = Database.CreateDbContext();

        for (var index = 0; index < count; index++)
        {
            var startedAt = Now.AddMinutes(-(count - index + 1));

            db.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Failed,
                FailureReason = reason.ToString(),
                Attempt = index + 1,
                StartedAt = startedAt,
                EndedAt = startedAt.AddSeconds(30)
            });
        }

        await db.SaveChangesAsync();
    }

    private async Task AddRunAsync(
        TaskGraph graph,
        RunStatus status,
        decimal costUsd,
        DateTimeOffset startedAt,
        int attempt,
        decimal reviewCostUsd = 0m)
    {
        await using var db = Database.CreateDbContext();
        db.Runs.Add(new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = status,
            Attempt = attempt,
            StartedAt = startedAt,
            EndedAt = IsTerminal(status) ? startedAt.AddMinutes(1) : null,
            CostUsd = costUsd,
            ReviewCostUsd = reviewCostUsd
        });
        await db.SaveChangesAsync();
    }

    private static bool IsTerminal(RunStatus status) =>
        status is RunStatus.Succeeded
            or RunStatus.Failed
            or RunStatus.TimedOut
            or RunStatus.Cancelled;

    /// <summary>Work source that runs a test action before answering.</summary>
    private sealed class CallbackWorkSource(Func<Task<WorkItem?>> next) : IWorkSource
    {
        public Task<WorkItem?> TryGetNextAsync(
            Guid projectId,
            string workerId,
            CancellationToken cancellationToken = default) => next();
    }
}
