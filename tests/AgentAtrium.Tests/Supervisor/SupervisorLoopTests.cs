using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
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

    private SupervisorLoop CreateLoop(
        IWorkSource source,
        TimeProvider time,
        RecordingRunExecutor? executor = null,
        RecordingRunLifecycle? lifecycle = null,
        SupervisorState? state = null)
    {
        var factory = Database.CreateFactory();
        return new SupervisorLoop(
            factory,
            new ProjectLoopStore(factory, time),
            source,
            executor ?? new RecordingRunExecutor(),
            lifecycle ?? new RecordingRunLifecycle(),
            state ?? new SupervisorState(time),
            Options.Create(new SupervisorOptions { WorkerId = WorkerId }),
            time,
            NullLogger<SupervisorLoop>.Instance);
    }

    private async Task<TaskGraph> SeedProjectWithLoopAsync(
        LoopStatus status,
        LoopStopReason? reason,
        string? detail)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = graph.Project.Id,
            Status = status,
            StopReason = reason,
            StopDetail = detail,
            UpdatedAt = Now.AddHours(-1),
            UpdatedBy = ProjectLoopActors.Human
        });
        await db.SaveChangesAsync();
        return graph;
    }
}
