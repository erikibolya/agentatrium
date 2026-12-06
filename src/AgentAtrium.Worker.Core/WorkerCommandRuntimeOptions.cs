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
    /// Resolves the per-command deadline. Defaults to <see cref="WorkerCommandTimeouts.ForCommand"/>
    /// so server and worker values stay aligned.
    /// </summary>
    public Func<string, string, TimeSpan> DeadlineResolver { get; init; } =
        WorkerCommandTimeouts.ForCommand;

    /// <summary>
    /// OpenCode commands that may execute at once on this worker. The supervisor runs up to one
    /// task per roster agent, so a lane width of one would serialize every agent behind the first
    /// wait. Eight covers a normal atrium roster; add workers for a larger floor.
    /// </summary>
    public int OpenCodeConcurrency { get; init; } = 8;

    public int GitConcurrency { get; init; } = 1;

    public int CommandRunConcurrency { get; init; } = 1;

    public int FileWriteConcurrency { get; init; } = 1;

    /// <summary>Maximum commands queued ahead of a lane's execution slots.</summary>
    public int LaneQueueCapacity { get; init; } = 16;
}
