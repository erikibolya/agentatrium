namespace AgentAtrium.Supervisor;

/// <summary>
/// Supervisor loop settings, bound from the <c>Supervisor</c> configuration section.
/// The worker reads the values once at startup; a tick never re-reads configuration.
/// </summary>
/// <remarks>
/// The queue claim uses <see cref="LeaseSeconds"/>; the executor uses the run and verify timeouts
/// and <see cref="RequireNonEmptyDiff"/>; the lifecycle uses <see cref="RetryBackoffSeconds"/> and
/// <see cref="AutoCompleteReview"/>. The supervisor loop uses <see cref="MaxLoopHours"/> through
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

    /// <summary>Wall-clock limit for one project loop. Default 8 hours.</summary>
    public int MaxLoopHours { get; set; } = 8;

    /// <summary>Delay before a failed task becomes claimable again. Default 30 seconds.</summary>
    public int RetryBackoffSeconds { get; set; } = 30;

    /// <summary>Consecutive failures before the loop stops. Default 3.</summary>
    public int MaxConsecutiveFailures { get; set; } = 3;

    /// <summary>Whether a task that produces an empty diff counts as a failure. Default true.</summary>
    public bool RequireNonEmptyDiff { get; set; } = true;

    /// <summary>
    /// Temporary M2 review policy: whether a successful, verified run moves its task from
    /// <c>Review</c> to <c>Done</c> immediately. Default true, because M2 has no reviewer gate.
    /// When false, the task stays in <c>Review</c> and a <c>review.pending</c> event is emitted
    /// instead; the reviewer decision is M3. M3 either flips this option or replaces it with the
    /// reviewer gate, so no schema column exists for it.
    /// </summary>
    public bool AutoCompleteReview { get; set; } = true;
}
