using AgentAtrium.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class RunEventIdTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task NewRunEvent_UsesAUuidVersion7Id()
    {
        TaskGraph graph;
        Guid eventId;

        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);
            var run = new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Starting
            };
            db.Runs.Add(run);
            await db.SaveChangesAsync();

            var runEvent = new RunEvent
            {
                RunId = run.Id,
                Type = "session.created",
                PayloadJson = "{}"
            };

            Assert.Equal(7, runEvent.Id.Version);
            eventId = runEvent.Id;

            db.RunEvents.Add(runEvent);
            await db.SaveChangesAsync();
        }

        await using var verify = Database.CreateDbContext();
        var stored = await verify.RunEvents.SingleAsync();

        Assert.Equal(eventId, stored.Id);
        Assert.Equal(7, stored.Id.Version);
    }
}
