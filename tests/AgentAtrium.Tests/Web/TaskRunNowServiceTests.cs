using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The task-level Run now action over PostgreSQL. It must raise a Ready task to the top of the real
/// queue, wake the supervisor, and return the typed gate for a missing agent, a Draft design brief
/// or a Blocked task. The TaskSet boost path reuses the existing temporary-capacity service.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class TaskRunNowServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task ReadyTaskWithIdleRole_QueuesAtTopAndSignals()
    {
        var graph = await SeedGraphAsync();
        var time = new FixedTimeProvider(Now);
        var (service, signal, events, queue, changed) = CreateService(time);

        var result = await service.RunNowAsync(graph.Task.Id);

        Assert.Equal(TaskRunNowOutcome.Queued, result.Outcome);
        Assert.True(result.Succeeded);
        Assert.Equal(graph.Role.Name, result.Role);
        Assert.True(
            await signal.WaitAsync(TimeSpan.FromSeconds(1)),
            "Run now must wake the supervisor.");
        Assert.True(Volatile.Read(ref changed[0]) > 0, "Run now must notify the board.");

        var persisted = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, persisted.Status);
        Assert.Equal(TaskRunNowService.RunNowPriority, persisted.Priority);
        Assert.True(persisted.AvailableAt <= Now.AddSeconds(1));
        Assert.Null(persisted.LeaseOwner);
        Assert.Null(persisted.LeaseUntil);
        Assert.True(await queue.HasClaimableWorkAsync(graph.Project.Id));
    }

    [Fact]
    public async Task ReadyTaskWithoutAnIdleRoleAgent_ReturnsNeedsBoostWithTheRole()
    {
        var graph = await SeedGraphAsync(agentBusy: true);
        var time = new FixedTimeProvider(Now);
        var (service, _, _, _, _) = CreateService(time);

        var result = await service.RunNowAsync(graph.Task.Id);

        Assert.Equal(TaskRunNowOutcome.NeedsBoost, result.Outcome);
        Assert.True(result.RequiresBoost);
        Assert.Equal(graph.Role.Name, result.Role);
        Assert.Contains(graph.Role.Name, result.Message);

        // The task is still raised, so the boost that follows is the next thing the supervisor
        // can claim; the action did not silently bypass the missing agent.
        var persisted = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, persisted.Status);
        Assert.Equal(TaskRunNowService.RunNowPriority, persisted.Priority);
    }

    [Fact]
    public async Task BacklogImplementationTask_ReturnsNotEligibleWithoutQueuingIt()
    {
        var graph = await SeedGraphAsync();
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.Status = WorkItemStatus.Backlog;
            await db.SaveChangesAsync();
        }

        var time = new FixedTimeProvider(Now);
        var (service, signal, _, _, _) = CreateService(time);

        var result = await service.RunNowAsync(graph.Task.Id);

        Assert.Equal(TaskRunNowOutcome.NotEligible, result.Outcome);
        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(100)));
        var persisted = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Backlog, persisted.Status);
        Assert.Equal(3, persisted.Priority);
    }

    [Fact]
    public async Task DraftDesignStudy_ReturnsBriefApprovalRequiredAndKeepsTheGate()
    {
        var design = await SeedDraftDesignAsync();
        var time = new FixedTimeProvider(Now);
        var (service, _, _, _, _) = CreateService(time);

        var result = await service.RunNowAsync(design.TaskId);

        Assert.Equal(TaskRunNowOutcome.BriefApprovalRequired, result.Outcome);
        Assert.False(result.Succeeded);

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == design.TaskId);
        Assert.Equal(WorkItemStatus.Backlog, task.Status);
        var study = await db.DesignStudies.AsNoTracking().SingleAsync(row => row.Id == design.StudyId);
        Assert.Equal(DesignStudyStatus.Draft, study.Status);
    }

    [Fact]
    public async Task BlockedTask_ReturnsResolveRequiredAndDoesNotMove()
    {
        var graph = await SeedGraphAsync();
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.Status = WorkItemStatus.Blocked;
            task.StopReason = TaskStopReason.VerifyFailed;
            task.Priority = 2;
            await db.SaveChangesAsync();
        }

        var time = new FixedTimeProvider(Now);
        var (service, signal, _, _, _) = CreateService(time);

        var result = await service.RunNowAsync(graph.Task.Id);

        Assert.Equal(TaskRunNowOutcome.ResolveRequired, result.Outcome);
        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(100)));

        var persisted = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, persisted.Status);
        Assert.Equal(TaskStopReason.VerifyFailed, persisted.StopReason);
        Assert.Equal(2, persisted.Priority);
    }

    [Fact]
    public async Task RunningTask_ReturnsAlreadyInProgressWithoutASecondRun()
    {
        var graph = await SeedGraphAsync();
        var time = new FixedTimeProvider(Now);
        var (service, _, _, _, _) = CreateService(time);

        var first = await service.RunNowAsync(graph.Task.Id);
        Assert.Equal(TaskRunNowOutcome.Queued, first.Outcome);

        // Simulate the supervisor's CAS claim after the signal. A second click must observe the
        // Running row and refuse instead of claiming or resetting it.
        await using (var db = Database.CreateDbContext())
        {
            await db.TaskItems
                .Where(row => row.Id == graph.Task.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.Status, WorkItemStatus.Running)
                    .SetProperty(row => row.Attempts, 1)
                    .SetProperty(row => row.AgentAttempts, 1)
                    .SetProperty(row => row.LeaseOwner, "worker-run-now")
                    .SetProperty(row => row.LeaseUntil, Now.AddMinutes(10)));
        }

        var second = await service.RunNowAsync(graph.Task.Id);

        Assert.Equal(TaskRunNowOutcome.AlreadyInProgress, second.Outcome);
        var persisted = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Running, persisted.Status);
        Assert.Equal("worker-run-now", persisted.LeaseOwner);
        Assert.Equal(1, persisted.Attempts);
    }

    [Fact]
    public async Task RunNowOutsideWorkingHours_SetsAManualOverrideAndResumesASchedulePause()
    {
        var graph = await SeedGraphAsync();
        await using (var db = Database.CreateDbContext())
        {
            db.ProjectSupervisorSchedules.Add(new ProjectSupervisorSchedule
            {
                ProjectId = graph.Project.Id,
                Enabled = true,
                TimeZoneId = "UTC",
                // Now is 09:30 UTC, so the project is outside its 10:00-12:00 window.
                Windows = [new SupervisorWorkingWindow(SupervisorWeekday.EveryDay, "10:00", "12:00")],
                FinishInProgress = true,
                CreatedAt = Now.AddDays(-1),
                UpdatedAt = Now.AddDays(-1),
                UpdatedBy = SupervisorScheduleActors.Human
            });
            db.ProjectLoops.Add(new ProjectLoop
            {
                ProjectId = graph.Project.Id,
                Status = LoopStatus.Paused,
                StopReason = LoopStopReason.PausedBySchedule,
                UpdatedAt = Now.AddMinutes(-5),
                UpdatedBy = ProjectLoopActors.Scheduler
            });
            await db.SaveChangesAsync();
        }

        var time = new FixedTimeProvider(Now);
        var factory = Database.CreateFactory();
        var loops = new ProjectLoopStore(factory, time);
        var schedules = new SupervisorScheduleStore(factory, time);
        var (service, _, _, _, _) = CreateService(time, loops, schedules);

        var result = await service.RunNowAsync(graph.Task.Id);

        Assert.Equal(TaskRunNowOutcome.Queued, result.Outcome);

        await using var verify = Database.CreateDbContext();
        var loop = await verify.ProjectLoops.AsNoTracking()
            .SingleAsync(row => row.ProjectId == graph.Project.Id);
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.Null(loop.StopReason);
        Assert.Equal(ProjectLoopActors.Human, loop.UpdatedBy);

        var schedule = await verify.ProjectSupervisorSchedules.AsNoTracking()
            .SingleAsync(row => row.ProjectId == graph.Project.Id);
        Assert.Equal(Now.AddMinutes(60), schedule.ManualOverrideUntil);
        Assert.Equal(TaskRunNowActors.Human, schedule.UpdatedBy);
    }

    [Fact]
    public async Task MemberRunNowOutsideWorkingHours_DoesNotCreateAnOverrideOrResumeTheLoop()
    {
        var graph = await SeedGraphAsync();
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
            db.ProjectLoops.Add(new ProjectLoop
            {
                ProjectId = graph.Project.Id,
                Status = LoopStatus.Paused,
                StopReason = LoopStopReason.PausedBySchedule,
                UpdatedAt = Now.AddMinutes(-5),
                UpdatedBy = ProjectLoopActors.Scheduler
            });
            await db.SaveChangesAsync();
        }

        var time = new FixedTimeProvider(Now);
        var factory = Database.CreateFactory();
        var loops = new ProjectLoopStore(factory, time);
        var schedules = new SupervisorScheduleStore(factory, time);
        var (service, _, _, _, _) = CreateService(
            time,
            loops,
            schedules,
            new SubmitOnlyAccess());

        var result = await service.RunNowAsync(graph.Task.Id);

        // The task is still promoted; only the loop-control override is denied.
        Assert.Equal(TaskRunNowOutcome.Queued, result.Outcome);
        await using var verify = Database.CreateDbContext();
        var loop = await verify.ProjectLoops.AsNoTracking()
            .SingleAsync(row => row.ProjectId == graph.Project.Id);
        Assert.Equal(LoopStatus.Paused, loop.Status);
        Assert.Equal(LoopStopReason.PausedBySchedule, loop.StopReason);
        var schedule = await verify.ProjectSupervisorSchedules.AsNoTracking()
            .SingleAsync(row => row.ProjectId == graph.Project.Id);
        Assert.Null(schedule.ManualOverrideUntil);
    }

    [Fact]
    public async Task BoostExternal_StartsOneTaskSetBoostForExactlyThisTask()
    {
        var graph = await SeedGraphAsync();
        var time = new FixedTimeProvider(Now);
        var signal = new SupervisorSignal(TimeProvider.System);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var factory = Database.CreateFactory();
        var queue = new DapperTaskQueue(factory, time);
        var boosts = new TemporaryBoostService(
            factory,
            signal,
            events,
            time,
            access: null,
            queue: queue);
        var service = new TaskRunNowService(
            factory,
            queue,
            signal,
            events,
            time,
            access: null,
            boosts: boosts);

        var result = await service.RunNowAsync(graph.Task.Id, TaskRunNowMode.BoostExternal);

        Assert.Equal(TaskRunNowOutcome.Boosted, result.Outcome);
        Assert.True(result.Succeeded);
        Assert.NotNull(result.BoostId);

        await using var db = Database.CreateDbContext();
        var boost = await db.TemporaryBoosts.AsNoTracking().SingleAsync(row => row.Id == result.BoostId!.Value);
        Assert.Equal(TemporaryBoostMode.TaskSet, boost.Mode);
        Assert.Equal([graph.Task.Id], boost.TaskSetTaskIds);
        Assert.Equal(1, boost.RequestedAgents);
        Assert.Equal(1, boost.GrantedAgents);
        Assert.Equal(graph.Role.Id, boost.Roles.Single().RoleId);

        // Exactly one task row remains: the boost snapshots the task, it does not duplicate it.
        Assert.Equal(1, await db.TaskItems.CountAsync(row => row.Id == graph.Task.Id));
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(TaskRunNowService.RunNowPriority, task.Priority);
    }

    private (TaskRunNowService Service, SupervisorSignal Signal, SupervisorEvents Events, ITaskQueue Queue, int[] Changed)
        CreateService(
            TimeProvider time,
            ProjectLoopStore? loops = null,
            SupervisorScheduleStore? schedules = null,
            IProjectAccess? access = null)
    {
        var factory = Database.CreateFactory();
        var signal = new SupervisorSignal(TimeProvider.System);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var changed = new int[1];
        events.Changed += () => Interlocked.Increment(ref changed[0]);
        var queue = new DapperTaskQueue(factory, time);
        var service = new TaskRunNowService(
            factory,
            queue,
            signal,
            events,
            time,
            access: access,
            loops: loops,
            schedules: schedules,
            scheduleOptions: Options.Create(new SupervisorScheduleOptions
            {
                ManualOverrideMinutes = 60
            }));
        return (service, signal, events, queue, changed);
    }

    private async Task<TaskGraph> SeedGraphAsync(bool agentBusy = false)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Task.Status = WorkItemStatus.Ready;
        graph.Task.Priority = 3;
        graph.Task.CreatedAt = Now.AddMinutes(-5);
        graph.Task.AvailableAt = Now.AddMinutes(-5);
        if (agentBusy)
        {
            // The queue treats an active run as busy even when the persisted agent state is Idle.
            db.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running,
                StartedAt = Now.AddMinutes(-2)
            });
        }

        await db.SaveChangesAsync();
        return graph;
    }

    private async Task<(Guid TaskId, Guid StudyId)> SeedDraftDesignAsync()
    {
        await using var db = Database.CreateDbContext();
        var project = TestData.NewProject($"run-now-design-{Guid.NewGuid():N}");
        var role = new Role
        {
            Name = "Designer",
            AgentName = "nova",
            SystemPrompt = "design",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            ProjectId = project.Id,
            RoleId = role.Id,
            DisplayName = "Nova",
            Initials = "NV",
            Color = "#c084fc",
            DeskIndex = 0
        };
        var task = new TaskItem
        {
            ProjectId = project.Id,
            RoleId = role.Id,
            Kind = TaskKind.DesignStudy,
            Title = "compact board study",
            Description = "a denser board",
            AcceptanceCriteria = "three variants",
            Status = WorkItemStatus.Backlog,
            Priority = 3,
            Attempts = 0,
            MaxAttempts = 5,
            CreatedAt = Now.AddMinutes(-5),
            AvailableAt = Now.AddMinutes(-5)
        };
        var study = new DesignStudy
        {
            ProjectId = project.Id,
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

        db.Projects.Add(project);
        db.Roles.Add(role);
        db.Agents.Add(agent);
        db.TaskItems.Add(task);
        db.DesignStudies.Add(study);
        await db.SaveChangesAsync();
        return (task.Id, study.Id);
    }

    private async Task<TaskItem> ReadTaskAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == taskId);
    }

    private sealed class SubmitOnlyAccess : IProjectAccess
    {
        public Task<ProjectAccessDecision> CheckAsync(
            Guid projectId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(capability is ProjectCapability.Read or ProjectCapability.SubmitTask
                ? ProjectAccessDecision.AllowedAccess(projectId, isAdmin: false, canReview: false)
                : ProjectAccessDecision.Denied(ProjectAccessError.Forbidden, projectId));

        public Task<ProjectAccessDecision> CheckRunAsync(
            Guid runId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ProjectAccessDecision> CheckAutonomySessionAsync(
            Guid sessionId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> IsAdminAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(null);

        public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<Guid>?>(null);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
