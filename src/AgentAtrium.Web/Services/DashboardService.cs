using AgentAtrium.Core.Domain;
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
    ILogger<DashboardService> logger) : IDashboardService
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
            .ThenBy(p => p.Id)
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
            .Where(t => t.ProjectId == project.Id)
            .Select(t => new
            {
                t.Id,
                t.Title,
                RoleName = t.Role != null ? t.Role.Name : null,
                t.Status,
                t.Priority,
                t.StartedAt,
                t.Description,
                t.CreatedAt
            })
            .ToListAsync(cancellationToken);

        // One projected query for the newest run of every task in the project. Ordering happens
        // in SQL and the first row per task wins, so the board never needs a query per card and
        // never guesses a run.
        var runs = await db.Runs
            .AsNoTracking()
            .Where(r => r.Task.ProjectId == project.Id)
            .OrderByDescending(r => r.StartedAt)
            .ThenByDescending(r => r.Id)
            .Select(r => new LatestRunRow(
                r.TaskId,
                r.Id,
                r.Status,
                r.Attempt,
                r.FailureReason,
                r.VerifyExitCode,
                r.CommitSha,
                r.BranchName,
                r.CostUsd,
                r.StartedAt,
                r.EndedAt,
                r.Agent.DisplayName,
                r.Agent.Initials,
                r.Agent.Color))
            .ToListAsync(cancellationToken);

        var latestRuns = new Dictionary<Guid, LatestRunRow>();
        foreach (var run in runs)
        {
            latestRuns.TryAdd(run.TaskId, run);
        }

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

        var taskCards = BoardOrdering.Sort(
            tasks.Select(t =>
            {
                latestRuns.TryGetValue(t.Id, out var latestRun);

                return new TaskCard(
                    t.Id,
                    t.Title,
                    t.RoleName ?? "Unassigned",
                    t.Status,
                    t.Priority,
                    latestRun?.AgentName,
                    latestRun?.AgentInitials,
                    latestRun?.AgentColor,
                    t.StartedAt,
                    t.Description,
                    t.CreatedAt,
                    latestRun is null
                        ? null
                        : new TaskRunEvidence(
                            latestRun.Id,
                            latestRun.Status,
                            latestRun.Attempt,
                            latestRun.FailureReason,
                            latestRun.VerifyExitCode,
                            latestRun.CommitSha,
                            latestRun.BranchName,
                            latestRun.CostUsd,
                            latestRun.StartedAt,
                            latestRun.EndedAt));
            }));

        return new DashboardSnapshot(
            project.Id,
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

    private sealed record LatestRunRow(
        Guid TaskId,
        Guid Id,
        RunStatus Status,
        int Attempt,
        string? FailureReason,
        int? VerifyExitCode,
        string? CommitSha,
        string? BranchName,
        decimal CostUsd,
        DateTimeOffset StartedAt,
        DateTimeOffset? EndedAt,
        string AgentName,
        string AgentInitials,
        string AgentColor);
}
