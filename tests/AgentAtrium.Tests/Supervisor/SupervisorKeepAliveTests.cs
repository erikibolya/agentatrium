using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>The supervisor restarts a queue-empty loop when progressable work appears, never a human stop.</summary>
[Collection(DatabaseCollection.Name)]
public sealed class SupervisorKeepAliveTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task RestartAsync_QueueEmptyWithReadyWork_StartsTheLoop()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        var keepAlive = CreateService();

        Assert.Equal(1, await keepAlive.RestartAsync());

        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.AsNoTracking().SingleAsync(row => row.ProjectId == graph.Project.Id);
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.Null(loop.StopReason);
        Assert.Equal(Now, loop.StartedAt);
    }

    [Fact]
    public async Task RestartAsync_HumanStopWithWork_IsRespected()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.StoppedByHuman);
        var keepAlive = CreateService();

        Assert.Equal(0, await keepAlive.RestartAsync());

        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.AsNoTracking().SingleAsync(row => row.ProjectId == graph.Project.Id);
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.Equal(LoopStopReason.StoppedByHuman, loop.StopReason);
    }

    [Fact]
    public async Task RestartAsync_SchedulePauseWithWork_IsRespected()
    {
        var graph = await SeedAsync(LoopStatus.Paused, LoopStopReason.PausedBySchedule);
        var keepAlive = CreateService();

        Assert.Equal(0, await keepAlive.RestartAsync());

        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.AsNoTracking().SingleAsync(row => row.ProjectId == graph.Project.Id);
        Assert.Equal(LoopStatus.Paused, loop.Status);
        Assert.Equal(LoopStopReason.PausedBySchedule, loop.StopReason);
    }

    [Fact]
    public async Task RestartAsync_QueueEmptyWithWorkOutsideWorkingHours_StaysStopped()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        await SeedScheduleAsync(graph.Project.Id);

        var outside = new DateTimeOffset(2026, 12, 1, 18, 30, 0, TimeSpan.Zero);
        var keepAlive = CreateService(
            outside,
            new SupervisorScheduleStore(Database.CreateFactory(), new ManualTimeProvider(outside)));

        Assert.Equal(0, await keepAlive.RestartAsync());

        await using var db = Database.CreateDbContext();
        var loop = await db.ProjectLoops.AsNoTracking().SingleAsync(row => row.ProjectId == graph.Project.Id);
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.Equal(LoopStopReason.QueueEmpty, loop.StopReason);
    }

    [Fact]
    public async Task RestartAsync_QueueEmptyWithWorkInsideWorkingHours_Starts()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        await SeedScheduleAsync(graph.Project.Id);

        var inside = new DateTimeOffset(2026, 12, 1, 10, 30, 0, TimeSpan.Zero);
        var keepAlive = CreateService(
            inside,
            new SupervisorScheduleStore(Database.CreateFactory(), new ManualTimeProvider(inside)));

        Assert.Equal(1, await keepAlive.RestartAsync());
    }

    [Fact]
    public async Task RestartAsync_QueueEmptyWithAnEnabledScheduleAndNoWindows_StaysStopped()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        await using (var db = Database.CreateDbContext())
        {
            db.ProjectSupervisorSchedules.Add(new ProjectSupervisorSchedule
            {
                ProjectId = graph.Project.Id,
                Enabled = true,
                TimeZoneId = "UTC",
                Windows = [],
                FinishInProgress = true,
                CreatedAt = Now,
                UpdatedAt = Now
            });
            await db.SaveChangesAsync();
        }

        var keepAlive = CreateService(
            Now,
            new SupervisorScheduleStore(Database.CreateFactory(), new ManualTimeProvider(Now)));

        Assert.Equal(0, await keepAlive.RestartAsync());
    }

    [Fact]
    public async Task RestartAsync_QueueEmptyWithoutWork_StaysStopped()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.Status = WorkItemStatus.Done;
            await db.SaveChangesAsync();
        }

        var keepAlive = CreateService();

        Assert.Equal(0, await keepAlive.RestartAsync());
    }

    [Fact]
    public async Task RestartAsync_QueueEmptyWithAnActionableReview_StartsSoTheGateCanAdvance()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.Status = WorkItemStatus.Review;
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

        Assert.Equal(1, await CreateService().RestartAsync());
    }

    [Fact]
    public async Task RestartAsync_QueueEmptyWithANonActionableReview_StaysStopped()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.Status = WorkItemStatus.Review;
            db.Runs.Add(new Run
            {
                TaskId = task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Failed,
                Attempt = 1,
                StartedAt = Now.AddMinutes(-10),
                EndedAt = Now.AddMinutes(-9)
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await CreateService().RestartAsync());
    }

    [Fact]
    public async Task RestartAsync_QueueEmptyWithAHumanApprovedReview_StaysStopped()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.Status = WorkItemStatus.Review;
            AddReviewRun(db, graph, ReviewVerdict.Approve);
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await CreateService().RestartAsync());
    }

    [Fact]
    public async Task RestartAsync_QueueEmptyWithAnAutonomousApprovedReview_Starts()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
            project.ReviewMode = ReviewMode.Autonomous;
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.Status = WorkItemStatus.Review;
            AddReviewRun(db, graph, ReviewVerdict.Approve);
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, await CreateService().RestartAsync());
    }

    [Fact]
    public async Task RestartAsync_DependencyBlockedReady_StaysStopped()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
            var blocker = TestData.NewTask(project, "unfinished-dependency", status: WorkItemStatus.Backlog);
            db.TaskItems.Add(blocker);
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.DependsOnTaskIds = [blocker.Id];
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await CreateService().RestartAsync());
    }

    [Fact]
    public async Task RestartAsync_FutureAvailableAt_StaysStopped()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.AvailableAt = Now.AddMinutes(5);
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await CreateService().RestartAsync());
    }

    [Fact]
    public async Task RestartAsync_WorkScopeBlockedByAnEarlierTask_StaysStopped()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
            var earlier = TestData.NewTask(
                project,
                "earlier-same-scope",
                createdAt: Now.AddMinutes(-6),
                status: WorkItemStatus.Ready,
                workScope: "checkout");
            db.TaskItems.Add(earlier);
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.WorkScope = "checkout";
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await CreateService().RestartAsync());
    }

    [Fact]
    public async Task RestartAsync_UnstaffedRole_StaysStopped()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        await using (var db = Database.CreateDbContext())
        {
            var role = new Role
            {
                Name = "unstaffed-role",
                AgentName = "unstaffed-agent",
                SystemPrompt = "test",
                PermissionsJson = "{}"
            };
            db.Roles.Add(role);
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.RoleId = role.Id;
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await CreateService().RestartAsync());
    }

    [Fact]
    public async Task RestartAsync_WorkerCapacityBlocked_StaysStopped()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        await using (var db = Database.CreateDbContext())
        {
            var worker = new WorkerNode
            {
                Name = "keepalive-full-worker",
                TokenHash = Guid.NewGuid().ToString("N"),
                EffectiveSessionCapacity = 1,
                RecommendedSessionCapacity = 1,
                LastSeenAt = Now
            };
            db.Workers.Add(worker);

            var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
            project.DefaultWorkerId = worker.Id;

            var idleAgent = await db.Agents.SingleAsync(row => row.Id == graph.Agent.Id);
            idleAgent.WorkerId = worker.Id;

            // A second agent of the same role fills the worker's only session. The ready task has an
            // idle same-role agent, so only worker capacity can hold it back.
            var busyAgent = new AgentInstance
            {
                ProjectId = project.Id,
                RoleId = idleAgent.RoleId,
                DisplayName = "Busy Agent",
                Initials = "BA",
                Color = "#000000",
                DeskIndex = 1,
                WorkerId = worker.Id
            };
            db.Agents.Add(busyAgent);

            var busyTask = TestData.NewTask(project, "busy-session", status: WorkItemStatus.Running);
            busyTask.RoleId = idleAgent.RoleId;
            busyTask.ClaimedAgentId = busyAgent.Id;
            busyTask.StartedAt = Now.AddMinutes(-1);
            busyTask.LeaseOwner = "seed";
            busyTask.LeaseUntil = Now.AddMinutes(10);
            db.TaskItems.Add(busyTask);

            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await CreateService().RestartAsync());
    }

    [Fact]
    public async Task RestartAsync_ArchivedProjectWithReadyWork_IsNeverStarted()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
            project.ArchivedAt = Now.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await CreateService().RestartAsync());

        await using var verify = Database.CreateDbContext();
        var loop = await verify.ProjectLoops.AsNoTracking()
            .SingleAsync(row => row.ProjectId == graph.Project.Id);
        Assert.Equal(LoopStatus.Stopped, loop.Status);
    }

    [Fact]
    public async Task RestartAsync_QueueEmptyWithInfrastructureInflatedClaimCount_StartsTheLoop()
    {
        // Infrastructure retries advance Attempts without spending the agent budget. A Ready task
        // with Attempts >= MaxAttempts but AgentAttempts < MaxAttempts is claimable, so the loop
        // must restart instead of staying QueueEmpty forever.
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.Status = WorkItemStatus.Ready;
            task.Attempts = 5;
            task.AgentAttempts = 2;
            task.MaxAttempts = 3;
            task.AvailableAt = Now.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, await CreateService().RestartAsync());

        await using var verify = Database.CreateDbContext();
        var loop = await verify.ProjectLoops.AsNoTracking()
            .SingleAsync(row => row.ProjectId == graph.Project.Id);
        Assert.Equal(LoopStatus.Running, loop.Status);
    }

    private static void AddReviewRun(AtriumDbContext db, TaskGraph graph, ReviewVerdict verdict)
    {
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            StartedAt = Now.AddMinutes(-10),
            EndedAt = Now.AddMinutes(-9)
        };
        db.Runs.Add(run);
        db.Approvals.Add(new Approval
        {
            Run = run,
            Kind = ReviewSchema.ReviewKind,
            Status = ApprovalStatus.Approved,
            CreatedAt = Now.AddMinutes(-9),
            PayloadJson = ReviewJson.Serialize(new ReviewApprovalPayload
            {
                TaskId = graph.Task.Id,
                RunId = run.Id,
                Attempt = 1,
                Verdict = verdict,
                CreatedAt = Now.AddMinutes(-9)
            })
        });
    }

    private SupervisorKeepAlive CreateService(
        DateTimeOffset? now = null,
        SupervisorScheduleStore? schedules = null)
    {
        var instant = now ?? Now;
        var factory = Database.CreateFactory();
        var time = new ManualTimeProvider(instant);
        return new SupervisorKeepAlive(
            factory,
            new ProjectLoopStore(factory, time),
            time,
            NullLogger<SupervisorKeepAlive>.Instance,
            new DapperTaskQueue(factory, time),
            schedules);
    }

    private async Task SeedScheduleAsync(Guid projectId)
    {
        await using var db = Database.CreateDbContext();
        db.ProjectSupervisorSchedules.Add(new ProjectSupervisorSchedule
        {
            ProjectId = projectId,
            Enabled = true,
            TimeZoneId = "UTC",
            FinishInProgress = true,
            Windows =
            [
                new SupervisorWorkingWindow(SupervisorWeekday.EveryDay, "09:00", "17:00")
            ],
            CreatedAt = Now,
            UpdatedAt = Now
        });
        await db.SaveChangesAsync();
    }

    private async Task<TaskGraph> SeedAsync(LoopStatus status, LoopStopReason? stopReason)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);

        // The fixture clock is fixed; the seeded row must be due on that clock, not on wall time.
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
        await db.SaveChangesAsync();
        return graph;
    }
}
