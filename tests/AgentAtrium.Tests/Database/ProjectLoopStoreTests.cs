using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class ProjectLoopStoreTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task GetOrCreate_FromManyConcurrentContexts_CreatesOneLoop()
    {
        TaskGraph graph;
        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);
        }

        var factory = Database.CreateFactory();
        var storeA = new ProjectLoopStore(factory, TimeProvider.System);
        var storeB = new ProjectLoopStore(factory, TimeProvider.System);

        var results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(index => (index % 2 == 0 ? storeA : storeB)
                .GetOrCreateAsync(graph.Project.Id)));

        var loopId = results[0].Id;
        Assert.All(results, loop => Assert.Equal(loopId, loop.Id));

        await using var verify = Database.CreateDbContext();
        var stored = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(loopId, stored.Id);
        Assert.Equal(graph.Project.Id, stored.ProjectId);
        Assert.Equal(LoopStatus.Stopped, stored.Status);
    }

    [Fact]
    public async Task GetOrCreate_PersistsEnumsAsStringsWithTheSupervisorActor()
    {
        TaskGraph graph;
        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);
        }

        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);
        await store.GetOrCreateAsync(graph.Project.Id);

        await using var connection = new NpgsqlConnection(Database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT "Status", "StopReason", "UpdatedBy"
            FROM "ProjectLoops"
            WHERE "ProjectId" = @projectId
            """,
            connection);
        command.Parameters.AddWithValue("projectId", graph.Project.Id);

        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Stopped", reader.GetString(0));
        Assert.True(reader.IsDBNull(1));
        Assert.Equal("supervisor", reader.GetString(2));
        Assert.False(await reader.ReadAsync());
    }

    [Fact]
    public async Task GetOrCreate_ReturnsAnExistingLoopWithoutOverwritingIt()
    {
        TaskGraph graph;
        var existing = new ProjectLoop
        {
            Status = LoopStatus.Running,
            StopReason = LoopStopReason.QueueEmpty,
            UpdatedBy = ProjectLoopActors.Human,
            LastHeartbeatAt = DateTimeOffset.UtcNow
        };

        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);
            existing.ProjectId = graph.Project.Id;
            db.ProjectLoops.Add(existing);
            await db.SaveChangesAsync();
        }

        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);
        var loop = await store.GetOrCreateAsync(graph.Project.Id);

        Assert.Equal(existing.Id, loop.Id);
        Assert.Equal(LoopStatus.Running, loop.Status);
        Assert.Equal(LoopStopReason.QueueEmpty, loop.StopReason);
        Assert.Equal(ProjectLoopActors.Human, loop.UpdatedBy);

        await using var verify = Database.CreateDbContext();
        Assert.Equal(1, await verify.ProjectLoops.CountAsync());
    }

    [Fact]
    public async Task StopReasonEnums_ArePersistedAsTheirNames()
    {
        TaskGraph graph;
        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);
            graph.Task.StopReason = TaskStopReason.VerifyFailed;
            graph.Task.StopDetail = "verify exited 1";
            db.ProjectLoops.Add(new ProjectLoop
            {
                ProjectId = graph.Project.Id,
                Status = LoopStatus.Paused,
                StopReason = LoopStopReason.PausedByHuman,
                StopDetail = "human paused the loop",
                UpdatedBy = ProjectLoopActors.Human
            });
            await db.SaveChangesAsync();
        }

        await using var connection = new NpgsqlConnection(Database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT t."StopReason", l."Status", l."StopReason"
            FROM "TaskItems" AS t
            JOIN "ProjectLoops" AS l ON l."ProjectId" = t."ProjectId"
            WHERE t."Id" = @taskId
            """,
            connection);
        command.Parameters.AddWithValue("taskId", graph.Task.Id);

        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("VerifyFailed", reader.GetString(0));
        Assert.Equal("Paused", reader.GetString(1));
        Assert.Equal("PausedByHuman", reader.GetString(2));
    }

    [Fact]
    public async Task TryStop_OnARunningLoop_PersistsReasonDetailActorAndTimeAndIsIdempotent()
    {
        TaskGraph graph;
        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);
            db.ProjectLoops.Add(new ProjectLoop
            {
                ProjectId = graph.Project.Id,
                Status = LoopStatus.Running,
                UpdatedBy = ProjectLoopActors.Human
            });
            await db.SaveChangesAsync();
        }

        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);

        var stopped = await store.TryStopAsync(
            graph.Project.Id,
            LoopStopReason.QueueEmpty,
            "queue drained",
            now);

        Assert.True(stopped);

        await using (var verify = Database.CreateDbContext())
        {
            var loop = await verify.ProjectLoops.SingleAsync();
            Assert.Equal(LoopStatus.Stopped, loop.Status);
            Assert.Equal(LoopStopReason.QueueEmpty, loop.StopReason);
            Assert.Equal("queue drained", loop.StopDetail);
            Assert.Equal(ProjectLoopActors.Supervisor, loop.UpdatedBy);
            Assert.Equal(now, loop.UpdatedAt);
        }

        var stoppedAgain = await store.TryStopAsync(
            graph.Project.Id,
            LoopStopReason.QueueEmpty,
            "queue drained again",
            now.AddMinutes(1));

        Assert.False(stoppedAgain);

        await using var after = Database.CreateDbContext();
        var unchanged = await after.ProjectLoops.SingleAsync();
        Assert.Equal("queue drained", unchanged.StopDetail);
        Assert.Equal(now, unchanged.UpdatedAt);
    }

    [Theory]
    [InlineData(LoopStatus.Stopped, LoopStopReason.QueueEmpty)]
    [InlineData(LoopStatus.Paused, LoopStopReason.PausedByHuman)]
    public async Task TryStop_WhenTheLoopIsNotRunning_ReturnsFalseAndKeepsTheRow(
        LoopStatus status,
        LoopStopReason reason)
    {
        TaskGraph graph;
        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);
            db.ProjectLoops.Add(new ProjectLoop
            {
                ProjectId = graph.Project.Id,
                Status = status,
                StopReason = reason,
                StopDetail = "set by a human",
                UpdatedAt = now.AddMinutes(-5),
                UpdatedBy = ProjectLoopActors.Human
            });
            await db.SaveChangesAsync();
        }

        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);
        var stopped = await store.TryStopAsync(
            graph.Project.Id,
            LoopStopReason.QueueEmpty,
            "the supervisor must not override this",
            now);

        Assert.False(stopped);

        await using var verify = Database.CreateDbContext();
        var loop = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(status, loop.Status);
        Assert.Equal(reason, loop.StopReason);
        Assert.Equal("set by a human", loop.StopDetail);
        Assert.Equal(ProjectLoopActors.Human, loop.UpdatedBy);
        Assert.Equal(now.AddMinutes(-5), loop.UpdatedAt);
    }

    [Fact]
    public async Task TryStop_WhenTheLoopRowDoesNotExist_ReturnsFalse()
    {
        TaskGraph graph;
        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);
        }

        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);

        var stopped = await store.TryStopAsync(
            graph.Project.Id,
            LoopStopReason.QueueEmpty,
            "no row to stop",
            now);

        Assert.False(stopped);

        await using var verify = Database.CreateDbContext();
        Assert.Equal(0, await verify.ProjectLoops.CountAsync());
    }

    [Fact]
    public async Task Seed_CreatesOneLoopPerSeededProject()
    {
        await Database.SeedAsync();

        await using var db = Database.CreateDbContext();
        var project = await db.Projects.SingleAsync();
        var loop = await db.ProjectLoops.SingleAsync();

        Assert.Equal(project.Id, loop.ProjectId);
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.Null(loop.StopReason);
        Assert.Equal("seed", loop.UpdatedBy);
    }
}
