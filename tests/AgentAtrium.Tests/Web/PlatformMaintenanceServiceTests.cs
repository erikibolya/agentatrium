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
/// The hosted timer that replaced the local watchdog: it recovers on the first tick, repeats on the
/// next timer tick without duplicating the action, and survives a failing tick instead of taking the
/// host down.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class PlatformMaintenanceServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ExecuteAsync_RecoversOnTheFirstTickAndRepeatsIdempotentlyOnTheNextTick()
    {
        var firstProject = await SeedQueueEmptyProjectWithWorkAsync();
        var clock = new ManualTimeProvider(Now);
        var coordinator = CreateCoordinator(clock, Database.CreateFactory());
        var service = CreateService(coordinator, clock);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitForLoopStatusAsync(firstProject, LoopStatus.Running);
            Assert.Equal(1, await AuditCountAsync(firstProject));

            // A project that stopped queue-empty while the timer was idle is covered by the next
            // tick, and the already recovered project is not started or audited twice.
            var secondProject = await SeedQueueEmptyProjectWithWorkAsync();
            clock.Advance(TimeSpan.FromSeconds(60));

            await WaitForLoopStatusAsync(secondProject, LoopStatus.Running);
            Assert.Equal(1, await AuditCountAsync(firstProject));
            Assert.Equal(1, await AuditCountAsync(secondProject));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RunTickAsync_OutsideWorkingHours_DoesNotRestartAQueueEmptyLoop()
    {
        var projectId = await SeedQueueEmptyProjectWithWorkAsync();
        await using (var db = Database.CreateDbContext())
        {
            db.ProjectSupervisorSchedules.Add(new ProjectSupervisorSchedule
            {
                ProjectId = projectId,
                Enabled = true,
                TimeZoneId = "UTC",
                Windows = [new SupervisorWorkingWindow(SupervisorWeekday.EveryDay, "09:00", "17:00")],
                FinishInProgress = true,
                CreatedAt = Now.AddDays(-1),
                UpdatedAt = Now.AddDays(-1),
                UpdatedBy = SupervisorScheduleActors.Human
            });
            await db.SaveChangesAsync();
        }

        var clock = new ManualTimeProvider(Now);
        var factory = Database.CreateFactory();
        var coordinator = CreateCoordinator(
            clock,
            factory,
            schedules: new SupervisorScheduleStore(factory, clock));

        var result = await coordinator.RunTickAsync();

        Assert.Equal(0, result.LoopsRecovered);
        await using var verify = Database.CreateDbContext();
        var loop = await verify.ProjectLoops.AsNoTracking()
            .SingleAsync(row => row.ProjectId == projectId);
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.Equal(LoopStopReason.QueueEmpty, loop.StopReason);
    }

    [Fact]
    public async Task ExecuteAsync_WhenATickThrows_KeepsTheHostAliveAndStopsCleanly()
    {
        var clock = new ManualTimeProvider(Now);
        var coordinator = CreateCoordinator(clock, new ThrowingDbContextFactory());
        var service = CreateService(coordinator, clock);

        await service.StartAsync(CancellationToken.None);

        // The manual clock fires the timer; the tick finds the database unavailable. The exception
        // must be isolated inside the tick, otherwise StopAsync rethrows the faulted execute task.
        clock.Advance(TimeSpan.FromSeconds(60));
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        clock.Advance(TimeSpan.FromSeconds(60));
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        await service.StopAsync(CancellationToken.None);
    }

    private static PlatformMaintenanceService CreateService(
        PlatformMaintenanceCoordinator coordinator,
        TimeProvider clock) =>
        new(
            coordinator,
            Options.Create(new PlatformMaintenanceOptions
            {
                InitialDelaySeconds = 0,
                IntervalSeconds = 60
            }),
            clock,
            NullLogger<PlatformMaintenanceService>.Instance);

    private PlatformMaintenanceCoordinator CreateCoordinator(
        TimeProvider clock,
        IDbContextFactory<AtriumDbContext> factory,
        SupervisorScheduleStore? schedules = null)
    {
        var audits = new PlatformMaintenanceAuditStore(factory);
        return new PlatformMaintenanceCoordinator(
            factory,
            new ProjectLoopStore(factory, clock),
            new WorkerCommandService(factory, clock, audits),
            audits,
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            clock,
            Options.Create(new SupervisorOptions { MaxConsecutiveFailures = 3 }),
            NullLogger<PlatformMaintenanceCoordinator>.Instance,
            buildIdentity: null,
            queue: new DapperTaskQueue(factory, clock),
            schedules: schedules);
    }

    private async Task<Guid> SeedQueueEmptyProjectWithWorkAsync()
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var worker = new WorkerNode
        {
            Name = $"timer-worker-{suffix}",
            TokenHash = Guid.NewGuid().ToString("N"),
            MachineName = "TIMER-PC",
            OperatingSystem = "Windows",
            AppVersion = "1.0.0",
            BuildCommit = "timer001",
            LastSeenAt = Now,
            CreatedAt = Now.AddHours(-1)
        };
        var project = TestData.NewProject($"timer-project-{suffix}");
        project.DefaultWorkerId = worker.Id;
        var role = new Role
        {
            Name = $"timer-role-{suffix}",
            AgentName = "timer-agent",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        var task = TestData.NewTask(project, $"timer-task-{suffix}", status: WorkItemStatus.Ready);
        task.RoleId = role.Id;
        task.AvailableAt = Now.AddMinutes(-5);
        task.CreatedAt = Now.AddMinutes(-5);
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Timer Agent",
            Initials = "TI",
            Color = "#ffffff",
            DeskIndex = 0,
            WorkerId = worker.Id
        };
        db.AddRange(worker, project, role, agent, task);
        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = project.Id,
            Status = LoopStatus.Stopped,
            StopReason = LoopStopReason.QueueEmpty,
            UpdatedAt = Now.AddMinutes(-5),
            UpdatedBy = ProjectLoopActors.Supervisor
        });
        await db.SaveChangesAsync();
        return project.Id;
    }

    private async Task WaitForLoopStatusAsync(Guid projectId, LoopStatus expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            await using var db = Database.CreateDbContext();
            var loop = await db.ProjectLoops
                .AsNoTracking()
                .SingleOrDefaultAsync(row => row.ProjectId == projectId);
            if (loop?.Status == expected)
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException(
            $"The loop for project {projectId} did not reach {expected} within 10 s.");
    }

    private async Task<int> AuditCountAsync(Guid projectId)
    {
        await using var db = Database.CreateDbContext();
        return await db.PlatformMaintenanceActions.CountAsync(action => action.ProjectId == projectId);
    }

    /// <summary>A database outage: every context creation fails before any query runs.</summary>
    private sealed class ThrowingDbContextFactory : IDbContextFactory<AtriumDbContext>
    {
        public AtriumDbContext CreateDbContext() => throw new InvalidOperationException(
            "The database is unavailable.");

        public Task<AtriumDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The database is unavailable.");
    }
}
