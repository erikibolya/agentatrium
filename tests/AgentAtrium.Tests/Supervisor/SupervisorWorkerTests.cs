using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

[Collection(DatabaseCollection.Name)]
public sealed class SupervisorWorkerTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string WorkerId = "worker-7";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task TickAsync_RecordsWorkerIdTickAndActiveTask()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running);
        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        var worker = CreateWorker(
            state,
            time,
            new RecordingWorkSource
            {
                Next = new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title)
            });

        var outcome = await worker.TickAsync();

        Assert.Equal(LoopOutcomeKind.RanTask, outcome.Kind);

        var snapshot = state.Snapshot();
        Assert.True(snapshot.IsAlive);
        Assert.Equal(WorkerId, snapshot.WorkerId);
        Assert.Equal(Now, snapshot.LastTick);
        Assert.Equal("running", snapshot.Status);
        Assert.Equal(graph.Task.Id, snapshot.ActiveTaskId);
    }

    [Fact]
    public async Task TickAsync_WhenTheLoopIsIdle_ClearsTheActiveTask()
    {
        await SeedProjectWithLoopAsync(LoopStatus.Stopped);
        var time = new ManualTimeProvider(Now);
        var state = new SupervisorState(time);
        state.SetStatus("running", Guid.NewGuid());
        var worker = CreateWorker(state, time, new RecordingWorkSource());

        var outcome = await worker.TickAsync();

        Assert.Equal(LoopOutcomeKind.Idle, outcome.Kind);

        var snapshot = state.Snapshot();
        Assert.True(snapshot.IsAlive);
        Assert.Equal(WorkerId, snapshot.WorkerId);
        Assert.Equal(Now, snapshot.LastTick);
        Assert.Equal("idle", snapshot.Status);
        Assert.Null(snapshot.ActiveTaskId);
    }

    private SupervisorWorker CreateWorker(
        SupervisorState state,
        TimeProvider time,
        IWorkSource source)
    {
        var factory = Database.CreateFactory();
        var options = Options.Create(new SupervisorOptions { WorkerId = WorkerId });
        var loop = new SupervisorLoop(
            factory,
            new ProjectLoopStore(factory, time),
            source,
            options,
            time,
            NullLogger<SupervisorLoop>.Instance);

        return new SupervisorWorker(
            loop,
            state,
            options,
            time,
            NullLogger<SupervisorWorker>.Instance);
    }

    private async Task<TaskGraph> SeedProjectWithLoopAsync(LoopStatus status)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = graph.Project.Id,
            Status = status,
            UpdatedAt = Now.AddHours(-1),
            UpdatedBy = ProjectLoopActors.Human
        });
        await db.SaveChangesAsync();
        return graph;
    }
}
