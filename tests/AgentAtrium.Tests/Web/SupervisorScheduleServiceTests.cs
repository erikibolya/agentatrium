using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The hosted working-hours pass against PostgreSQL. The tests assert durable loop rows and the
/// in-flight run row, not only the service's returned counts.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class SupervisorScheduleServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    private static readonly SupervisorWorkingWindow InsideWindow =
        new(SupervisorWeekday.Tuesday, "08:00", "10:00");

    private static readonly SupervisorWorkingWindow OutsideWindow =
        new(SupervisorWeekday.Tuesday, "10:00", "12:00");

    [Fact]
    public async Task InsideWindow_StartsAStoppedQueueEmptyLoopWithWork()
    {
        var graph = await SeedAsync(
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            enabled: true,
            InsideWindow);

        var result = await CreateService().RunOnceAsync();

        Assert.Equal(1, result.Started);
        await AssertLoopAsync(
            graph.Project.Id,
            LoopStatus.Running,
            stopReason: null,
            actor: ProjectLoopActors.Scheduler);
    }

    [Fact]
    public async Task InsideWindow_DoesNotStartAHumanStopBudgetOrFailureStop()
    {
        var stopReasons = new[]
        {
            LoopStopReason.StoppedByHuman,
            LoopStopReason.BudgetExhausted,
            LoopStopReason.Deadline,
            LoopStopReason.RepeatedFailure,
            LoopStopReason.NoProgress
        };

        foreach (var reason in stopReasons)
        {
            var graph = await SeedAsync(
                LoopStatus.Stopped,
                reason,
                enabled: true,
                InsideWindow);

            var result = await CreateService().RunOnceAsync();

            Assert.Equal(0, result.Started);
            await AssertLoopAsync(graph.Project.Id, LoopStatus.Stopped, reason);
        }
    }

    [Fact]
    public async Task OutsideWindow_PausesRunningLoopAndLeavesTheInFlightRunAlone()
    {
        var graph = await SeedAsync(
            LoopStatus.Running,
            stopReason: null,
            enabled: true,
            OutsideWindow);
        Guid runId;
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.Status = WorkItemStatus.Running;
            task.StartedAt = Now.AddMinutes(-2);
            task.LeaseOwner = "seed";
            task.LeaseUntil = Now.AddMinutes(10);
            var run = new Run
            {
                TaskId = task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = Now.AddMinutes(-2)
            };
            db.Runs.Add(run);
            await db.SaveChangesAsync();
            runId = run.Id;
        }

        var result = await CreateService().RunOnceAsync();

        Assert.Equal(1, result.Paused);
        await AssertLoopAsync(graph.Project.Id, LoopStatus.Paused, LoopStopReason.PausedBySchedule);

        await using var verify = Database.CreateDbContext();
        var persistedRun = await verify.Runs.AsNoTracking().SingleAsync(row => row.Id == runId);
        Assert.Equal(RunStatus.Running, persistedRun.Status);
        Assert.Null(persistedRun.EndedAt);
        var taskAfter = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == graph.Task.Id);
        Assert.Equal(WorkItemStatus.Running, taskAfter.Status);
    }

    [Fact]
    public async Task OutsideWindow_DoesNotPauseAHumanPauseOrAStoppedLoop()
    {
        var paused = await SeedAsync(
            LoopStatus.Paused,
            LoopStopReason.PausedByHuman,
            enabled: true,
            OutsideWindow);
        var deployPaused = await SeedAsync(
            LoopStatus.Paused,
            LoopStopReason.PausedForDeploy,
            enabled: true,
            OutsideWindow);
        var stopped = await SeedAsync(
            LoopStatus.Stopped,
            LoopStopReason.StoppedByHuman,
            enabled: true,
            OutsideWindow);

        var result = await CreateService().RunOnceAsync();

        Assert.Equal(0, result.Paused);
        Assert.Equal(0, result.Started);
        await AssertLoopAsync(paused.Project.Id, LoopStatus.Paused, LoopStopReason.PausedByHuman);
        await AssertLoopAsync(deployPaused.Project.Id, LoopStatus.Paused, LoopStopReason.PausedForDeploy);
        await AssertLoopAsync(stopped.Project.Id, LoopStatus.Stopped, LoopStopReason.StoppedByHuman);
    }

    [Fact]
    public async Task DisabledSchedule_ResumesOnlyItsOwnPause()
    {
        var schedulePaused = await SeedAsync(
            LoopStatus.Paused,
            LoopStopReason.PausedBySchedule,
            enabled: false,
            windows: []);
        var humanPaused = await SeedAsync(
            LoopStatus.Paused,
            LoopStopReason.PausedByHuman,
            enabled: false,
            windows: []);

        var result = await CreateService().RunOnceAsync();

        Assert.Equal(1, result.Resumed);
        await AssertLoopAsync(
            schedulePaused.Project.Id,
            LoopStatus.Running,
            stopReason: null,
            actor: ProjectLoopActors.Scheduler);
        await AssertLoopAsync(humanPaused.Project.Id, LoopStatus.Paused, LoopStopReason.PausedByHuman);
    }

    [Fact]
    public async Task InsideWindow_ResumesASchedulePausedLoop()
    {
        var graph = await SeedAsync(
            LoopStatus.Paused,
            LoopStopReason.PausedBySchedule,
            enabled: true,
            InsideWindow);
        await using (var db = Database.CreateDbContext())
        {
            var loop = await db.ProjectLoops.SingleAsync(row => row.ProjectId == graph.Project.Id);
            loop.DeadlineAt = Now.AddHours(4);
            loop.UpdatedAt = Now.AddHours(-2);
            await db.SaveChangesAsync();
        }

        var result = await CreateService().RunOnceAsync();

        Assert.Equal(1, result.Resumed);
        await AssertLoopAsync(
            graph.Project.Id,
            LoopStatus.Running,
            stopReason: null,
            actor: ProjectLoopActors.Scheduler);
        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.AsNoTracking().SingleAsync(loop => loop.ProjectId == graph.Project.Id);
        Assert.Equal(Now.AddHours(6), row.DeadlineAt);
    }

    [Fact]
    public async Task ManualOverride_KeepsTheLoopRunningUntilItExpires()
    {
        var graph = await SeedAsync(
            LoopStatus.Running,
            stopReason: null,
            enabled: true,
            OutsideWindow);
        await SetOverrideAsync(graph.Project.Id, Now.AddMinutes(10));

        var during = await CreateService().RunOnceAsync();

        Assert.Equal(0, during.Paused);
        await AssertLoopAsync(graph.Project.Id, LoopStatus.Running, stopReason: null);

        await SetOverrideAsync(graph.Project.Id, Now.AddMinutes(-1));
        var after = await CreateService().RunOnceAsync();

        Assert.Equal(1, after.Paused);
        await AssertLoopAsync(graph.Project.Id, LoopStatus.Paused, LoopStopReason.PausedBySchedule);
    }

    [Fact]
    public async Task ManualOverride_ResumesASchedulePauseWhenTheHumanAskedToRunNow()
    {
        var graph = await SeedAsync(
            LoopStatus.Paused,
            LoopStopReason.PausedBySchedule,
            enabled: true,
            OutsideWindow);
        await SetOverrideAsync(graph.Project.Id, Now.AddMinutes(10));

        var result = await CreateService().RunOnceAsync();

        Assert.Equal(1, result.Resumed);
        await AssertLoopAsync(graph.Project.Id, LoopStatus.Running, stopReason: null);
    }

    [Fact]
    public async Task MaintenanceGate_BlocksEveryAction()
    {
        var graph = await SeedAsync(
            LoopStatus.Running,
            stopReason: null,
            enabled: true,
            OutsideWindow);
        var gate = new MaintenanceGate();
        gate.BlockClaims();

        var result = await CreateService(gate).RunOnceAsync();

        Assert.True(result.Skipped);
        await AssertLoopAsync(graph.Project.Id, LoopStatus.Running, stopReason: null);
    }

    [Fact]
    public async Task RepeatedTicks_AreIdempotent()
    {
        var graph = await SeedAsync(
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            enabled: true,
            InsideWindow);
        var service = CreateService();

        var first = await service.RunOnceAsync();
        var second = await service.RunOnceAsync();

        Assert.Equal(1, first.Started);
        Assert.Equal(0, second.Started);
        Assert.Equal(0, second.Paused);
        await AssertLoopAsync(graph.Project.Id, LoopStatus.Running, stopReason: null);
    }

    [Fact]
    public async Task OutsideWindow_ASchedulePauseIsANoOp()
    {
        var graph = await SeedAsync(
            LoopStatus.Paused,
            LoopStopReason.PausedBySchedule,
            enabled: true,
            OutsideWindow);

        var result = await CreateService().RunOnceAsync();

        Assert.Equal(0, result.Paused);
        Assert.Equal(0, result.Resumed);
        await AssertLoopAsync(graph.Project.Id, LoopStatus.Paused, LoopStopReason.PausedBySchedule);
    }

    [Fact]
    public async Task InsideWindow_WithoutClaimableWork_DoesNotStartAnEmptyLoop()
    {
        var graph = await SeedAsync(
            LoopStatus.Stopped,
            LoopStopReason.QueueEmpty,
            enabled: true,
            InsideWindow);
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.Status = WorkItemStatus.Done;
            task.CompletedAt = Now.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var result = await CreateService().RunOnceAsync();

        Assert.Equal(0, result.Started);
        await AssertLoopAsync(graph.Project.Id, LoopStatus.Stopped, LoopStopReason.QueueEmpty);
    }

    private SupervisorScheduleService CreateService(MaintenanceGate? gate = null)
    {
        var factory = Database.CreateFactory();
        var time = new ManualTimeProvider(Now);
        return new SupervisorScheduleService(
            new SupervisorScheduleStore(factory, time),
            new ProjectLoopStore(factory, time),
            new DapperTaskQueue(factory, time),
            factory,
            new SupervisorSignal(time),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            Options.Create(new SupervisorScheduleOptions
            {
                PollSeconds = 45,
                ManualOverrideMinutes = 60
            }),
            time,
            NullLogger<SupervisorScheduleService>.Instance,
            gate);
    }

    private async Task<TaskGraph> SeedAsync(
        LoopStatus status,
        LoopStopReason? stopReason,
        bool enabled,
        params SupervisorWorkingWindow[] windows)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Task.AvailableAt = Now.AddMinutes(-5);
        graph.Task.CreatedAt = Now.AddMinutes(-5);
        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = graph.Project.Id,
            Status = status,
            StopReason = stopReason,
            UpdatedAt = Now.AddMinutes(-5),
            UpdatedBy = ProjectLoopActors.Human
        });
        db.ProjectSupervisorSchedules.Add(new ProjectSupervisorSchedule
        {
            ProjectId = graph.Project.Id,
            Enabled = enabled,
            TimeZoneId = "UTC",
            Windows = windows.ToList(),
            FinishInProgress = true,
            CreatedAt = Now.AddDays(-1),
            UpdatedAt = Now.AddDays(-1),
            UpdatedBy = SupervisorScheduleActors.Human
        });
        await db.SaveChangesAsync();
        return graph;
    }

    private async Task SetOverrideAsync(Guid projectId, DateTimeOffset until)
    {
        await using var db = Database.CreateDbContext();
        var schedule = await db.ProjectSupervisorSchedules.SingleAsync(row => row.ProjectId == projectId);
        schedule.ManualOverrideUntil = until;
        schedule.UpdatedAt = Now;
        await db.SaveChangesAsync();
    }

    private async Task AssertLoopAsync(
        Guid projectId,
        LoopStatus status,
        LoopStopReason? stopReason,
        string? actor = null)
    {
        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.AsNoTracking().SingleAsync(row => row.ProjectId == projectId);
        Assert.Equal(status, loop.Status);
        Assert.Equal(stopReason, loop.StopReason);
        if (actor is not null)
        {
            Assert.Equal(actor, loop.UpdatedBy);
        }
    }
}
