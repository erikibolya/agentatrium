using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Executes one claimed task attempt. The production implementation is <see cref="RunExecutor"/>;
/// the interface is the loop's executor seam so pipeline tests can provide a fake without a real
/// repository, OpenCode server or database run row.
/// </summary>
public interface IRunExecutor
{
    /// <summary>Runs one attempt for <paramref name="claim"/> and returns its persisted outcome.</summary>
    Task<RunOutcome> ExecuteAsync(
        TaskClaim claim,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Applies one <see cref="RunOutcome"/> to the task and agent lifecycle. The production
/// implementation is <see cref="RunLifecycle"/>; the interface is the loop's lifecycle seam so
/// pipeline tests can observe the order and content of both calls.
/// </summary>
public interface IRunLifecycle
{
    /// <summary>Applies <paramref name="outcome"/> to <paramref name="claim"/>'s task and agent.</summary>
    Task<RunLifecycleResult> ApplyAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken = default);
}
