namespace AgentAtrium.Supervisor;

/// <summary>
/// Supervisor loop settings, bound from the <c>Supervisor</c> configuration section.
/// The worker reads the values once at startup; a tick never re-reads configuration.
/// </summary>
/// <remarks>
/// The queue claim uses <see cref="LeaseSeconds"/>; the executor uses the run and verify timeouts
/// and <see cref="RequireNonEmptyDiff"/>; the lifecycle uses <see cref="RetryBackoffSeconds"/> and
/// <see cref="AutoCompleteReview"/>; the review coordinator uses
/// <see cref="IntegrationAttempts"/> before it blocks a conflicting merge. The supervisor loop uses <see cref="MaxLoopHours"/> through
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

    /// <summary>
    /// Maximum number of supervisor pipelines that may run at the same time. Default 2, validated
    /// 1..32. The durable settings row overrides this value on the next worker wake; this option
    /// is the fallback when no row exists yet.
    /// </summary>
    public int MaxConcurrentRuns { get; set; } = AgentAtrium.Core.Domain.SupervisorConcurrencyLimits.Default;

    /// <summary>Whether a task that produces an empty diff counts as a failure. Default true.</summary>
    public bool RequireNonEmptyDiff { get; set; } = true;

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
}
