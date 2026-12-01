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

    [Fact]
    public async Task ExecuteAsync_TicksOnThePollIntervalAndMarksStoppedOnCancellation()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running);
        var time = new ManualTimeProvider(Now);
        var source = new GatedWorkSource();
        var state = new SupervisorState(time);
        var worker = CreateWorker(state, time, source);

        await worker.StartAsync(CancellationToken.None);
        await time.WaitForTimerAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // The first tick only happens when the manual clock reaches the poll interval.
        Assert.Equal(0, source.Calls);
        time.Advance(TimeSpan.FromSeconds(2));
        var first = await source.NextCallAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(graph.Project.Id, first.ProjectId);
        Assert.Equal(WorkerId, first.WorkerId);
        first.Answer.SetResult(new WorkItem(graph.Task.Id, graph.Project.Id, graph.Task.Title));

        // A second call proves the first tick finished and the timer fired again.
        time.Advance(TimeSpan.FromSeconds(2));
        await source.NextCallAsync().WaitAsync(TimeSpan.FromSeconds(10));

        var during = state.Snapshot();
        Assert.True(during.IsAlive);
        Assert.Equal("running", during.Status);
        Assert.Equal(graph.Task.Id, during.ActiveTaskId);
        Assert.Equal(Now.AddSeconds(4), during.LastTick);

        await worker.StopAsync(CancellationToken.None);

        var after = state.Snapshot();
        Assert.False(after.IsAlive);
        Assert.Equal("stopped", after.Status);
        Assert.Null(after.ActiveTaskId);
        Assert.Equal(Now.AddSeconds(4), after.LastTick);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
    }

    [Fact]
    public async Task ExecuteAsync_WhenATickThrows_RecordsErrorAndKeepsPolling()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running);
        var time = new ManualTimeProvider(Now);
        var source = new GatedWorkSource { FailFirstCall = true };
        var state = new SupervisorState(time);
        var worker = CreateWorker(state, time, source);

        await worker.StartAsync(CancellationToken.None);
        await time.WaitForTimerAsync().WaitAsync(TimeSpan.FromSeconds(10));

        time.Advance(TimeSpan.FromSeconds(2));
        var failed = await source.NextCallAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(graph.Project.Id, failed.ProjectId);

        // The second call only happens because the worker survived the first failure.
        time.Advance(TimeSpan.FromSeconds(2));
        await source.NextCallAsync().WaitAsync(TimeSpan.FromSeconds(10));

        var during = state.Snapshot();
        Assert.True(during.IsAlive);
        Assert.Equal("error", during.Status);
        Assert.Equal(Now.AddSeconds(4), during.LastTick);
        Assert.Null(during.ActiveTaskId);

        await worker.StopAsync(CancellationToken.None);
        Assert.Equal("stopped", state.Snapshot().Status);
    }

    [Fact]
    public async Task ExecuteAsync_SignalWakesTheWorkerImmediately()
    {
        var graph = await SeedProjectWithLoopAsync(LoopStatus.Running);
        var time = new ManualTimeProvider(Now);
        var source = new GatedWorkSource();
        var state = new SupervisorState(time);
        var signal = new SupervisorSignal(time);
        var worker = CreateWorker(state, time, source, signal);

        await worker.StartAsync(CancellationToken.None);
        await time.WaitForTimerAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // No clock advance: only the control signal can produce this tick.
        Assert.Equal(0, source.Calls);
        signal.Signal();

        var call = await source.NextCallAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(graph.Project.Id, call.ProjectId);
        Assert.Equal(WorkerId, call.WorkerId);
        call.Answer.SetResult(null);

        await worker.StopAsync(CancellationToken.None);
    }

    private SupervisorWorker CreateWorker(
        SupervisorState state,
        TimeProvider time,
        IWorkSource source,
        SupervisorSignal? signal = null,
        SupervisorEvents? events = null)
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
            signal ?? new SupervisorSignal(time),
            events ?? new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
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
