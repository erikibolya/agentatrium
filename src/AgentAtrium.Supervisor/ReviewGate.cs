using System.Text;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Core.Localization;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Starts one read-only OpenCode reviewer session in the run's retained worktree, parses its
/// structured verdict and stores it as a <c>review</c> approval plus a <c>review.completed</c>
/// event.
/// </summary>
/// <remarks>
/// <para>
/// The reviewer is evidence, not a decision. This class never writes the task status, the run
/// status or an agent row. A malformed verdict, an OpenCode failure, a missing reviewer role or a
/// worktree that the reviewer modified is a typed error with a <see cref="ApprovalStatus.Pending"/>
/// approval; it is never converted into an approval.
/// </para>
/// <para>
/// Read-only intent is enforced in three places: the reviewer role ships with edit/shell denied,
/// the prompt forbids writes, and the gate compares HEAD and the dirty state before and after the
/// session. A changed worktree fails the review instead of trusting the verdict.
/// </para>
/// </remarks>
public sealed class ReviewGate(
    IDbContextFactory<AtriumDbContext> factory,
    IOpenCodeRunApi openCode,
    IWorktreeService worktrees,
    IRunEventSink events,
    IReviewEvidenceStore evidence,
    IWorkerPathMapper workerPaths,
    IOptions<SupervisorOptions> options,
    TimeProvider time,
    ILogger<ReviewGate> logger,
    ILanguageSettingSource? language = null,
    IKnowledgeService? knowledge = null) : IReviewGate
{
    /// <summary>Event written after every reviewer pass, including a typed failure.</summary>
    public const string CompletedEventType = "review.completed";

    internal const int RawOutputCap = 4000;
    internal const int ErrorCap = 2000;
    internal const int VerifyExcerptCap = 2000;

    public Task<ReviewGateResult> ReviewAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        return ReviewCoreAsync(outcome, claim.TaskId, cancellationToken);
    }

    public Task<ReviewGateResult> ReviewAsync(
        RunOutcome outcome,
        Guid taskId,
        CancellationToken cancellationToken = default) =>
        ReviewCoreAsync(outcome, taskId, cancellationToken);

    private async Task<ReviewGateResult> ReviewCoreAsync(
        RunOutcome outcome,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        if (!outcome.Succeeded || outcome.RunId is not { } runId)
        {
            return ReviewGateResult.Skipped;
        }

        var context = await LoadContextAsync(runId, taskId, cancellationToken);
        if (context is null)
        {
            logger.LogWarning(
                "Run {RunId} for task {TaskId} no longer exists; the reviewer gate was skipped.",
                runId,
                taskId);
            return ReviewGateResult.Skipped;
        }

        if (context.ExistingApproval is { } existing)
        {
            if (!ShouldRetryInfrastructureFailure(context, existing))
            {
                return MapExisting(existing);
            }

            logger.LogInformation(
                "Retrying the reviewer for run {RunId} after {Failures} of {MaxFailures} infrastructure failures.",
                context.Run.Id,
                context.Task.InfrastructureAttempts,
                options.Value.MaxInfrastructureFailures);
        }

        var failure = ValidateContext(context);
        if (failure is not null)
        {
            return await RecordErrorAsync(
                context,
                failure.Value.Code,
                failure.Value.Message,
                sessionId: null,
                directory: null,
                cost: 0m,
                tokens: 0,
                rawOutput: null,
                cancellationToken);
        }

        var reviewerRole = context.ReviewerRole!;
        if (!OpenCodeModelRefParser.TryParse(reviewerRole.Model, out var model, out var modelError))
        {
            return await RecordErrorAsync(
                context,
                "ReviewerModelInvalid",
                $"The reviewer role '{reviewerRole.Name}' has an invalid model: {modelError}",
                sessionId: null,
                directory: null,
                cost: 0m,
                tokens: 0,
                rawOutput: null,
                cancellationToken);
        }

        var handle = new WorktreeHandle(
            context.Run.WorktreePath!,
            context.Run.BranchName!,
            context.Project.DefaultBranch,
            context.Run.WorkerId);

        string headBefore;
        try
        {
            if (await worktrees.IsDirtyAsync(handle, cancellationToken))
            {
                return await RecordErrorAsync(
                    context,
                    "WorktreeDirty",
                    "The run worktree has uncommitted changes; the reviewer was not started.",
                    sessionId: null,
                    directory: null,
                    cost: 0m,
                    tokens: 0,
                    rawOutput: null,
                    cancellationToken);
            }

            headBefore = await worktrees.ResolveHeadAsync(handle, cancellationToken);
        }
        catch (WorktreeException ex)
        {
            return await RecordErrorAsync(
                context,
                "WorktreeUnavailable",
                "The run worktree could not be inspected: " + ex.Message,
                sessionId: null,
                directory: null,
                cost: 0m,
                tokens: 0,
                rawOutput: null,
                cancellationToken);
        }

        if (!string.Equals(headBefore, context.Run.CommitSha, StringComparison.OrdinalIgnoreCase))
        {
            return await RecordErrorAsync(
                context,
                "CommitMismatch",
                $"The worktree HEAD '{headBefore}' is not the run commit '{context.Run.CommitSha}'. The review artifact is stale.",
                sessionId: null,
                directory: null,
                cost: 0m,
                tokens: 0,
                rawOutput: null,
                cancellationToken);
        }

        // Copy the builder's ignored visual evidence before the reviewer session. A capture failure
        // is never allowed to invalidate an otherwise valid review; it becomes a visible notice.
        string? evidenceWarning = null;
        try
        {
            var capture = await evidence.CaptureAsync(context.Run, CancellationToken.None);
            evidenceWarning = capture.Warning;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            evidenceWarning = "The run's visual evidence could not be captured: " + ex.Message;
            logger.LogWarning(ex, "Visual evidence for run {RunId} could not be captured.", context.Run.Id);
        }

        var prompt = await RenderPromptAsync(context, cancellationToken);
        var title = "Review: " + context.Task.Title;

        OpenCodeCreatedSession created;
        try
        {
            created = await openCode.CreateSessionAsync(
                handle.Path,
                title,
                OpenCodeSessionKind.Review,
                cancellationToken);
        }
        catch (OpenCodeException ex) when (IsInfrastructureFailure(ex))
        {
            return await RecordErrorAsync(
                context,
                ReviewErrorCodes.InfrastructureFailed,
                "The worker or OpenCode lane could not create the reviewer session: " + ex.Message,
                sessionId: null,
                directory: null,
                cost: 0m,
                tokens: 0,
                rawOutput: null,
                cancellationToken);
        }
        catch (OpenCodeException ex)
        {
            return await RecordErrorAsync(
                context,
                "ReviewSessionFailed",
                "OpenCode could not create the reviewer session: " + ex.Message,
                sessionId: null,
                directory: null,
                cost: 0m,
                tokens: 0,
                rawOutput: null,
                cancellationToken);
        }

        if (!WorktreePathComparer.AreEquivalent(handle.Path, created.Directory))
        {
            await InterruptQuietlyAsync(created.Id);
            return await RecordErrorAsync(
                context,
                "ReviewSessionDirectory",
                $"OpenCode created reviewer session '{created.Id}' in '{created.Directory}' instead of the worktree '{handle.Path}'.",
                sessionId: created.Id,
                directory: created.Directory,
                cost: 0m,
                tokens: 0,
                rawOutput: null,
                cancellationToken);
        }

        try
        {
            await openCode.SetAgentAsync(created.Id, reviewerRole.AgentName, model, cancellationToken);
            await openCode.PromptAsync(created.Id, prompt, cancellationToken);
        }
        catch (OpenCodeException ex) when (IsInfrastructureFailure(ex))
        {
            await InterruptQuietlyAsync(created.Id);
            return await RecordErrorAsync(
                context,
                ReviewErrorCodes.InfrastructureFailed,
                "The worker or OpenCode lane could not start the reviewer prompt: " + ex.Message,
                sessionId: created.Id,
                directory: created.Directory,
                cost: 0m,
                tokens: 0,
                rawOutput: null,
                cancellationToken);
        }
        catch (OpenCodeException ex)
        {
            await InterruptQuietlyAsync(created.Id);
            return await RecordErrorAsync(
                context,
                "ReviewPromptFailed",
                "OpenCode could not start the reviewer prompt: " + ex.Message,
                sessionId: created.Id,
                directory: created.Directory,
                cost: 0m,
                tokens: 0,
                rawOutput: null,
                cancellationToken);
        }

        var timeout = TimeSpan.FromSeconds(options.Value.ReviewTimeoutSeconds);
        using var waitTimeout = new CancellationTokenSource(timeout);
        using var waitToken = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            waitTimeout.Token);

        var timedOut = false;
        OpenCodeException? waitFailure = null;

        try
        {
            await openCode.WaitAsync(
                created.Id,
                time.GetUtcNow() + timeout + TimeSpan.FromMinutes(5),
                waitToken.Token);
        }
        catch (OpenCodeTimeoutException)
        {
            timedOut = true;
        }
        catch (OperationCanceledException) when (
            waitTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await InterruptQuietlyAsync(created.Id);
            throw;
        }
        catch (OpenCodeException ex)
        {
            waitFailure = ex;
        }

        if (timedOut || waitFailure is not null)
        {
            await InterruptQuietlyAsync(created.Id);
            return await RecordErrorAsync(
                context,
                timedOut ? ReviewErrorCodes.Timeout : ReviewErrorCodes.OpenCodeFailed,
                timedOut
                    ? $"The reviewer did not become idle within {options.Value.ReviewTimeoutSeconds} seconds."
                    : "OpenCode stopped responding while the reviewer was running: " + waitFailure!.Message,
                sessionId: created.Id,
                directory: created.Directory,
                cost: 0m,
                tokens: 0,
                rawOutput: null,
                cancellationToken);
        }

        OpenCodeMessages? messages;
        OpenCodeStats? stats;
        try
        {
            messages = await openCode.GetMessagesAsync(created.Id, cancellationToken);
            stats = await openCode.GetStatsAsync(created.Id, cancellationToken);
        }
        catch (OpenCodeException ex)
        {
            return await RecordErrorAsync(
                context,
                ReviewErrorCodes.EvidenceFailed,
                "The reviewer result could not be collected: " + ex.Message,
                sessionId: created.Id,
                directory: created.Directory,
                cost: 0m,
                tokens: 0,
                rawOutput: null,
                cancellationToken);
        }

        var openCodeFailure = DescribeOpenCodeFailure(messages, stats);
        if (openCodeFailure is not null)
        {
            return await RecordErrorAsync(
                context,
                "ReviewOpenCodeFailed",
                openCodeFailure,
                sessionId: created.Id,
                directory: created.Directory,
                cost: stats?.Cost ?? 0m,
                tokens: stats?.Tokens ?? 0,
                rawOutput: Cap(messages?.Summary, RawOutputCap),
                cancellationToken);
        }

        // Read-only intent is checked against the real checkout, not the model's word. A reviewer
        // that edited or committed anything invalidates the verdict.
        try
        {
            var headAfter = await worktrees.ResolveHeadAsync(handle, CancellationToken.None);
            var dirtyAfter = await worktrees.IsDirtyAsync(handle, CancellationToken.None);
            if (dirtyAfter ||
                !string.Equals(headAfter, headBefore, StringComparison.OrdinalIgnoreCase))
            {
                return await RecordErrorAsync(
                    context,
                    "ReviewerModifiedWorktree",
                    "The reviewer changed the worktree or its HEAD; the verdict is not trusted and no approval was recorded.",
                    sessionId: created.Id,
                    directory: created.Directory,
                    cost: stats?.Cost ?? 0m,
                    tokens: stats?.Tokens ?? 0,
                    rawOutput: Cap(messages?.Summary, RawOutputCap),
                    cancellationToken);
            }
        }
        catch (WorktreeException ex)
        {
            return await RecordErrorAsync(
                context,
                "WorktreeUnavailable",
                "The worktree could not be checked after the reviewer ran: " + ex.Message,
                sessionId: created.Id,
                directory: created.Directory,
                cost: stats?.Cost ?? 0m,
                tokens: stats?.Tokens ?? 0,
                rawOutput: Cap(messages?.Summary, RawOutputCap),
                cancellationToken);
        }

        var parsed = ReviewVerdictParser.Parse(messages?.Summary);
        if (!parsed.Succeeded)
        {
            return await RecordErrorAsync(
                context,
                parsed.ErrorCode ?? "MalformedVerdict",
                parsed.Error ?? "The reviewer output was not a valid verdict.",
                sessionId: created.Id,
                directory: created.Directory,
                cost: stats?.Cost ?? 0m,
                tokens: stats?.Tokens ?? 0,
                rawOutput: Cap(messages?.Summary, RawOutputCap),
                cancellationToken);
        }

        var verdict = parsed.Result!;
        var now = time.GetUtcNow();
        var payload = new ReviewApprovalPayload
        {
            TaskId = context.Task.Id,
            RunId = context.Run.Id,
            Attempt = context.Run.Attempt,
            Verdict = verdict.Verdict,
            Summary = verdict.Summary,
            Findings = verdict.Findings,
            Feedback = verdict.Feedback,
            Reviewer = new ReviewReviewerInfo
            {
                RoleName = reviewerRole.Name,
                AgentName = reviewerRole.AgentName,
                Model = reviewerRole.Model,
                SessionId = created.Id,
                Directory = created.Directory,
                ReadOnly = true
            },
            CommitSha = context.Run.CommitSha,
            BranchName = context.Run.BranchName,
            WorktreePath = context.Run.WorktreePath,
            DiffStat = context.Run.DiffStat,
            Verify = new ReviewVerifyEvidence(
                context.Run.VerifyCommand,
                context.Run.VerifyExitCode,
                context.Run.VerifyDurationMs,
                Cap(context.Run.VerifyStdout, VerifyExcerptCap),
                Cap(context.Run.VerifyStderr, VerifyExcerptCap)),
            EvidenceNotice = evidenceWarning,
            CreatedAt = now,
            CostUsd = stats?.Cost ?? 0m,
            Tokens = stats?.Tokens ?? 0
        };

        var approval = new Approval
        {
            RunId = context.Run.Id,
            Kind = ReviewSchema.ReviewKind,
            PayloadJson = ReviewJson.Serialize(payload),
            Status = verdict.Verdict == ReviewVerdict.Approve
                ? ApprovalStatus.Approved
                : ApprovalStatus.Rejected,
            CreatedAt = now,
            DecidedAt = now
        };

        await PersistReviewCostAsync(
            context.Run.Id,
            created.Id,
            payload.CostUsd,
            payload.Tokens,
            CancellationToken.None);

        await using (var db = await factory.CreateDbContextAsync(CancellationToken.None))
        {
            db.Approvals.Add(approval);
            await db.SaveChangesAsync(CancellationToken.None);
        }

        await EmitCompletedAsync(context, approval.Id, payload, cancellationToken);

        logger.LogInformation(
            "Reviewer {Reviewer} returned {Verdict} for run {RunId} (task {TaskId}) with {FindingCount} finding(s); the task stays in Review.",
            reviewerRole.AgentName,
            verdict.Verdict,
            context.Run.Id,
            context.Task.Id,
            verdict.Findings.Count);

        return new ReviewGateResult(
            verdict.Verdict == ReviewVerdict.Approve ? ReviewGateOutcome.Approved : ReviewGateOutcome.Rejected,
            approval.Id,
            verdict,
            null,
            null,
            verdict.Summary);
    }

    private async Task<GateContext?> LoadContextAsync(
        Guid runId,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var run = await db.Runs
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == runId, cancellationToken);
        if (run is null || run.TaskId != taskId)
        {
            return null;
        }

        var task = await db.TaskItems
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == run.TaskId, cancellationToken);
        if (task is null)
        {
            return null;
        }

        var project = await db.Projects
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == task.ProjectId, cancellationToken);
        if (project is null)
        {
            return null;
        }

        var existing = await db.Approvals
            .AsNoTracking()
            .Where(row => row.RunId == runId && row.Kind == ReviewSchema.ReviewKind)
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var hasDecision = await db.Approvals
            .AsNoTracking()
            .AnyAsync(
                row => row.RunId == runId && row.Kind == ReviewSchema.DecisionKind,
                cancellationToken);

        var roles = await db.Roles
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var reviewerName = string.IsNullOrWhiteSpace(project.ReviewerRoleName)
            ? options.Value.ReviewerRoleName
            : project.ReviewerRoleName.Trim();
        var reviewerRole = roles.FirstOrDefault(role =>
            string.Equals(role.Name, reviewerName, StringComparison.OrdinalIgnoreCase));

        // A project row from before the settings migration has the default name "Reviewer".
        // Deployments and tests may have renamed the role through Supervisor:ReviewerRoleName;
        // fall back to that configured name when the project-specific one does not exist.
        if (reviewerRole is null &&
            !string.Equals(reviewerName, options.Value.ReviewerRoleName, StringComparison.OrdinalIgnoreCase))
        {
            reviewerRole = roles.FirstOrDefault(role =>
                string.Equals(role.Name, options.Value.ReviewerRoleName, StringComparison.OrdinalIgnoreCase));
            if (reviewerRole is not null)
            {
                reviewerName = reviewerRole.Name;
            }
        }

        return new GateContext(
            run,
            task,
            project,
            reviewerRole,
            existing,
            reviewerName,
            hasDecision);
    }

    private static (string Code, string Message)? ValidateContext(GateContext context)
    {
        if (string.IsNullOrWhiteSpace(context.Run.WorktreePath))
        {
            return ("WorktreeMissing", "The run has no retained worktree to review.");
        }

        if (string.IsNullOrWhiteSpace(context.Run.BranchName))
        {
            return ("BranchMissing", "The run has no branch to review or merge.");
        }

        if (string.IsNullOrWhiteSpace(context.Run.CommitSha))
        {
            return ("CommitMissing", "The run has no commit to review.");
        }

        if (context.ReviewerRole is null)
        {
            return (
                "ReviewerRoleMissing",
                $"No role named '{context.ReviewerRoleName}' exists; the reviewer session was not started.");
        }

        if (string.IsNullOrWhiteSpace(context.ReviewerRole.AgentName))
        {
            return (
                "ReviewerRoleInvalid",
                $"The reviewer role '{context.ReviewerRole.Name}' has no AgentName; OpenCode cannot select a reviewer.");
        }

        return null;
    }

    private bool ShouldRetryInfrastructureFailure(GateContext context, Approval existing)
    {
        if (context.HasDecision || context.Task.Status != WorkItemStatus.Review)
        {
            return false;
        }

        var maximum = Math.Max(1, options.Value.MaxInfrastructureFailures);
        if (context.Task.InfrastructureAttempts >= maximum)
        {
            return false;
        }

        var payload = ReviewJson.Deserialize<ReviewApprovalPayload>(existing.PayloadJson);
        return payload is { Verdict: ReviewVerdict.Error } &&
               ReviewErrorCodes.IsInfrastructure(payload.ErrorCode);
    }

    private static bool IsInfrastructureFailure(OpenCodeException exception) =>
        exception is OpenCodeUnavailableException or OpenCodeTimeoutException;

    private ReviewGateResult MapExisting(Approval existing)
    {
        var payload = ReviewJson.Deserialize<ReviewApprovalPayload>(existing.PayloadJson);
        if (payload is null)
        {
            return new ReviewGateResult(
                ReviewGateOutcome.Error,
                existing.Id,
                null,
                "MalformedApprovalPayload",
                "An existing review approval could not be parsed; no second reviewer session was started.",
                null);
        }

        var outcome = payload.Verdict switch
        {
            ReviewVerdict.Approve => ReviewGateOutcome.Approved,
            ReviewVerdict.Reject => ReviewGateOutcome.Rejected,
            _ => ReviewGateOutcome.Error
        };

        var verdict = new ReviewVerdictResult(
            payload.Verdict,
            payload.Summary,
            payload.Findings,
            payload.Feedback);

        return new ReviewGateResult(
            outcome,
            existing.Id,
            payload.Verdict == ReviewVerdict.Error ? null : verdict,
            payload.ErrorCode,
            payload.Error,
            payload.Summary);
    }

    private async Task<ReviewGateResult> RecordErrorAsync(
        GateContext context,
        string code,
        string message,
        string? sessionId,
        string? directory,
        decimal cost,
        long tokens,
        string? rawOutput,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var cappedMessage = Cap(message, ErrorCap) ?? "The reviewer failed without a message.";

        await PersistReviewCostQuietlyAsync(
            context.Run.Id,
            sessionId,
            cost,
            tokens,
            CancellationToken.None);

        var payload = new ReviewApprovalPayload
        {
            TaskId = context.Task.Id,
            RunId = context.Run.Id,
            Attempt = context.Run.Attempt,
            Verdict = ReviewVerdict.Error,
            Summary = "The reviewer could not produce a verdict.",
            Findings = [],
            Feedback = string.Empty,
            Reviewer = new ReviewReviewerInfo
            {
                RoleName = context.ReviewerRole?.Name ?? context.ReviewerRoleName,
                AgentName = context.ReviewerRole?.AgentName ?? string.Empty,
                Model = context.ReviewerRole?.Model,
                SessionId = sessionId,
                Directory = directory,
                ReadOnly = true
            },
            CommitSha = context.Run.CommitSha,
            BranchName = context.Run.BranchName,
            WorktreePath = context.Run.WorktreePath,
            DiffStat = context.Run.DiffStat,
            Verify = new ReviewVerifyEvidence(
                context.Run.VerifyCommand,
                context.Run.VerifyExitCode,
                context.Run.VerifyDurationMs,
                Cap(context.Run.VerifyStdout, VerifyExcerptCap),
                Cap(context.Run.VerifyStderr, VerifyExcerptCap)),
            ErrorCode = code,
            Error = cappedMessage,
            RawOutput = rawOutput,
            CreatedAt = now,
            CostUsd = cost,
            Tokens = tokens
        };

        var approval = new Approval
        {
            RunId = context.Run.Id,
            Kind = ReviewSchema.ReviewKind,
            PayloadJson = ReviewJson.Serialize(payload),
            Status = ApprovalStatus.Pending,
            CreatedAt = now,
            DecidedAt = null
        };

        try
        {
            await using var db = await factory.CreateDbContextAsync(CancellationToken.None);
            db.Approvals.Add(approval);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(
                ex,
                "The reviewer error for run {RunId} could not be persisted; task {TaskId} stays in Review with no review evidence.",
                context.Run.Id,
                context.Task.Id);

            return new ReviewGateResult(
                ReviewGateOutcome.Error,
                null,
                null,
                code,
                cappedMessage,
                null);
        }

        await EmitCompletedAsync(context, approval.Id, payload, cancellationToken);

        logger.LogWarning(
            "Reviewer gate for run {RunId} (task {TaskId}) failed with {Code}: {Message}",
            context.Run.Id,
            context.Task.Id,
            code,
            cappedMessage);

        return new ReviewGateResult(
            ReviewGateOutcome.Error,
            approval.Id,
            null,
            code,
            cappedMessage,
            null);
    }

    /// <summary>
    /// Records one reviewer session's cost on the run and in the per-session ledger. The ledger's
    /// unique <c>(RunId, SessionId)</c> key makes repeated writes for the same session no-ops, while
    /// distinct reviewer attempts (for example an infrastructure retry) accumulate. The approval
    /// payload keeps its own cost evidence; this write is what the budget gates read.
    /// </summary>
    private async Task PersistReviewCostAsync(
        Guid runId,
        string? sessionId,
        decimal costUsd,
        long tokens,
        CancellationToken cancellationToken)
    {
        if (costUsd <= 0m || string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var entryId = Guid.NewGuid();
        var createdAt = time.GetUtcNow();

        // One statement, so the ledger insert and the run total cannot disagree. ON CONFLICT makes
        // a repeat for the same reviewer session add nothing; the guarded UPDATE adds the inserted
        // cost exactly once.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            WITH inserted AS (
                INSERT INTO "RunReviewCosts" ("Id", "RunId", "SessionId", "CostUsd", "Tokens", "CreatedAt")
                VALUES ({entryId}, {runId}, {sessionId}, {costUsd}, {tokens}, {createdAt})
                ON CONFLICT ("RunId", "SessionId") DO NOTHING
                RETURNING "CostUsd"
            )
            UPDATE "Runs"
            SET "ReviewCostUsd" = "ReviewCostUsd" + COALESCE((SELECT "CostUsd" FROM inserted), 0)
            WHERE "Id" = {runId};
            """,
            cancellationToken);
    }

    private async Task PersistReviewCostQuietlyAsync(
        Guid runId,
        string? sessionId,
        decimal costUsd,
        long tokens,
        CancellationToken cancellationToken)
    {
        try
        {
            await PersistReviewCostAsync(runId, sessionId, costUsd, tokens, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The approval row is the reviewer evidence and must still be written when the cost
            // ledger write fails; the failure is visible in the log instead of hidden.
            logger.LogError(
                ex,
                "The reviewer cost for run {RunId} session {SessionId} could not be persisted.",
                runId,
                sessionId);
        }
    }

    private async Task EmitCompletedAsync(
        GateContext context,
        Guid approvalId,
        ReviewApprovalPayload payload,
        CancellationToken cancellationToken)
    {
        try
        {
            await events.EmitAsync(
                context.Run.Id,
                CompletedEventType,
                new
                {
                    taskId = context.Task.Id,
                    runId = context.Run.Id,
                    approvalId,
                    verdict = payload.Verdict.ToString(),
                    summary = payload.Summary,
                    findings = payload.Findings.Count,
                    errorCode = payload.ErrorCode,
                    error = payload.Error,
                    evidenceNotice = payload.EvidenceNotice,
                    reviewer = payload.Reviewer.AgentName,
                    sessionId = payload.Reviewer.SessionId,
                    commitSha = payload.CommitSha
                },
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "review.completed for run {RunId} could not be persisted; the approval row remains the primary evidence.",
                context.Run.Id);
        }
    }

    private async Task<string> RenderPromptAsync(
        GateContext context,
        CancellationToken cancellationToken)
    {
        var worktree = context.Run.WorktreePath!;
        var evidence = ReviewEvidenceLimits.EvidencePathUnder(worktree);
        var promptWorktree = await workerPaths.MapAsync(context.Run.WorkerId, worktree, cancellationToken);
        var promptRepository = await workerPaths.MapAsync(
            context.Run.WorkerId,
            context.Project.RepoPath,
            cancellationToken);
        var promptEvidence = await workerPaths.MapAsync(context.Run.WorkerId, evidence, cancellationToken);

        string? outputLanguage = null;
        try
        {
            outputLanguage = await (language ?? EnglishLanguageSettingSource.Instance)
                .GetLanguageAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "The persisted output language could not be read; the reviewer prompt falls back to English.");
        }

        return ReviewPromptRenderer.Render(new ReviewPromptInput
        {
            ProjectName = context.Project.Name,
            RepositoryPath = promptRepository,
            BaseBranch = context.Project.DefaultBranch,
            WorktreePath = promptWorktree,
            EvidencePath = promptEvidence,
            TaskTitle = context.Task.Title,
            TaskDescription = context.Task.Description,
            AcceptanceCriteria = context.Task.AcceptanceCriteria,
            Attempt = context.Run.Attempt,
            CommitSha = context.Run.CommitSha,
            KnowledgeContext = await LoadKnowledgeAsync(context, cancellationToken),
            BranchName = context.Run.BranchName,
            DiffStat = context.Run.DiffStat,
            RunSummary = context.Run.Summary,
            VerifyCommand = context.Run.VerifyCommand,
            VerifyExitCode = context.Run.VerifyExitCode,
            VerifyDurationMs = context.Run.VerifyDurationMs,
            VerifyStdout = context.Run.VerifyStdout,
            VerifyStderr = context.Run.VerifyStderr,
            OutputLanguage = outputLanguage
        });
    }

    /// <summary>
    /// Reads the reviewer's bounded knowledge block and persists its citations. A read or write
    /// failure is logged and never blocks the review; the reviewer prompt is evidence-based anyway.
    /// </summary>
    private async Task<string?> LoadKnowledgeAsync(GateContext context, CancellationToken cancellationToken)
    {
        if (knowledge is null)
        {
            return null;
        }

        try
        {
            var block = await knowledge.BuildPromptContextAsync(
                context.Project.Id,
                context.ReviewerRole?.Id,
                cancellationToken);
            if (!block.HasContent)
            {
                return null;
            }

            await knowledge.RecordCitationsAsync(context.Run.Id, context.Project.Id, block, cancellationToken);
            return block.Text;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "Reviewer knowledge for run {RunId} could not be read; the review continues without it.",
                context.Run.Id);
            return null;
        }
    }

    private static string? DescribeOpenCodeFailure(OpenCodeMessages? messages, OpenCodeStats? stats)
    {
        if (messages is null)
        {
            return "OpenCode messages were not collected for the reviewer session.";
        }

        var idle = messages.Messages
            .LastOrDefault(message => string.Equals(message.Type, "idle", StringComparison.Ordinal));
        if (idle is null)
        {
            return "The reviewer session became idle without an idle message; success cannot be proven.";
        }

        if (idle.Error is not null)
        {
            return $"The reviewer idle error {idle.Error.Type}: {idle.Error.Message}";
        }

        if (!string.Equals(idle.Outcome, "succeeded", StringComparison.Ordinal))
        {
            return $"The reviewer idle outcome was '{idle.Outcome ?? "(missing)"}'.";
        }

        if (stats?.Session.Outcome is "failed" or "interrupted")
        {
            return $"The reviewer session outcome was '{stats.Session.Outcome}'.";
        }

        return null;
    }

    private async Task InterruptQuietlyAsync(string sessionId)
    {
        try
        {
            await openCode.InterruptAsync(sessionId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is OpenCodeException or OperationCanceledException)
        {
            logger.LogDebug(ex, "The reviewer session {SessionId} could not be interrupted.", sessionId);
        }
    }

    internal static string? Cap(string? value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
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

    private sealed record GateContext(
        Run Run,
        TaskItem Task,
        Project Project,
        Role? ReviewerRole,
        Approval? ExistingApproval,
        string ReviewerRoleName,
        bool HasDecision = false);
}
