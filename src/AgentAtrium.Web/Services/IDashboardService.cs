using AgentAtrium.Web.Models;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The board read model used by the live page. The interface exists so tests can supply a
/// snapshot without Postgres and count reads; the registered implementation is
/// <see cref="DashboardService"/>.
/// </summary>
public interface IDashboardService
{
    Task<DashboardSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default);
}
