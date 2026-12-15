namespace AgentAtrium.Supervisor;

/// <summary>
/// Supervisor loop settings, bound from the <c>Supervisor</c> configuration section.
/// The worker reads the values once at startup; a tick never re-reads configuration.
/// </summary>
/// <remarks>
/// The queue claim uses <see cref="LeaseSeconds"/>; the executor uses the run and verify timeouts
/// and <see cref="RequireNonEmptyDiff"/>; the lifecycle uses <see cref="RetryBackoffSeconds"/> and
/// <see cref="AutoCompleteReview"/>; the review coordinator uses
/// <see cref="IntegrationAttempts"/> before it blocks a conflicting merge and
/// <see cref="AutoRepairSameFailureLimit"/>/<see cref="AutoRepairMaxAttempts"/> before it stops
/// returning a merge/verify failure to the builder. The supervisor loop uses <see cref="MaxLoopHours"/> through
/// the durable deadline set by Start and <see cref="MaxConsecutiveFailures"/> for its repeated
/// failure gate. The worker uses <see cref="PollIntervalSeconds"/> for its loop tick and
/// <see cref="RecoveryIntervalSeconds"/> for expired-lease recovery.
/// </remarks>
public sealed class SupervisorOptions
{
    public const string SectionName = "Supervisor";

    /// <summary>Identity written into leases and logs. Defaults to the machine name.</summary>
    public string WorkerId { get; set; } = Environment.MachineName;

    /// <summary>How long the worker waits between ticks. Default 2 seconds.</summary>
    public int PollIntervalSeconds { get; set; } = 2;

    /// <summary>
    /// How often the worker reclaims expired task leases, independent of whether the project loop
    /// is Running, Paused or Stopped. Default 60 seconds.
    /// </summary>
    public int RecoveryIntervalSeconds { get; set; } = 60;

    /// <summary>How long a claimed task stays leased to this worker. Default 300 seconds.</summary>
    public int LeaseSeconds { get; set; } = 300;

    /// <summary>
    /// How long the durable single-supervisor lease remains valid without a renewal. Only the owner
    /// may claim, stop, review, recover or merge; after this window another app process may take
    /// over. Default 120 seconds.
    /// </summary>
    public int SupervisorLeaseSeconds { get; set; } = 120;

    /// <summary>
    /// How often the supervisor lease is renewed and a passive instance retries acquisition. Must
    /// be shorter than <see cref="SupervisorLeaseSeconds"/>; default 20 seconds.
    /// </summary>
    public int SupervisorLeaseRenewSeconds { get; set; } = 20;

    /// <summary>Upper bound for one OpenCode run. Default 1800 seconds.</summary>
    public int RunTimeoutSeconds { get; set; } = 1800;

    /// <summary>Upper bound for the project verify command. Default 900 seconds.</summary>
    public int VerifyTimeoutSeconds { get; set; } = 900;

    /// <summary>
    /// How many automatic integration attempts may merge the project default branch into a reviewed
    /// run branch after a merge conflict, before the task blocks for a human. Zero disables the
    /// recovery path. These attempts never increment the task's agent attempt budget. Default 2.
    /// </summary>
    public int IntegrationAttempts { get; set; } = 2;

    /// <summary>Wall-clock limit for one project loop. Default 8 hours.</summary>
    public int MaxLoopHours { get; set; } = 8;

    /// <summary>Delay before a failed task becomes claimable again. Default 30 seconds.</summary>
    public int RetryBackoffSeconds { get; set; } = 30;

    /// <summary>Consecutive failures before the loop stops. Default 3.</summary>
    public int MaxConsecutiveFailures { get; set; } = 3;

    /// <summary>Whether a task that produces an empty diff counts as a failure. Default true.</summary>
    public bool RequireNonEmptyDiff { get; set; } = true;

    /// <summary>
    /// How many identical automatic merge or checkout-preflight failures may be recorded for the
    /// same run commit and default-branch head before the review policy refuses another attempt.
    /// A repaired default branch produces a new signature and is allowed again. Zero disables the
    /// guard. Default 1: one failed automatic merge is evidence enough to wait for a repair.
    /// </summary>
    public int MaxRepeatedMergeFailures { get; set; } = 1;

    /// <summary>
    /// How many automatic repairs are allowed for the exact same merge/verify failure signature
    /// before the task blocks for a human. A new default-branch head, conflict file set or verify
    /// error produces a new signature and may be repaired again. Zero disables auto-repair, which
    /// restores the block-immediately behaviour. Default 2.
    /// </summary>
    public int AutoRepairSameFailureLimit { get; set; } = AutoRepairPolicy.DefaultSameFailureLimit;

    /// <summary>
    /// Hard per-task backstop across every automatic repair signature. When this many repairs have
    /// already been applied to the task, the next merge/verify failure blocks for a human. Zero
    /// disables auto-repair. Default 8.
    /// </summary>
    public int AutoRepairMaxAttempts { get; set; } = AutoRepairPolicy.DefaultMaxAttempts;

