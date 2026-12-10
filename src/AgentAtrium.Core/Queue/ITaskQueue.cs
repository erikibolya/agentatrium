using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Queue;

/// <summary>
/// The durable task queue the supervisor claims from.
/// </summary>
/// <remarks>
/// Every mutation after a claim is guarded by the lease owner and the attempt number: a caller
/// that no longer holds the lease, or that holds an older claim of the same task, cannot move it.
/// Implementations must be safe for concurrent claimants; a task is leased to exactly one owner
/// until it is released, requeued, blocked or its lease expires.
/// </remarks>
public interface ITaskQueue
{
    /// <summary>
    /// Atomically claims the next eligible task in <paramref name="projectId"/>: the highest
    /// priority (lowest number) that is <see cref="WorkItemStatus.Ready"/> and whose
    /// <see cref="TaskItem.AvailableAt"/> has passed, oldest first on a tie.
    /// </summary>
    /// <remarks>
    /// A task is eligible only when every id in <see cref="TaskItem.DependsOnTaskIds"/> resolves
    /// to a task in <see cref="WorkItemStatus.Done"/>; a dangling id is never eligible. A non-null
    /// <see cref="TaskItem.WorkScope"/> is claimed strictly oldest-first within the project: the
    /// task is not eligible while any earlier same-scope task is <see cref="WorkItemStatus.Ready"/>,
    /// <see cref="WorkItemStatus.Running"/> or <see cref="WorkItemStatus.Review"/>.
    /// <see cref="WorkItemStatus.Done"/>, <see cref="WorkItemStatus.Blocked"/> and
    /// <see cref="WorkItemStatus.Cancelled"/> release the next task. Null scopes are independent.
    /// </remarks>
    /// <returns>The claim, or <c>null</c> when no task is eligible.</returns>
    Task<TaskClaim?> TryClaimAsync(
        Guid projectId,
        string owner,
        TimeSpan lease,
        CancellationToken cancellationToken = default);

