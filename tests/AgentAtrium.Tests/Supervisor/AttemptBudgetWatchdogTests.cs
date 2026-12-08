using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// The watchdog is the safety net for rows the claim predicate would silently skip. It runs
/// independently of the project loop status, so a stopped or paused project cannot hide an
/// exhausted task from the human.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class AttemptBudgetWatchdogTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task Enforce_BlocksAnExhaustedReadyTaskEvenWhenTheLoopIsStopped()
    {
        var graph = await SeedAsync();
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Ready;
                task.Attempts = 1;
                task.AgentAttempts = 3;
                task.MaxAttempts = 3;
                task.AvailableAt = Now.AddMinutes(-1);
            });
        await SeedLoopAsync(graph.Project.Id, LoopStatus.Stopped, LoopStopReason.QueueEmpty);

        var blocked = await CreateWatchdog().EnforceAsync();

        Assert.Equal(1, blocked);
        var stored = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, stored.Status);
        Assert.Equal(TaskStopReason.MaxAttempts, stored.StopReason);
        Assert.Contains("3 of 3", stored.StopDetail, StringComparison.Ordinal);
        Assert.Equal(1, stored.Attempts);
        Assert.Equal(3, stored.AgentAttempts);
    }

    [Fact]
    public async Task Enforce_LeavesAClaimableTaskWhoseClaimSequenceIsAboveTheBudget()
    {
        var graph = await SeedAsync();
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Ready;
                task.Attempts = 9;
                task.AgentAttempts = 1;
                task.MaxAttempts = 3;
            });

        Assert.Equal(0, await CreateWatchdog().EnforceAsync());

        var stored = await ReadTaskAsync(graph.Task.Id);
        Assert.Equal(WorkItemStatus.Ready, stored.Status);
        Assert.Null(stored.StopReason);
    }

    [Fact]
    public async Task Enforce_BlocksTheLowClaimSequenceHighAgentBudgetShape()
    {
        var graph = await SeedAsync();
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Ready;
                task.Attempts = 1;
                task.AgentAttempts = 3;
                task.MaxAttempts = 3;
            });

        Assert.Equal(1, await CreateWatchdog().EnforceAsync());

        // A second pass changes nothing; the watchdog is idempotent.
        Assert.Equal(0, await CreateWatchdog().EnforceAsync());
    }

    [Fact]
    public async Task Enforce_IgnoresAnArchivedProject()
    {
        var graph = await SeedAsync();
        await UpdateTaskAsync(
            graph.Task.Id,
            task =>
            {
                task.Status = WorkItemStatus.Ready;
                task.AgentAttempts = 3;
                task.MaxAttempts = 3;
            });
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
            project.ArchivedAt = Now.AddMinutes(-5);
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await CreateWatchdog().EnforceAsync());
        Assert.Equal(WorkItemStatus.Ready, (await ReadTaskAsync(graph.Task.Id)).Status);
    }

    private AttemptBudgetWatchdog CreateWatchdog()
    {
        var factory = Database.CreateFactory();
        var time = new ManualTimeProvider(Now);
        return new AttemptBudgetWatchdog(
            factory,
            new DapperTaskQueue(factory, time),
            time,
            NullLogger<AttemptBudgetWatchdog>.Instance);
    }

    private async Task<TaskGraph> SeedAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
    }

    private async Task UpdateTaskAsync(Guid taskId, Action<TaskItem> update)
    {
        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == taskId);
        update(task);
        await db.SaveChangesAsync();
    }

    private async Task<TaskItem> ReadTaskAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == taskId);
    }

    private async Task SeedLoopAsync(Guid projectId, LoopStatus status, LoopStopReason? stopReason)
    {
        await using var db = Database.CreateDbContext();
        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = projectId,
            Status = status,
            StopReason = stopReason,
            UpdatedAt = Now.AddMinutes(-5),
            UpdatedBy = ProjectLoopActors.Human
        });
        await db.SaveChangesAsync();
    }
}
