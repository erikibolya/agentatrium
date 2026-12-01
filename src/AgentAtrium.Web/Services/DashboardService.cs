using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

public sealed class DashboardService(
    IDbContextFactory<AtriumDbContext> factory,
    IOpenCodeClient openCode,
    SupervisorState supervisor,
    ILogger<DashboardService> logger)
{
    public async Task<DashboardSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var health = await openCode.GetHealthAsync(cancellationToken);
        var sessions = health.IsOnline
            ? await openCode.GetActiveSessionsAsync(cancellationToken)
            : [];

        DashboardSnapshot? snapshot = null;
        try
        {
            snapshot = await LoadFromDatabaseAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not load the dashboard from Postgres; using demo data.");
        }

        snapshot ??= DemoDashboard.Create();

        return snapshot with
        {
            OpenCode = health,
            SessionCount = sessions.Count,
            Supervisor = supervisor.Snapshot()
        };
    }

    private async Task<DashboardSnapshot?> LoadFromDatabaseAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var project = await db.Projects
            .AsNoTracking()
            .OrderBy(p => p.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (project is null)
        {
            return null;
        }

        var agents = await db.Agents
            .AsNoTracking()
            .Include(a => a.Role)
            .Where(a => a.ProjectId == project.Id)
            .OrderBy(a => a.DeskIndex)
            .ToListAsync(cancellationToken);

        var tasks = await db.TaskItems
            .AsNoTracking()
            .Include(t => t.Role)
            .Include(t => t.Runs)
            .ThenInclude(r => r.Agent)
            .Where(t => t.ProjectId == project.Id)
            .OrderByDescending(t => t.Priority)
            .ThenByDescending(t => t.CreatedAt)
            .ToListAsync(cancellationToken);

        var agentCards = agents
            .Select(a => new AgentCard(
                a.Id,
                a.DisplayName,
                a.Role.Name,
                a.Initials,
                a.Color,
                a.State,
                a.CurrentTask,
                a.DeskIndex,
                a.StateChangedAt,
                a.CostToday))
            .ToList();

        var taskCards = tasks
            .Select(t =>
            {
                var latestAgent = t.Runs
                    .OrderByDescending(r => r.StartedAt)
                    .Select(r => r.Agent)
                    .FirstOrDefault();

                return new TaskCard(
                    t.Id,
                    t.Title,
                    t.Role?.Name ?? "Unassigned",
                    t.Status,
                    t.Priority,
                    latestAgent?.DisplayName,
                    latestAgent?.Initials,
                    latestAgent?.Color,
                    t.StartedAt,
                    t.Description);
            })
            .ToList();

        return new DashboardSnapshot(
            project.Name,
            project.RepoPath,
            project.DefaultBranch,
            agentCards,
            taskCards,
            new OpenCodeHealth(false, null, "OpenCode has not been queried yet."),
            0,
            supervisor.Snapshot(),
            false);
    }
}
