using AgentAtrium.Supervisor;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>Deterministic clock for supervisor tests; advancing it never needs a sleep.</summary>
internal sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
{
    public DateTimeOffset UtcNow { get; set; } = utcNow;

    public override DateTimeOffset GetUtcNow() => UtcNow;
}

/// <summary>
/// Work source double that records every call and returns a fixed item. Set
/// <see cref="Next"/> to prove the loop asked for work.
/// </summary>
internal sealed class RecordingWorkSource : IWorkSource
{
    public int Calls { get; private set; }

    public string? LastWorkerId { get; private set; }

    public WorkItem? Next { get; set; }

    public Task<WorkItem?> TryGetNextAsync(string workerId, CancellationToken cancellationToken = default)
    {
        Calls++;
        LastWorkerId = workerId;
        return Task.FromResult(Next);
    }
}
