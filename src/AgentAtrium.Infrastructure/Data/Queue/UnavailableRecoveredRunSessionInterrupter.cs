using AgentAtrium.Core.Queue;

namespace AgentAtrium.Infrastructure.Data.Queue;

/// <summary>
/// Fail-closed interrupter for a host without the worker/OpenCode command bridge. It cannot prove
/// an orphaned session stopped, so lease recovery marks the run's checkout unsafe and the next
/// attempt recreates it instead of adopting a tree an orphan may still edit. The web host replaces
/// this registration with its routing interrupter.
/// </summary>
public sealed class UnavailableRecoveredRunSessionInterrupter : IRecoveredRunSessionInterrupter
{
    public Task<RecoveredRunInterruptResult> InterruptAsync(
        RecoveredRunSession session,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(RecoveredRunInterruptResult.Failed(
            "No worker/OpenCode session bridge is registered on this host."));
}
