namespace AgentAtrium.Supervisor;

/// <summary>
/// One durable elastic-capacity pass for every active auto temporary boost. The supervisor worker
/// calls it on each wake so a waiting role is staffed before the pool reads its roster; the reaper
/// also calls it on its bounded interval. Implementations must be idempotent and safe to run from
/// two hosts: the scheduler serialises itself with a database lock and re-reads the persisted rows.
/// </summary>
public interface IAutoBoostScheduler
{
    Task ReconcileAsync(CancellationToken cancellationToken = default);
}
