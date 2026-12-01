namespace AgentAtrium.Supervisor;

/// <summary>
/// Supervisor loop settings, bound from the <c>Supervisor</c> configuration section.
/// The worker reads the values once at startup; a tick never re-reads configuration.
/// </summary>
/// <remarks>
/// Only <see cref="WorkerId"/> and <see cref="PollIntervalSeconds"/> are used by the M2.4 loop
/// skeleton. The remaining values are the contract the later M2 tasks build on: the queue claim
/// uses the lease, the run and verify runners use the timeouts, and M2.12 owns the wall-clock,
/// retry and failure limits.
/// </remarks>
public sealed class SupervisorOptions
{
    public const string SectionName = "Supervisor";

    /// <summary>Identity written into leases and logs. Defaults to the machine name.</summary>
    public string WorkerId { get; set; } = Environment.MachineName;

    /// <summary>How long the worker waits between ticks. Default 2 seconds.</summary>
    public int PollIntervalSeconds { get; set; } = 2;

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
}
