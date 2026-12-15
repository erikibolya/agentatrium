using AgentAtrium.Web.Models;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The administrator-only board surface for permanently deleting a single task and its recorded
/// workspace artifacts. There is no public API or MCP route for this operation.
/// </summary>
public interface ITaskDeleteService
{
    /// <summary>
    /// Permanently deletes <paramref name="taskId"/> from <paramref name="projectId"/> after the
    /// caller types the exact task title. Refuses acting non-human actors, non-administrators,
    /// unknown or cross-project tasks, title mismatches, active work, goals with children and
    /// task kinds that cannot be cleaned safely. Only after the row transaction commits does it
    /// remove the task's recorded worktree, local atrium branch, evidence and intake folders.
    /// </summary>
    Task<TaskDeleteResult> DeleteAsync(
        Guid projectId,
        Guid taskId,
        string actor,
        string confirmation,
        CancellationToken cancellationToken = default);
}
