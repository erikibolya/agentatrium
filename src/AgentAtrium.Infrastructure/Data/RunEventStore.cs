using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Runs;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Infrastructure.Data;

/// <summary>
/// PostgreSQL implementation of <see cref="IRunEventSink"/>. <see cref="EmitAsync"/> is one short
/// write in its own context; <see cref="CreateEvent"/> builds an unsaved row so a caller can insert
/// the event in its own transaction. The ordinary timeline is best effort: the caller logs a failed
/// write and continues, and the <c>Run</c> row remains the primary evidence.
/// </summary>
/// <remarks>
/// The timestamp is strictly increasing per process even when the injected clock has a coarse
/// resolution, so events emitted in the same millisecond still sort in emission order. A
/// multi-process writer would need a database sequence or an outbox for a global order.
/// </remarks>
public sealed class RunEventStore(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time) : IRunEventSink
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly object _timestampGate = new();
    private DateTimeOffset _lastTimestamp = DateTimeOffset.MinValue;

    public async Task EmitAsync(
        Guid runId,
        string type,
        object? payload,
        CancellationToken cancellationToken = default)
    {
        var runEvent = CreateEvent(runId, type, payload);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        db.RunEvents.Add(runEvent);
        await db.SaveChangesAsync(cancellationToken);
    }

    public RunEvent CreateEvent(Guid runId, string type, object? payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);

        var json = payload is null ? "{}" : JsonSerializer.Serialize(payload, JsonOptions);

        return new RunEvent
        {
            Id = Guid.CreateVersion7(),
            RunId = runId,
            Type = type,
            PayloadJson = json,
            CreatedAt = NextTimestamp()
        };
    }

    private DateTimeOffset NextTimestamp()
    {
        lock (_timestampGate)
        {
            // PostgreSQL stores timestamptz at microsecond precision. Align before comparing so
            // the value kept in memory is exactly the value the next read returns.
            var utcTicks = time.GetUtcNow().UtcDateTime.Ticks;
            var now = new DateTimeOffset(utcTicks - (utcTicks % 10), TimeSpan.Zero);

            if (now <= _lastTimestamp)
            {
                // One microsecond (ten ticks) is the smallest increment that survives a round trip.
                now = _lastTimestamp.AddTicks(10);
            }

            _lastTimestamp = now;
            return now;
        }
    }
}
