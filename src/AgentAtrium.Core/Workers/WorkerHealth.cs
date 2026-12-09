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

    /// <summary>
    /// The minimum warning window before the online window expires. A worker that has not reported
    /// its heartbeat interval yet (an older build) is graded against this default of 90 seconds.
    /// </summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(90);

    /// <summary>
    /// The warning window for one worker. A worker reports its own heartbeat interval, so a slower
    /// heartbeat (for example 120 s) gets proportionally more room instead of being reported stale
    /// between every pair of beats. The floor stays <see cref="StaleAfter"/>; a very slow heartbeat
    /// whose window reaches past <see cref="OnlineWindow"/> simply has no stale band and goes from
    /// online to offline, which is the honest reading for that configuration.
    /// </summary>
    public static TimeSpan StaleAfterFor(int? heartbeatSeconds)
    {
        if (heartbeatSeconds is not { } seconds || seconds <= 0)
        {
            return StaleAfter;
        }

        var window = TimeSpan.FromSeconds(seconds * 3.0);
        return window < StaleAfter ? StaleAfter : window;
    }

    public static long StaleAfterSeconds(int? heartbeatSeconds = null) =>
        (long)StaleAfterFor(heartbeatSeconds).TotalSeconds;

    public static TimeSpan? Age(DateTimeOffset? lastSeenAt, DateTimeOffset now) =>
        lastSeenAt is { } lastSeen
            ? now - lastSeen
            : null;

    public static WorkerHealthState Classify(
        DateTimeOffset? lastSeenAt,
        DateTimeOffset now,
        bool revoked,
        int? heartbeatSeconds = null)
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

        return age > StaleAfterFor(heartbeatSeconds)
            ? WorkerHealthState.Stale
            : WorkerHealthState.Online;
    }
}
