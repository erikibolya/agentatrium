using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Queue;

/// <summary>
/// A task leased by one supervisor process. The claim carries the task row as it looked when the
/// lease was taken, so the caller can render the prompt without a second read. The task is
/// detached from any DbContext; mutate it through the queue, not through this snapshot.
/// </summary>
/// <param name="Task">The claimed task, already in <see cref="WorkItemStatus.Running"/> with the incremented attempt.</param>
/// <param name="LeaseOwner">The owner string that guards renew, release, requeue and block.</param>
/// <param name="Attempt">The attempt number the claim starts. The first claim is 1. The attempt is
/// part of the guard, so a claim left over from an earlier attempt cannot move the task.</param>
/// <param name="LeaseUntil">When the lease expires unless it is renewed.</param>
public sealed record TaskClaim(
    TaskItem Task,
    int Attempt,
    string LeaseOwner,
    DateTimeOffset LeaseUntil)
{
    public Guid TaskId => Task.Id;

    public Guid ProjectId => Task.ProjectId;

    /// <summary>The idle agent the queue reserved for this claim (null on a legacy/hand-built claim).</summary>
    public Guid? ClaimedAgentId => Task.ClaimedAgentId;
}
