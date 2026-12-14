using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Mcp;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The viewer asking for a failure explanation. The current single-tenant app is a local admin
/// surface, so <see cref="LocalAdmin"/> is the default; a deployment with project membership can
/// pass only the projects the viewer may see. The service rejects any other project and never
/// returns a run row for it.
/// </summary>
public sealed record FailureViewer(bool IsAdmin, IReadOnlySet<Guid> ProjectIds)
{
    public static FailureViewer LocalAdmin { get; } = new(true, new HashSet<Guid>());

    public static FailureViewer ForProjects(params Guid[] projectIds) =>
        new(false, projectIds.ToHashSet());

    public bool CanView(Guid projectId) => IsAdmin || ProjectIds.Contains(projectId);
}

/// <summary>
/// The boundary that supplies the current viewer's project access. The application registers
/// <see cref="ClaimsFailureViewerAccess"/>; the local-admin implementation remains the safe default
/// for a host without accounts (rendering tests and internal system reads).
/// </summary>
public interface IFailureViewerAccess
{
    Task<FailureViewer> GetViewerAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Project access for a host without accounts. The cookie gate in <c>Program.cs</c> already rejects
/// anonymous callers; this default keeps the read model working in isolated tests.
/// </summary>
public sealed class LocalAdminFailureViewerAccess : IFailureViewerAccess
{
    public Task<FailureViewer> GetViewerAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(FailureViewer.LocalAdmin);
}

/// <summary>
/// Resolves the real viewer from project membership. An administrator (or the read-only MCP machine
/// principal) sees every project; a user sees only the project ids shared with them.
/// </summary>
public sealed class ClaimsFailureViewerAccess(IProjectAccess access) : IFailureViewerAccess
{
    public async Task<FailureViewer> GetViewerAsync(CancellationToken cancellationToken = default)
    {
        var visibleProjectIds = await access.GetVisibleProjectIdsAsync(cancellationToken);
        return visibleProjectIds is null
            ? FailureViewer.LocalAdmin
            : new FailureViewer(false, visibleProjectIds.ToHashSet());
    }
}

/// <summary>
/// Reads the typed "Why this stopped" model for one task. The lookup is scoped to the requested
/// project and to the viewer's access, and every free-text field is redacted and bounded before it
/// leaves the service. A missing task or a task from another project returns no explanation at all.
/// </summary>
public interface ITaskFailureExplanationService
{
    Task<TaskFailureExplanationLookup> GetAsync(
        Guid taskId,
        Guid projectId,
        FailureViewer viewer,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class TaskFailureExplanationService(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time) : ITaskFailureExplanationService
{
    private const int StopDetailMax = 1200;
    private const int VerifyOutputMax = 1600;
    private const int FeedbackMax = 800;
    private const int EventPayloadMax = 500;
    private const int RecentEventCount = 6;

    /// <summary>
    /// Event types that explain a stop. Transcript noise (tool calls, prompts, raw stream frames)
    /// stays on the run page so the panel does not become a wall of logs.
    /// </summary>
    private static readonly string[] MeaningfulEventTypes =
    [
        "run.started",
        "run.succeeded",
        "run.failed",
        "run.timeout",
        "verify.failed",
        "verify.completed",
        "review.rejected",
        "review.completed",
        "review.preflight_failed",
        "review.merge_failed",
        "review.auto_merge_failed",
        "review.auto_retry",
        "review.infrastructure_failure",
        "review.feedback_stalled",
        "review.auto_approved",
        "review.approved",
        "review.merged",
        "task.split",
        "worktree.created",
        "worktree.reused",
        "worktree.recreated",
        "worktree.retained",
        "task.transitioned",
        "task.retried",
        "task.cancelled",
        "session.created",
        "session.interrupt",
        "permission.requested"
    ];

    public async Task<TaskFailureExplanationLookup> GetAsync(
        Guid taskId,
        Guid projectId,
        FailureViewer viewer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewer);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        // Read the task before any run, then check the project boundary. A task from another
        // project is reported as not found so the caller cannot tell it apart from a missing id.
        var task = await db.TaskItems
            .AsNoTracking()
            .Where(candidate => candidate.Id == taskId)
            .Select(candidate => new
            {
                candidate.Id,
                candidate.ProjectId,
                candidate.Title,
                candidate.Status,
                candidate.StopReason,
                candidate.StopDetail,
                candidate.AgentAttempts,
                candidate.MaxAttempts,
                candidate.InfrastructureAttempts,
                candidate.BudgetUsd,
                candidate.LeaseOwner,
                candidate.LeaseUntil,
                ProjectDefaultBranch = candidate.Project.DefaultBranch,
                ProjectBudgetUsd = candidate.Project.BudgetUsd,
                ProjectDailyBudgetUsd = candidate.Project.DailyBudgetUsd
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (task is null || task.ProjectId != projectId)
        {
            return TaskFailureExplanationLookup.NotFound();
        }

        if (!viewer.CanView(task.ProjectId))
        {
            return TaskFailureExplanationLookup.Forbidden();
        }

        var latestRun = await db.Runs
            .AsNoTracking()
            .Where(run => run.TaskId == taskId && run.Task.ProjectId == projectId)
            .OrderByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .Select(run => new
            {
                run.Id,
                run.Status,
                run.FailureReason,
                run.Attempt,
                run.VerifyCommand,
                run.VerifyExitCode,
                run.VerifyStdout,
                run.VerifyStderr,
                run.VerifyDurationMs,
                run.DiffStat,
                run.BranchName,
                run.WorktreePath,
                run.CommitSha,
                run.CostUsd,
                run.ReviewCostUsd,
                run.Tokens,
                run.StartedAt,
                run.EndedAt,
                AgentName = run.Agent.DisplayName,
                WorkerName = run.Worker != null ? run.Worker.Name : null,
                run.WorkerId,
                Review = run.Approvals
                    .Where(approval => approval.Kind == ReviewSchema.ReviewKind)
                    .OrderByDescending(approval => approval.CreatedAt)
                    .ThenByDescending(approval => approval.Id)
                    .Select(approval => new ApprovalRow(approval.Id, approval.PayloadJson, approval.CreatedAt))
                    .FirstOrDefault(),
                Decision = run.Approvals
                    .Where(approval => approval.Kind == ReviewSchema.DecisionKind)
                    .OrderByDescending(approval => approval.CreatedAt)
                    .ThenByDescending(approval => approval.Id)
                    .Select(approval => new ApprovalRow(approval.Id, approval.PayloadJson, approval.CreatedAt))
                    .FirstOrDefault()
            })
            .FirstOrDefaultAsync(cancellationToken);

        IReadOnlyList<FailureEventEvidence> recentEvents = [];
        if (latestRun is not null)
        {
            var eventRows = await db.RunEvents
                .AsNoTracking()
                .Where(runEvent =>
                    runEvent.RunId == latestRun.Id &&
                    MeaningfulEventTypes.Contains(runEvent.Type))
                .OrderByDescending(runEvent => runEvent.CreatedAt)
                .ThenByDescending(runEvent => runEvent.Id)
                .Take(RecentEventCount)
                .Select(runEvent => new
                {
                    runEvent.Type,
                    runEvent.PayloadJson,
                    runEvent.CreatedAt
                })
                .ToListAsync(cancellationToken);

            recentEvents = eventRows
                .OrderBy(runEvent => runEvent.CreatedAt)
                .ThenBy(runEvent => runEvent.Type, StringComparer.Ordinal)
                .Select(runEvent => new FailureEventEvidence(
                    runEvent.Type,
                    McpRedaction.Json(runEvent.PayloadJson, EventPayloadMax),
                    runEvent.CreatedAt))
                .ToArray();
        }

        var taskSpend = await db.Runs
            .AsNoTracking()
            .Where(run => run.TaskId == taskId && run.Task.ProjectId == projectId)
            .Select(run => (decimal?)(run.CostUsd + run.ReviewCostUsd))
            .SumAsync(cancellationToken) ?? 0m;

        var reviewEvidence = latestRun?.Review is null
            ? null
            : ReviewEvidence.FromPayload(
                latestRun.Review.Id,
                latestRun.Review.PayloadJson,
                latestRun.Review.CreatedAt);
        var decisionEvidence = latestRun?.Decision is null
            ? null
            : ReviewDecisionEvidence.FromPayload(
                latestRun.Decision.Id,
                latestRun.Decision.PayloadJson,
                latestRun.Decision.CreatedAt);

        var latest = latestRun is null
            ? null
            : new FailureLatestRunEvidence(
                latestRun.Id,
                latestRun.Status,
                Redact(latestRun.FailureReason, 200),
                latestRun.Attempt,
                Redact(latestRun.AgentName, 120),
                Redact(latestRun.WorkerName, 120),
                Redact(latestRun.VerifyCommand, 240),
                latestRun.VerifyExitCode,
                Redact(latestRun.VerifyStdout, VerifyOutputMax),
                Redact(latestRun.VerifyStderr, VerifyOutputMax),
                latestRun.VerifyDurationMs,
                Redact(latestRun.BranchName, 240),
                Redact(latestRun.WorktreePath, 400),
                Redact(latestRun.CommitSha, 80),
                latestRun.CostUsd + latestRun.ReviewCostUsd,
                latestRun.Tokens,
                latestRun.StartedAt,
                latestRun.EndedAt,
                reviewEvidence is null
                    ? null
                    : new FailureReviewEvidence(
                        reviewEvidence.Verdict,
                        Redact(reviewEvidence.Summary, FeedbackMax) ?? string.Empty,
                        Redact(reviewEvidence.Feedback, FeedbackMax) ?? string.Empty,
                        reviewEvidence.Findings
                            .Select(finding => new ReviewFinding(
                                Redact(finding.File, 240) ?? string.Empty,
                                finding.Line,
                                finding.Severity,
                                Redact(finding.Message, FeedbackMax) ?? string.Empty))
                            .ToArray(),
                        Redact(reviewEvidence.ReviewerAgent, 120) ?? string.Empty,
                        Redact(reviewEvidence.ErrorCode, 120),
                        Redact(reviewEvidence.Error, FeedbackMax)),
                decisionEvidence?.Decision,
                decisionEvidence?.ReviewerVerdict,
                Redact(decisionEvidence?.Feedback, FeedbackMax),
                Redact(decisionEvidence?.ErrorCode, 120),
                Redact(decisionEvidence?.Error, FeedbackMax),
                Redact(latestRun.DiffStat, 2000),
                decisionEvidence?.FeedbackSignature,
                decisionEvidence?.FeedbackRepeat,
                decisionEvidence?.FeedbackDistinct,
                decisionEvidence?.SplitGoalTaskId,
                decisionEvidence?.SplitReason);

        var generatedAt = time.GetUtcNow();
        FailureSplitEvidence? split = null;
        if (decisionEvidence?.SplitGoalTaskId is { } splitGoalId)
        {
            var goal = await db.TaskItems
                .AsNoTracking()
                .Where(row => row.Id == splitGoalId && row.ProjectId == projectId)
                .Select(row => new { row.Id, row.Title, row.Status })
                .SingleOrDefaultAsync(cancellationToken);

            if (goal is not null)
            {
                var children = await db.TaskItems
                    .AsNoTracking()
                    .Where(row => row.ParentTaskId == splitGoalId && row.ProjectId == projectId)
                    .OrderBy(row => row.CreatedAt)
                    .ThenBy(row => row.Id)
                    .Select(row => new { row.Id, row.Title, row.Status })
                    .ToListAsync(cancellationToken);

                split = new FailureSplitEvidence(
                    decisionEvidence.FeedbackSignature ??
                    ReviewFeedbackSignature.Compute(
                        decisionEvidence.ReviewerVerdict,
                        decisionEvidence.ReviewerErrorCode,
                        decisionEvidence.ReviewerSummary,
                        decisionEvidence.ReviewerFindings,
                        decisionEvidence.ReviewerError,
                        decisionEvidence.ReviewerFeedback) ??
                    string.Empty,
                    decisionEvidence.FeedbackRepeat ?? 1,
                    goal.Id,
                    Redact(goal.Title, 300),
                    goal.Status,
                    children
                        .Select(child => new FailureSplitChild(
                            child.Id,
                            Redact(child.Title, 300) ?? string.Empty,
                            child.Status))
                        .ToArray(),
                    decisionEvidence.SplitReason ?? string.Empty);
            }
        }

        var facts = new TaskFailureFacts(
            task.Id,
            task.ProjectId,
            task.Title,
            task.Status,
            task.StopReason,
            Redact(task.StopDetail, StopDetailMax),
            task.AgentAttempts,
            task.MaxAttempts,
            task.InfrastructureAttempts,
            task.BudgetUsd,
            task.ProjectBudgetUsd,
            task.ProjectDailyBudgetUsd,
            task.ProjectDefaultBranch,
            Redact(task.LeaseOwner, 200),
            task.LeaseUntil,
            taskSpend,
            latest,
            recentEvents,
            generatedAt);

        var analysis = TaskFailureAnalyzer.Analyze(facts);
        var branch = TaskFailureAnalyzer.DescribeBranch(facts);
        var budget = new FailureBudgetEvidence(
            task.BudgetUsd,
            task.ProjectBudgetUsd,
            task.ProjectDailyBudgetUsd,
            task.AgentAttempts,
            task.MaxAttempts,
            task.InfrastructureAttempts,
            latest?.CostUsd ?? 0m,
            taskSpend,
            Redact(task.LeaseOwner, 200),
            task.LeaseUntil);

        return TaskFailureExplanationLookup.Found(new TaskFailureExplanation(
            task.Id,
            task.ProjectId,
            task.Title,
            task.Status,
            task.StopReason,
            Redact(task.StopDetail, StopDetailMax),
            analysis.Classification,
            analysis.ClassificationLabel,
            analysis.Cause,
            analysis.Summary,
            analysis.EvidenceBullets,
            analysis.NextSteps,
            latest,
            budget,
            branch,
            recentEvents,
            generatedAt,
            split));
    }

    private static string? Redact(string? value, int maxLength) =>
        McpRedaction.Text(value, maxLength);

    /// <summary>Only the columns the explanation needs from an approval payload.</summary>
    private sealed record ApprovalRow(Guid Id, string PayloadJson, DateTimeOffset CreatedAt);
}
