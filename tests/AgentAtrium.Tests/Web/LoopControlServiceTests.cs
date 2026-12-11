using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

[Collection(DatabaseCollection.Name)]
public sealed class LoopControlServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task StartPauseResumeStop_RoundTripsThroughTheDurableRowAndSignalsTheWorker()
    {
        var graph = await SeedGraphAsync(availableAt: DateTimeOffset.UtcNow.AddMinutes(-5));
        var time = new ManualTimeProvider(Now);
        var (service, signal, _) = CreateService(time);
        var startWait = signal.WaitAsync(TimeSpan.FromSeconds(10));
        var started = await service.StartAsync(graph.Project.Id, ProjectLoopActors.Human);
        Assert.True(started.Succeeded);
        Assert.Equal(LoopStatus.Running, started.Status!.Status);
        Assert.Equal(Now, started.Status.StartedAt);
        Assert.Equal(Now.AddHours(8), started.Status.DeadlineAt);
        Assert.Equal(1, started.Status.ReadyCount);
        Assert.True(await startWait.WaitAsync(TimeSpan.FromSeconds(10)));

        var paused = await service.PauseAsync(graph.Project.Id, ProjectLoopActors.Human);
        Assert.True(paused.Succeeded);
        Assert.Equal(LoopStatus.Paused, paused.Status!.Status);
        Assert.Equal(LoopStopReason.PausedByHuman, paused.Status.StopReason);
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(10)));

        // Pause time does not consume the wall-clock budget: one hour later the deadline moves
        // forward by that hour on resume.
        time.UtcNow = Now.AddHours(1);
        var resumed = await service.ResumeAsync(graph.Project.Id, ProjectLoopActors.Human);
        Assert.True(resumed.Succeeded);
        Assert.Equal(LoopStatus.Running, resumed.Status!.Status);
        Assert.Null(resumed.Status.StopReason);
        Assert.Equal(Now.AddHours(9), resumed.Status.DeadlineAt);
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(10)));

        var stopped = await service.StopAsync(graph.Project.Id, ProjectLoopActors.Human);
        Assert.True(stopped.Succeeded);
        Assert.Equal(LoopStatus.Stopped, stopped.Status!.Status);
        Assert.Equal(LoopStopReason.StoppedByHuman, stopped.Status.StopReason);
        Assert.Equal("Stopped by human from the board.", stopped.Status.StopDetail);
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(10)));

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, row.Status);
        Assert.Equal(LoopStopReason.StoppedByHuman, row.StopReason);
        Assert.Equal(ProjectLoopActors.Human, row.UpdatedBy);
        Assert.Equal(Now.AddHours(1), row.UpdatedAt);
        Assert.Equal(Now.AddHours(9), row.DeadlineAt);
    }

    [Fact]
    public async Task InvalidAction_ReturnsATypedErrorAndDoesNotPersistOrSignal()
    {
        var graph = await SeedGraphAsync();
        await SetLoopAsync(graph.Project.Id, LoopStatus.Running);
        var time = new ManualTimeProvider(Now);
        var (service, _, _) = CreateService(time);

        var result = await service.StartAsync(graph.Project.Id, ProjectLoopActors.Human);

        Assert.False(result.Succeeded);
        Assert.Equal(LoopControlError.InvalidState, result.Error);
        Assert.Contains("Cannot start", result.Message);
        Assert.Contains("Running", result.Message);

        await using var db = Database.CreateDbContext();
        Assert.Equal(LoopStatus.Running, (await db.ProjectLoops.SingleAsync()).Status);
    }

    [Fact]
    public async Task Action_AfterAnotherActorChangedTheRow_LosesCleanlyAndKeepsTheirState()
    {
        var graph = await SeedGraphAsync();
        await SetLoopAsync(graph.Project.Id, LoopStatus.Running);
        var time = new ManualTimeProvider(Now);
        var (service, _, _) = CreateService(time);

        // Simulate another human (or the supervisor) pausing the loop after the board read it.
        await SetLoopAsync(
            graph.Project.Id,
            LoopStatus.Paused,
            LoopStopReason.PausedByHuman,
            "Paused by another actor.",
            "another-actor",
            Now.AddMinutes(-1));

        var result = await service.PauseAsync(graph.Project.Id, ProjectLoopActors.Human);

        Assert.False(result.Succeeded);
        Assert.Equal(LoopControlError.InvalidState, result.Error);
        Assert.Contains("Paused", result.Message);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Paused, row.Status);
        Assert.Equal("another-actor", row.UpdatedBy);
        Assert.Equal("Paused by another actor.", row.StopDetail);
        Assert.Equal(Now.AddMinutes(-1), row.UpdatedAt);
    }

    [Fact]
    public async Task GetStatus_ReturnsQueueDepthActiveTaskAndLiveWorkerState()
    {
        var graph = await SeedGraphAsync(availableAt: DateTimeOffset.UtcNow.AddMinutes(-5));
        await SetLoopAsync(graph.Project.Id, LoopStatus.Running);

        await using (var db = Database.CreateDbContext())
        {
            db.TaskItems.AddRange(
                NewTask(graph, "ready-one", WorkItemStatus.Ready, DateTimeOffset.UtcNow.AddMinutes(-5)),
                NewTask(graph, "ready-two", WorkItemStatus.Ready, DateTimeOffset.UtcNow.AddMinutes(-4)),
                NewTask(graph, "not-yet", WorkItemStatus.Ready, DateTimeOffset.UtcNow.AddHours(1)),
                NewTask(graph, "already-done", WorkItemStatus.Done, DateTimeOffset.UtcNow.AddHours(-1)));

            var runningTask = NewTask(graph, "active-task", WorkItemStatus.Running, Now.AddMinutes(-10));
            db.TaskItems.Add(runningTask);
            await db.SaveChangesAsync();

            db.Runs.Add(new Run
            {
                TaskId = runningTask.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = Now.AddMinutes(-3)
            });
            await db.SaveChangesAsync();
        }

        var time = new ManualTimeProvider(Now);
        var (service, _, state) = CreateService(time);
        state.MarkAlive("worker-9");
        state.Tick();

        var result = await service.GetStatusAsync(graph.Project.Id);

        Assert.True(result.Succeeded);
        var status = result.Status!;
        Assert.Equal(graph.Project.Id, status.ProjectId);
        Assert.Equal(graph.Project.Name, status.ProjectName);
        Assert.Equal(LoopStatus.Running, status.Status);
        Assert.Equal(3, status.ReadyCount);
        Assert.Equal(1, status.ActiveRunCount);
        Assert.Equal("active-task", status.ActiveTask!.Title);
        Assert.Equal(RunStatus.Running, status.ActiveTask.RunStatus);
        Assert.Equal("worker-9", status.Worker.WorkerId);
        Assert.True(status.Worker.IsAlive);
        Assert.Equal(Now, status.Worker.LastTick);
    }

    [Fact]
    public async Task GetStatus_ForAnUnknownProject_ReturnsANotFoundError()
    {
        var time = new ManualTimeProvider(Now);
        var (service, _, _) = CreateService(time);

        var result = await service.GetStatusAsync(Guid.NewGuid());

        Assert.False(result.Succeeded);
        Assert.Equal(LoopControlError.ProjectNotFound, result.Error);
        Assert.Null(result.Status);
    }

    [Fact]
    public async Task GetStatus_ForAProjectWithoutALoopRow_ReadsStoppedWithoutInsertingOne()
    {
        var graph = await SeedGraphAsync();
        var time = new ManualTimeProvider(Now);
        var (service, _, _) = CreateService(time);

        var result = await service.GetStatusAsync(graph.Project.Id);

        Assert.True(result.Succeeded);
        Assert.Equal(LoopStatus.Stopped, result.Status!.Status);
        // No row means there is no update evidence to show. The read must not invent a timestamp
        // or an actor that never wrote the row.
        Assert.Null(result.Status.UpdatedAt);
        Assert.Null(result.Status.UpdatedBy);

        await using var db = Database.CreateDbContext();
        Assert.False(await db.ProjectLoops.AnyAsync(loop => loop.ProjectId == graph.Project.Id));
    }

    [Fact]
    public async Task StartOutsideWorkingHours_SetsTheOverrideAndPauseClearsIt()
    {
        var graph = await SeedGraphAsync();
        var time = new ManualTimeProvider(Now);
        var factory = Database.CreateFactory();
        var schedules = new SupervisorScheduleStore(factory, time);
        await using (var db = Database.CreateDbContext())
        {
            db.ProjectSupervisorSchedules.Add(new ProjectSupervisorSchedule
            {
                ProjectId = graph.Project.Id,
                Enabled = true,
                TimeZoneId = "UTC",
                Windows = [new SupervisorWorkingWindow(SupervisorWeekday.EveryDay, "10:00", "12:00")],
                FinishInProgress = true,
                CreatedAt = Now.AddDays(-1),
                UpdatedAt = Now.AddDays(-1),
                UpdatedBy = SupervisorScheduleActors.Human
            });
            await db.SaveChangesAsync();
        }

        var (service, _, _) = CreateService(time, schedules);

        var started = await service.StartAsync(graph.Project.Id, ProjectLoopActors.Human);
        Assert.True(started.Succeeded);

        await using (var verify = Database.CreateDbContext())
        {
            var schedule = await verify.ProjectSupervisorSchedules.AsNoTracking()
                .SingleAsync(row => row.ProjectId == graph.Project.Id);
            Assert.Equal(Now.AddMinutes(60), schedule.ManualOverrideUntil);
            Assert.Equal(ProjectLoopActors.Human, schedule.UpdatedBy);
        }

        var paused = await service.PauseAsync(graph.Project.Id, ProjectLoopActors.Human);
        Assert.True(paused.Succeeded);

        await using var after = Database.CreateDbContext();
        var cleared = await after.ProjectSupervisorSchedules.AsNoTracking()
            .SingleAsync(row => row.ProjectId == graph.Project.Id);
        Assert.Null(cleared.ManualOverrideUntil);
    }

    [Fact]
    public async Task StartInsideWorkingHours_DoesNotSetAnOverride()
    {
        var graph = await SeedGraphAsync();
        var time = new ManualTimeProvider(Now);
        var factory = Database.CreateFactory();
        var schedules = new SupervisorScheduleStore(factory, time);
        await using (var db = Database.CreateDbContext())
        {
            db.ProjectSupervisorSchedules.Add(new ProjectSupervisorSchedule
            {
                ProjectId = graph.Project.Id,
                Enabled = true,
                TimeZoneId = "UTC",
                Windows = [new SupervisorWorkingWindow(SupervisorWeekday.EveryDay, "09:00", "12:00")],
                FinishInProgress = true,
                CreatedAt = Now.AddDays(-1),
                UpdatedAt = Now.AddDays(-1),
                UpdatedBy = SupervisorScheduleActors.Human
            });
            await db.SaveChangesAsync();
        }

        var (service, _, _) = CreateService(time, schedules);

        var started = await service.StartAsync(graph.Project.Id, ProjectLoopActors.Human);

        Assert.True(started.Succeeded);
        await using var verify = Database.CreateDbContext();
        var schedule = await verify.ProjectSupervisorSchedules.AsNoTracking()
            .SingleAsync(row => row.ProjectId == graph.Project.Id);
        Assert.Null(schedule.ManualOverrideUntil);
    }

    private (LoopControlService Service, SupervisorSignal Signal, SupervisorState State) CreateService(
        TimeProvider time,
        SupervisorScheduleStore? schedules = null)
    {
        var factory = Database.CreateFactory();
        var state = new SupervisorState(time);
        var signal = new SupervisorSignal(time);
        var service = new LoopControlService(
            factory,
            new ProjectLoopStore(factory, time),
            new DapperTaskQueue(factory),
            state,
            signal,
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            time,
            NullLogger<LoopControlService>.Instance,
            access: null,
            maintenance: null,
            schedules: schedules,
            scheduleOptions: Options.Create(new SupervisorScheduleOptions
            {
                ManualOverrideMinutes = 60
            }));

        return (service, signal, state);
    }

    private async Task<TaskGraph> SeedGraphAsync(DateTimeOffset? availableAt = null)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Task.AvailableAt = availableAt ?? DateTimeOffset.UtcNow.AddMinutes(-5);
        await db.SaveChangesAsync();
        return graph;
    }

    private async Task SetLoopAsync(
        Guid projectId,
        LoopStatus status,
        LoopStopReason? reason = null,
        string? detail = null,
        string actor = ProjectLoopActors.Supervisor,
        DateTimeOffset? updatedAt = null)
    {
        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.SingleOrDefaultAsync(row => row.ProjectId == projectId);
        if (loop is null)
        {
            loop = new ProjectLoop { ProjectId = projectId };
            db.ProjectLoops.Add(loop);
        }

        loop.Status = status;
        loop.StopReason = reason;
        loop.StopDetail = detail;
        loop.UpdatedBy = actor;
        loop.UpdatedAt = updatedAt ?? Now;
        await db.SaveChangesAsync();
    }

    private static TaskItem NewTask(
        TaskGraph graph,
        string title,
        WorkItemStatus status,
        DateTimeOffset availableAt) => new()
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = title,
            Description = "test",
            AcceptanceCriteria = "test",
            Status = status,
            AvailableAt = availableAt,
            CreatedAt = availableAt,
            MaxAttempts = 3
        };
}
