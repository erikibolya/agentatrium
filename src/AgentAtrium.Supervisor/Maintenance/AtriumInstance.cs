namespace AgentAtrium.Supervisor;

/// <summary>
/// Identity of the running app process. A deployment drain records it so the next process can
/// tell that it is a new container and may resume the loops the previous process paused.
/// </summary>
public sealed class AtriumInstance(TimeProvider time, string? id = null)
{
    public string Id { get; } = id ?? Guid.CreateVersion7().ToString("N");
    public DateTimeOffset StartedAt { get; } = time.GetUtcNow();
}
