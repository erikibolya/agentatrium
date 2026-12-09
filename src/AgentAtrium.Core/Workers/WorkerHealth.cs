namespace AgentAtrium.Core.Workers;

/// <summary>How fresh a worker's last heartbeat is. A stale worker is still inside the online
/// window but has missed at least one normal heartbeat, so the board can warn before it drops.</summary>
public enum WorkerHealthState
{
    Online,
    Stale,
    Offline,
    NeverSeen,
    Revoked
}

/// <summary>
/// One classification shared by the workers page, the loop API and platform maintenance. The
/// online window is the presence window the heartbeat itself uses; stale is a shorter warning
/// window so a worker does not disappear silently between heartbeats.
/// </summary>
public static class WorkerHealthPolicy
{
    /// <summary>A worker is online for this long after its last heartbeat.</summary>
    public static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(WorkerTokens.OnlineSeconds);

    /// <summary>The warning window before the online window expires. Default 90 seconds.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(90);

    public static long StaleAfterSeconds => (long)StaleAfter.TotalSeconds;

    public static TimeSpan? Age(DateTimeOffset? lastSeenAt, DateTimeOffset now) =>
        lastSeenAt is { } lastSeen
            ? now - lastSeen
            : null;

    public static WorkerHealthState Classify(
        DateTimeOffset? lastSeenAt,
        DateTimeOffset now,
        bool revoked)
    {
        if (revoked)
        {
            return WorkerHealthState.Revoked;
        }

        if (lastSeenAt is not { } lastSeen)
        {
            return WorkerHealthState.NeverSeen;
        }

        var age = now - lastSeen;
        if (age > OnlineWindow)
        {
            return WorkerHealthState.Offline;
        }

        return age > StaleAfter
            ? WorkerHealthState.Stale
            : WorkerHealthState.Online;
    }
}
