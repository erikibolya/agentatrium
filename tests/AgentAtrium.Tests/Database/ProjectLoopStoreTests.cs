using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Supervisor;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Data.Common;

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

    [Fact]
    public async Task Start_FromStopped_RecordsStartedDeadlineActorAndClearsThePreviousStop()
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var graph = await SeedLoopAsync(new ProjectLoop
        {
            Status = LoopStatus.Stopped,
            StopReason = LoopStopReason.QueueEmpty,
            StopDetail = "the previous run drained the queue",
            LastHeartbeatAt = now.AddMinutes(-20),
            StartedAt = now.AddHours(-4),
            DeadlineAt = now.AddHours(-1),
            UpdatedAt = now.AddHours(-1),
            UpdatedBy = ProjectLoopActors.Supervisor
        });

        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System, TimeSpan.FromHours(8));
        var result = await store.StartAsync(graph.Project.Id, "alice", now);

        Assert.True(result.Succeeded);
        Assert.Equal(ProjectLoopTransitionOutcome.Changed, result.Outcome);
        Assert.Equal(LoopStatus.Running, result.Loop.Status);
        Assert.Equal(now, result.Loop.StartedAt);
        Assert.Equal(now.AddHours(8), result.Loop.DeadlineAt);
        Assert.Null(result.Loop.StopReason);
        Assert.Null(result.Loop.StopDetail);
        Assert.Null(result.Loop.LastHeartbeatAt);
        Assert.Equal("alice", result.Loop.UpdatedBy);
        Assert.Equal(now, result.Loop.UpdatedAt);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Equal(now, row.StartedAt);
        Assert.Equal(now.AddHours(8), row.DeadlineAt);
        Assert.Null(row.StopReason);
        Assert.Null(row.StopDetail);
        Assert.Null(row.LastHeartbeatAt);
        Assert.Equal("alice", row.UpdatedBy);
        Assert.Equal(now, row.UpdatedAt);
    }

    [Fact]
    public async Task Start_WithoutALoopRow_CreatesOneAndStartsIt()
    {
        TaskGraph graph;
        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);
        }

        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System, TimeSpan.FromHours(2));
        var result = await store.StartAsync(graph.Project.Id, "alice", now);

        Assert.True(result.Succeeded);
        Assert.Equal(LoopStatus.Running, result.Loop.Status);
        Assert.Equal(now.AddHours(2), result.Loop.DeadlineAt);

        await using var verify = Database.CreateDbContext();
        Assert.Equal(1, await verify.ProjectLoops.CountAsync());
        Assert.Equal(LoopStatus.Running, (await verify.ProjectLoops.SingleAsync()).Status);
    }

    [Theory]
    [InlineData(LoopStatus.Running, null)]
    [InlineData(LoopStatus.Paused, LoopStopReason.PausedByHuman)]
    public async Task Start_WhenTheLoopIsNotStopped_ReturnsInvalidStateAndKeepsTheRow(
        LoopStatus status,
        LoopStopReason? reason)
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var updatedAt = now.AddHours(-2);
        var graph = await SeedLoopAsync(new ProjectLoop
        {
            Status = status,
            StopReason = reason,
            StopDetail = "owned by a human",
            UpdatedAt = updatedAt,
            UpdatedBy = ProjectLoopActors.Human
        });

        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);
        var result = await store.StartAsync(graph.Project.Id, "alice", now);

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectLoopTransitionOutcome.InvalidState, result.Outcome);
        Assert.Equal(status, result.Loop.Status);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(status, row.Status);
        Assert.Equal(reason, row.StopReason);
        Assert.Equal("owned by a human", row.StopDetail);
        Assert.Equal(ProjectLoopActors.Human, row.UpdatedBy);
        Assert.Equal(updatedAt, row.UpdatedAt);
    }

    [Fact]
    public async Task Pause_FromRunning_KeepsTheDeadlineAndRecordsReasonActorAndTime()
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var startedAt = now.AddHours(-1);
        var deadline = now.AddHours(7);
        var graph = await SeedLoopAsync(new ProjectLoop
        {
            Status = LoopStatus.Running,
            StartedAt = startedAt,
            DeadlineAt = deadline,
            UpdatedAt = now.AddMinutes(-5),
            UpdatedBy = ProjectLoopActors.Supervisor
        });

        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);
        var result = await store.PauseAsync(graph.Project.Id, "bob", now);

        Assert.True(result.Succeeded);
        Assert.Equal(LoopStatus.Paused, result.Loop.Status);
        Assert.Equal(LoopStopReason.PausedByHuman, result.Loop.StopReason);
        Assert.Equal("Paused by bob.", result.Loop.StopDetail);
        Assert.Equal(startedAt, result.Loop.StartedAt);
        Assert.Equal(deadline, result.Loop.DeadlineAt);
        Assert.Equal("bob", result.Loop.UpdatedBy);
        Assert.Equal(now, result.Loop.UpdatedAt);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Paused, row.Status);
        Assert.Equal(LoopStopReason.PausedByHuman, row.StopReason);
        Assert.Equal(deadline, row.DeadlineAt);
        Assert.Equal("bob", row.UpdatedBy);
        Assert.Equal(now, row.UpdatedAt);
    }

    [Theory]
    [InlineData(LoopStatus.Stopped)]
    [InlineData(LoopStatus.Paused)]
    public async Task Pause_WhenTheLoopIsNotRunning_ReturnsInvalidState(LoopStatus status)
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var graph = await SeedLoopAsync(new ProjectLoop
        {
            Status = status,
            StopDetail = "leave this alone",
            UpdatedAt = now.AddHours(-1),
            UpdatedBy = ProjectLoopActors.Human
        });

        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);
        var result = await store.PauseAsync(graph.Project.Id, "bob", now);

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectLoopTransitionOutcome.InvalidState, result.Outcome);
        Assert.Equal(status, result.Loop.Status);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(status, row.Status);
        Assert.Equal("leave this alone", row.StopDetail);
        Assert.Equal(ProjectLoopActors.Human, row.UpdatedBy);
        Assert.Equal(now.AddHours(-1), row.UpdatedAt);
    }

    [Fact]
    public async Task Resume_FromPaused_ShiftsTheDeadlineByThePausedDurationAndClearsTheStop()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var startedAt = now.AddHours(-5);
        var deadline = now.AddHours(3);
        var pausedAt = now.AddHours(-2);
        var graph = await SeedLoopAsync(new ProjectLoop
        {
            Status = LoopStatus.Paused,
            StartedAt = startedAt,
            DeadlineAt = deadline,
            StopReason = LoopStopReason.PausedByHuman,
            StopDetail = "Paused by bob.",
            UpdatedAt = pausedAt,
            UpdatedBy = "bob"
        });

        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);
        var result = await store.ResumeAsync(graph.Project.Id, "carol", now);

        Assert.True(result.Succeeded);
        Assert.Equal(LoopStatus.Running, result.Loop.Status);
        Assert.Equal(startedAt, result.Loop.StartedAt);
        Assert.Equal(deadline.AddHours(2), result.Loop.DeadlineAt);
        Assert.Null(result.Loop.StopReason);
        Assert.Null(result.Loop.StopDetail);
        Assert.Equal("carol", result.Loop.UpdatedBy);
        Assert.Equal(now, result.Loop.UpdatedAt);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Equal(deadline.AddHours(2), row.DeadlineAt);
        Assert.Null(row.StopReason);
        Assert.Null(row.StopDetail);
        Assert.Equal("carol", row.UpdatedBy);
        Assert.Equal(now, row.UpdatedAt);
    }

    [Fact]
    public async Task Resume_WithoutADeadline_StartsAFreshBudget()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var graph = await SeedLoopAsync(new ProjectLoop
        {
            Status = LoopStatus.Paused,
            DeadlineAt = null,
            UpdatedAt = now.AddMinutes(-10),
            UpdatedBy = "bob"
        });

        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System, TimeSpan.FromHours(3));
        var result = await store.ResumeAsync(graph.Project.Id, "carol", now);

        Assert.True(result.Succeeded);
        Assert.Equal(now.AddHours(3), result.Loop.DeadlineAt);
    }

    [Fact]
    public async Task Resume_WhenTheLoopIsNotPaused_ReturnsInvalidState()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var graph = await SeedLoopAsync(new ProjectLoop
        {
            Status = LoopStatus.Running,
            UpdatedAt = now.AddHours(-1),
            UpdatedBy = ProjectLoopActors.Supervisor
        });

        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);
        var result = await store.ResumeAsync(graph.Project.Id, "carol", now);

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectLoopTransitionOutcome.InvalidState, result.Outcome);

        await using var verify = Database.CreateDbContext();
        Assert.Equal(LoopStatus.Running, (await verify.ProjectLoops.SingleAsync()).Status);
    }

    [Theory]
    [InlineData(LoopStatus.Running)]
    [InlineData(LoopStatus.Paused)]
    public async Task Stop_FromRunningOrPaused_RecordsHumanReasonDetailActorTimeAndKeepsHistory(
        LoopStatus status)
    {
        var now = new DateTimeOffset(2026, 12, 1, 14, 0, 0, TimeSpan.Zero);
        var startedAt = now.AddHours(-2);
        var deadline = now.AddHours(6);
        var graph = await SeedLoopAsync(new ProjectLoop
        {
            Status = status,
            StartedAt = startedAt,
            DeadlineAt = deadline,
            UpdatedAt = now.AddMinutes(-10),
            UpdatedBy = "bob"
        });

        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);
        var result = await store.StopAsync(graph.Project.Id, "dave", "moving on", now);

        Assert.True(result.Succeeded);
        Assert.Equal(LoopStatus.Stopped, result.Loop.Status);
        Assert.Equal(LoopStopReason.StoppedByHuman, result.Loop.StopReason);
        Assert.Equal("moving on", result.Loop.StopDetail);
        Assert.Equal(startedAt, result.Loop.StartedAt);
        Assert.Equal(deadline, result.Loop.DeadlineAt);
        Assert.Equal("dave", result.Loop.UpdatedBy);
        Assert.Equal(now, result.Loop.UpdatedAt);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, row.Status);
        Assert.Equal(LoopStopReason.StoppedByHuman, row.StopReason);
        Assert.Equal("moving on", row.StopDetail);
        Assert.Equal(startedAt, row.StartedAt);
        Assert.Equal(deadline, row.DeadlineAt);
        Assert.Equal("dave", row.UpdatedBy);
        Assert.Equal(now, row.UpdatedAt);
    }

    [Fact]
    public async Task Stop_WhenAlreadyStopped_ReturnsInvalidStateAndKeepsTheReason()
    {
        var now = new DateTimeOffset(2026, 12, 1, 14, 0, 0, TimeSpan.Zero);
        var graph = await SeedLoopAsync(new ProjectLoop
        {
            Status = LoopStatus.Stopped,
            StopReason = LoopStopReason.QueueEmpty,
            StopDetail = "queue drained",
            UpdatedAt = now.AddHours(-1),
            UpdatedBy = ProjectLoopActors.Supervisor
        });

        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);
        var result = await store.StopAsync(graph.Project.Id, "dave", "second stop", now);

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectLoopTransitionOutcome.InvalidState, result.Outcome);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, row.Status);
        Assert.Equal(LoopStopReason.QueueEmpty, row.StopReason);
        Assert.Equal("queue drained", row.StopDetail);
        Assert.Equal(ProjectLoopActors.Supervisor, row.UpdatedBy);
    }

    [Fact]
    public async Task ConcurrentPauses_OnlyOneActorWinsAndTheRowKeepsTheWinner()
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var graph = await SeedLoopAsync(new ProjectLoop
        {
            Status = LoopStatus.Running,
            DeadlineAt = now.AddHours(7),
            UpdatedAt = now.AddHours(-1),
            UpdatedBy = ProjectLoopActors.Human
        });

        var factory = Database.CreateFactory();
        var stores = Enumerable.Range(0, 8)
            .Select(_ => new ProjectLoopStore(factory, TimeProvider.System))
            .ToArray();

        var results = await Task.WhenAll(stores.Select((store, index) =>
            store.PauseAsync(graph.Project.Id, $"actor-{index}", now)));

        var winners = results.Where(result => result.Succeeded).ToArray();
        Assert.Single(winners);
        Assert.All(
            results.Where(result => !result.Succeeded),
            result => Assert.Contains(
                result.Outcome,
                new[] { ProjectLoopTransitionOutcome.InvalidState, ProjectLoopTransitionOutcome.Conflict }));

        var winnerIndex = Array.IndexOf(results, winners[0]);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Paused, row.Status);
        Assert.Equal(LoopStopReason.PausedByHuman, row.StopReason);
        Assert.Equal($"actor-{winnerIndex}", row.UpdatedBy);
        Assert.Equal(now, row.UpdatedAt);
    }

    [Fact]
    public async Task Pause_WhenAnotherActorCommitsBeforeTheConditionalUpdate_ReturnsConflict()
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var graph = await SeedLoopAsync(new ProjectLoop
        {
            Status = LoopStatus.Running,
            DeadlineAt = now.AddHours(7),
            UpdatedAt = now.AddHours(-1),
            UpdatedBy = ProjectLoopActors.Human
        });

        // Hold the row lock so the store's read sees Running but its UPDATE has to wait.
        await using var connection = new NpgsqlConnection(Database.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        await using (var lockCommand = new NpgsqlCommand(
            """
            SELECT "Id" FROM "ProjectLoops"
            WHERE "ProjectId" = @projectId
            FOR UPDATE
            """,
            connection,
            transaction))
        {
            lockCommand.Parameters.AddWithValue("projectId", graph.Project.Id);
            await lockCommand.ExecuteScalarAsync();
        }

        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);
        var pause = store.PauseAsync(graph.Project.Id, "alice", now);

        await WaitForBlockedLoopUpdateAsync();

        // The other actor wins while the store is blocked. When the lock is released, the
        // conditional UPDATE re-checks Status and must affect zero rows.
        await using (var updateCommand = new NpgsqlCommand(
            """
            UPDATE "ProjectLoops"
            SET "Status" = 'Paused',
                "StopReason" = 'PausedByHuman',
                "StopDetail" = 'Paused by another actor.',
                "UpdatedAt" = @now,
                "UpdatedBy" = 'another-actor'
            WHERE "ProjectId" = @projectId
            """,
            connection,
            transaction))
        {
            updateCommand.Parameters.AddWithValue("projectId", graph.Project.Id);
            updateCommand.Parameters.AddWithValue("now", now.AddMinutes(-1));
            await updateCommand.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        var result = await pause.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(result.Succeeded);
        Assert.Equal(ProjectLoopTransitionOutcome.Conflict, result.Outcome);
        Assert.Equal(LoopStatus.Paused, result.Loop.Status);
        Assert.Equal("another-actor", result.Loop.UpdatedBy);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Paused, row.Status);
        Assert.Equal("another-actor", row.UpdatedBy);
        Assert.Equal(now.AddMinutes(-1), row.UpdatedAt);
    }

    [Fact]
    public async Task Start_WithAnEmptyActor_ThrowsWithoutTouchingTheRow()
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var graph = await SeedLoopAsync(new ProjectLoop
        {
            Status = LoopStatus.Stopped,
            UpdatedAt = now.AddHours(-1),
            UpdatedBy = ProjectLoopActors.Human
        });

        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);

        await Assert.ThrowsAsync<ArgumentException>(
            () => store.StartAsync(graph.Project.Id, "   ", now));

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, row.Status);
        Assert.Equal(ProjectLoopActors.Human, row.UpdatedBy);
    }

    [Fact]
    public async Task StartWithAudit_CommitsTheRecoveryTransitionAndItsAuditRowTogether()
    {
        var now = new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);
        var graph = await SeedLoopAsync(new ProjectLoop
        {
            Status = LoopStatus.Stopped,
            StopReason = LoopStopReason.QueueEmpty,
            UpdatedAt = now.AddMinutes(-5),
            UpdatedBy = ProjectLoopActors.Supervisor
        });
        // The production factory enables transient-failure retries, so this exercises the real
        // execution-strategy path around the transaction.
        var store = new ProjectLoopStore(Database.CreateRetryingFactory(), TimeProvider.System);
        var loop = await store.GetOrCreateAsync(graph.Project.Id);

        var result = await store.StartWithAuditAsync(
            graph.Project.Id,
            ProjectLoopActors.Supervisor,
            now,
            RecoveryAudit(graph.Project.Id, loop.UpdatedAt, now));

        Assert.Equal(ProjectLoopTransitionOutcome.Changed, result.Outcome);
        Assert.Equal(LoopStatus.Running, result.Loop.Status);

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        var action = await verify.PlatformMaintenanceActions.AsNoTracking().SingleAsync();
        Assert.Equal(PlatformMaintenanceActionKinds.LoopRecovered, action.Kind);
        Assert.Equal(graph.Project.Id, action.ProjectId);
        Assert.Equal(LoopStopReason.QueueEmpty.ToString(), action.Reason);

        // A repeated tick finds the loop Running and writes no second audit row.
        var repeated = await store.StartWithAuditAsync(
            graph.Project.Id,
            ProjectLoopActors.Supervisor,
            now,
            RecoveryAudit(graph.Project.Id, loop.UpdatedAt, now));

        Assert.Equal(ProjectLoopTransitionOutcome.InvalidState, repeated.Outcome);
        Assert.Equal(1, await verify.PlatformMaintenanceActions.CountAsync());
    }

    [Fact]
    public async Task StartWithAudit_WhenTheAuditInsertFails_RollsTheStartBack()
    {
        var now = new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);
        var graph = await SeedLoopAsync(new ProjectLoop
        {
            Status = LoopStatus.Stopped,
            StopReason = LoopStopReason.QueueEmpty,
            UpdatedAt = now.AddMinutes(-5),
            UpdatedBy = ProjectLoopActors.Supervisor
        });
        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);
        var loop = await store.GetOrCreateAsync(graph.Project.Id);

        // The detail column is varchar(2000): a longer value makes the audit insert fail, which must
        // roll back the loop UPDATE instead of leaving a Running loop without recovery evidence.
        var audit = RecoveryAudit(graph.Project.Id, loop.UpdatedAt, now);
        audit.Detail = new string('x', 2001);

        await Assert.ThrowsAnyAsync<DbException>(
            () => store.StartWithAuditAsync(
                graph.Project.Id,
                ProjectLoopActors.Supervisor,
                now,
                audit));

        await using var verify = Database.CreateDbContext();
        var row = await verify.ProjectLoops.SingleAsync();
        Assert.Equal(LoopStatus.Stopped, row.Status);
        Assert.Null(row.StartedAt);
        Assert.Empty(await verify.PlatformMaintenanceActions.ToListAsync());
    }

    [Fact]
    public async Task StartWithAudit_WhenTheRecoveryAuditAlreadyExists_StillStartsWithoutDuplicatingIt()
    {
        var now = new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);
        var graph = await SeedLoopAsync(new ProjectLoop
        {
            Status = LoopStatus.Stopped,
            StopReason = LoopStopReason.QueueEmpty,
            UpdatedAt = now.AddMinutes(-5),
            UpdatedBy = ProjectLoopActors.Supervisor
        });
        var store = new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System);
        var loop = await store.GetOrCreateAsync(graph.Project.Id);
        var audit = RecoveryAudit(graph.Project.Id, loop.UpdatedAt, now);

        // An earlier tick recorded the evidence and the process died before the start committed.
        await using (var db = Database.CreateDbContext())
        {
            db.PlatformMaintenanceActions.Add(audit);
            await db.SaveChangesAsync();
        }

        var result = await store.StartWithAuditAsync(
            graph.Project.Id,
            ProjectLoopActors.Supervisor,
            now,
            RecoveryAudit(graph.Project.Id, loop.UpdatedAt, now));

        Assert.Equal(ProjectLoopTransitionOutcome.Changed, result.Outcome);
        await using var verify = Database.CreateDbContext();
        Assert.Equal(LoopStatus.Running, (await verify.ProjectLoops.SingleAsync()).Status);
        Assert.Equal(1, await verify.PlatformMaintenanceActions.CountAsync());
    }

    [Fact]
    public async Task PauseBySchedule_PausesARunningLoopWithTheScheduleReason()
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var graph = await SeedLoopAsync(new ProjectLoop
        {
            Status = LoopStatus.Running,
            DeadlineAt = now.AddHours(4),
            UpdatedAt = now.AddMinutes(-10),
            UpdatedBy = ProjectLoopActors.Human
        });
        var store = new ProjectLoopStore(Database.CreateFactory(), new ManualTimeProvider(now));

        var result = await store.PauseByScheduleAsync(
            graph.Project.Id,
            ProjectLoopActors.Scheduler,
            now);

        Assert.Equal(ProjectLoopTransitionOutcome.Changed, result.Outcome);
        await using var verify = Database.CreateDbContext();
        var loop = await verify.ProjectLoops.AsNoTracking().SingleAsync();
        Assert.Equal(LoopStatus.Paused, loop.Status);
        Assert.Equal(LoopStopReason.PausedBySchedule, loop.StopReason);
        Assert.Equal(ProjectLoopActors.Scheduler, loop.UpdatedBy);
        Assert.Equal(now.AddHours(4), loop.DeadlineAt);
    }

    [Fact]
    public async Task ResumeBySchedule_OnlyResumesASchedulePauseAndShiftsTheDeadline()
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var schedulePaused = await SeedLoopAsync(new ProjectLoop
        {
            Status = LoopStatus.Paused,
            StopReason = LoopStopReason.PausedBySchedule,
            DeadlineAt = now.AddHours(4),
            UpdatedAt = now.AddHours(-2),
            UpdatedBy = ProjectLoopActors.Scheduler
        });
        var humanPaused = await SeedLoopAsync(new ProjectLoop
        {
            Status = LoopStatus.Paused,
            StopReason = LoopStopReason.PausedByHuman,
            DeadlineAt = now.AddHours(4),
            UpdatedAt = now.AddHours(-2),
            UpdatedBy = ProjectLoopActors.Human
        });
        var store = new ProjectLoopStore(Database.CreateFactory(), new ManualTimeProvider(now));

        var resumed = await store.ResumeByScheduleAsync(
            schedulePaused.Project.Id,
            ProjectLoopActors.Scheduler,
            now);
        var refused = await store.ResumeByScheduleAsync(
            humanPaused.Project.Id,
            ProjectLoopActors.Scheduler,
            now);

        Assert.Equal(ProjectLoopTransitionOutcome.Changed, resumed.Outcome);
        Assert.Equal(ProjectLoopTransitionOutcome.Conflict, refused.Outcome);

        await using var verify = Database.CreateDbContext();
        var scheduleLoop = await verify.ProjectLoops.AsNoTracking()
            .SingleAsync(row => row.ProjectId == schedulePaused.Project.Id);
        Assert.Equal(LoopStatus.Running, scheduleLoop.Status);
        Assert.Null(scheduleLoop.StopReason);
        Assert.Equal(now.AddHours(6), scheduleLoop.DeadlineAt);
        Assert.Equal(ProjectLoopActors.Scheduler, scheduleLoop.UpdatedBy);

        var humanLoop = await verify.ProjectLoops.AsNoTracking()
            .SingleAsync(row => row.ProjectId == humanPaused.Project.Id);
        Assert.Equal(LoopStatus.Paused, humanLoop.Status);
        Assert.Equal(LoopStopReason.PausedByHuman, humanLoop.StopReason);
    }

    private static PlatformMaintenanceAction RecoveryAudit(
        Guid projectId,
        DateTimeOffset previousUpdatedAt,
        DateTimeOffset now) => new()
        {
            Kind = PlatformMaintenanceActionKinds.LoopRecovered,
            ProjectId = projectId,
            Reason = LoopStopReason.QueueEmpty.ToString(),
            Detail = "Claimable work appeared while the loop was stopped queue-empty.",
            IdempotencyKey = $"loop.recovered:{projectId}:{previousUpdatedAt:O}",
            CreatedAt = now
        };

    /// <summary>
    /// Waits until the store's conditional UPDATE is actually blocked by the test's row lock, so
    /// the test wins the race instead of relying on a sleep.
    /// </summary>
    private async Task WaitForBlockedLoopUpdateAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);

        while (DateTime.UtcNow < deadline)
        {
            await using var connection = new NpgsqlConnection(Database.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                SELECT COUNT(*)
                FROM pg_stat_activity
                WHERE state = 'active'
                  AND datname = current_database()
                  AND wait_event_type = 'Lock'
                  AND query LIKE '%UPDATE "ProjectLoops"%'
                """,
                connection);

            var waiting = Convert.ToInt64(await command.ExecuteScalarAsync());
            if (waiting > 0)
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("The project loop UPDATE never blocked on the test row lock.");
    }

    private async Task<TaskGraph> SeedLoopAsync(ProjectLoop loop)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        loop.ProjectId = graph.Project.Id;
        db.ProjectLoops.Add(loop);
        await db.SaveChangesAsync();
        return graph;
    }
}
