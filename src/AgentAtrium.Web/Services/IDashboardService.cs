using AgentAtrium.Web.Models;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The board read model used by the live page. The interface exists so tests can supply a
/// snapshot without Postgres and count reads; the registered implementation is
/// <see cref="DashboardService"/>.
/// </summary>
/// <remarks>
/// A null snapshot means there is no project to draw, not a failure. A database failure or a
/// cancellation is thrown to the caller; the interface never returns demo data as a success.
/// </remarks>
public interface IDashboardService
{
    Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one selected project. The default keeps simple test doubles on the single-project
    /// behavior; the real implementation selects by id.
    /// </summary>
    Task<DashboardSnapshot?> GetSnapshotAsync(
        Guid? projectId,
        CancellationToken cancellationToken = default) =>
        GetSnapshotAsync(cancellationToken);
}
