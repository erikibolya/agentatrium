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

    // A reviewer session must be able to start while the bounded supervisor pool has active
    // runs. One OpenCode lane made the reviewer createSession wait behind a long run and time
    // out, so the completed work stayed in Review forever.
    public int OpenCodeConcurrency { get; init; } = 3;

    /// <summary>
    /// Live state reads run beside the run's OpenCode commands. Keeping this lane separate is what
    /// lets the board see a session while <c>opencode.wait</c> is still blocking the OpenCode lane.
    /// </summary>
    public int OpenCodeLiveConcurrency { get; init; } = 1;

    public int GitConcurrency { get; init; } = 1;

    public int CommandRunConcurrency { get; init; } = 1;

    public int FileWriteConcurrency { get; init; } = 1;

    /// <summary>Maximum commands queued ahead of a lane's execution slots.</summary>
    public int LaneQueueCapacity { get; init; } = 16;
}
