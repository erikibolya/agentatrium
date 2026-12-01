using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class RunEventStoreTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Emit_PersistsUuidV7JsonPayloadAndMonotonicInjectedTimestamps()
    {
        TaskGraph graph;
        Guid runId;

        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);
            var run = new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running
            };

            db.Runs.Add(run);
            await db.SaveChangesAsync();
            runId = run.Id;
        }

        var timestamp = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var store = new RunEventStore(Database.CreateFactory(), new FixedTimeProvider(timestamp));

        await store.EmitAsync(
            runId,
            "verify.completed",
            new { exitCode = 0, command = "dotnet test AgentAtrium.slnx" });
        await store.EmitAsync(runId, "run.succeeded", new { commitSha = "abc123" });

        await using var verify = Database.CreateDbContext();
        var stored = await verify.RunEvents
            .OrderBy(row => row.CreatedAt)
            .ThenBy(row => row.Id)
            .ToListAsync();

        Assert.Equal(2, stored.Count);
        Assert.All(stored, row => Assert.Equal(runId, row.RunId));
        Assert.All(stored, row => Assert.Equal(7, row.Id.Version));
        Assert.Equal("verify.completed", stored[0].Type);
        Assert.Equal(timestamp, stored[0].CreatedAt);
        Assert.Equal(timestamp.AddTicks(10), stored[1].CreatedAt);
        Assert.True(stored[1].CreatedAt > stored[0].CreatedAt);

        using var payload = JsonDocument.Parse(stored[0].PayloadJson);
        Assert.Equal(0, payload.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Equal(
            "dotnet test AgentAtrium.slnx",
            payload.RootElement.GetProperty("command").GetString());
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
