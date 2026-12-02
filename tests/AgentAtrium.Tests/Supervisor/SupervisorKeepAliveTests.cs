using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>The supervisor restarts a queue-empty loop when new work appears, never a human stop.</summary>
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
    public async Task RestartAsync_QueueEmptyWithAReviewTask_StartsSoTheGateCanAdvance()
    {
        var graph = await SeedAsync(LoopStatus.Stopped, LoopStopReason.QueueEmpty);
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
            task.Status = WorkItemStatus.Review;
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, await CreateService().RestartAsync());
    }

    private SupervisorKeepAlive CreateService()
    {
        var factory = Database.CreateFactory();
        var time = new ManualTimeProvider(Now);
        return new SupervisorKeepAlive(
            factory,
            new ProjectLoopStore(factory, time),
            time,
            NullLogger<SupervisorKeepAlive>.Instance);
    }

    private async Task<TaskGraph> SeedAsync(LoopStatus status, LoopStopReason? stopReason)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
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
