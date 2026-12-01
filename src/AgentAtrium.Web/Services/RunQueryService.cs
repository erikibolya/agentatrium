using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Read-only projections of persisted runs for the history pages. Every method uses a
/// no-tracking context and never writes. Missing task or agent rows render as
/// <see cref="RunDisplay.Missing"/> instead of inventing data.
/// </summary>
public sealed class RunQueryService(IDbContextFactory<AtriumDbContext> factory) : IRunQueryService
{
    public async Task<IReadOnlyList<RunListItem>> ListAsync(
        Guid? projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var query = db.Runs.AsNoTracking();
        if (projectId is { } selectedProject)
        {
            query = query.Where(run => run.Task.ProjectId == selectedProject);
        }

        var runs = await query
            .OrderByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .Select(run => new
            {
                run.Id,
                run.TaskId,
                run.AgentInstanceId,
                run.Attempt,
                run.Status,
                run.StartedAt,
                run.EndedAt,
                run.CostUsd,
                run.FailureReason
            })
            .ToListAsync(cancellationToken);

        if (runs.Count == 0)
        {
            return [];
        }

        var taskIds = runs.Select(run => run.TaskId).Distinct().ToList();
        var tasks = await db.TaskItems
            .AsNoTracking()
            .Where(task => taskIds.Contains(task.Id))
            .Select(task => new { task.Id, task.Title })
            .ToListAsync(cancellationToken);

        var agentIds = runs.Select(run => run.AgentInstanceId).Distinct().ToList();
        var agents = await db.Agents
            .AsNoTracking()
            .Where(agent => agentIds.Contains(agent.Id))
            .Select(agent => new
            {
                agent.Id,
                agent.DisplayName,
                agent.Initials,
                agent.Color
            })
            .ToListAsync(cancellationToken);

        var taskTitles = tasks.ToDictionary(task => task.Id, task => task.Title);
        var agentById = agents.ToDictionary(agent => agent.Id);

        return runs.Select(run =>
        {
            taskTitles.TryGetValue(run.TaskId, out var taskTitle);
            agentById.TryGetValue(run.AgentInstanceId, out var agent);

            return new RunListItem(
                run.Id,
                RunDisplay.Text(taskTitle),
                RunDisplay.Text(agent?.DisplayName),
                RunDisplay.Text(agent?.Initials),
                string.IsNullOrWhiteSpace(agent?.Color) ? "#334155" : agent.Color,
                run.Attempt,
                run.Status,
                run.StartedAt,
                run.EndedAt,
                run.EndedAt is { } ended ? ended - run.StartedAt : null,
                run.CostUsd,
                run.FailureReason);
        }).ToArray();
    }

    public async Task<RunDetail?> GetAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var run = await db.Runs
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == runId, cancellationToken);

        if (run is null)
        {
            return null;
        }

        var task = await db.TaskItems
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == run.TaskId, cancellationToken);

        var projectName = task is null
            ? null
            : await db.Projects
                .AsNoTracking()
                .Where(project => project.Id == task.ProjectId)
                .Select(project => project.Name)
                .FirstOrDefaultAsync(cancellationToken);

        var agent = await db.Agents
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == run.AgentInstanceId, cancellationToken);

        var events = await db.RunEvents
            .AsNoTracking()
            .Where(runEvent => runEvent.RunId == runId)
            .OrderBy(runEvent => runEvent.CreatedAt)
            .ThenBy(runEvent => runEvent.Id)
            .Select(runEvent => new RunEventLine(
                runEvent.Id,
                runEvent.Type,
                runEvent.PayloadJson,
                runEvent.CreatedAt))
            .ToListAsync(cancellationToken);

        return new RunDetail(
            run.Id,
            RunDisplay.Text(task?.Title),
            RunDisplay.Text(task?.Description),
            RunDisplay.Text(task?.AcceptanceCriteria),
            RunDisplay.Text(projectName),
            RunDisplay.Text(agent?.DisplayName),
            RunDisplay.Text(agent?.Initials),
            string.IsNullOrWhiteSpace(agent?.Color) ? "#334155" : agent.Color,
            run.Attempt,
            run.Status,
            run.OpenCodeSessionId,
            run.PromptText,
            run.Summary,
            run.DiffStat,
            run.CommitSha,
            run.WorktreePath,
            run.BranchName,
            run.VerifyCommand,
            run.VerifyExitCode,
            run.VerifyStdout,
            run.VerifyStderr,
            run.VerifyDurationMs,
            run.FailureReason,
            run.Feedback,
            run.StartedAt,
            run.EndedAt,
            run.EndedAt is { } ended ? ended - run.StartedAt : null,
            run.CostUsd,
            run.Tokens,
            events);
    }
}