    /// <summary>
    /// How many consecutive reviewer attempts may carry the exact same feedback signature before
    /// the task is split instead of requeued. The signature covers the verdict, typed error, the
    /// reviewer summary/feedback and the blocker/major findings. One repeated signature is still
    /// retried; the next identical one is a stall. Zero splits on the first occurrence, and a
    /// negative value disables the same-signature guard. Default 1.
    /// </summary>
    public int ReviewFeedbackSameSignatureLimit { get; set; } = 1;

    /// <summary>
    /// How many distinct reviewer feedback signatures may be returned to the builder before the
    /// task is split. A new signature is progress, but an unbounded stream of new findings means
    /// the task is too large for one attempt loop. Zero or negative disables the cap. Default 4.
    /// The task's hard <c>AgentAttempts</c>/<c>MaxAttempts</c> budget still applies first when the
    /// configured limit is larger than the task budget.
    /// </summary>
    public int ReviewFeedbackMaxDistinctAttempts { get; set; } = 4;

    /// <summary>
    /// How many blocker findings on distinct files make the feedback clearly multi-blocker. At or
    /// above this count the task is split immediately instead of spending a retry. Zero disables
    /// the multi-blocker trigger. Default 2.
    /// </summary>
    public int ReviewFeedbackMultipleBlockerLimit { get; set; } = 2;

    /// <summary>
    /// The maximum automatic split depth. A normal task has depth 0; its remediation goal has
    /// depth 1. When a split goal reaches this depth and its reviewer feedback stalls, it is
    /// blocked instead of split again, so one stalled goal can never create an infinite chain.
    /// Zero disables automatic splitting (a stalled task blocks), and the default is 1.
    /// </summary>
    public int ReviewFeedbackMaxSplitDepth { get; set; } = 1;

    /// <summary>
    /// How many times an approved run that cannot be integrated may be returned to the programmer
    /// with the reviewer findings and the integration output before the task is blocked for a
    /// human. One bounded remediation attempt is the default; zero blocks at the first failure.
    /// The remediation consumes the normal agent attempt budget and always keeps the branch.
    /// </summary>
    public int MaxIntegrationRemediations { get; set; } = 1;

    /// <summary>
    /// When work is waiting but no task has reached Done for this many minutes, the supervisor
    /// stops the loop with <c>NoProgress</c> instead of retrying the same work forever. The stop
    /// detail names the waiting work. Zero or negative disables the guard. Default 240 minutes.
    /// </summary>
    public int NoProgressWindowMinutes { get; set; } = 240;

    /// <summary>
    /// Legacy M2 emergency policy: whether a successful, verified run moves its task from
    /// <c>Review</c> to <c>Done</c> without a reviewer or a human. Default false in M3; the
    /// reviewer gate and the human decision are the normal path. Set true only for an explicitly
    /// gated legacy test or a deliberate unattended deployment.
    /// </summary>
    public bool AutoCompleteReview { get; set; }

    /// <summary>Upper bound for one reviewer OpenCode session. Default 900 seconds.</summary>
    public int ReviewTimeoutSeconds { get; set; } = 900;

    /// <summary>
    /// Lease for the durable reviewer attempt that is written before any OpenCode reviewer session
    /// exists. A live review renews the lease while it waits; after a crash another process may
    /// take the attempt over once the lease expires and resume or interrupt the recorded session
    /// instead of starting a duplicate. Default 300 seconds.
    /// </summary>
    public int ReviewAttemptLeaseSeconds { get; set; } = 300;

    /// <summary>
    /// Deadline for one OpenCode command sent to a worker (create session, set agent, prompt,
    /// messages, stats, diff, interrupt). Default 600 seconds; the previous fixed two minutes was
    /// too short for a loaded worker to create a session.
    /// </summary>
    public int OpenCodeCommandTimeoutSeconds { get; set; } = 600;

    /// <summary>
    /// Consecutive infrastructure failures (worker/OpenCode lane timeout or unavailability, or a
    /// run/reviewer deadline) allowed before a task is blocked. Default 5. Infrastructure failures
    /// never spend the task's normal <see cref="AgentAtrium.Core.Domain.TaskItem.MaxAttempts"/>.
    /// </summary>
    public int MaxInfrastructureFailures { get; set; } = 5;

    /// <summary>
    /// The role name used for the read-only reviewer session. The seed ships a role named
    /// <c>Reviewer</c>; a deployment can rename it here. A missing role is a typed review error,
    /// never a fabricated approval.
    /// </summary>
    public string ReviewerRoleName { get; set; } = "Reviewer";

    /// <summary>
    /// Estimated maximum cost of one builder run held against the project and daily budgets from
    /// claim until the terminal cost is persisted. The reservation is capped by the remaining
    /// headroom, so a run can still start near the limit; the live poll raises the reservation to
    /// the observed cost. Zero or a negative value falls back to the default. Default 1.00.
    /// </summary>
    public decimal BudgetReservationUsd { get; set; } = DefaultBudgetReservationUsd;

    /// <summary>The fallback estimate used when <see cref="BudgetReservationUsd"/> is not positive.</summary>
    public const decimal DefaultBudgetReservationUsd = 1.00m;
}
