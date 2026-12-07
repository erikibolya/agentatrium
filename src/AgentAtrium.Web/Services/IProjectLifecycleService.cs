using AgentAtrium.Web.Models;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The human-only project lifecycle surface used by the Projects page and the settings Danger
/// zone. Every action is confirmed in the UI and every result is typed, so a refused action can
/// be rendered without guessing or optimistically changing the card.
/// </summary>
public interface IProjectLifecycleService
{
    Task<ProjectArchiveResult> ArchiveAsync(
        Guid projectId,
        string actor,
        CancellationToken cancellationToken = default);

    Task<ProjectRestoreResult> RestoreAsync(
        Guid projectId,
        string actor,
        CancellationToken cancellationToken = default);

    Task<ProjectDeleteResult> DeleteAsync(
        Guid projectId,
        string actor,
        string confirmation,
        Guid? replacementProjectId = null,
        ProjectCleanupOptions? cleanupOptions = null,
        CancellationToken cancellationToken = default);
}
