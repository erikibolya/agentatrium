using AgentAtrium.Core.Workers;

namespace AgentAtrium.Worker.Core;

/// <summary>
/// Runtime knobs for the command poll loop and its lanes. The defaults are the production values;
/// tests override the poll intervals, shutdown grace and deadline resolver.
/// </summary>
public sealed class WorkerCommandRuntimeOptions
{
    public static WorkerCommandRuntimeOptions Default { get; } = new();

    /// <summary>Delay after an empty poll before asking the server again.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Delay after a failed poll before retrying.</summary>
    public TimeSpan PollFailureDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a lane waits for a cancelled executor before abandoning it.</summary>
    public TimeSpan ExecutorAbandonGrace { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Upper bound on waiting for lanes at stop; a wedged executor cannot hang shutdown.</summary>
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Total attempts (including the first) for posting a finished command's result. Transient
    /// transport failures are retried; a real 4xx rejection or a terminal server outcome is not.
    /// </summary>
    public int CompletionAttempts { get; init; } = 4;

    /// <summary>The first delay before retrying a transient result-post failure.</summary>
    public TimeSpan CompletionRetryBaseDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The cap for the exponential result-post retry delay.</summary>
    public TimeSpan CompletionRetryMaxDelay { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How often the worker refreshes its hardware profile. The probe is a few OS counters and a
    /// time-bounded vendor GPU query, not a benchmark; a slow poll keeps a hot-plugged GPU or a
    /// changed container memory limit visible without measuring every heartbeat.
    /// </summary>
    public TimeSpan HardwareRefreshInterval { get; init; } = DefaultHardwareRefreshInterval;

    /// <summary>The default hardware refresh cadence.</summary>
    public static TimeSpan DefaultHardwareRefreshInterval { get; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Resolves the per-command deadline. Defaults to <see cref="WorkerCommandTimeouts.ForCommand"/>
    /// so server and worker values stay aligned.
    /// </summary>
    public Func<string, string, TimeSpan> DeadlineResolver { get; init; } =
        WorkerCommandTimeouts.ForCommand;

    /// <summary>
    /// How long before the command's absolute server deadline the worker cancels execution. The
    /// margin is reserved for posting the terminal result, so the worker always gives up before the
    /// server waiter. A non-positive remaining budget is never executed.
    /// </summary>
    public TimeSpan ExpirySafetyMargin { get; init; } = WorkerCommandTimeouts.ExpirySafetyMargin;

    /// <summary>
    /// The number of OpenCode run consumers the worker starts with, before its first heartbeat. The
    /// server's reported agent capacity (the active roster capped by the worker's effective session
    /// cap) is authoritative after each heartbeat: it can widen or narrow this lane. A narrow target
    /// drains idle consumers between commands and never cancels one already running, so this local
    /// value is the starting width rather than a permanent floor.
    /// </summary>
    public int OpenCodeConcurrency { get; init; } = 8;

    /// <summary>
    /// The reserved OpenCode lane for reviewer/QA sessions. It is separate from the run lane, so a
    /// completed run's review always gets a session even when every run slot is busy. Two slots let
    /// two runs that finish together start their reviewers without one waiting on the other; the
    /// supervisor's reviewer slot still keeps a single review pipeline for each project.
    /// </summary>
    public int OpenCodeReviewConcurrency { get; init; } = 2;

    /// <summary>
    /// Live state reads run beside the run's OpenCode commands. Keeping this lane separate is what
    /// lets the board see a session while <c>opencode.wait</c> is still blocking the OpenCode lane.
    /// </summary>
    public int OpenCodeLiveConcurrency { get; init; } = 1;

    /// <summary>
    /// The bounded lane for task-scoped remediation chats. One slot keeps chat spending and
    /// concurrency small; a chat waits for this slot instead of taking a run or reviewer slot.
    /// </summary>
    public int OpenCodeChatConcurrency { get; init; } = 1;

    public int GitConcurrency { get; init; } = 1;

    public int CommandRunConcurrency { get; init; } = 1;

    /// <summary>
    /// The width of the separate full test/verify suite lane. The recommended range is 2-4; the
    /// default is 2, never the hardware session maximum. Coding runs do not wait on this lane, and
    /// this cap never reduces the OpenCode run lane.
    /// </summary>
    public int TestSuiteConcurrency { get; init; } = WorkerTestSuiteCapacity.Default;

    public int FileWriteConcurrency { get; init; } = 1;

    /// <summary>
    /// One self-update at a time. The server only queues an update on an idle worker, and a publish
    /// must never run twice beside itself.
    /// </summary>
    public int WorkerUpdateConcurrency { get; init; } = 1;

    /// <summary>
    /// One design render at a time. A render builds the Web project and is CPU/RAM heavy; the
    /// server's worker lane waits instead of queueing a second build beside it.
    /// </summary>
    public int DesignRenderConcurrency { get; init; } = 1;

    /// <summary>
    /// Maximum commands queued ahead of a lane's execution slots. A claim is made only while the
    /// lane's queue has a free slot; a full lane is not offered to the server, so its backlog stays
    /// Pending and cannot block claims for the other lanes.
    /// </summary>
    public int LaneQueueCapacity { get; init; } = 16;

    /// <summary>
    /// Builds the runtime options a worker host should use for a saved configuration. The OpenCode
    /// lane is the only knob the worker exposes today; it stays within 1..64 so a typo cannot
    /// allocate an unbounded number of consumers.
    /// </summary>
    public static WorkerCommandRuntimeOptions FromConfig(WorkerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new WorkerCommandRuntimeOptions
        {
            OpenCodeConcurrency = Math.Clamp(config.OpenCodeConcurrency, 1, 64)
        };
    }
}
