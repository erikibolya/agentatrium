using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Worktrees;

/// <summary>Why the platform chose to publish (or is waiting instead of publishing).</summary>
public enum PublishBatchTrigger
{
    None,
    /// <summary>Stable policy publishes whenever the local default is ahead and quiet.</summary>
    StableAhead,
    /// <summary>Rapid mode reached the configured minimum number of unpublished commits.</summary>
    Count,
    /// <summary>Rapid mode's oldest unpublished commit is older than the configured age.</summary>
    Age,
    /// <summary>Rapid mode's deterministic idle flush fired: no active run and no Ready queue.</summary>
    IdleFlush,
    /// <summary>A human explicitly pressed Publish now.</summary>
    Manual
}

/// <summary>
/// The pure, deterministic trigger decision for one project sync pass. It never mutates a checkout
/// and never talks to a forge; the hosted service applies the decision on top of the existing
/// auto-sync PR path.
/// </summary>
public sealed record PublishBatchDecision(
    bool ShouldPublish,
    PublishBatchTrigger Trigger,
    string Reason,
    DateTimeOffset? NextTriggerAt)
{
    public bool IsWaiting => !ShouldPublish && NextTriggerAt is not null;
}

public static class PublishBatchPolicy
{
    /// <summary>
    /// Decide whether the current pending work should be published now.
    /// </summary>
    /// <param name="policy">The persisted project policy.</param>
    /// <param name="minCommits">Configured Rapid minimum count (clamped to valid bounds).</param>
    /// <param name="maxAgeMinutes">Configured Rapid maximum age in minutes (clamped).</param>
    /// <param name="pendingCommitCount">Unpublished commits in the current pending batch.</param>
    /// <param name="oldestPendingCommitAt">Commit time of the oldest unpublished commit, if known.</param>
    /// <param name="projectIdle">
    /// Deterministic idle flush condition: no active run/in-flight claim AND no Ready queued task.
    /// </param>
    /// <param name="manualRequested">A durable human Publish now request is pending.</param>
    /// <param name="now">The service clock in UTC.</param>
    public static PublishBatchDecision Decide(
        PublishPolicy policy,
        int minCommits,
        int maxAgeMinutes,
        int pendingCommitCount,
        DateTimeOffset? oldestPendingCommitAt,
        bool projectIdle,
        bool manualRequested,
        DateTimeOffset now)
    {
        if (pendingCommitCount <= 0)
        {
            return new PublishBatchDecision(
                false,
                PublishBatchTrigger.None,
                "There are no unpublished local commits to publish.",
                null);
        }

        if (policy == PublishPolicy.Stable)
        {
            return new PublishBatchDecision(
                true,
                PublishBatchTrigger.StableAhead,
                $"Stable policy publishes {pendingCommitCount} unpublished commit(s) as soon as the project is quiet.",
                now);
        }

        var minimum = PublishPolicyRules.NormalizeMinCommits(minCommits);
        var maxAge = PublishPolicyRules.NormalizeMaxAgeMinutes(maxAgeMinutes);

        if (manualRequested)
        {
            return new PublishBatchDecision(
                true,
                PublishBatchTrigger.Manual,
                $"Publish now was requested; publishing the current batch of {pendingCommitCount} commit(s).",
                now);
        }

        if (pendingCommitCount >= minimum)
        {
            return new PublishBatchDecision(
                true,
                PublishBatchTrigger.Count,
                $"Rapid batch count reached: {pendingCommitCount}/{minimum} unpublished commit(s).",
                now);
        }

        var ageDeadline = oldestPendingCommitAt?.AddMinutes(maxAge);
        if (oldestPendingCommitAt is { } oldest && now - oldest >= TimeSpan.FromMinutes(maxAge))
        {
            var ageMinutes = Math.Max(0, (int)Math.Floor((now - oldest).TotalMinutes));
            return new PublishBatchDecision(
                true,
                PublishBatchTrigger.Age,
                $"Rapid batch age reached: oldest unpublished commit is {ageMinutes} minute(s) old (limit {maxAge}).",
                now);
        }

        if (projectIdle)
        {
            return new PublishBatchDecision(
                true,
                PublishBatchTrigger.IdleFlush,
                $"Rapid idle flush: the project has no active run and no Ready queue with {pendingCommitCount} unpublished commit(s).",
                now);
        }

        var ageText = oldestPendingCommitAt is { } oldestAt
            ? $"oldest is {Math.Max(0, (int)Math.Floor((now - oldestAt).TotalMinutes))} of {maxAge} minute(s) old"
            : "oldest commit age is unknown";
        var nextText = ageDeadline is { } deadline && deadline > now
            ? $" or at {deadline:yyyy-MM-dd HH:mm} UTC"
            : string.Empty;
        return new PublishBatchDecision(
            false,
            PublishBatchTrigger.None,
            $"Rapid batch is waiting: {pendingCommitCount}/{minimum} unpublished commit(s); {ageText}; next trigger when the count reaches {minimum}{nextText}.",
            ageDeadline is { } next && next > now ? next : null);
    }
}
