using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Mcp;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The read-only loop projection. Unlike <see cref="LoopControlService"/>, it never calls
/// <c>GetOrCreateAsync</c>: a project without a loop row reads as Stopped and nothing is written.
/// </summary>
public sealed class LoopQueryService(
    IDbContextFactory<AtriumDbContext> factory,
    ProjectLoopStore loops,
    AgentAtrium.Core.Queue.ITaskQueue queue,
    SupervisorState supervisor,
    SupervisorSettingsStore? settings = null)
{
    private static readonly RunStatus[] ActiveRunStatuses =
    [
        RunStatus.Starting,
        RunStatus.Running,
        RunStatus.WaitingForApproval
    ];

    public async Task<LoopRead> GetAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        string projectName;
        string reviewMode;
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var row = await db.Projects
                .AsNoTracking()
                .Where(candidate => candidate.Id == projectId)
                .Select(candidate => new
                {
                    candidate.Name,
                    candidate.ReviewMode
                })
                .SingleOrDefaultAsync(cancellationToken);

            if (row is null)
            {
                throw new AtriumReadException($"Project '{projectId}' was not found.");
            }

            projectName = row.Name;
            reviewMode = row.ReviewMode.ToString();
        }

        var loop = await loops.GetAsync(projectId, cancellationToken);
        var readyCount = await queue.CountReadyAsync(projectId, cancellationToken);
        var activeTasks = await LoadActiveTasksAsync(projectId, cancellationToken);
        var maxConcurrentRuns = settings is null
            ? SupervisorConcurrencyLimits.Default
            : (await settings.GetAsync(cancellationToken)).MaxConcurrentRuns;

        var snapshot = supervisor.Snapshot();
        var active = activeTasks.FirstOrDefault();

        return new LoopRead(
            projectId,
            projectName,
            reviewMode,
            loop?.Status.ToString() ?? LoopStatus.Stopped.ToString(),
            loop?.StopReason?.ToString(),
            McpRedaction.Text(loop?.StopDetail),
            loop?.StartedAt,
            loop?.DeadlineAt,
            loop?.UpdatedAt,
            loop?.UpdatedBy,
            loop?.LastHeartbeatAt,
            readyCount,
            activeTasks.Count,
            active is null
                ? null
                : new LoopActiveTaskRead(
                    active.TaskId,
                    active.Title,
                    active.RunStatus.ToString(),
                    active.StartedAt),
            maxConcurrentRuns,
            snapshot.ToRead());
    }

    private async Task<IReadOnlyList<LoopActiveTask>> LoadActiveTasksAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        return await db.Runs
            .AsNoTracking()
            .Where(run => run.Task.ProjectId == projectId && ActiveRunStatuses.Contains(run.Status))
            .OrderBy(run => run.StartedAt)
            .ThenBy(run => run.Id)
            .Select(run => new LoopActiveTask(
                run.TaskId,
                run.Task.Title,
                run.Status,
                run.StartedAt))
            .ToListAsync(cancellationToken);
    }
}
