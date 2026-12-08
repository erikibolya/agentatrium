using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Read-only projections of persisted runs for the history pages. Every method uses a
/// no-tracking context and never writes. Missing task or agent rows render as
/// <see cref="RunDisplay.Missing"/> instead of inventing data.
/// </summary>
public sealed class RunQueryService(
    IDbContextFactory<AtriumDbContext> factory,
    IReviewEvidenceStore? evidence = null) : IRunQueryService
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

        var runIds = runs.Select(run => run.Id).ToList();
        var approvals = await db.Approvals
            .AsNoTracking()
            .Where(approval => runIds.Contains(approval.RunId) &&
                               (approval.Kind == ReviewSchema.ReviewKind ||
                                approval.Kind == ReviewSchema.DecisionKind))
            .OrderBy(approval => approval.CreatedAt)
            .ThenBy(approval => approval.Id)
            .Select(approval => new
            {
                approval.Id,
                approval.RunId,
                approval.Kind,
                approval.PayloadJson,
                approval.CreatedAt
            })
            .ToListAsync(cancellationToken);

        var reviewByRun = new Dictionary<Guid, ReviewEvidence>();
        var decisionByRun = new Dictionary<Guid, ReviewDecisionEvidence>();
        foreach (var approval in approvals)
        {
            if (approval.Kind == ReviewSchema.ReviewKind &&
                ReviewEvidence.FromPayload(approval.Id, approval.PayloadJson, approval.CreatedAt) is { } review)
            {
                reviewByRun[approval.RunId] = review;
            }
            else if (approval.Kind == ReviewSchema.DecisionKind &&
                     ReviewDecisionEvidence.FromPayload(approval.Id, approval.PayloadJson, approval.CreatedAt) is { } decision)
            {
                decisionByRun[approval.RunId] = decision;
            }
        }

        return runs.Select(run =>
        {
            taskTitles.TryGetValue(run.TaskId, out var taskTitle);
            agentById.TryGetValue(run.AgentInstanceId, out var agent);
            reviewByRun.TryGetValue(run.Id, out var review);
            decisionByRun.TryGetValue(run.Id, out var decision);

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
                run.FailureReason,
                review,
                decision);
        }).ToArray();
    }

    /// <summary>
    /// Resolves the project filter header for <c>/runs?project=</c>. It queries <c>Projects</c>
    /// directly so an archived project still resolves; an unknown id returns null.
    /// </summary>
    public async Task<RunHistoryProject?> GetProjectAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        return await db.Projects
            .AsNoTracking()
            .Where(project => project.Id == projectId)
            .Select(project => new RunHistoryProject(project.Id, project.Name, project.ArchivedAt))
            .SingleOrDefaultAsync(cancellationToken);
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

        var project = task is null
            ? null
            : await db.Projects
                .AsNoTracking()
                .Where(candidate => candidate.Id == task.ProjectId)
                .Select(candidate => new { candidate.Name, candidate.DefaultBranch, candidate.RepoPath })
                .FirstOrDefaultAsync(cancellationToken);

        var projectName = project?.Name;
        var projectDefaultBranch = project?.DefaultBranch;

        var latestRunId = await db.Runs
            .AsNoTracking()
            .Where(candidate => candidate.TaskId == run.TaskId)
            .OrderByDescending(candidate => candidate.Attempt)
            .ThenByDescending(candidate => candidate.StartedAt)
            .ThenByDescending(candidate => candidate.Id)
            .Select(candidate => candidate.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var agent = await db.Agents
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == run.AgentInstanceId, cancellationToken);

        var workerName = run.WorkerId is { } workerId
            ? await db.Workers
                .AsNoTracking()
                .Where(worker => worker.Id == workerId)
                .Select(worker => worker.Name)
                .FirstOrDefaultAsync(cancellationToken)
            : null;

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

        var approvals = await db.Approvals
            .AsNoTracking()
            .Where(approval => approval.RunId == runId &&
                               (approval.Kind == ReviewSchema.ReviewKind ||
                                approval.Kind == ReviewSchema.DecisionKind))
            .OrderBy(approval => approval.CreatedAt)
            .ThenBy(approval => approval.Id)
            .ToListAsync(cancellationToken);

        var review = approvals
            .Where(approval => approval.Kind == ReviewSchema.ReviewKind)
            .Select(ReviewEvidence.FromApproval)
            .LastOrDefault(evidence => evidence is not null);

        var decision = approvals
            .Where(approval => approval.Kind == ReviewSchema.DecisionKind)
            .Select(ReviewDecisionEvidence.FromApproval)
            .LastOrDefault(evidence => evidence is not null);

        IReadOnlyList<ReviewScreenshot> screenshots = [];
        if (evidence is not null)
        {
            try
            {
                screenshots = await evidence.ListAsync(runId, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A broken evidence folder must not hide the run. The gallery is optional.
                screenshots = [];
            }
        }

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
            events,
            task?.Status,
            projectDefaultBranch,
            review,
            decision,
            latestRunId == run.Id,
            screenshots,
            workerName,
            task?.AutonomySessionId);
    }
}
