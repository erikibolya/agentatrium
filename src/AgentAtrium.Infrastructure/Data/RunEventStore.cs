using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Runs;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Infrastructure.Data;

/// <summary>
/// PostgreSQL implementation of <see cref="IRunEventSink"/>. Each emit is one short write in its
/// own context, so the event is durable before the executor starts the next external call.
/// </summary>
public sealed class RunEventStore(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time) : IRunEventSink
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task EmitAsync(
        Guid runId,
        string type,
        object? payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);

        var json = payload is null ? "{}" : JsonSerializer.Serialize(payload, JsonOptions);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        db.RunEvents.Add(new RunEvent
        {
            Id = Guid.CreateVersion7(),
            RunId = runId,
            Type = type,
            PayloadJson = json,
            CreatedAt = time.GetUtcNow()
        });

        await db.SaveChangesAsync(cancellationToken);
    }
}
