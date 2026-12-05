namespace AgentAtrium.Core.Domain;

/// <summary>
/// Classifies a run failure as infrastructure when the agent never got a fair attempt: a worker
/// or OpenCode lane timeout/unavailability, or the run deadline expiring while the lane was
/// unreachable. Infrastructure failures are retried on their own budget and do not spend a normal
/// agent attempt; only repeated infrastructure failures block the task.
/// </summary>
public static class RunFailureClassifier
{
    public static bool IsInfrastructure(RunFailureReason reason) =>
        reason is RunFailureReason.Timeout or RunFailureReason.Infrastructure;
}
