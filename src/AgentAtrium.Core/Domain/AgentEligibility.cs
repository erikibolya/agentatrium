namespace AgentAtrium.Core.Domain;

/// <summary>
/// The single rule for whether a roster agent may take new work. The queue's SQL claim/staffed
/// predicate and the executor fallback apply the same conditions; every capacity read uses this
/// helper so it never opens a slot for an agent the queue would refuse.
/// </summary>
public static class AgentEligibility
{
    /// <summary>
    /// A temporary agent is live until its own boundary. A permanent agent has no boundary.
    /// </summary>
    public static bool IsTemporaryAgentLive(AgentInstance agent, DateTimeOffset now) =>
        IsTemporaryAgentLive(agent.TemporaryUntil, now);

    private static bool IsTemporaryAgentLive(DateTimeOffset? temporaryUntil, DateTimeOffset now) =>
        temporaryUntil is null || temporaryUntil > now;

    /// <summary>
    /// Whether a boost may grant a new claim. A duration or auto boost covers any task of the
    /// agent's role. A task-set boost covers only a task in its immutable snapshot, so a null task
    /// id never matches one.
    /// </summary>
    public static bool IsBoostEligible(TemporaryBoost? boost, Guid? taskId, DateTimeOffset now)
    {
        if (boost is null || boost.Status != TemporaryBoostStatus.Active)
        {
            return false;
        }

        if (boost.ExpiresAt is { } expiresAt && expiresAt <= now)
        {
            return false;
        }

        return boost.Mode switch
        {
            TemporaryBoostMode.Duration or TemporaryBoostMode.Auto => true,
            TemporaryBoostMode.TaskSet => taskId is { } id && boost.TaskSetTaskIds.Contains(id),
            _ => false
        };
    }

    /// <summary>
    /// One agent/task eligibility check. A permanent agent is always eligible while the project is
    /// active; a temporary agent also needs its boost to be active, unexpired and covering the
    /// task when the boost is task-set scoped.
    /// </summary>
    public static bool IsEligible(
        AgentInstance agent,
        TemporaryBoost? boost,
        Guid? taskId,
        DateTimeOffset now) =>
        IsEligible(agent.TemporaryUntil, agent.TemporaryBoostId, boost, taskId, now);

    /// <summary>
    /// The projection-friendly overload of <see cref="IsEligible(AgentInstance, TemporaryBoost?, Guid?, DateTimeOffset)"/>.
    /// </summary>
    public static bool IsEligible(
        DateTimeOffset? temporaryUntil,
        Guid? temporaryBoostId,
        TemporaryBoost? boost,
        Guid? taskId,
        DateTimeOffset now)
    {
        if (!IsTemporaryAgentLive(temporaryUntil, now))
        {
            return false;
        }

        if (temporaryBoostId is null)
        {
            return true;
        }

        return boost is not null
            && boost.Id == temporaryBoostId
            && IsBoostEligible(boost, taskId, now);
    }
}