    /// <summary>Extends the lease of a task the caller still owns at the same attempt.</summary>
    /// <returns><c>false</c> when the owner or attempt no longer matches; the lease is then untouched.</returns>
    Task<bool> RenewAsync(
        TaskClaim claim,
        DateTimeOffset until,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a claimed task to <see cref="WorkItemStatus.Ready"/> and clears the lease and the
    /// start time. When the attempt budget is already exhausted, the task is blocked with
    /// <see cref="TaskStopReason.MaxAttempts"/> instead: it could not be claimed again.
    /// </summary>
    /// <returns><c>false</c> when the owner or attempt no longer matches.</returns>
    Task<bool> ReleaseAsync(
        TaskClaim claim,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a claimed task to <see cref="WorkItemStatus.Ready"/>, clears the lease and the start
    /// time, and holds it back until <paramref name="availableAt"/> (the retry backoff). When the
    /// attempt budget is already exhausted, the task is blocked with
    /// <see cref="TaskStopReason.MaxAttempts"/> instead: it could not be claimed again.
    /// </summary>
    /// <returns><c>false</c> when the owner or attempt no longer matches.</returns>
    Task<bool> RequeueAsync(
        TaskClaim claim,
        DateTimeOffset availableAt,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a claimed task to <see cref="WorkItemStatus.Ready"/> after an infrastructure
    /// failure. The normal <see cref="TaskItem.AgentAttempts"/> budget is not spent: the claim's
    /// agent attempt is given back and <see cref="TaskItem.InfrastructureAttempts"/> is incremented
    /// by one. The task is held back until <paramref name="availableAt"/>.
    /// </summary>
    /// <returns><c>false</c> when the owner or claim no longer matches.</returns>
    Task<bool> RequeueInfrastructureAsync(
        TaskClaim claim,
        DateTimeOffset availableAt,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves a claimed task to <see cref="WorkItemStatus.Blocked"/>, clears the lease and records
    /// why it left the queue.
    /// </summary>
    /// <returns><c>false</c> when the owner or attempt no longer matches.</returns>
    Task<bool> BlockAsync(
        TaskClaim claim,
        TaskStopReason reason,
        string detail,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Enforces the attempt-budget invariant for one project: every
    /// <see cref="WorkItemStatus.Ready"/> row whose
    /// <see cref="TaskItem.AgentAttempts"/> has reached <see cref="TaskItem.MaxAttempts"/> becomes
    /// <see cref="WorkItemStatus.Blocked"/> with <see cref="TaskStopReason.MaxAttempts"/> and a
    /// clear detail. A <see cref="WorkItemStatus.Running"/> row is blocked only when it also has no
    /// active run and no live lease, so the final allowed attempt can still finish normally.
    /// </summary>
    /// <remarks>
    /// This is the queue-level safety net for legacy rows, hand repairs and any other writer that
    /// could leave an exhausted row in Ready. It never compares against
    /// <see cref="TaskItem.Attempts"/>: infrastructure retries may raise the claim sequence above
    /// the maximum while the agent budget is still intact. The row is removed from Ready instead
    /// of being silently skipped, so the board can show it in Needs Attention with a real Retry.
    /// </remarks>
    /// <returns>The number of rows that were moved to Blocked; zero when every row is valid.</returns>
    Task<int> EnforceAttemptBudgetAsync(
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts the tasks in the project that can be claimed right now. The predicate is the claim
    /// predicate: Ready, due, attempts left, dependencies done and no earlier same-scope task in
    /// Ready, Running or Review.
    /// </summary>
    Task<int> CountReadyAsync(
        Guid projectId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the project has at least one <see cref="WorkItemStatus.Ready"/> task the queue could
    /// claim right now. This is the exact claim predicate: due, agent attempts left, dependencies
    /// done, no earlier same-scope task, a same-role agent on the roster, an idle agent, a worker
    /// with a free session, and an active (non-archived) project.
    /// </summary>
    /// <remarks>
    /// The keep-alive and platform maintenance use this instead of counting any Ready row, so a
    /// task waiting on a dependency, a work scope, a retry backoff, a hire or a full worker never
    /// resets a stopped loop's <c>StartedAt</c>/<c>DeadlineAt</c>. It is the existence form of the
    /// claim, not a second, weaker predicate.
    /// </remarks>
    Task<bool> HasClaimableWorkAsync(
        Guid projectId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the earliest <see cref="TaskItem.AvailableAt"/> among the project's claimable
    /// <see cref="WorkItemStatus.Ready"/> tasks, or <c>null</c> when the project has none.
    /// </summary>
    /// <remarks>
    /// The supervisor uses this to tell an empty queue from a queue whose only task is held back by
    /// a retry backoff. A returned time in the future means "wait"; a past time means another
    /// claimant or a race took the task between the claim and this read. The predicate mirrors the
    /// claim: only Ready rows with <c>AgentAttempts &lt; MaxAttempts</c>, finished dependencies and no
    /// earlier same-scope task in Ready, Running or Review count, so a legacy exhausted row or a
    /// task waiting on work cannot keep the loop waiting forever.
    /// </remarks>
    Task<DateTimeOffset?> GetNextReadyAtAsync(
        Guid projectId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts the project's <see cref="WorkItemStatus.Ready"/> tasks with attempts left that the
    /// claim predicate cannot take because an unfinished dependency or an earlier same-scope task
    /// is still ahead of them. Backoff, staffing and worker capacity are not part of this count;
    /// they have their own reads and wait states.
    /// </summary>
    /// <remarks>
    /// The supervisor uses this to tell a dependency/scope wait from an empty queue. Such a row is
    /// not returned by <see cref="CountReadyAsync"/> or <see cref="GetNextReadyAtAsync"/>, because
    /// both use the claim predicate, so without this read the no-work path would stop the loop with
    /// <c>QueueEmpty</c> while the project is legitimately waiting for earlier work.
    /// </remarks>
    Task<int> CountDeferredReadyAsync(
        Guid projectId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the first otherwise-claimable <see cref="WorkItemStatus.Ready"/> task whose role has
    /// no agent on the project roster, or <c>null</c> when every Ready task has a same-role agent.
    /// The supervisor uses this to keep the loop Running with an explicit "hire an agent" reason
    /// instead of reporting a generic claim race for work that can never start.
    /// </summary>
    Task<UnstaffedReadyWork?> GetUnstaffedReadyAsync(
        Guid projectId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the first otherwise-claimable <see cref="WorkItemStatus.Ready"/> task that is held
    /// back only because its worker's effective session capacity is already fully claimed, or
    /// <c>null</c> when no Ready task targets a full worker. The supervisor uses this to keep the
    /// loop Running with an explicit "waiting for the worker lane" reason instead of treating the
    /// row as a claim race or letting a create-session storm start.
    /// </summary>
    Task<WorkerCapacityReadyWork?> GetWorkerCapacityBlockedReadyAsync(
        Guid projectId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Groups the project's claimable <see cref="WorkItemStatus.Ready"/> work by its persisted role,
    /// highest-priority role first. The predicate is exactly the claim predicate, so an auto boost
    /// only adds an externalist where a task could actually be claimed now. A task without a role
    /// cannot be matched to an agent and is not reported.
    /// </summary>
    Task<IReadOnlyList<RoleReadyWork>> GetClaimableReadyByRoleAsync(
        Guid projectId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the ids of the tasks that are claimable right now under the exact claim predicate.
    /// The auto scheduler uses this to decide whether an idle task-set externalist is actually
    /// available for the waiting work: a task-set agent may claim only a snapshot task, so it must
    /// not mask demand for a Ready task outside its snapshot.
    /// </summary>
    Task<IReadOnlyList<Guid>> GetClaimableReadyTaskIdsAsync(
        Guid projectId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reclaims tasks whose lease expired before <paramref name="now"/>. Only tasks that are still
    /// <see cref="WorkItemStatus.Running"/> and hold a lease are considered, so rows that never had
    /// one (for example demo seed data) are untouched. The orphaned active run is marked
    /// <see cref="RunStatus.Failed"/> with a <c>run.failed</c> event, its pending approvals are
    /// expired, and the task is requeued with a backoff on the infrastructure budget: the claim's
    /// <see cref="TaskItem.AgentAttempts"/> is given back and
    /// <see cref="TaskItem.InfrastructureAttempts"/> advances, because a dead worker is the same
    /// infrastructure class as an unavailable worker. Only after the queue's maximum infrastructure
    /// failures is the task blocked with <see cref="TaskStopReason.InfrastructureFailed"/>. When the
    /// latest run for the task is already <see cref="RunStatus.Succeeded"/> with a recorded commit,
    /// the task is moved <see cref="WorkItemStatus.Running"/> -> <see cref="WorkItemStatus.Review"/>
    /// and is never requeued: a builder success wrote the commit in the same transaction as that
    /// transition, so it is the stronger fact. That path records the same <c>review.pending</c>
    /// marker and run agent cost as a normal builder success, in the same recovery transaction and
    /// exactly once per run: a run that already carries the marker is not charged again. A Succeeded
    /// run without a commit is an orchestrator delegation crash (run success and goal/children/cost
    /// are separate transactions): the goal is requeued on the infrastructure budget so the plan is
    /// replayed, never sent to code review. Before a non-terminal orphan run is failed, recovery
    /// interrupts its recorded <c>OpenCodeSessionId</c> on the run's <c>WorkerId</c> through
    /// <see cref="IRecoveredRunSessionInterrupter"/> while the task row is still locked, so no new
    /// attempt can start first. When the session cannot be interrupted, the run gets a
    /// <c>worktree.unsafe</c> event: the next attempt must remove/recreate the checkout instead of
    /// adopting one an orphan may still be editing. A terminal run is never interrupted.
    /// </summary>
    /// <returns>The number of expired leases recovered.</returns>
    Task<int> RecoverExpiredAsync(
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A Ready task that cannot be claimed because its role has no agent. The role name is the
/// persisted role, or <c>unassigned</c> when the task has no <c>RoleId</c>.
/// </summary>
/// <param name="Role">The role the queued work needs.</param>
/// <param name="ReadyCount">How many otherwise-claimable tasks are waiting on that role.</param>
public sealed record UnstaffedReadyWork(string Role, int ReadyCount);

/// <summary>
/// A Ready task that cannot be claimed because the worker it targets has reached its effective
/// session capacity. The worker name and its cap are reported so the board can say which machine is
/// full instead of showing a generic wait.
/// </summary>
/// <param name="Worker">The worker name the blocked work targets.</param>
/// <param name="ReadyCount">How many otherwise-claimable tasks wait on that worker.</param>
/// <param name="EffectiveCapacity">The worker's effective session cap at read time.</param>
public sealed record WorkerCapacityReadyWork(
    string Worker,
    int ReadyCount,
    int EffectiveCapacity);

/// <summary>
/// One role's share of the project's claimable Ready work. The auto scheduler adds capacity only
/// for a role with waiting tasks that no available agent can staff.
/// </summary>
/// <param name="RoleId">The persisted role the waiting tasks need.</param>
/// <param name="Role">The role name for the UI and the audit detail.</param>
/// <param name="ReadyCount">How many claimable tasks wait in that role.</param>
public sealed record RoleReadyWork(Guid RoleId, string Role, int ReadyCount);
