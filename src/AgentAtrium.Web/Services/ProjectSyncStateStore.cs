using System.Collections.Concurrent;
using AgentAtrium.Core.Worktrees;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The last typed synchronization report per project. It is process state, like
/// <c>SupervisorState</c>: a restart re-observes the checkout on the next tick, and the checkout
/// itself remains the durable source of truth.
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

    public IReadOnlyList<ProjectSyncReport> Snapshot() =>
        _reports.Values
            .OrderBy(report => report.ProjectId)
            .ToArray();
}
