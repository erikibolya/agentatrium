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
/// online window is derived from the worker's reported heartbeat interval; stale is a shorter
/// warning window so a worker does not disappear silently between heartbeats.
/// </summary>
public static class WorkerHealthPolicy
{
    /// <summary>
    /// The default and minimum presence window. A worker that has not reported its heartbeat
    /// interval (an older build) is judged against this window.
    /// </summary>
    public static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(WorkerTokens.OnlineSeconds);

    /// <summary>
    /// The longest presence window any accepted heartbeat interval can produce. Used as the broad
    /// pre-filter for queries that must then apply each worker's own window.
    /// </summary>
    public static readonly TimeSpan MaxOnlineWindow = TimeSpan.FromSeconds(
        WorkerTokens.OnlineSecondsFor(WorkerTokens.MaxHeartbeatSeconds));

    /// <summary>
    /// The minimum warning window before the online window expires. A worker that has not reported
    /// its heartbeat interval yet (an older build) is graded against this default of 90 seconds.
    /// </summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(90);

    /// <summary>
    /// The presence window for one worker: the default 180 seconds or three reported heartbeat
    /// intervals, whichever is longer. The reported interval is bounded by
    /// <see cref="WorkerTokens.MaxHeartbeatSeconds"/>, so a malformed value cannot make the worker
    /// effectively immortal.
    /// </summary>
    public static TimeSpan OnlineWindowFor(int? heartbeatSeconds) =>
        TimeSpan.FromSeconds(WorkerTokens.OnlineSecondsFor(heartbeatSeconds));

    /// <summary>
    /// The warning window for one worker. A worker reports its own heartbeat interval, so a slower
    /// heartbeat (for example 120 s) gets proportionally more room instead of being reported stale
    /// between every pair of beats. The floor stays <see cref="StaleAfter"/>; a heartbeat of 60 s or
    /// more has no stale band because its presence window is also three intervals, so it goes
    /// straight from online to offline, which is the honest reading for that configuration.
    /// </summary>
    public static TimeSpan StaleAfterFor(int? heartbeatSeconds)
    {
        if (WorkerTokens.EffectiveHeartbeatSeconds(heartbeatSeconds) is not { } seconds)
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
        if (age > OnlineWindowFor(heartbeatSeconds))
        {
            return WorkerHealthState.Offline;
        }

        return age > StaleAfterFor(heartbeatSeconds)
            ? WorkerHealthState.Stale
            : WorkerHealthState.Online;
    }
}
