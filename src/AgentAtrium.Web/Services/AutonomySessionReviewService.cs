using System.Text;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Web.Services;

/// <summary>Typed failure modes of an autonomy session review decision.</summary>
public enum AutonomyReviewError
{
    None,
    SessionNotFound,
    TaskNotFound,
    Validation,
    NotEligible,
    Conflict,

    /// <summary>
    /// Request changes was refused because the autonomy session is terminal. Requeueing would put
    /// the feature back into a session that no longer runs, so the task stays in Review for a
    /// human approve or reject instead.
    /// </summary>
    SessionEnded,
    MergeFailed,

    /// <summary>The member has no review permission for the project.</summary>
    Forbidden,
    Unexpected
}

/// <summary>The result of one autonomy review action with the re-read persisted session.</summary>
public sealed record AutonomyReviewOutcome(
    AutonomyReviewError Error,
    string? Message,
    AutonomySessionReviewView? Review = null)
{
    public bool Succeeded => Error == AutonomyReviewError.None;

    public static AutonomyReviewOutcome Success(AutonomySessionReviewView review, string? message = null) =>
        new(AutonomyReviewError.None, message, review);

    public static AutonomyReviewOutcome Failed(AutonomyReviewError error, string message) =>
        new(error, message);
}

/// <summary>
/// The autonomy session review page is the only human decision surface for an autonomy feature.
/// It renders the persisted reports and, for every feature the session created, the latest run's
/// branch, commit, verify evidence, reviewer findings, risk and recommendation.
/// </summary>
public interface IAutonomySessionReviewService
{
    Task<AutonomySessionReviewView?> GetAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies one human decision to one feature. Approve delegates to
    /// <see cref="IReviewDecisionCoordinator"/> with the human actor and merges into the project
    /// default branch, never main/master. Request changes delegates the same way with feedback and
    /// requeues the task. Reject records a terminal decision and blocks the task while keeping the
    /// branch and worktree. A repeated decision is idempotent; a different or stale decision is a
    /// typed conflict. The returned view is always re-read from the database.
    /// </summary>
    Task<AutonomyReviewOutcome> DecideAsync(
        Guid sessionId,
        Guid taskId,
        Guid expectedRunId,
        AutonomyDecisionKind decision,
        string? note = null,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class AutonomySessionReviewService(
    IDbContextFactory<AtriumDbContext> factory,
    IReviewDecisionCoordinator decisions,
    IReviewEvidenceStore evidence,
    IRunEventSink events,
    TimeProvider time,
    ILogger<AutonomySessionReviewService> logger,
    IProjectAccess? access = null) : IAutonomySessionReviewService
{
    public const string RejectedEventType = "autonomy.review.rejected";
    private const int NoteCapBytes = 4 * 1024;
    private const int StopDetailCapBytes = 4 * 1024;

    public async Task<AutonomySessionReviewView?> GetAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        if (access is not null)
        {
            var read = await access.CheckAutonomySessionAsync(
                sessionId,
                ProjectCapability.Read,
                cancellationToken);
            if (!read.Allowed)
            {
                return null;
            }
        }

        var canReview = access is null ||
            (await access.CheckAutonomySessionAsync(
                sessionId,
                ProjectCapability.ReviewDecision,
                cancellationToken)).Allowed;

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var session = await db.AutonomySessions
            .AsNoTracking()
            .AsSplitQuery()
            .Include(row => row.Project)
            .Include(row => row.Reports)
            .Include(row => row.Tasks)
            .SingleOrDefaultAsync(row => row.Id == sessionId, cancellationToken);

        if (session is null)
        {
            return null;
        }

        var scheduleName = session.ScheduleId is { } scheduleId
            ? await db.AutonomySchedules
                .AsNoTracking()
                .Where(row => row.Id == scheduleId)
                .Select(row => row.Name)
                .FirstOrDefaultAsync(cancellationToken)
            : null;

        var tasks = session.Tasks
            .OrderBy(row => row.CreatedAt)
            .ThenBy(row => row.Id)
            .ToList();

        var latestRuns = await LoadLatestRunsAsync(db, tasks, cancellationToken);
        var runIds = latestRuns.Values.Select(run => run.Id).ToList();
        var approvals = await LoadApprovalsAsync(db, runIds, cancellationToken);
        var canRequestChanges = AutonomySessionStateMachine.AcceptsNewWork(session.Status);

        var features = new List<AutonomyFeatureView>(tasks.Count);
        foreach (var task in tasks)
        {
            latestRuns.TryGetValue(task.Id, out var run);
            var review = run is null ? null : LastReview(approvals, run.Id);
            var reviewDecision = run is null ? null : LastReviewDecision(approvals, run.Id);
            var decision = run is null ? null : LastAutonomyDecision(approvals, run.Id);
            var screenshots = run is null
                ? []
                : await ListScreenshotsAsync(run.Id, cancellationToken);

            var risk = AssessRisk(run, review);
            var recommendation = Recommend(risk, task, run, review, reviewDecision, decision);

            features.Add(new AutonomyFeatureView(
                session.Id,
                task.Id,
                run?.Id,
                IsLatestRun: run is not null,
                task.Title,
                task.Description,
                task.AcceptanceCriteria,
                task.Status,
                run?.Status,
                run?.Attempt,
                run?.BranchName,
                run?.CommitSha,
                run?.WorktreePath,
                run?.VerifyCommand,
                run?.VerifyExitCode,
                run?.VerifyDurationMs,
                run?.VerifyStdout,
                run?.VerifyStderr,
                review,
                reviewDecision,
                decision,
                risk,
                recommendation.Decision,
                recommendation.Reason,
                screenshots,
                canReview,
                canRequestChanges));
        }

        return new AutonomySessionReviewView(
            session.Id,
            session.ProjectId,
            session.Project.Name,
            session.Project.DefaultBranch,
            session.Status,
            session.Objective,
            session.Summary,
            session.Error,
            session.OccurrenceKey,
            session.ScheduledFor,
            session.CreatedAt,
            session.StartedAt,
            session.EndedAt,
            scheduleName,
            session.Reports
                .OrderByDescending(report => report.CreatedAt)
                .ThenByDescending(report => report.Id)
                .Select(report => new AutonomySessionReportView(
                    report.Kind,
                    report.Title,
                    report.Body,
                    report.CreatedAt))
                .ToArray(),
            features);
    }

    public async Task<AutonomyReviewOutcome> DecideAsync(
        Guid sessionId,
        Guid taskId,
        Guid expectedRunId,
        AutonomyDecisionKind decision,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        if (decision is not (AutonomyDecisionKind.Approve or
            AutonomyDecisionKind.Reject or
            AutonomyDecisionKind.RequestChanges))
        {
            return AutonomyReviewOutcome.Failed(
                AutonomyReviewError.Validation,
                "decision must be approve, reject or request-changes.");
        }

        if (access is not null)
        {
            var check = await access.CheckAutonomySessionAsync(
                sessionId,
                ProjectCapability.ReviewDecision,
                cancellationToken);
            if (!check.Allowed)
            {
                return check.Error is ProjectAccessError.NotMember or ProjectAccessError.ProjectNotFound
                    ? AutonomyReviewOutcome.Failed(
                        AutonomyReviewError.SessionNotFound,
                        $"No autonomy session exists with id {sessionId}.")
                    : AutonomyReviewOutcome.Failed(
                        AutonomyReviewError.Forbidden,
                        UiText.Messages.ReviewPermissionRequired);
            }
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var context = await LoadDecisionContextAsync(
            db,
            sessionId,
            taskId,
            expectedRunId,
            cancellationToken);
        if (context is null)
        {
            return AutonomyReviewOutcome.Failed(
                AutonomyReviewError.SessionNotFound,
                $"No autonomy session exists with id {sessionId}.");
        }

        if (context.Task is null || context.Run is null)
        {
            return AutonomyReviewOutcome.Failed(
                AutonomyReviewError.TaskNotFound,
                context.Task is null
                    ? $"Session {sessionId} has no feature with task id {taskId}."
                    : $"Feature '{context.Task.Title}' has no run yet; there is nothing to decide.");
        }

        // Idempotency first: a persisted decision is the durable marker, even when the task has
        // already left Review or the branch was pruned.
        if (context.Decision is not null)
        {
            if (context.Decision.Decision == decision)
            {
                var view = await GetAsync(sessionId, cancellationToken);
                return view is null
                    ? AutonomyReviewOutcome.Failed(
                        AutonomyReviewError.Unexpected,
                        "The decision was already applied but the session could not be re-read.")
                    : AutonomyReviewOutcome.Success(
                        view,
                        "The decision was already applied; nothing changed.");
            }

            return await ConflictAsync(
                sessionId,
                $"This feature was already {AutonomyReviewDisplay.DecisionPastLabel(context.Decision.Decision)} by {context.Decision.Actor}; a second decision was not applied.",
                cancellationToken);
        }

        var trimmedNote = note?.Trim() ?? string.Empty;
        if (decision != AutonomyDecisionKind.Approve && trimmedNote.Length == 0)
        {
            return AutonomyReviewOutcome.Failed(
                AutonomyReviewError.Validation,
                decision == AutonomyDecisionKind.Reject
                    ? "A rejection needs a note explaining what is wrong."
                    : "Requesting changes needs a note for the next attempt.");
        }

        // A coordinator decision already exists (for example a human used the run review panel or a
        // previous autonomy action wrote the review decision but crashed before its own marker).
        // The same effective decision is adopted idempotently; anything else is a conflict.
        if (context.ReviewDecision is not null)
        {
            var effective = context.ReviewDecision.Decision == ReviewDecisionKind.Approve
                ? AutonomyDecisionKind.Approve
                : AutonomyDecisionKind.RequestChanges;
            if (effective != decision)
            {
                return await ConflictAsync(
                    sessionId,
                    $"A review decision is already persisted for this run ({context.ReviewDecision.Decision}); the requested {AutonomyReviewDisplay.DecisionLabel(decision)} was not applied.",
                    cancellationToken);
            }

            if (context.Run.Status != RunStatus.Succeeded ||
                context.Task.Status is not (WorkItemStatus.Review or WorkItemStatus.Done or WorkItemStatus.Ready or WorkItemStatus.Blocked))
            {
                return await ConflictAsync(
                    sessionId,
                    "The review decision is persisted but the feature state no longer matches it; nothing was applied.",
                    cancellationToken);
            }

            await PersistDecisionAsync(
                context,
                decision,
                context.ReviewDecision.Feedback ?? trimmedNote,
                merged: context.ReviewDecision.Merged,
                mergeCommitSha: context.ReviewDecision.MergeCommitSha,
                defaultBranch: context.ReviewDecision.DefaultBranch,
                requeued: decision == AutonomyDecisionKind.RequestChanges &&
                          context.Task.Status == WorkItemStatus.Ready,
                taskStatusAfter: context.Task.Status,
                cancellationToken);

            return await CompletedAsync(
                sessionId,
                "The decision was already applied; nothing changed.",
                cancellationToken);
        }

        var eligibility = EligibilityProblem(context);
        if (eligibility is not null)
        {
            return await ConflictAsync(sessionId, eligibility, cancellationToken);
        }

        // Request changes is the only decision that requeues the feature. A terminal session is a
        // closed envelope: the task must stay in Review for an approve or reject, never return to
        // the queue where the supervisor would claim it outside the session.
        if (decision == AutonomyDecisionKind.RequestChanges &&
            !AutonomySessionStateMachine.AcceptsNewWork(context.Session.Status))
        {
            logger.LogInformation(
                "Request changes for task {TaskId} in autonomy session {SessionId} was refused because the session is {Status}; the task stays in Review.",
                context.Task!.Id,
                context.Session.Id,
                context.Session.Status);
            return await SessionEndedAsync(
                sessionId,
                context.Session.Status,
                cancellationToken);
        }

        return decision switch
        {
            AutonomyDecisionKind.Approve => await ApproveAsync(context, cancellationToken),
            AutonomyDecisionKind.RequestChanges => await RequestChangesAsync(
                context,
                Cap(trimmedNote, NoteCapBytes),
                cancellationToken),
            _ => await RejectAsync(context, Cap(trimmedNote, NoteCapBytes), cancellationToken)
        };
    }

    private async Task<AutonomyReviewOutcome> ApproveAsync(
        DecisionContext context,
        CancellationToken cancellationToken)
    {
        // The coordinator merges into the project default branch. AgentAtrium's integration branch
        // is never main or master; refuse before any git operation so no path can merge main.
        if (!AutonomyReviewDisplay.IsIntegrationBranch(context.Project.DefaultBranch))
        {
            return await ConflictAsync(
                context.Session.Id,
                $"The project default branch is '{context.Project.DefaultBranch}'. AgentAtrium never merges main or master; configure an integration branch such as dev before approving.",
                cancellationToken);
        }

        var outcome = await decisions.DecideAsync(
            context.Run!.Id,
            ReviewDecisionKind.Approve,
            ReviewActors.Human,
            feedback: null,
            cancellationToken);

        if (!outcome.Succeeded)
        {
            return MapCoordinatorFailure(outcome);
        }

        var persisted = await ReloadDecisionEvidenceAsync(context.Run.Id, cancellationToken);
        await PersistDecisionAsync(
            context,
            AutonomyDecisionKind.Approve,
            note: null,
            merged: persisted?.Merged ?? true,
            mergeCommitSha: persisted?.MergeCommitSha,
            defaultBranch: persisted?.DefaultBranch ?? context.Project.DefaultBranch,
            requeued: false,
            taskStatusAfter: WorkItemStatus.Done,
            cancellationToken);

        return await CompletedAsync(
            context.Session.Id,
            outcome.Message ?? "The feature was approved and merged into the default branch.",
            cancellationToken);
    }

    private async Task<AutonomyReviewOutcome> RequestChangesAsync(
        DecisionContext context,
        string note,
        CancellationToken cancellationToken)
    {
        // The existing coordinator owns the queue transition: Review -> Ready with backoff and the
        // note in the decision payload, while the branch and worktree stay in place.
        var outcome = await decisions.DecideAsync(
            context.Run!.Id,
            ReviewDecisionKind.Reject,
            ReviewActors.Human,
            note,
            cancellationToken);

        if (!outcome.Succeeded)
        {
            return MapCoordinatorFailure(outcome);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var after = await db.TaskItems
            .AsNoTracking()
            .Where(row => row.Id == context.Task!.Id)
            .Select(row => new { row.Status })
            .SingleAsync(cancellationToken);
        var persisted = await ReloadDecisionEvidenceAsync(context.Run.Id, cancellationToken);

        await PersistDecisionAsync(
            context,
            AutonomyDecisionKind.RequestChanges,
            persisted?.Feedback ?? note,
            merged: false,
            mergeCommitSha: null,
            defaultBranch: persisted?.DefaultBranch ?? context.Project.DefaultBranch,
            requeued: after.Status == WorkItemStatus.Ready,
            taskStatusAfter: after.Status,
            cancellationToken);

        return await CompletedAsync(
            context.Session.Id,
            outcome.Message ?? "The feature returned to the queue with the note in its feedback.",
            cancellationToken);
    }

    private async Task<AutonomyReviewOutcome> RejectAsync(
        DecisionContext context,
        string note,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var detail = Cap(
            $"Autonomy review rejected by a human: {note}. The branch and worktree were kept.",
            StopDetailCapBytes);
        var payload = new AutonomyReviewDecisionPayload
        {
            SessionId = context.Session.Id,
            TaskId = context.Task!.Id,
            RunId = context.Run!.Id,
            Decision = AutonomyDecisionKind.Reject,
            Actor = ReviewActors.Human,
            Note = note,
            Merged = false,
            DefaultBranch = context.Project.DefaultBranch,
            Requeued = false,
            TaskStatusAfter = WorkItemStatus.Blocked,
            DecidedAt = now
        };
        var approvalId = Guid.CreateVersion7();

        var applied = await ExecuteInTransactionAsync(
            async (db, ct) =>
            {
                var rows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {"Blocked"},
                        "AvailableAt" = {now},
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL,
                        "StartedAt" = NULL,
                        "CompletedAt" = NULL,
                        "StopReason" = {TaskStopReason.HumanBlocked.ToString()},
                        "StopDetail" = {detail}
                    WHERE "Id" = {context.Task.Id}
                      AND "Status" = {"Review"}
                    """,
                    ct);

                if (rows != 1)
                {
                    return false;
                }

                db.Approvals.Add(new Approval
                {
                    Id = approvalId,
                    RunId = context.Run.Id,
                    Kind = AutonomyReviewSchema.DecisionKind,
                    PayloadJson = ReviewJson.Serialize(payload),
                    Status = ApprovalStatus.Rejected,
                    CreatedAt = now,
                    DecidedAt = now
                });
                await db.SaveChangesAsync(ct);
                return true;
            },
            cancellationToken);

        if (!applied)
        {
            return await ConflictAsync(
                context.Session.Id,
                "The feature changed while the rejection was being recorded; the task was not blocked.",
                cancellationToken);
        }

        await EmitSafeAsync(
            context.Run.Id,
            RejectedEventType,
            new
            {
                sessionId = context.Session.Id,
                taskId = context.Task.Id,
                runId = context.Run.Id,
                actor = ReviewActors.Human,
                note,
                branch = context.Run.BranchName,
                commitSha = context.Run.CommitSha,
                defaultBranch = context.Project.DefaultBranch,
                decisionApprovalId = approvalId
            },
            CancellationToken.None);

        logger.LogInformation(
            "Autonomy feature {TaskId} in session {SessionId} was rejected by a human; the task is blocked and the branch was kept.",
            context.Task.Id,
            context.Session.Id);

        return await CompletedAsync(
            context.Session.Id,
            "The feature was rejected; the task is blocked and the branch and worktree were kept.",
            cancellationToken);
    }

    private async Task PersistDecisionAsync(
        DecisionContext context,
        AutonomyDecisionKind decision,
        string? note,
        bool merged,
        string? mergeCommitSha,
        string? defaultBranch,
        bool requeued,
        WorkItemStatus taskStatusAfter,
        CancellationToken cancellationToken)
    {
        var existing = await LoadAutonomyDecisionAsync(context.Run!.Id, cancellationToken);
        if (existing is not null)
        {
            return;
        }

        var now = time.GetUtcNow();
        var payload = new AutonomyReviewDecisionPayload
        {
            SessionId = context.Session.Id,
            TaskId = context.Task!.Id,
            RunId = context.Run.Id,
            Decision = decision,
            Actor = ReviewActors.Human,
            Note = note,
            Merged = merged,
            MergeCommitSha = mergeCommitSha,
            DefaultBranch = defaultBranch,
            Requeued = requeued,
            TaskStatusAfter = taskStatusAfter,
            DecidedAt = now
        };

        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            db.Approvals.Add(new Approval
            {
                Id = Guid.CreateVersion7(),
                RunId = context.Run.Id,
                Kind = AutonomyReviewSchema.DecisionKind,
                PayloadJson = ReviewJson.Serialize(payload),
                Status = decision == AutonomyDecisionKind.Approve
                    ? ApprovalStatus.Approved
                    : ApprovalStatus.Rejected,
                CreatedAt = now,
                DecidedAt = now
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The coordinator decision is already durable; a retried page action adopts it from
            // the review.decision approval instead of applying a second merge or transition.
            logger.LogWarning(
                ex,
                "The autonomy decision marker for run {RunId} could not be persisted; the review decision remains the durable marker.",
                context.Run.Id);
        }
    }

    private async Task<AutonomyFeatureDecisionView?> LoadAutonomyDecisionAsync(
        Guid runId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var approval = await db.Approvals
            .AsNoTracking()
            .Where(row => row.RunId == runId && row.Kind == AutonomyReviewSchema.DecisionKind)
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return approval is null
            ? null
            : AutonomyFeatureDecisionView.FromPayload(approval.Id, approval.PayloadJson, approval.CreatedAt);
    }

    private async Task<ReviewDecisionEvidence?> ReloadDecisionEvidenceAsync(
        Guid runId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var approval = await db.Approvals
            .AsNoTracking()
            .Where(row => row.RunId == runId && row.Kind == ReviewSchema.DecisionKind)
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return approval is null
            ? null
            : ReviewDecisionEvidence.FromPayload(approval.Id, approval.PayloadJson, approval.CreatedAt);
    }

    private async Task<AutonomyReviewOutcome> CompletedAsync(
        Guid sessionId,
        string message,
        CancellationToken cancellationToken)
    {
        var view = await GetAsync(sessionId, cancellationToken);
        return view is null
            ? AutonomyReviewOutcome.Failed(
                AutonomyReviewError.Unexpected,
                "The action was applied but the session could not be re-read.")
            : AutonomyReviewOutcome.Success(view, message);
    }

    private async Task<AutonomyReviewOutcome> ConflictAsync(
        Guid sessionId,
        string message,
        CancellationToken cancellationToken)
    {
        // Re-read before returning so the page never renders a stale optimistic state after a
        // conflict; the caller still receives the typed error.
        var view = await GetAsync(sessionId, cancellationToken);
        return new AutonomyReviewOutcome(AutonomyReviewError.Conflict, message, view);
    }

    private async Task<AutonomyReviewOutcome> SessionEndedAsync(
        Guid sessionId,
        AutonomySessionStatus status,
        CancellationToken cancellationToken)
    {
        var label = AutonomyReviewDisplay.SessionStatusLabel(status);
        var view = await GetAsync(sessionId, cancellationToken);
        return new AutonomyReviewOutcome(
            AutonomyReviewError.SessionEnded,
            $"The autonomy session is {label}; requesting changes would requeue this feature into a session that no longer runs. Nothing was changed. Approve or reject the feature, or start a new autonomy session for more work.",
            view);
    }

    private static AutonomyReviewOutcome MapCoordinatorFailure(
        ReviewDecisionOutcome outcome) =>
        outcome.Failure switch
        {
            ReviewDecisionFailure.Validation =>
                AutonomyReviewOutcome.Failed(AutonomyReviewError.Validation, outcome.Message ?? "The decision is invalid."),
            ReviewDecisionFailure.RunNotFound =>
                AutonomyReviewOutcome.Failed(AutonomyReviewError.TaskNotFound, outcome.Message ?? "The run no longer exists."),
            ReviewDecisionFailure.MergeFailed =>
                AutonomyReviewOutcome.Failed(AutonomyReviewError.MergeFailed, outcome.Message ?? "The merge failed."),
            ReviewDecisionFailure.Conflict =>
                AutonomyReviewOutcome.Failed(AutonomyReviewError.Conflict, outcome.Message ?? "Another decision already won."),
            ReviewDecisionFailure.SessionEnded =>
                AutonomyReviewOutcome.Failed(AutonomyReviewError.SessionEnded, outcome.Message ?? "The autonomy session has ended."),
            ReviewDecisionFailure.ReviewPending =>
                AutonomyReviewOutcome.Failed(AutonomyReviewError.NotEligible, outcome.Message ?? "The reviewer verdict is not recorded yet."),
            ReviewDecisionFailure.InvalidState =>
                AutonomyReviewOutcome.Failed(AutonomyReviewError.NotEligible, outcome.Message ?? "The feature is not in Review."),
            _ => AutonomyReviewOutcome.Failed(AutonomyReviewError.Unexpected, outcome.Message ?? "The decision was not applied.")
        };

    private static string? EligibilityProblem(DecisionContext context)
    {
        if (context.Review is null)
        {
            return "The reviewer verdict is not recorded yet; the controls unlock after review.completed.";
        }

        if (context.Review.Verdict != ReviewVerdict.Approve)
        {
            return "Only a reviewer-approved feature can be decided; this run is retried automatically.";
        }

        if (context.Task!.Status != WorkItemStatus.Review)
        {
            return $"Feature '{context.Task.Title}' is {context.Task.Status}, not Review; the decision was not applied.";
        }

        if (context.Run!.Status != RunStatus.Succeeded)
        {
            return $"Run {context.Run.Id} is {context.Run.Status}, not Succeeded; only a succeeded run can be decided.";
        }

        if (!context.IsLatestRun)
        {
            return "A newer run exists for this feature; only the latest run can be decided.";
        }

        if (string.IsNullOrWhiteSpace(context.Run.CommitSha) ||
            string.IsNullOrWhiteSpace(context.Run.BranchName))
        {
            return "The run has no commit or branch; it cannot be merged or retried from the review page.";
        }

        return null;
    }

    private async Task<DecisionContext?> LoadDecisionContextAsync(
        AtriumDbContext db,
        Guid sessionId,
        Guid taskId,
        Guid expectedRunId,
        CancellationToken cancellationToken)
    {
        var session = await db.AutonomySessions
            .AsNoTracking()
            .Include(row => row.Project)
            .SingleOrDefaultAsync(row => row.Id == sessionId, cancellationToken);
        if (session is null)
        {
            return null;
        }

        var task = await db.TaskItems
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == taskId && row.AutonomySessionId == sessionId, cancellationToken);
        if (task is null)
        {
            return new DecisionContext(session, null, null, null, null, null, true);
        }

        var latest = await db.Runs
            .AsNoTracking()
            .Where(row => row.TaskId == task.Id)
            .OrderByDescending(row => row.Attempt)
            .ThenByDescending(row => row.StartedAt)
            .ThenByDescending(row => row.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (latest is null)
        {
            return new DecisionContext(session, task, null, null, null, null, true);
        }

        // The page rendered one specific run. Deciding a run id that is no longer the latest is a
        // stale action, never an implicit decision on the newer run. Loading the expected run (not
        // just the latest) makes the stale conflict deterministic and leaves the newer run alone.
        var run = latest.Id == expectedRunId
            ? latest
            : await db.Runs
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    row => row.Id == expectedRunId && row.TaskId == task.Id,
                    cancellationToken);

        if (run is null)
        {
            return new DecisionContext(session, task, null, null, null, null, false);
        }

        var approvals = await LoadApprovalsAsync(db, [run.Id], cancellationToken);
        return new DecisionContext(
            session,
            task,
            run,
            LastReview(approvals, run.Id),
            LastReviewDecision(approvals, run.Id),
            LastAutonomyDecision(approvals, run.Id),
            IsLatestRun: run.Id == latest.Id);
    }

    private static async Task<Dictionary<Guid, Run>> LoadLatestRunsAsync(
        AtriumDbContext db,
        IReadOnlyList<TaskItem> tasks,
        CancellationToken cancellationToken)
    {
        if (tasks.Count == 0)
        {
            return [];
        }

        var taskIds = tasks.Select(task => task.Id).ToList();
        var runs = await db.Runs
            .AsNoTracking()
            .Where(run => taskIds.Contains(run.TaskId))
            .OrderByDescending(run => run.Attempt)
            .ThenByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .ToListAsync(cancellationToken);

        return runs
            .GroupBy(run => run.TaskId)
            .ToDictionary(group => group.Key, group => group.First());
    }

    private static async Task<ApprovalSet> LoadApprovalsAsync(
        AtriumDbContext db,
        IReadOnlyList<Guid> runIds,
        CancellationToken cancellationToken)
    {
        if (runIds.Count == 0)
        {
            return ApprovalSet.Empty;
        }

        var approvals = await db.Approvals
            .AsNoTracking()
            .Where(row => runIds.Contains(row.RunId) &&
                          (row.Kind == ReviewSchema.ReviewKind ||
                           row.Kind == ReviewSchema.DecisionKind ||
                           row.Kind == AutonomyReviewSchema.DecisionKind))
            .OrderBy(row => row.CreatedAt)
            .ThenBy(row => row.Id)
            .ToListAsync(cancellationToken);

        return new ApprovalSet(approvals);
    }

    private static ReviewEvidence? LastReview(ApprovalSet approvals, Guid runId) =>
        approvals.ForRun(runId, ReviewSchema.ReviewKind)
            .Select(ReviewEvidence.FromApproval)
            .LastOrDefault(evidence => evidence is not null);

    private static ReviewDecisionEvidence? LastReviewDecision(ApprovalSet approvals, Guid runId) =>
        approvals.ForRun(runId, ReviewSchema.DecisionKind)
            .Select(ReviewDecisionEvidence.FromApproval)
            .LastOrDefault(evidence => evidence is not null);

    private static AutonomyFeatureDecisionView? LastAutonomyDecision(ApprovalSet approvals, Guid runId) =>
        approvals.ForRun(runId, AutonomyReviewSchema.DecisionKind)
            .Select(approval => AutonomyFeatureDecisionView.FromPayload(
                approval.Id,
                approval.PayloadJson,
                approval.CreatedAt))
            .LastOrDefault(evidence => evidence is not null);

    private async Task<IReadOnlyList<ReviewScreenshot>> ListScreenshotsAsync(
        Guid runId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await evidence.ListAsync(runId, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Broken evidence must not hide the feature; the gallery is supplemental.
            logger.LogWarning(ex, "The review evidence for run {RunId} could not be listed.", runId);
            return [];
        }
    }

    private static AutonomyFeatureRisk AssessRisk(Run? run, ReviewEvidence? review)
    {
        if (run is null || run.Status != RunStatus.Succeeded)
        {
            return AutonomyFeatureRisk.High;
        }

        if (review is null || review.Verdict != ReviewVerdict.Approve)
        {
            return AutonomyFeatureRisk.High;
        }

        if (run.VerifyExitCode is not 0)
        {
            return AutonomyFeatureRisk.High;
        }

        if (review.Findings.Any(finding => finding.Severity == ReviewFindingSeverity.Blocker))
        {
            return AutonomyFeatureRisk.High;
        }

        if (review.Findings.Any(finding => finding.Severity == ReviewFindingSeverity.Major) ||
            review.Verify?.ExitCode is not 0)
        {
            return AutonomyFeatureRisk.Medium;
        }

        return AutonomyFeatureRisk.Low;
    }

    private static Recommendation Recommend(
        AutonomyFeatureRisk risk,
        TaskItem task,
        Run? run,
        ReviewEvidence? review,
        ReviewDecisionEvidence? reviewDecision,
        AutonomyFeatureDecisionView? decision)
    {
        if (decision is not null)
        {
            return new Recommendation(
                null,
                $"Already {AutonomyReviewDisplay.DecisionLabel(decision.Decision).ToLowerInvariant()} by {decision.Actor}.");
        }

        if (reviewDecision is not null)
        {
            return new Recommendation(
                null,
                $"A {reviewDecision.Decision.ToString().ToLowerInvariant()} decision is already persisted.");
        }

        if (run is null)
        {
            return new Recommendation(null, "No run exists for this feature yet.");
        }

        if (task.Status != WorkItemStatus.Review)
        {
            return new Recommendation(null, $"The feature is {task.Status}; no review decision is available.");
        }

        if (run.Status != RunStatus.Succeeded)
        {
            return new Recommendation(null, $"The latest run is {run.Status}; only a succeeded run can be decided.");
        }

        if (review is null)
        {
            return new Recommendation(null, "The reviewer verdict is not recorded yet.");
        }

        if (review.Verdict != ReviewVerdict.Approve)
        {
            return new Recommendation(null, "The reviewer did not approve; the task is retried automatically.");
        }

        if (risk == AutonomyFeatureRisk.High &&
            review.Findings.Any(finding => finding.Severity == ReviewFindingSeverity.Blocker))
        {
            return new Recommendation(
                AutonomyDecisionKind.Reject,
                "A blocker finding remains, so rejecting the feature is the safer decision.");
        }

        return risk switch
        {
            AutonomyFeatureRisk.High => new Recommendation(
                AutonomyDecisionKind.RequestChanges,
                "The verify evidence or reviewer findings are not clean; request changes before merging."),
            AutonomyFeatureRisk.Medium => new Recommendation(
                AutonomyDecisionKind.RequestChanges,
                "Non-blocking reviewer findings remain; request changes if they must be fixed before merge."),
            _ => new Recommendation(
                AutonomyDecisionKind.Approve,
                "The reviewer approved, the verify command passed and no blocker or major finding remains.")
        };
    }

    private async Task<bool> ExecuteInTransactionAsync(
        Func<AtriumDbContext, CancellationToken, Task<bool>> step,
        CancellationToken cancellationToken)
    {
        await using var strategyDb = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyDb.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(
            async ct =>
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var commit = await step(db, ct);
                if (commit)
                {
                    await transaction.CommitAsync(CancellationToken.None);
                }
                else
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }

                return commit;
            },
            cancellationToken);
    }

    private async Task EmitSafeAsync(
        Guid runId,
        string type,
        object payload,
        CancellationToken cancellationToken)
    {
        try
        {
            await events.EmitAsync(runId, type, payload, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "The {EventType} event for run {RunId} could not be persisted; the decision approval remains the primary evidence.",
                type,
                runId);
        }
    }

    internal static string Cap(string? value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length <= maxBytes)
        {
            return value;
        }

        var marker = $"\n…[truncated: {bytes.Length} bytes]";
        var budget = Math.Max(0, maxBytes - Encoding.UTF8.GetByteCount(marker));
        var length = Math.Min(budget, bytes.Length);
        while (length > 0 && (bytes[length] & 0xC0) == 0x80)
        {
            length--;
        }

        return Encoding.UTF8.GetString(bytes, 0, length) + marker;
    }

    private sealed record DecisionContext(
        AutonomySession Session,
        TaskItem? Task,
        Run? Run,
        ReviewEvidence? Review,
        ReviewDecisionEvidence? ReviewDecision,
        AutonomyFeatureDecisionView? Decision,
        bool IsLatestRun)
    {
        public Project Project => Session.Project;
    }

    private sealed record Recommendation(AutonomyDecisionKind? Decision, string Reason);

    private sealed class ApprovalSet(IReadOnlyList<Approval> approvals)
    {
        public static ApprovalSet Empty { get; } = new([]);

        public IEnumerable<Approval> ForRun(Guid runId, string kind) =>
            approvals.Where(row => row.RunId == runId && row.Kind == kind);
    }
}
