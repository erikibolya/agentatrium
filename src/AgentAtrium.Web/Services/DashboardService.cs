using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The board read model. It never substitutes demo data: a database failure propagates to the
/// page (which keeps the last good snapshot and reports the failure), a cancellation propagates,
/// and a database without a project reads as <c>null</c> — an empty board, not a fake one.
/// </summary>
public sealed class DashboardService(
    IDbContextFactory<AtriumDbContext> factory,
    IOpenCodeClient openCode,
    SupervisorState supervisor) : IDashboardService
{
    public async Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var health = await openCode.GetHealthAsync(cancellationToken);
        var sessions = health.IsOnline
            ? await openCode.GetActiveSessionsAsync(cancellationToken)
            : [];

        // No catch here on purpose. A failing or cancelled read is a failed read; the page owns
        // the last-good-snapshot policy and the honest paused indicator.
        var snapshot = await LoadFromDatabaseAsync(cancellationToken);

        return snapshot is null
            ? null
            : snapshot with
            {
                OpenCode = health,
                SessionCount = sessions.Count,
                Supervisor = supervisor.Snapshot()
            };
    }

    private async Task<DashboardSnapshot?> LoadFromDatabaseAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        // The board default is always an active project. An archived project may still be the
        // oldest row, but it is read-only history and must not become the visible board.
        var project = await db.Projects
            .AsNoTracking()
            .Where(p => p.ArchivedAt == null)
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

        // One query, one row per task. The newest run is selected in SQL with ORDER BY
        // (StartedAt DESC, Id DESC) LIMIT 1 per task, so the database never ships the run history
        // of the project to discard all but the last row in memory.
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
                t.CreatedAt,
                LatestRun = t.Runs
                    .Where(r => r.Task.ProjectId == project.Id)
                    .OrderByDescending(r => r.StartedAt)
                    .ThenByDescending(r => r.Id)
                    .Select(r => new LatestRunRow(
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
                        r.Agent.Color,
                        r.Approvals
                            .Where(a => a.Kind == ReviewSchema.ReviewKind)
                            .OrderByDescending(a => a.CreatedAt)
                            .ThenByDescending(a => a.Id)
                            .Select(a => new ApprovalRow(a.Id, a.PayloadJson, a.CreatedAt))
                            .FirstOrDefault(),
                        r.Approvals
                            .Where(a => a.Kind == ReviewSchema.DecisionKind)
                            .OrderByDescending(a => a.CreatedAt)
                            .ThenByDescending(a => a.Id)
                            .Select(a => new ApprovalRow(a.Id, a.PayloadJson, a.CreatedAt))
                            .FirstOrDefault()))
                    .FirstOrDefault()
            })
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

        var taskCards = BoardOrdering.Sort(
            tasks.Select(t => new TaskCard(
                t.Id,
                t.Title,
                t.RoleName ?? "Unassigned",
                t.Status,
                t.Priority,
                t.LatestRun?.AgentName,
                t.LatestRun?.AgentInitials,
                t.LatestRun?.AgentColor,
                t.StartedAt,
                t.Description,
                t.CreatedAt,
                t.LatestRun is null
                    ? null
                    : new TaskRunEvidence(
                        t.LatestRun.Id,
                        t.LatestRun.Status,
                        t.LatestRun.Attempt,
                        t.LatestRun.FailureReason,
                        t.LatestRun.VerifyExitCode,
                        t.LatestRun.CommitSha,
                        t.LatestRun.BranchName,
                        t.LatestRun.CostUsd,
                        t.LatestRun.StartedAt,
                        t.LatestRun.EndedAt,
                        t.LatestRun.Review is null
                            ? null
                            : ReviewEvidence.FromPayload(
                                t.LatestRun.Review.Id,
                                t.LatestRun.Review.PayloadJson,
                                t.LatestRun.Review.CreatedAt),
                        t.LatestRun.Decision is null
                            ? null
                            : ReviewDecisionEvidence.FromPayload(
                                t.LatestRun.Decision.Id,
                                t.LatestRun.Decision.PayloadJson,
                                t.LatestRun.Decision.CreatedAt)))));

        return new DashboardSnapshot(
            project.Id,
            project.Name,
            project.RepoPath,
            project.DefaultBranch,
            agentCards,
            taskCards,
            new OpenCodeHealth(false, null, "OpenCode has not been queried yet."),
            0,
            supervisor.Snapshot());
    }

    /// <summary>
    /// The newest run columns for a task. The projection is resolved inside the per-task
    /// subquery, so the ids come back with the row instead of being matched in memory.
    /// </summary>
    private sealed record LatestRunRow(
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
        string AgentColor,
        ApprovalRow? Review = null,
        ApprovalRow? Decision = null);

    /// <summary>Only the columns the read model needs from an approval payload.</summary>
    private sealed record ApprovalRow(Guid Id, string PayloadJson, DateTimeOffset CreatedAt);
}
