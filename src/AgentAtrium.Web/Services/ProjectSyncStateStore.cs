using System.Collections.Concurrent;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The latest typed synchronization report per project. The hosted service persists every report
/// to the durable <c>ProjectSyncStates</c> row before recording it here, so a read after a restart
/// reloads the durable batch/publish state instead of showing an empty in-memory cache.
/// </summary>
public sealed class ProjectSyncStateStore
{
    private readonly ConcurrentDictionary<Guid, ProjectSyncReport> _reports = new();

    public ProjectSyncReport? Get(Guid projectId) =>
        _reports.TryGetValue(projectId, out var report) ? report : null;

    public void Record(ProjectSyncReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        _reports[report.ProjectId] = report;
    }

    /// <summary>
    /// Returns the cached report, or reloads the durable row written by an earlier process.
    /// The durable row is the source of truth after restart; the cache is only a fast path.
    /// </summary>
    public async Task<ProjectSyncReport?> GetOrLoadAsync(
        IDbContextFactory<AtriumDbContext> factory,
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        if (_reports.TryGetValue(projectId, out var cached))
        {
            return cached;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.ProjectSyncStates
            .AsNoTracking()
            .SingleOrDefaultAsync(state => state.ProjectId == projectId, cancellationToken);
        if (row is null)
        {
            return null;
        }

        var report = row.ToReport();
        _reports[projectId] = report;
        return report;
    }

    public IReadOnlyList<ProjectSyncReport> Snapshot() =>
        _reports.Values
            .OrderBy(report => report.ProjectId)
            .ToArray();
}
