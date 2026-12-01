using AgentAtrium.Web.Models;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The read-only run projection used by the board sidebar. It exposes only the persisted detail
/// lookup so the page cannot invent run evidence.
/// </summary>
public interface IRunQueryService
{
    Task<RunDetail?> GetAsync(Guid runId, CancellationToken cancellationToken = default);
}
