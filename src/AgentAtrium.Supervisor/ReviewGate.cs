using System.Text;
using AgentAtrium.Core.Design;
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
    IKnowledgeService? knowledge = null,
    IDesignHandoffService? designHandoff = null,
    IKnowledgeProposalExtractor? knowledgeExtractor = null,
    IKnowledgeAutoCurator? knowledgeAutoCurator = null) : IReviewGate
{
    /// <summary>Event written after every reviewer pass, including a typed failure.</summary>
    public const string CompletedEventType = "review.completed";

    internal const int RawOutputCap = 4000;
    internal const int ErrorCap = 2000;
    internal const int VerifyExcerptCap = 2000;

    private readonly ReviewAttemptStore _attempts = new(factory, options, time);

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

        // A design task never runs the code reviewer. Its review is the human design decision in
        // the studio; the executor leaves the task in Review and the design branch is retained.
        // An audit task is read-only and never enters Review; if a legacy row did, the reviewer must
        // still not run over a report that has no code change.
        if (context.Task.Kind is TaskKind.DesignStudy or TaskKind.Audit)
        {
            logger.LogInformation(
                "Run {RunId} task {TaskId} is {Kind}; the code reviewer was not started.",
                runId,
                taskId,
                context.Task.Kind);
            return ReviewGateResult.Skipped;
        }

        if (context.ExistingApproval is { } existing)
        {
            if (!ShouldRetryInfrastructureFailure(context, existing))
            {
                // The approval is the terminal evidence for this run. An attempt that crashed
                // between the approval insert and its own completion is closed here so it cannot
                // keep the run's active reviewer slot.
                var payload = ReviewJson.Deserialize<ReviewApprovalPayload>(existing.PayloadJson);
                await CloseActiveAttemptsQuietlyAsync(
                    context.Run.Id,
                    payload is { Verdict: ReviewVerdict.Error }
                        ? ReviewAttemptStatus.Failed
                        : ReviewAttemptStatus.Completed);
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
                ReviewErrorCodes.ReviewerModelInvalid,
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

        // An implementation task that came from an approved design must not keep the Design Lab
        // wrapper or the unselected variants. The committed tree is the final artifact: the
        // deletion of the design base files is allowed, but any remaining Design Lab file is a
        // deterministic contract violation independent of the model verdict.
        if (context.Task.SourceDesignStudyId is not null)
        {
            bool stillContainsDesignLab;
            try
            {
                stillContainsDesignLab = await worktrees.HeadContainsPathAsync(
                    handle,
                    DesignStudioLayout.DesignLabRoot,
                    cancellationToken);
            }
            catch (WorktreeException ex)
            {
                return await RecordErrorAsync(
                    context,
                    "WorktreeUnavailable",
                    "The final implemented tree could not be checked for Design Lab files: " + ex.Message,
                    sessionId: null,
                    directory: null,
                    cost: 0m,
                    tokens: 0,
                    rawOutput: null,
                    cancellationToken);
            }

            if (stillContainsDesignLab)
            {
                return await RecordDesignLabRejectionAsync(context, cancellationToken);
            }
        }

        // The durable attempt is claimed before any session is created or any expensive evidence
        // is captured. The unique active-claim index is the fence against a second app process;
        // an expired claim is taken over in place so its recorded session can be resumed.
        var claim = await _attempts.TryClaimAsync(context.Run, cancellationToken);
        if (!claim.Acquired)
        {
            logger.LogInformation(
                "Another reviewer attempt owns run {RunId} for task {TaskId}; no second session was created.",
                context.Run.Id,
                context.Task.Id);
            return ReviewGateResult.InProgress(
                $"Another reviewer attempt currently owns run {context.Run.Id}; no second session was created.");
        }

        if (claim.CanResume)
        {
            return await ResumeReviewerAsync(
                context,
                handle,
                reviewerRole,
                claim,
                cancellationToken);
        }

        return await StartReviewerAsync(
            context,
            handle,
            reviewerRole,
            model!,
            claim,
            headBefore,
            cancellationToken);
    }

    /// <summary>
    /// Starts the reviewer session for a fresh durable attempt. The session id is persisted before
    /// the prompt, so a crash at any later point leaves enough evidence to resume or interrupt the
    /// session instead of creating a duplicate.
    /// </summary>
    private async Task<ReviewGateResult> StartReviewerAsync(
        GateContext context,
        WorktreeHandle handle,
        Role reviewerRole,
        OpenCodeModelRef model,
        ReviewAttemptClaim claim,
        string headBefore,
        CancellationToken cancellationToken)
    {
        var owned = claim;
        try
        {
            // Copy the builder's ignored visual evidence before the reviewer session. A capture
            // failure is never allowed to invalidate an otherwise valid review; it becomes a
            // visible notice.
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

            // Evidence capture and prompt rendering can be slow. Confirm the claim (and renew the
            // lease) immediately before creating the session so a takeover during that work cannot
            // let two processes create a reviewer.
            if (!await TryKeepClaimAsync(claim))
            {
                return ReviewGateResult.ClaimLost(
                    $"The reviewer claim for run {context.Run.Id} was lost before the session was created.");
            }

            OpenCodeCreatedSession created;
            try
            {
                created = await WithLeaseRenewalAsync(
                    claim,
                    openCode.CreateSessionAsync(
                        handle.Path,
                        title,
                        OpenCodeSessionKind.Review,
                        cancellationToken),
                    cancellationToken);
            }
            catch (OpenCodeException ex) when (IsInfrastructureFailure(ex))
            {
                return await RecordAttemptErrorAsync(
                    context,
                    ReviewErrorCodes.InfrastructureFailed,
                    "The worker or OpenCode lane could not create the reviewer session: " + ex.Message,
                    sessionId: null,
                    directory: null,
                    cost: 0m,
                    tokens: 0,
                    rawOutput: null,
                    claim,
                    cancellationToken);
            }
            catch (OpenCodeException ex)
            {
                return await RecordAttemptErrorAsync(
                    context,
                    "ReviewSessionFailed",
                    "OpenCode could not create the reviewer session: " + ex.Message,
                    sessionId: null,
                    directory: null,
                    cost: 0m,
                    tokens: 0,
                    rawOutput: null,
                    claim,
                    cancellationToken);
            }

            if (!WorktreePathComparer.AreEquivalent(handle.Path, created.Directory))
            {
                await InterruptQuietlyAsync(created.Id);
                return await RecordAttemptErrorAsync(
                    context,
                    "ReviewSessionDirectory",
                    $"OpenCode created reviewer session '{created.Id}' in '{created.Directory}' instead of the worktree '{handle.Path}'.",
                    sessionId: created.Id,
                    directory: created.Directory,
                    cost: 0m,
                    tokens: 0,
                    rawOutput: null,
                    claim,
                    cancellationToken);
            }

            if (!await _attempts.AttachSessionAsync(
                    claim,
                    created.Id,
                    created.Directory,
                    cancellationToken))
            {
                // Another process took the claim while the session was created. Interrupt the
                // orphan this caller produced; the new owner owns the durable attempt.
                await InterruptQuietlyAsync(created.Id);
                return ReviewGateResult.ClaimLost(
                    $"The reviewer claim for run {context.Run.Id} was lost before the session was recorded.");
            }

            owned = claim with { SessionId = created.Id, Directory = created.Directory };

            try
            {
                await WithLeaseRenewalAsync(
                    owned,
                    openCode.SetAgentAsync(created.Id, reviewerRole.AgentName, model, cancellationToken),
                    cancellationToken);
                await WithLeaseRenewalAsync(
                    owned,
                    openCode.PromptAsync(created.Id, prompt, cancellationToken),
                    cancellationToken);
            }
            catch (OpenCodeException ex) when (IsInfrastructureFailure(ex))
            {
                await InterruptQuietlyAsync(created.Id);
                return await RecordAttemptErrorAsync(
                    context,
                    ReviewErrorCodes.InfrastructureFailed,
                    "The worker or OpenCode lane could not start the reviewer prompt: " + ex.Message,
                    sessionId: created.Id,
                    directory: created.Directory,
                    cost: 0m,
                    tokens: 0,
                    rawOutput: null,
                    owned,
                    cancellationToken);
            }
            catch (OpenCodeException ex)
            {
                await InterruptQuietlyAsync(created.Id);
                return await RecordAttemptErrorAsync(
                    context,
                    "ReviewPromptFailed",
                    "OpenCode could not start the reviewer prompt: " + ex.Message,
                    sessionId: created.Id,
                    directory: created.Directory,
                    cost: 0m,
                    tokens: 0,
                    rawOutput: null,
                    owned,
                    cancellationToken);
            }

            return await WaitAndCollectAsync(
                context,
                handle,
                reviewerRole,
                owned,
                created.Id,
                created.Directory,
                headBefore,
                evidenceWarning,
                resumed: false,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // A graceful shutdown must not leave an idle-forever attempt behind: interrupt the
            // session when there is one and close the claim so the next tick starts fresh.
            if (owned.SessionId is { } sessionId)
            {
                await InterruptQuietlyAsync(sessionId);
            }

            await CompleteAttemptQuietlyAsync(owned, ReviewAttemptStatus.Interrupted);
            throw;
        }
    }

    /// <summary>
    /// Resumes the recorded reviewer session after a crash or a reclaimed lease. The prompt was
    /// already sent by the previous owner, so this waits for the same session, collects its
    /// evidence and writes the one approval the claim allows.
    /// </summary>
    private async Task<ReviewGateResult> ResumeReviewerAsync(
        GateContext context,
        WorktreeHandle handle,
        Role reviewerRole,
        ReviewAttemptClaim claim,
        CancellationToken cancellationToken)
    {
        var sessionId = claim.SessionId!;
        var directory = string.IsNullOrWhiteSpace(claim.Directory) ? handle.Path : claim.Directory;

        logger.LogInformation(
            "Resuming durable reviewer session {SessionId} for run {RunId} task {TaskId} attempt {Attempt}.",
            sessionId,
            context.Run.Id,
            context.Task.Id,
            claim.Attempt);

        if (!await TryKeepClaimAsync(claim))
        {
            return ReviewGateResult.ClaimLost(
                $"The durable reviewer claim for run {context.Run.Id} was lost before the session could be resumed.");
        }

        try
        {
            return await WaitAndCollectAsync(
                context,
                handle,
                reviewerRole,
                claim,
                sessionId,
                directory,
                headBefore: context.Run.CommitSha!,
                evidenceWarning: null,
                resumed: true,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            await InterruptQuietlyAsync(sessionId);
            await CompleteAttemptQuietlyAsync(claim, ReviewAttemptStatus.Interrupted);
            throw;
        }
    }

    /// <summary>
    /// Waits for the reviewer session, verifies that it did not change the worktree and persists
    /// one verdict or typed error under the durable claim. The lease is renewed during long calls.
    /// </summary>
    private async Task<ReviewGateResult> WaitAndCollectAsync(
        GateContext context,
        WorktreeHandle handle,
        Role reviewerRole,
        ReviewAttemptClaim claim,
        string sessionId,
        string directory,
        string headBefore,
        string? evidenceWarning,
        bool resumed,
        CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(1, options.Value.ReviewTimeoutSeconds));
        using var waitTimeout = new CancellationTokenSource(timeout);
        using var waitToken = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            waitTimeout.Token);

        var timedOut = false;
        OpenCodeException? waitFailure = null;

        try
        {
            await WithLeaseRenewalAsync(
                claim,
                openCode.WaitAsync(
                    sessionId,
                    time.GetUtcNow() + timeout + TimeSpan.FromMinutes(5),
                    waitToken.Token),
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
            await InterruptQuietlyAsync(sessionId);
            await CompleteAttemptQuietlyAsync(claim, ReviewAttemptStatus.Interrupted);
            throw;
        }
        catch (OpenCodeException ex)
        {
            waitFailure = ex;
        }

        if (timedOut || waitFailure is not null)
        {
            await InterruptQuietlyAsync(sessionId);
            return await RecordAttemptErrorAsync(
                context,
                timedOut ? ReviewErrorCodes.Timeout : ReviewErrorCodes.OpenCodeFailed,
                timedOut
                    ? $"The reviewer did not become idle within {options.Value.ReviewTimeoutSeconds} seconds."
                    : resumed
                        ? "The durable reviewer session could not be resumed: " + waitFailure!.Message
                        : "OpenCode stopped responding while the reviewer was running: " + waitFailure!.Message,
                sessionId,
                directory,
                cost: 0m,
                tokens: 0,
                rawOutput: null,
                claim,
                cancellationToken);
        }

        OpenCodeMessages? messages;
        OpenCodeStats? stats;
        try
        {
            messages = await WithLeaseRenewalAsync(
                claim,
                openCode.GetMessagesAsync(sessionId, cancellationToken),
                cancellationToken);
            stats = await WithLeaseRenewalAsync(
                claim,
                openCode.GetStatsAsync(sessionId, cancellationToken),
                cancellationToken);
        }
        catch (OpenCodeException ex)
        {
            return await RecordAttemptErrorAsync(
                context,
                ReviewErrorCodes.EvidenceFailed,
                resumed
                    ? "The resumed reviewer result could not be collected: " + ex.Message
                    : "The reviewer result could not be collected: " + ex.Message,
                sessionId,
                directory,
                cost: 0m,
                tokens: 0,
                rawOutput: null,
                claim,
                cancellationToken);
        }

        var openCodeFailure = DescribeOpenCodeFailure(messages, stats);
        if (openCodeFailure is not null)
        {
            return await RecordAttemptErrorAsync(
                context,
                "ReviewOpenCodeFailed",
                openCodeFailure,
                sessionId,
                directory,
                cost: stats?.Cost ?? 0m,
                tokens: stats?.Tokens ?? 0,
                rawOutput: Cap(messages?.Summary, RawOutputCap),
                claim,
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
                return await RecordAttemptErrorAsync(
                    context,
                    "ReviewerModifiedWorktree",
                    "The reviewer changed the worktree or its HEAD; the verdict is not trusted and no approval was recorded.",
                    sessionId,
                    directory,
                    cost: stats?.Cost ?? 0m,
                    tokens: stats?.Tokens ?? 0,
                    rawOutput: Cap(messages?.Summary, RawOutputCap),
                    claim,
                    cancellationToken);
            }
        }
        catch (WorktreeException ex)
        {
            return await RecordAttemptErrorAsync(
                context,
                "WorktreeUnavailable",
                "The worktree could not be checked after the reviewer ran: " + ex.Message,
                sessionId,
                directory,
                cost: stats?.Cost ?? 0m,
                tokens: stats?.Tokens ?? 0,
                rawOutput: Cap(messages?.Summary, RawOutputCap),
                claim,
                cancellationToken);
        }

        var parsed = ReviewVerdictParser.Parse(messages?.Summary);
        if (!parsed.Succeeded)
        {
            return await RecordAttemptErrorAsync(
                context,
                parsed.ErrorCode ?? "MalformedVerdict",
                parsed.Error ?? "The reviewer output was not a valid verdict.",
                sessionId,
                directory,
                cost: stats?.Cost ?? 0m,
                tokens: stats?.Tokens ?? 0,
                rawOutput: Cap(messages?.Summary, RawOutputCap),
                claim,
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
            EvidenceNotice = evidenceWarning,
            CreatedAt = now,
            CostUsd = stats?.Cost ?? 0m,
            Tokens = stats?.Tokens ?? 0
        };

        // Final ownership check before any durable evidence: a process whose lease was taken over
        // must not write a second verdict for the same run.
        if (!await TryKeepClaimAsync(claim))
        {
            return ReviewGateResult.ClaimLost(
                $"The durable reviewer claim for run {context.Run.Id} was lost before the verdict was persisted.");
        }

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
            sessionId,
            payload.CostUsd,
            payload.Tokens,
            CancellationToken.None);

        await using (var db = await factory.CreateDbContextAsync(CancellationToken.None))
        {
            db.Approvals.Add(approval);
            await db.SaveChangesAsync(CancellationToken.None);
        }

        await CompleteAttemptQuietlyAsync(claim, ReviewAttemptStatus.Completed);
        await EmitCompletedAsync(context, approval.Id, payload, cancellationToken);
        await ExtractKnowledgeQuietlyAsync(context, verdict);
        if (verdict.Verdict == ReviewVerdict.Reject)
        {
            await CurateReviewKnowledgeQuietlyAsync(context, verdict);
        }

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

    /// <summary>
    /// Runs one OpenCode call while periodically renewing the reviewer lease. A review that waits
    /// longer than the lease must keep the claim, otherwise a second process could resume the same
    /// session while the first is still collecting its verdict.
    /// </summary>
    private async Task<T> WithLeaseRenewalAsync<T>(
        ReviewAttemptClaim claim,
        Task<T> operation,
        CancellationToken cancellationToken)
    {
        while (!operation.IsCompleted && !cancellationToken.IsCancellationRequested)
        {
            var delay = Task.Delay(RenewInterval, cancellationToken);
            var completed = await Task.WhenAny(operation, delay);
            if (completed == operation || cancellationToken.IsCancellationRequested)
            {
                break;
            }

            await TryExtendQuietlyAsync(claim);
        }

        return await operation;
    }

    private async Task WithLeaseRenewalAsync(
        ReviewAttemptClaim claim,
        Task operation,
        CancellationToken cancellationToken)
    {
        while (!operation.IsCompleted && !cancellationToken.IsCancellationRequested)
        {
            var delay = Task.Delay(RenewInterval, cancellationToken);
            var completed = await Task.WhenAny(operation, delay);
            if (completed == operation || cancellationToken.IsCancellationRequested)
            {
                break;
            }

            await TryExtendQuietlyAsync(claim);
        }

        await operation;
    }

    private TimeSpan RenewInterval => TimeSpan.FromSeconds(
        Math.Clamp(options.Value.ReviewAttemptLeaseSeconds / 2, 2, 30));

    private async Task TryExtendQuietlyAsync(ReviewAttemptClaim claim)
    {
        try
        {
            await _attempts.TryExtendAsync(claim, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(
                ex,
                "The reviewer lease for run attempt {AttemptId} could not be renewed.",
                claim.Id);
        }
    }

    private async Task<bool> TryKeepClaimAsync(ReviewAttemptClaim claim)
    {
        try
        {
            return await _attempts.TryExtendAsync(claim, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(
                ex,
                "The reviewer claim for run attempt {AttemptId} could not be confirmed.",
                claim.Id);
            return false;
        }
    }

    private async Task CompleteAttemptQuietlyAsync(
        ReviewAttemptClaim claim,
        ReviewAttemptStatus status)
    {
        try
        {
            await _attempts.CompleteAsync(claim, status, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The attempt row is bookkeeping, not evidence. A failed close leaves the completed
            // attempt active; the next gate pass repairs it from the approval row.
            logger.LogWarning(
                ex,
                "The reviewer attempt {AttemptId} (attempt {AttemptNumber}) could not be closed as {Status}.",
                claim.Id,
                claim.Attempt,
                status);
        }
    }

    private async Task CloseActiveAttemptsQuietlyAsync(
        Guid runId,
        ReviewAttemptStatus status)
    {
        try
        {
            await _attempts.CloseActiveForRunAsync(runId, status, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(
                ex,
                "Stale reviewer attempts for run {RunId} could not be closed.",
                runId);
        }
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
            .Include(row => row.Role)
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

        // The reviewed task's team is the role's team when the role is team-scoped; otherwise the
        // agent that produced the run supplies it. This keeps team A's Reviewer from reviewing
        // team B through a same-named shared role's absence, while a shared role stays usable.
        var runAgentTeamId = await db.Agents
            .AsNoTracking()
            .Where(agent => agent.Id == run.AgentInstanceId)
            .Select(agent => agent.TeamId)
            .SingleOrDefaultAsync(cancellationToken);

        var reviewerRole = ReviewerRoleResolver.Resolve(
            roles,
            task.Role?.TeamId ?? runAgentTeamId,
            reviewerName,
            options.Value.ReviewerRoleName);
        if (reviewerRole is not null)
        {
            reviewerName = reviewerRole.Name;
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
            return (
                ReviewErrorCodes.WorktreeMissing,
                "The run has no retained worktree to review.");
        }

        if (string.IsNullOrWhiteSpace(context.Run.BranchName))
        {
            return (
                ReviewErrorCodes.BranchMissing,
                "The run has no branch to review or merge.");
        }

        if (string.IsNullOrWhiteSpace(context.Run.CommitSha))
        {
            return (
                ReviewErrorCodes.CommitMissing,
                "The run has no commit to review.");
        }

        if (context.ReviewerRole is null)
        {
            return (
                ReviewErrorCodes.ReviewerRoleMissing,
                $"No role named '{context.ReviewerRoleName}' exists; the reviewer session was not started.");
        }

        if (string.IsNullOrWhiteSpace(context.ReviewerRole.AgentName))
        {
            return (
                ReviewErrorCodes.ReviewerRoleInvalid,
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
                ReviewErrorCodes.MalformedApprovalPayload,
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

    private async Task<ReviewGateResult> RecordDesignLabRejectionAsync(
        GateContext context,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        const string summary =
            "The implementation still contains Design Lab files. The Design Lab wrapper and every unselected variant must be removed before the approved design can be accepted.";
        const string feedback =
            "Remove every file under src/AgentAtrium.Web/Components/DesignLab/ and keep only the integrated approved variant, then retry the run.";

        var verdict = new ReviewVerdictResult(
            ReviewVerdict.Reject,
            summary,
            [
                new ReviewFinding(
                    DesignStudioLayout.DesignLabRoot + "/",
                    null,
                    ReviewFindingSeverity.Blocker,
                    "The final tree of an approved-design implementation must not contain Design Lab files.")
            ],
            feedback);

        var payload = new ReviewApprovalPayload
        {
            TaskId = context.Task.Id,
            RunId = context.Run.Id,
            Attempt = context.Run.Attempt,
            Verdict = ReviewVerdict.Reject,
            Summary = summary,
            Findings = verdict.Findings,
            Feedback = feedback,
            Reviewer = new ReviewReviewerInfo
            {
                RoleName = context.ReviewerRole?.Name ?? context.ReviewerRoleName,
                AgentName = context.ReviewerRole?.AgentName ?? string.Empty,
                Model = context.ReviewerRole?.Model,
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
            CreatedAt = now
        };

        var approval = new Approval
        {
            RunId = context.Run.Id,
            Kind = ReviewSchema.ReviewKind,
            PayloadJson = ReviewJson.Serialize(payload),
            Status = ApprovalStatus.Rejected,
            CreatedAt = now,
            DecidedAt = now
        };

        await using (var db = await factory.CreateDbContextAsync(CancellationToken.None))
        {
            db.Approvals.Add(approval);
            await db.SaveChangesAsync(CancellationToken.None);
        }

        await EmitCompletedAsync(context, approval.Id, payload, cancellationToken);

        logger.LogInformation(
            "Design Lab files remained in the final diff of run {RunId} (task {TaskId}); the reviewer rejected the implementation without starting a session.",
            context.Run.Id,
            context.Task.Id);

        return new ReviewGateResult(
            ReviewGateOutcome.Rejected,
            approval.Id,
            verdict,
            null,
            null,
            summary);
    }

    private Task<ReviewGateResult> RecordErrorAsync(
        GateContext context,
        string code,
        string message,
        string? sessionId,
        string? directory,
        decimal cost,
        long tokens,
        string? rawOutput,
        CancellationToken cancellationToken) =>
        RecordErrorCoreAsync(
            context,
            code,
            message,
            sessionId,
            directory,
            cost,
            tokens,
            rawOutput,
            cancellationToken,
            claim: null);

    private Task<ReviewGateResult> RecordAttemptErrorAsync(
        GateContext context,
        string code,
        string message,
        string? sessionId,
        string? directory,
        decimal cost,
        long tokens,
        string? rawOutput,
        ReviewAttemptClaim claim,
        CancellationToken cancellationToken) =>
        RecordErrorCoreAsync(
            context,
            code,
            message,
            sessionId,
            directory,
            cost,
            tokens,
            rawOutput,
            cancellationToken,
            claim);

    private async Task<ReviewGateResult> RecordErrorCoreAsync(
        GateContext context,
        string code,
        string message,
        string? sessionId,
        string? directory,
        decimal cost,
        long tokens,
        string? rawOutput,
        CancellationToken cancellationToken,
        ReviewAttemptClaim? claim)
    {
        var now = time.GetUtcNow();
        var cappedMessage = Cap(message, ErrorCap) ?? "The reviewer failed without a message.";

        // A process that lost the durable claim must not write a second error/approval row.
        if (claim is not null && !await TryKeepClaimAsync(claim))
        {
            return ReviewGateResult.ClaimLost(
                $"The durable reviewer claim for run {context.Run.Id} was lost before the review error could be persisted.");
        }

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

            if (claim is not null)
            {
                await CompleteAttemptQuietlyAsync(claim, ReviewAttemptStatus.Failed);
            }

            return new ReviewGateResult(
                ReviewGateOutcome.Error,
                null,
                null,
                code,
                cappedMessage,
                null);
        }

        if (claim is not null)
        {
            await CompleteAttemptQuietlyAsync(claim, ReviewAttemptStatus.Failed);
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

        ApprovedDesignContract? approvedDesign = null;
        if (context.Task.SourceDesignStudyId is not null && designHandoff is not null)
        {
            try
            {
                approvedDesign = await designHandoff.LoadContractAsync(
                    context.Task,
                    worktree,
                    cancellationToken);
                if (approvedDesign is not null)
                {
                    approvedDesign = approvedDesign with
                    {
                        ReferencePath = ApprovedDesignLayout.PathUnder(promptWorktree)
                    };
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The contract is review evidence, not a prerequisite. A read failure is visible
                // in the log; the prompt still carries the task and the diff.
                logger.LogWarning(
                    ex,
                    "The approved design contract for task {TaskId} could not be read; the review continues without it.",
                    context.Task.Id);
            }
        }

        var knowledge = await LoadKnowledgeAsync(context, cancellationToken);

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
            RoleKnowledge = knowledge?.RoleSection,
            ProjectKnowledge = knowledge?.ProjectSection,
            Citations = knowledge?.Citations ?? [],
            BranchName = context.Run.BranchName,
            DiffStat = context.Run.DiffStat,
            RunSummary = context.Run.Summary,
            VerifyCommand = context.Run.VerifyCommand,
            VerifyExitCode = context.Run.VerifyExitCode,
            VerifyDurationMs = context.Run.VerifyDurationMs,
            VerifyStdout = context.Run.VerifyStdout,
            VerifyStderr = context.Run.VerifyStderr,
            ApprovedDesign = approvedDesign,
            OutputLanguage = outputLanguage
        });
    }

    /// <summary>
    /// Reads the reviewer's bounded knowledge block and persists its citations. A read or write
    /// failure is logged and never blocks the review; the reviewer prompt is evidence-based anyway.
    /// </summary>
    private async Task<KnowledgePromptContext?> LoadKnowledgeAsync(
        GateContext context,
        CancellationToken cancellationToken)
    {
        if (knowledge is null)
        {
            return null;
        }

        try
        {
            var block = await knowledge.BuildPromptContextAsync(
                new KnowledgePromptRequest(
                    context.Project.Id,
                    context.ReviewerRole?.Id,
                    context.Task.Title,
                    context.Task.Description,
                    context.Task.AcceptanceCriteria,
                    context.ReviewerRoleName,
                    IncludeReviewFailurePatterns: true),
                cancellationToken);
            if (!block.HasContent)
            {
                return null;
            }

            // Persist citations only after the read succeeded, and in its own guard, so a
            // persistence failure cannot discard the knowledge already loaded for the prompt.
            await PersistCitationsAsync(context, block, cancellationToken);
            return block;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "Reviewer knowledge for run {RunId} could not be read; the review continues without it.",
                context.Run.Id);
            return null;
        }
    }

    /// <summary>Persists reviewer citation evidence; a citation failure never fails the review.</summary>
    private async Task PersistCitationsAsync(
        GateContext context,
        KnowledgePromptContext block,
        CancellationToken cancellationToken)
    {
        if (knowledge is null || block.Citations.Count == 0)
        {
            return;
        }

        try
        {
            await knowledge.RecordCitationsAsync(context.Run.Id, context.Project.Id, block, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "Reviewer knowledge citations for run {RunId} could not be persisted; the review continues.",
                context.Run.Id);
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

    /// <summary>
    /// Runs the trusted Orchestrator auto-curator after a reviewer rejection is persisted. The
    /// reviewer itself never activates knowledge; the supervisor-owned step derives bounded active
    /// guidelines from the persisted verdict. A failure is logged and the verdict is unchanged.
    /// </summary>
    private async Task CurateReviewKnowledgeQuietlyAsync(GateContext context, ReviewVerdictResult verdict)
    {
        if (knowledgeAutoCurator is null)
        {
            return;
        }

        try
        {
            await knowledgeAutoCurator.CurateAsync(
                new KnowledgeAutoCurationRequest
                {
                    ProjectId = context.Task.ProjectId,
                    TaskId = context.Task.Id,
                    RunId = context.Run.Id,
                    RoleId = context.Task.RoleId,
                    TaskTitle = context.Task.Title,
                    AcceptanceCriteria = context.Task.AcceptanceCriteria,
                    RunSummary = context.Run.Summary,
                    ReviewerFeedback = verdict.Feedback,
                    Findings = verdict.Findings
                        .Select(finding => new KnowledgeAutoCurationFinding(
                            finding.File,
                            finding.Line,
                            finding.Severity.ToString(),
                            finding.Message))
                        .ToArray(),
                    Trigger = KnowledgeAutoCurationTrigger.ReviewRejected
                },
                CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                exception,
                "Orchestrator auto-curation for rejected run {RunId} task {TaskId} failed; the reviewer verdict is unchanged.",
                context.Run.Id,
                context.Task.Id);
        }
    }

    /// <summary>
    /// Derives proposed knowledge from the reviewer's findings after the verdict is persisted. The
    /// reviewer is evidence, not a decision: this writes only Proposed entries and never changes
    /// the task status or a review decision.
    /// </summary>
    private async Task ExtractKnowledgeQuietlyAsync(GateContext context, ReviewVerdictResult verdict)
    {
        if (knowledgeExtractor is null)
        {
            return;
        }

        try
        {
            await knowledgeExtractor.ExtractAsync(
                new KnowledgeExtractionRequest
                {
                    ProjectId = context.Task.ProjectId,
                    TaskId = context.Task.Id,
                    RunId = context.Run.Id,
                    RoleId = context.Task.RoleId,
                    TaskTitle = context.Task.Title,
                    RunSummary = context.Run.Summary,
                    DiffStat = context.Run.DiffStat,
                    ReviewerFeedback = verdict.Feedback,
                    Findings = verdict.Findings
                        .Select(finding => new KnowledgeExtractionFinding(
                            finding.File,
                            finding.Line,
                            finding.Severity.ToString(),
                            finding.Message))
                        .ToArray(),
                    Phase = KnowledgeExtractionPhase.ReviewVerdict
                },
                CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                exception,
                "Reviewer-verdict knowledge extraction for run {RunId} task {TaskId} failed; the verdict is unchanged.",
                context.Run.Id,
                context.Task.Id);
        }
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
