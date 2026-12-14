namespace AgentAtrium.Core.Workers;

/// <summary>
/// Whether a worker runs the build the platform expects. <see cref="Unknown"/> is an honest
/// "cannot tell" for an older worker without a commit and for a platform build without one; only a
/// known, different commit is <see cref="Stale"/>.
/// </summary>
public enum WorkerBuildState
{
    Unknown,
    Current,
    Stale
}

/// <summary>The typed reason behind a <see cref="WorkerBuildState"/>.</summary>
public enum WorkerBuildDriftReason
{
    None,

    /// <summary>The platform build itself has no source revision, so it cannot judge a worker.</summary>
    NoExpectedCommit,

    /// <summary>The worker is an older build that does not report its commit.</summary>
    WorkerCommitMissing,

    /// <summary>The worker reports a commit that differs from the platform's expected build.</summary>
    CommitMismatch
}

/// <summary>
/// Compares the commit a worker reports with the commit the platform expects. The comparison is
/// deliberately one-directional: the platform build is the target, and a worker that cannot report a
/// commit is unknown rather than either current or stale.
/// </summary>
public static class WorkerBuildDrift
{
    public static WorkerBuildState Classify(string? expectedCommit, string? workerCommit) =>
        Classify(expectedCommit, workerCommit, out _);

    public static WorkerBuildState Classify(
        string? expectedCommit,
        string? workerCommit,
        out WorkerBuildDriftReason reason)
    {
        var expected = Normalize(expectedCommit);
        if (expected is null)
        {
            reason = WorkerBuildDriftReason.NoExpectedCommit;
            return WorkerBuildState.Unknown;
        }

        var worker = Normalize(workerCommit);
        if (worker is null)
        {
            reason = WorkerBuildDriftReason.WorkerCommitMissing;
            return WorkerBuildState.Unknown;
        }

        if (string.Equals(expected, worker, StringComparison.OrdinalIgnoreCase))
        {
            reason = WorkerBuildDriftReason.None;
            return WorkerBuildState.Current;
        }

        reason = WorkerBuildDriftReason.CommitMismatch;
        return WorkerBuildState.Stale;
    }

    public static string? Normalize(string? commit)
    {
        var value = commit?.Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
