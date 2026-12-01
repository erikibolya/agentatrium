using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class RunEventStoreTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Emit_PersistsUuidV7JsonPayloadAndInjectedTimestamp()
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

        await using var verify = Database.CreateDbContext();
        var stored = await verify.RunEvents.SingleAsync();

        Assert.Equal(runId, stored.RunId);
        Assert.Equal("verify.completed", stored.Type);
        Assert.Equal(timestamp, stored.CreatedAt);
        Assert.Equal(7, stored.Id.Version);

        using var payload = JsonDocument.Parse(stored.PayloadJson);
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
