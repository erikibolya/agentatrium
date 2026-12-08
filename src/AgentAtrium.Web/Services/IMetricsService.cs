using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Models;

namespace AgentAtrium.Web.Services;

/// <summary>Read model for the operations metrics page and its hiring projections.</summary>
public interface IMetricsService
{
    /// <summary>
    /// Reads persisted tasks, runs, events, approvals and agents for one project. Returns null only
    /// when no project exists at all; a project with no work returns an empty dashboard with an
    /// honest <c>EmptyReason</c>.
    /// </summary>
    Task<MetricsDashboard?> GetAsync(MetricsQuery query, CancellationToken cancellationToken = default);

    Task<MetricsSettings> GetSettingsAsync(CancellationToken cancellationToken = default);

    Task<MetricsSettingsResult> SaveSettingsAsync(
        MetricsSettingsUpdate update,
        CancellationToken cancellationToken = default);
}
