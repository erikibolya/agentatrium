using System.Data.Common;
using System.Text;
using System.Text.Json;
using AgentAtrium.Core.Audit;
using AgentAtrium.Core.Delegation;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Core.Localization;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Prompts;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Executes exactly one claimed task attempt and leaves a persisted run with durable row
/// evidence and a best-effort event timeline.
/// </summary>
/// <remarks>
/// <para>
/// The executor owns the run and its evidence. Its only task transition is the successful
/// <see cref="WorkItemStatus.Running"/> -> <see cref="WorkItemStatus.Review"/> update inside the
/// lease-guarded success transaction. It marks the run's agent <see cref="AgentState.Working"/>
/// with the task title once the prompt is accepted and the run is <see cref="RunStatus.Running"/>,
/// so the board and office show the active run. It never reviews or merges and never writes a
/// terminal agent state; normal failure, retry, review and the final Idle/Error state belong to
/// <see cref="RunLifecycle"/>, and lease recovery writes the same terminal state for a crashed run.
/// </para>
/// <para>
/// Checkpoints are persisted before the next external call: the run row first, then the resolved
/// worktree handle, the created worktree, prompt, session, prompt-send (with the live agent state),
/// idle result, diff, verify result and terminal status. The run commit is written to git before
/// verify, so the reviewer is given exactly the tree verify ran on; a verify that leaves the
/// worktree dirty fails the run with <see cref="RunFailureReason.VerifyDirtyTree"/> instead of
/// folding unverified output into that commit. The worktree handle is written with
/// <c>CancellationToken.None</c> before git runs, and <c>EnsureWithResultAsync</c> adopts or
/// recreates state left by a crash. Terminal status writes are conditional on the expected active
/// status, so a recovery writer always wins over a late executor update. The worktree is never
/// removed here: it is retained as the review artifact until M3 prunes it after review/merge.
/// </para>
/// <para>
/// Agent selection honours the idle agent the queue reserved at claim time. When that reservation
/// is no longer eligible (offline, revoked, model removed), the fallback is restricted to an agent
/// with no active run and no other live claim whose worker still has a free effective session slot.
/// The fallback worker is re-checked under the same advisory lock the queue claim uses, and a full
/// lane or a busy agent returns a typed no-fault outcome instead of inserting an overcommitting
/// run. A used fallback updates <see cref="TaskItem.ClaimedAgentId"/> under the claim lease so
/// capacity and board reads see the run's real agent. The choice and the run insert share one
/// transaction guarded by a project/role advisory lock.
/// </para>
/// <para>
/// All database access uses <see cref="IDbContextFactory{TContext}"/> and short-lived contexts.
/// The executor is transient and holds no mutable state between calls.
/// </para>
/// </remarks>
public sealed class RunExecutor(
    IDbContextFactory<AtriumDbContext> factory,
    ITaskQueue queue,
    IWorktreeService worktrees,
    IOpenCodeRunApi openCode,
    ICommandRunner commands,
    IRunEventSink events,
    IReviewEvidenceStore reviewEvidence,
    IWorkerPathMapper workerPaths,
    IOptions<SupervisorOptions> options,
    TimeProvider time,
    ILogger<RunExecutor> logger,
    ILanguageSettingSource? language = null,
    IKnowledgeService? knowledge = null,
    BudgetReservationStore? budgets = null,
    IDesignRunService? designRuns = null,
    IDesignHandoffService? designHandoff = null,
    IKnowledgeProposalExtractor? knowledgeExtractor = null,
    IKnowledgeAutoCurator? knowledgeAutoCurator = null,
    IAuditRemediationService? auditRemediation = null) : IRunExecutor
{
    internal const int FeedbackCapBytes = 4 * 1024;
    internal const int VerifyStreamCapBytes = 64 * 1024;
    internal const int DiffStatCap = 4000;
    internal const int CurrentTaskCap = 500;

    /// <summary>
    /// The feedback recorded when the host stops gracefully. A graceful shutdown is an
    /// infrastructure event, not an agent failure: the lifecycle gives the agent attempt back and
    /// requeues the task on the separate infrastructure budget, exactly like a crashed worker's
    /// lease expiry.
    /// </summary>
    internal const string ShutdownFeedback =
        "The supervisor shut down gracefully while the run was in flight; the run is recorded as an infrastructure failure and the task is requeued without spending an agent attempt. The worktree is kept.";

    private static readonly TimeSpan EvidenceTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan InterruptTimeout = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The durable builder reservation ledger. The live poll raises its own reservation to the
    /// accrued cost and counts the other in-flight reservations, so a run cannot spend budget that
    /// a concurrent claim already accounted for.
    /// </summary>
    private readonly BudgetReservationStore _budgets =
        budgets ?? new BudgetReservationStore(factory, options, time);

    /// <summary>Only terminal runs count for budgets, matching the supervisor's project gate.</summary>
    private static readonly RunStatus[] TerminalRunStatuses =
    [
        RunStatus.Succeeded,
        RunStatus.Failed,
        RunStatus.TimedOut,
        RunStatus.Cancelled
    ];

    /// <summary>
    /// Runs one attempt for <paramref name="claim"/>. The returned outcome is a value; the run row
    /// is already terminal on every path that created one.
    /// </summary>
    public async Task<RunOutcome> ExecuteAsync(
        TaskClaim claim,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);

        Resolution resolution;
        try
        {
            resolution = await ResolveAsync(claim, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A shutdown before the run row exists has no terminal run to write. Return a typed
            // infrastructure outcome so the lifecycle requeues the claimed task instead of leaving
            // it Running for lease recovery or spending an agent attempt.
            logger.LogInformation(
                "Task {TaskId} attempt {Attempt} was cancelled by supervisor shutdown before a run row existed; the task is requeued on the infrastructure budget.",
                claim.TaskId,
                claim.Attempt);

            return RunOutcome.NotStarted(RunFailureReason.Infrastructure, ShutdownFeedback);
        }

        if (resolution.Failure is not null)
        {
            return resolution.Failure;
        }

        var project = resolution.Project!;
        var agent = resolution.Agent!;
        var role = resolution.Role!;
        var model = resolution.Model;
        var workerId = resolution.WorkerId;
        var run = resolution.Run!;

        await EmitSafeAsync(
            run.Id,
            "run.started",
            new
            {
                taskId = claim.TaskId,
                attempt = claim.Attempt,
                agentInstanceId = agent.Id,
                workerId = run.WorkerId,
                startedAt = run.StartedAt
            },
            cancellationToken);

        var execution = new ExecutionState(run.Id);

        try
        {
            return await ExecuteRunAsync(
                claim,
                project,
                role,
                agent,
                model,
                run,
                execution,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Graceful shutdown is infrastructure-shaped like lease expiry, not an unexpected
            // executor bug. The terminal write uses CancellationToken.None inside FailAsync, so a
            // cancelled caller token cannot leave the run Starting/Running with no outcome.
            logger.LogInformation(
                "Run {RunId} for task {TaskId} was cancelled by supervisor shutdown; recording it as infrastructure for the lifecycle.",
                run.Id,
                claim.TaskId);

            return await FailShutdownAsync(execution);
        }
        catch (Exception ex) when (!IsDatabaseUnavailable(ex))
        {
            logger.LogError(ex, "Run {RunId} for task {TaskId} failed unexpectedly.", run.Id, claim.TaskId);
            return await FailUnexpectedAsync(execution, ex);
        }
    }

    private async Task<RunOutcome> ExecuteRunAsync(
        TaskClaim claim,
        Project project,
        Role role,
        AgentInstance agent,
        OpenCodeModelRef? model,
        Run run,
        ExecutionState execution,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var agentName = role.AgentName;
        var agentDisplayName = agent.DisplayName;
        var previous = await LoadPreviousRunAsync(claim, cancellationToken);
        var previousReview = await LoadPreviousReviewFeedbackAsync(claim, cancellationToken);

        // Lease recovery marks the checkout unsafe when it cannot prove the orphaned OpenCode
        // session stopped. Any next attempt must remove/recreate it instead of adopting a checkout
        // an orphan may still be editing, including the orchestrator's plan session.
        var unsafeWorktree = await LoadUnsafeWorktreeAsync(claim, cancellationToken);

        // An audit task is a read-only report. It is dispatched before the role-based orchestrator
        // path so the audit contract, not the role name, decides how the run is executed.
        if (claim.Task.Kind == TaskKind.Audit)
        {
            return await ExecuteAuditAsync(
                claim,
                project,
                role,
                agent,
                model,
                run,
                execution,
                unsafeWorktree,
                cancellationToken);
        }

        // The Orchestrator does not edit code. It reads the goal and returns a JSON plan; the
        // lifecycle creates the child tasks and completes the goal without a worktree or verify.
        if (IsOrchestrator(role))
        {
            return await ExecuteOrchestrationAsync(
                claim,
                project,
                role,
                agent,
                model,
                run,
                execution,
                unsafeWorktree,
                cancellationToken);
        }

        var worktree = await EnsureWorktreeAsync(
            run,
            project,
            claim.Task,
            execution,
            unsafeWorktree,
            cancellationToken);
        if (worktree.Outcome is not null)
        {
            return worktree.Outcome;
        }

        var handle = worktree.Handle!;
        var lease = TimeSpan.FromSeconds(settings.LeaseSeconds);

        // Checkpoint 4: the claim may already be stale when the worktree finally exists.
        if (!await queue.RenewAsync(claim, time.GetUtcNow() + lease, cancellationToken))
        {
            return await FailAsync(execution,
                RunFailureReason.LeaseLost,
                "The task lease could not be renewed before the OpenCode session started.");
        }

        // An implementation task created by an approved design receives the frozen reference copy
        // before the prompt is rendered, so the builder starts from the variant a human approved.
        ApprovedDesignContract? approvedDesign = null;
        if (claim.Task.SourceDesignStudyId is not null)
        {
            if (designHandoff is null)
            {
                return await FailAsync(execution,
                    RunFailureReason.PromptFailed,
                    "This implementation task was created by an approved design, but the design handoff service is not configured. The run cannot start from the approved variant.");
            }

            try
            {
                var material = await designHandoff.MaterializeAsync(
                    project,
                    claim.Task,
                    handle.Path,
                    run.WorkerId,
                    cancellationToken);
                if (material is not null)
                {
                    approvedDesign = material.Contract with
                    {
                        ReferencePath = ApprovedDesignLayout.PathUnder(
                            await workerPaths.MapAsync(run.WorkerId, handle.Path, cancellationToken))
                    };
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "The approved design reference for task {TaskId} could not be materialized.",
                    claim.TaskId);
                return await FailAsync(execution,
                    RunFailureReason.PromptFailed,
                    "The approved design reference could not be materialized in the worktree: " + ex.Message);
            }
        }

        // The evidence folder lives in the builder's worktree. For a worker-owned run the worker
        // creates it; the app container must never create the worker's host path.
        var evidencePath = await reviewEvidence.PrepareAsync(handle.Path, run.WorkerId, cancellationToken);
        var promptWorktree = await workerPaths.MapAsync(run.WorkerId, handle.Path, cancellationToken);
        var promptRepository = await workerPaths.MapAsync(run.WorkerId, project.RepoPath, cancellationToken);
        var promptEvidence = await workerPaths.MapAsync(run.WorkerId, evidencePath, cancellationToken);
        var prompt = await RenderPromptAsync(
            project,
            claim.Task,
            promptWorktree,
            promptRepository,
            claim.Attempt,
            previous,
            previousReview,
            promptEvidence,
            approvedDesign,
            cancellationToken);
        if (prompt.Error is not null)
        {
            return await FailAsync(execution,
                RunFailureReason.PromptFailed,
                "The task prompt could not be rendered: " + prompt.Error);
        }

        await PersistCitationsAsync(run.Id, project.Id, prompt.Knowledge, cancellationToken);

        await UpdateRunAsync(run.Id, row => row.PromptText = prompt.Text, cancellationToken);
        await EmitSafeAsync(
            run.Id,
            "prompt.rendered",
            new
            {
                attempt = claim.Attempt,
                characters = prompt.Text!.Length,
                previousRunId = previous?.Id
            },
            cancellationToken);

        // The heartbeat starts before the first OpenCode call and covers prompt, wait, evidence
        // collection and verify. Every external call takes its token, so a lost lease aborts the
        // work instead of letting a recovered task run twice.
        await using var heartbeat = new LeaseHeartbeat(
            claim,
            queue,
            settings,
            time,
            logger,
            cancellationToken);

        SessionResult session;
        try
        {
            session = await CreateSessionAsync(
                run,
                handle,
                claim.Task,
                agentDisplayName,
                execution,
                heartbeat.Token);
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            return await FailAsync(execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost while OpenCode was creating the session.");
        }

        if (session.Outcome is not null)
        {
            return session.Outcome;
        }

        var created = session.Session!;

        try
        {
            await openCode.SetAgentAsync(created.Id, agentName, model, heartbeat.Token);
            await openCode.PromptAsync(created.Id, prompt.Text!, heartbeat.Token);
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            return await FailAsync(execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost before the prompt was sent.");
        }
        catch (OpenCodeException ex) when (IsInfrastructureFailure(ex))
        {
            return await FailAsync(execution,
                RunFailureReason.Infrastructure,
                $"The worker or OpenCode lane could not start the run: {ex.Message}");
        }
        catch (OpenCodeException ex)
        {
            return await FailAsync(execution,
                RunFailureReason.OpenCodeFailed,
                $"OpenCode could not start the run: {ex.Message}");
        }

        // The prompt is now delivered. Only here is the human retry note consumed: a failure while
        // creating the session or sending the prompt leaves it pending for the next claim, so the
        // board never claims the human's guidance was applied when the agent never saw it.
        await MarkRetryGuidanceAppliedAsync(claim, cancellationToken);

        if (heartbeat.Failure is not null)
        {
            return await FailAsync(execution,
                RunFailureReason.Unexpected,
                $"The lease heartbeat failed: {heartbeat.Failure.Message}");
        }

        if (heartbeat.LeaseLost)
        {
            return await FailAsync(execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost before the run started waiting.");
        }

        await EmitSafeAsync(
            run.Id,
            "prompt.sent",
            new
            {
                sessionId = created.Id,
                agent = agentName,
                model = model?.Id,
                characters = prompt.Text!.Length
            },
            cancellationToken);

        if (!await TryTransitionToRunningAsync(run.Id, cancellationToken))
        {
            // Recovery won before the run started. Interrupt once, then return the stored
            // terminal outcome; never resurrect a recovered run.
            await InterruptOnceAsync(execution);
            var stored = await LoadRunAsync(run.Id, CancellationToken.None);
            logger.LogWarning(
                "Run {RunId} was already {Status} when it tried to start running; returning the stored outcome.",
                run.Id,
                stored.Status);
            return RunOutcome.FromRun(stored);
        }

        // The prompt is accepted and the run is Running: this is the first moment the agent is
        // actually executing. Resolution, worktree, prompt rendering and session creation never
        // touch the agent, so a failure before this point cannot leave it Working. The lifecycle
        // (or lease recovery for an orphaned run) remains the terminal-state writer.
        await MarkAgentWorkingAsync(run.Id, run.AgentInstanceId, claim.Task, CancellationToken.None);

        var wait = await WaitForIdleAsync(
            claim,
            execution,
            created.Id,
            handle,
            heartbeat,
            settings,
            cancellationToken);
        if (wait is not null)
        {
            return wait;
        }

        OpenCodeEvidence evidence;
        try
        {
            evidence = await CollectEvidenceAsync(created.Id, handle, bestEffort: false, heartbeat.Token);
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            await CollectPartialEvidenceAsync(run.Id, created.Id, handle);
            return await FailAsync(execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost while collecting the OpenCode result.");
        }
        catch (OpenCodeException ex) when (IsInfrastructureFailure(ex))
        {
            return await FailAsync(execution,
                RunFailureReason.Infrastructure,
                $"The worker or OpenCode lane could not collect the result: {ex.Message}");
        }
        catch (OpenCodeException ex)
        {
            return await FailAsync(execution,
                RunFailureReason.OpenCodeFailed,
                $"OpenCode result could not be collected: {ex.Message}");
        }
        catch (WorktreeException ex)
        {
            return await FailAsync(execution,
                ClassifyWorktreeFailure(ex),
                $"The run diff could not be collected: {DescribeWorktreeFailure(ex)}");
        }

        evidence = await PersistEvidenceAsync(run.Id, evidence, cancellationToken);

        if (heartbeat.Failure is not null)
        {
            return await FailAsync(execution,
                RunFailureReason.Unexpected,
                $"The lease heartbeat failed: {heartbeat.Failure.Message}");
        }

        if (heartbeat.LeaseLost)
        {
            return await FailAsync(execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost after the session became idle.");
        }

        var openCodeFailure = DescribeOpenCodeFailure(evidence);
        if (openCodeFailure is not null)
        {
            return await FailAsync(execution, RunFailureReason.OpenCodeFailed, openCodeFailure);
        }

        var diffStat = evidence.DiffStat ?? string.Empty;
        if (string.IsNullOrWhiteSpace(diffStat))
        {
            try
            {
                diffStat = await worktrees.DiffStatAgainstBaseAsync(handle, heartbeat.Token);
            }
            catch (OperationCanceledException) when (heartbeat.LeaseLost)
            {
                return await FailAsync(execution,
                    RunFailureReason.LeaseLost,
                    "The task lease was lost while collecting committed-work evidence.");
            }
            catch (WorktreeException ex)
            {
                return await FailAsync(execution,
                    ClassifyWorktreeFailure(ex),
                    $"Committed-work evidence could not be collected: {DescribeWorktreeFailure(ex)}");
            }

            if (!string.IsNullOrWhiteSpace(diffStat))
            {
                await UpdateRunAsync(
                    run.Id,
                    row => row.DiffStat = CapText(diffStat, DiffStatCap),
                    cancellationToken);
            }
        }

        if (settings.RequireNonEmptyDiff && string.IsNullOrWhiteSpace(diffStat))
        {
            return await FailAsync(execution,
                RunFailureReason.EmptyDiff,
                $"The run produced no changes in worktree '{handle.Path}'.");
        }

        if (heartbeat.Failure is not null)
        {
            return await FailAsync(execution,
                RunFailureReason.Unexpected,
                $"The lease heartbeat failed: {heartbeat.Failure.Message}");
        }

        if (heartbeat.LeaseLost)
        {
            return await FailAsync(execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost before the run tree could be committed for verification.");
        }

        string commitSha;
        try
        {
            // Commit the agent's tree before verify, so the verify command runs on exactly the
            // commit the reviewer is given. An agent that already committed is fine: HEAD is
            // then the run's commit. Anything verify writes afterwards is rejected below and is
            // never folded into this commit.
            commitSha = await worktrees.CommitAllAsync(
                handle,
                "chore: record remaining changes for task " + claim.Task.Id,
                heartbeat.Token);
        }
        catch (WorktreeException ex) when (ex.Reason == WorktreeFailureReason.NothingToCommit)
        {
            try
            {
                commitSha = await worktrees.ResolveHeadAsync(handle, heartbeat.Token);
            }
            catch (WorktreeException headFailure)
            {
                return await FailAsync(execution,
                    ClassifyWorktreeFailure(headFailure),
                    $"The run commit could not be resolved: {DescribeWorktreeFailure(headFailure)}");
            }
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            return await FailAsync(execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost before the run commit was recorded.");
        }
        catch (WorktreeException ex)
        {
            return await FailAsync(execution,
                ClassifyWorktreeFailure(ex),
                $"The run could not be committed: {DescribeWorktreeFailure(ex)}");
        }

        if (heartbeat.LeaseLost)
        {
            return await FailAsync(execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost before the run was verified.");
        }

        if (heartbeat.Failure is not null)
        {
            return await FailAsync(execution,
                RunFailureReason.Unexpected,
                $"The lease heartbeat failed before verify: {heartbeat.Failure.Message}");
        }

        var verify = claim.Task.Kind == TaskKind.DesignStudy
            ? await RunDesignAsync(execution, claim, project, handle, run, commitSha, heartbeat)
            : await RunVerifyAsync(execution, project, handle, heartbeat);
        if (verify is not null)
        {
            return verify;
        }

        // The reviewed commit must be exactly the tree verify ran on. Verify is allowed to write
        // ignored files, but any tracked or untracked change makes the commit and the verified
        // tree diverge; fail with a typed reason and keep both the commit and the verify output.
        bool dirty;
        try
        {
            dirty = await worktrees.IsDirtyAsync(handle, heartbeat.Token);
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            return await FailAsync(execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost while checking the worktree after verify.");
        }
        catch (WorktreeException ex)
        {
            return await FailAsync(execution,
                ClassifyWorktreeFailure(ex),
                $"The worktree could not be checked after verify: {DescribeWorktreeFailure(ex)}");
        }

        if (dirty)
        {
            var writer = claim.Task.Kind == TaskKind.DesignStudy
                ? "design renderer"
                : "verify command";
            var outcome = claim.Task.Kind == TaskKind.DesignStudy ? "rendered" : "verified";
            await EmitSafeAsync(
                run.Id,
                "verify.dirty",
                new
                {
                    command = claim.Task.Kind == TaskKind.DesignStudy ? null : project.VerifyCommand?.Trim(),
                    commitSha,
                    worktreePath = handle.Path,
                    branch = handle.Branch
                },
                CancellationToken.None);

            return await FailAsync(execution,
                RunFailureReason.VerifyDirtyTree,
                $"The {writer} left uncommitted changes in worktree '{handle.Path}', so the recorded commit ('{commitSha}') is not the tree that was {outcome}. The run was not accepted; the commit and the render output are kept for inspection.");
        }

        if (heartbeat.LeaseLost)
        {
            return await FailAsync(execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost before the run was marked succeeded.");
        }

        if (heartbeat.Failure is not null)
        {
            return await FailAsync(execution,
                RunFailureReason.Unexpected,
                $"The lease heartbeat failed before the run was marked succeeded: {heartbeat.Failure.Message}");
        }

        // Lease-guarded: the Succeeded run row and the task's Running -> Review transition commit
        // together, and only while this exact claim still holds a live lease. If either side lost
        // the race, no success is written and the stored outcome (or LeaseLost) wins.
        var terminal = await TrySetSucceededAsync(
            claim,
            execution,
            commitSha,
            CancellationToken.None);

        if (!terminal.Changed)
        {
            if (terminal.Run.Status == RunStatus.Succeeded)
            {
                // The execution strategy re-ran the success unit after the transaction committed but
                // its acknowledgement was lost (or another writer recorded the same success). The
                // stored Succeeded row is the stronger fact: return it instead of interrupting the
                // session, logging a lost lease and rewriting the outcome as LeaseLost.
                logger.LogInformation(
                    "Run {RunId} was already Succeeded when the success CAS re-ran; returning the stored success. The worktree stays.",
                    execution.RunId);

                return RunOutcome.FromRun(terminal.Run);
            }

            logger.LogWarning(
                "Run {RunId} lost the success CAS to the stored {Status} outcome; the worktree stays.",
                execution.RunId,
                terminal.Run.Status);

            return await FailAsync(
                execution,
                RunFailureReason.LeaseLost,
                "The task lease or claim changed before the success transaction committed.");
        }

        await EmitSafeAsync(
            execution.RunId,
            "run.succeeded",
            new
            {
                commitSha,
                diffStat = terminal.Run.DiffStat,
                summary = terminal.Run.Summary,
                costUsd = terminal.Run.CostUsd,
                tokens = terminal.Run.Tokens,
                worktreePath = handle.Path,
                branch = handle.Branch
            },
            CancellationToken.None);

        // The worktree is the review artifact. The executor never removes it; M3 removes it
        // after review/merge. Record that decision explicitly on every successful run.
        await EmitSafeAsync(
            execution.RunId,
            WorktreeEventTypes.Retained,
            new
            {
                path = handle.Path,
                branch = handle.Branch,
                commitSha,
                retainedUntil = "review/merge"
            },
            CancellationToken.None);

        logger.LogInformation(
            "Run {RunId} for task {TaskId} succeeded with commit {CommitSha}; worktree retained at {WorktreePath}.",
            execution.RunId,
            claim.TaskId,
            commitSha,
            handle.Path);

        await ExtractKnowledgeQuietlyAsync(claim, terminal.Run);

        return RunOutcome.FromRun(terminal.Run);
    }

    /// <summary>
    /// Derives proposed knowledge from a successful run. It runs after the success transaction and
    /// the run.succeeded event, never changes the run or task row, and a failure is logged instead
    /// of turning a successful run into a failure.
    /// </summary>
    private async Task ExtractKnowledgeQuietlyAsync(TaskClaim claim, Run run)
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
                    ProjectId = claim.Task.ProjectId,
                    TaskId = claim.TaskId,
                    RunId = run.Id,
                    RoleId = claim.Task.RoleId,
                    TaskTitle = claim.Task.Title,
                    RunSummary = run.Summary,
                    DiffStat = run.DiffStat,
                    Phase = KnowledgeExtractionPhase.RunSucceeded
                },
                CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                exception,
                "Post-run knowledge extraction for run {RunId} task {TaskId} failed; the successful run is unchanged.",
                run.Id,
                claim.TaskId);
        }
    }

    /// <summary>
    /// Runs the trusted Orchestrator auto-curator after a goal closes without a code review. The
    /// helper is deliberately quiet: knowledge is evidence, so a malformed proposal, a secret, a
    /// database error or a missing project never changes the goal or the run outcome.
    /// </summary>
    private async Task CurateGoalKnowledgeQuietlyAsync(TaskClaim claim, Run run, string summary)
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
                    ProjectId = claim.Task.ProjectId,
                    TaskId = claim.TaskId,
                    RunId = run.Id,
                    RoleId = claim.Task.RoleId,
                    TaskTitle = claim.Task.Title,
                    AcceptanceCriteria = claim.Task.AcceptanceCriteria,
                    RunSummary = summary,
                    Trigger = KnowledgeAutoCurationTrigger.GoalCompleted
                },
                CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                exception,
                "Orchestrator auto-curation for completed goal {TaskId} run {RunId} failed; the goal is unchanged.",
                claim.TaskId,
                run.Id);
        }
    }

    /// <summary>
    /// The orchestrator path: no worktree, no diff, no verify and no reviewer. The agent reads the
    /// goal in the project checkout and returns a JSON plan; the lifecycle persists the children
    /// and completes the goal in one lease-guarded transaction.
    /// </summary>
    private async Task<RunOutcome> ExecuteOrchestrationAsync(
        TaskClaim claim,
        Project project,
        Role role,
        AgentInstance agent,
        OpenCodeModelRef? model,
        Run run,
        ExecutionState execution,
        UnsafeWorktree? unsafeWorktree,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var lease = TimeSpan.FromSeconds(settings.LeaseSeconds);

        if (!await queue.RenewAsync(claim, time.GetUtcNow() + lease, cancellationToken))
        {
            return await FailAsync(
                execution,
                RunFailureReason.LeaseLost,
                "The task lease could not be renewed before the orchestrator session started.");
        }

        var assignable = await LoadAssignableRolesAsync(project.Id, cancellationToken);
        if (assignable.Count == 0)
        {
            return await FailAsync(
                execution,
                RunFailureReason.AgentMissing,
                "The project has no specialist agents to delegate to.");
        }

        var existingTasks = await LoadExistingTaskLinesAsync(
            project.Id,
            claim.TaskId,
            cancellationToken);

        var worktree = await EnsureWorktreeAsync(
            run,
            project,
            claim.Task,
            execution,
            unsafeWorktree,
            cancellationToken);
        if (worktree.Outcome is not null)
        {
            return worktree.Outcome;
        }

        var handle = worktree.Handle!;
        var promptWorktree = await workerPaths.MapAsync(run.WorkerId, handle.Path, cancellationToken);
        var promptRepository = await workerPaths.MapAsync(run.WorkerId, project.RepoPath, cancellationToken);
        var outputLanguage = await ResolveOutputLanguageAsync("orchestrator", cancellationToken);
        var knowledge = await BuildKnowledgeAsync(
            new KnowledgePromptRequest(
                project.Id,
                role.Id,
                claim.Task.Title,
                claim.Task.Description,
                claim.Task.AcceptanceCriteria,
                role.Name),
            cancellationToken);

        string prompt;
        try
        {
            prompt = OrchestratorPromptRenderer.Render(new OrchestratorPromptInput
            {
                ProjectName = project.Name,
                RepositoryPath = promptRepository,
                WorktreePath = promptWorktree,
                TaskTitle = claim.Task.Title,
                TaskDescription = claim.Task.Description,
                AcceptanceCriteria = claim.Task.AcceptanceCriteria,
                Roles = assignable
                    .Select(candidate => new OrchestratorRoleOption(candidate.Name, candidate.Purpose))
                    .ToArray(),
                ExistingTasks = existingTasks,
                RetryGuidance = claim.Task.RetryGuidancePending ? claim.Task.RetryGuidance : null,
                RetryGuidanceActor = claim.Task.RetryGuidancePending ? claim.Task.RetryGuidanceActor : null,
                RoleKnowledge = knowledge?.RoleSection,
                ProjectKnowledge = knowledge?.ProjectSection,
                Citations = knowledge?.Citations ?? [],
                OutputLanguage = outputLanguage
            });
        }
        catch (ArgumentException ex)
        {
            return await FailAsync(
                execution,
                RunFailureReason.PromptFailed,
                "The orchestrator prompt could not be rendered: " + ex.Message);
        }

        await PersistCitationsAsync(run.Id, project.Id, knowledge, cancellationToken);
        await UpdateRunAsync(run.Id, row => row.PromptText = prompt, cancellationToken);
        await EmitSafeAsync(
            run.Id,
            "prompt.rendered",
            new
            {
                attempt = claim.Attempt,
                characters = prompt.Length,
                mode = "orchestration",
                roles = assignable.Select(candidate => candidate.Name).ToArray()
            },
            cancellationToken);

        await using var heartbeat = new LeaseHeartbeat(
            claim,
            queue,
            settings,
            time,
            logger,
            cancellationToken);

        SessionResult session;
        try
        {
            session = await CreateSessionAsync(
                run,
                handle,
                claim.Task,
                agent.DisplayName,
                execution,
                heartbeat.Token);
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            return await FailAsync(
                execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost while OpenCode was creating the orchestrator session.");
        }

        if (session.Outcome is not null)
        {
            return session.Outcome;
        }

        var created = session.Session!;

        try
        {
            await openCode.SetAgentAsync(created.Id, role.AgentName, model, heartbeat.Token);
            await openCode.PromptAsync(created.Id, prompt, heartbeat.Token);
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            return await FailAsync(
                execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost before the orchestrator prompt was sent.");
        }
        catch (OpenCodeException ex)
        {
            return await FailAsync(
                execution,
                RunFailureReason.OpenCodeFailed,
                $"OpenCode could not start the orchestrator: {ex.Message}");
        }

        // The orchestrator prompt is delivered. The note is consumed only now, with the same
        // attempt guard as the builder path; a failed session or prompt leaves it pending so the
        // next claim can deliver it instead of quietly dropping the human's advice.
        await MarkRetryGuidanceAppliedAsync(claim, cancellationToken);

        if (heartbeat.Failure is not null || heartbeat.LeaseLost)
        {
            return await FailAsync(
                execution,
                heartbeat.LeaseLost ? RunFailureReason.LeaseLost : RunFailureReason.Unexpected,
                heartbeat.LeaseLost
                    ? "The task lease was lost before the orchestrator started waiting."
                    : $"The lease heartbeat failed: {heartbeat.Failure!.Message}");
        }

        await EmitSafeAsync(
            run.Id,
            "prompt.sent",
            new
            {
                sessionId = created.Id,
                agent = role.AgentName,
                model = model?.Id,
                characters = prompt.Length,
                mode = "orchestration"
            },
            cancellationToken);

        if (!await TryTransitionToRunningAsync(run.Id, cancellationToken))
        {
            await InterruptOnceAsync(execution);
            var stored = await LoadRunAsync(run.Id, CancellationToken.None);
            return RunOutcome.FromRun(stored);
        }

        await MarkAgentWorkingAsync(run.Id, run.AgentInstanceId, claim.Task, CancellationToken.None);

        var wait = await WaitForIdleAsync(
            claim,
            execution,
            created.Id,
            handle,
            heartbeat,
            settings,
            cancellationToken);
        if (wait is not null)
        {
            return wait;
        }

        OpenCodeMessages messages;
        OpenCodeStats stats;
        try
        {
            messages = await openCode.GetMessagesAsync(created.Id, heartbeat.Token);
            stats = await openCode.GetStatsAsync(created.Id, heartbeat.Token);
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            return await FailAsync(
                execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost while collecting the orchestrator result.");
        }
        catch (OpenCodeException ex)
        {
            return await FailAsync(
                execution,
                RunFailureReason.OpenCodeFailed,
                $"The orchestrator result could not be collected: {ex.Message}");
        }

        var evidence = new OpenCodeEvidence(messages, stats, null, null);
        evidence = await PersistEvidenceAsync(run.Id, evidence, cancellationToken);

        if (heartbeat.Failure is not null)
        {
            return await FailAsync(
                execution,
                RunFailureReason.Unexpected,
                $"The lease heartbeat failed: {heartbeat.Failure.Message}");
        }

        if (heartbeat.LeaseLost)
        {
            return await FailAsync(
                execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost after the orchestrator became idle.");
        }

        var openCodeFailure = DescribeOpenCodeFailure(evidence, requireDiff: false);
        if (openCodeFailure is not null)
        {
            return await FailAsync(execution, RunFailureReason.OpenCodeFailed, openCodeFailure);
        }

        var rolesByName = assignable.ToDictionary(
            candidate => candidate.Name,
            candidate => candidate.Id,
            StringComparer.OrdinalIgnoreCase);
        var parsed = TaskDelegationParser.Parse(messages.Summary, rolesByName);
        if (!parsed.Succeeded)
        {
            return await FailAsync(
                execution,
                RunFailureReason.DelegationPlanInvalid,
                "The orchestrator plan was not accepted: " + parsed.Error);
        }

        var plan = parsed.Plan!;
        var summary = !string.IsNullOrWhiteSpace(plan.Summary)
            ? plan.Summary
            : plan.Disposition switch
            {
                DelegationDisposition.AlreadyDone => "The goal is already implemented.",
                DelegationDisposition.Duplicate => "The goal duplicates existing project work.",
                DelegationDisposition.Blocked => "The orchestrator could not plan the goal safely.",
                _ => $"Delegated {plan.Tasks.Count} task(s)."
            };

        if (plan.Disposition != DelegationDisposition.Work && plan.Evidence.Length > 0)
        {
            summary = $"{summary}\n\nEvidence: {plan.Evidence}";
        }

        var succeeded = await TrySetDelegatedRunSucceededAsync(
            execution,
            summary,
            handle.Path,
            handle.Branch,
            heartbeat.Token);
        if (!succeeded)
        {
            var stored = await LoadRunAsync(run.Id, CancellationToken.None);
            if (stored.Status == RunStatus.Succeeded)
            {
                return new RunOutcome
                {
                    RunId = stored.Id,
                    Status = stored.Status,
                    Summary = stored.Summary,
                    WorktreePath = stored.WorktreePath,
                    BranchName = stored.BranchName,
                    CompletesTask = true,
                    DelegatedTasks = plan.Tasks,
                    DelegationDisposition = plan.Disposition,
                    DelegationEvidence = plan.Evidence
                };
            }

            return await FailAsync(
                execution,
                RunFailureReason.LeaseLost,
                "The orchestrator run could not be marked succeeded under its lease.");
        }

        await EmitSafeAsync(
            run.Id,
            "run.succeeded",
            new
            {
                mode = "orchestration",
                delegated = plan.Tasks.Count,
                disposition = plan.Disposition.ToString(),
                evidence = plan.Evidence,
                summary,
                costUsd = evidence.Stats?.Cost ?? 0m,
                tokens = evidence.Stats?.Tokens ?? 0,
                repository = handle.Path
            },
            CancellationToken.None);

        logger.LogInformation(
            "Orchestrator run {RunId} for goal {TaskId} finished with disposition {Disposition} and {Count} delegated task(s).",
            run.Id,
            claim.TaskId,
            plan.Disposition,
            plan.Tasks.Count);

        if (plan.Disposition == DelegationDisposition.AlreadyDone)
        {
            // A goal the orchestrator closed without work is complete here. A delegated goal is
            // completed later by the child-task lifecycle; task completion triggers the same
            // curator from the review decision path.
            await CurateGoalKnowledgeQuietlyAsync(claim, run, summary);
        }

        return new RunOutcome
        {
            RunId = run.Id,
            Status = RunStatus.Succeeded,
            Summary = summary,
            WorktreePath = handle.Path,
            BranchName = handle.Branch,
            CompletesTask = true,
            DelegatedTasks = plan.Tasks,
            DelegationDisposition = plan.Disposition,
            DelegationEvidence = plan.Evidence
        };
    }

    /// <summary>
    /// The read-only audit path. It resolves the project/role/agent exactly like the orchestrator,
    /// prepares the existing read-only planning worktree, renders one bounded prompt, reads one JSON
    /// report and persists the report/findings. It never verifies, commits, reviews or merges. The
    /// run is marked Succeeded with no commit; the lifecycle moves the audit task Running -> Done.
    /// </summary>
    private async Task<RunOutcome> ExecuteAuditAsync(
        TaskClaim claim,
        Project project,
        Role role,
        AgentInstance agent,
        OpenCodeModelRef? model,
        Run run,
        ExecutionState execution,
        UnsafeWorktree? unsafeWorktree,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var lease = TimeSpan.FromSeconds(settings.LeaseSeconds);

        var audit = await LoadAuditReportAsync(claim.TaskId, cancellationToken);
        if (audit is null)
        {
            return await FailAsync(
                execution,
                RunFailureReason.PromptFailed,
                "The audit task has no ProjectAudit report row; start the audit from the project surface instead of creating the task directly.");
        }

        // A crash after the report was persisted but before the lifecycle completed the task is a
        // replay, not a second audit. The existing report and its findings/tasks are the stronger
        // durable fact; reusing them also prevents duplicate remediation tasks.
        if (audit.Status is ProjectAuditStatus.ReportReady or ProjectAuditStatus.Completed)
        {
            if (!await queue.RenewAsync(claim, time.GetUtcNow() + lease, cancellationToken))
            {
                return await FailAsync(
                    execution,
                    RunFailureReason.LeaseLost,
                    "The task lease could not be renewed before the existing audit report was reused.");
            }

            var summary = string.IsNullOrWhiteSpace(audit.Summary)
                ? $"Audit report reused with {audit.FindingCount} finding(s)."
                : audit.Summary;
            await UpdateRunAsync(
                run.Id,
                row => row.PromptText = "The existing audit report was reused after a crash; no new audit session was started.",
                CancellationToken.None);
            if (!await TryTransitionToRunningAsync(run.Id, cancellationToken))
            {
                await InterruptOnceAsync(execution);
                var stored = await LoadRunAsync(run.Id, CancellationToken.None);
                return RunOutcome.FromRun(stored);
            }

            if (!await TrySetAuditRunSucceededAsync(
                    execution,
                    summary,
                    worktreePath: null,
                    branch: null,
                    CancellationToken.None))
            {
                return await FailAsync(
                    execution,
                    RunFailureReason.LeaseLost,
                    "The existing audit report could not be attached to a succeeded run under its lease.");
            }

            await EmitSafeAsync(
                run.Id,
                "run.succeeded",
                new
                {
                    mode = "audit",
                    reused = true,
                    auditId = audit.Id,
                    findingCount = audit.FindingCount,
                    summary,
                    costUsd = 0m,
                    tokens = 0
                },
                CancellationToken.None);

            return new RunOutcome
            {
                RunId = run.Id,
                Status = RunStatus.Succeeded,
                Summary = summary,
                AuditCompleted = true
            };
        }

        if (!await queue.RenewAsync(claim, time.GetUtcNow() + lease, cancellationToken))
        {
            return await FailAsync(
                execution,
                RunFailureReason.LeaseLost,
                "The task lease could not be renewed before the audit session started.");
        }

        var worktree = await EnsureWorktreeAsync(
            run,
            project,
            claim.Task,
            execution,
            unsafeWorktree,
            cancellationToken);
        if (worktree.Outcome is not null)
        {
            return worktree.Outcome;
        }

        var handle = worktree.Handle!;
        var promptWorktree = await workerPaths.MapAsync(run.WorkerId, handle.Path, cancellationToken);
        var promptRepository = await workerPaths.MapAsync(run.WorkerId, project.RepoPath, cancellationToken);
        var outputLanguage = await ResolveOutputLanguageAsync("audit", cancellationToken);
        var knowledge = await BuildKnowledgeAsync(
            new KnowledgePromptRequest(
                project.Id,
                role.Id,
                TaskTitle: "Repository audit",
                TaskDescription: string.IsNullOrWhiteSpace(audit.FocusNote)
                    ? audit.Scope.ToString()
                    : audit.Scope + ": " + audit.FocusNote,
                RoleName: role.Name),
            cancellationToken);
        var dossier = await BuildAuditDossierAsync(project.Id, knowledge, cancellationToken);

        string prompt;
        try
        {
            prompt = AuditPromptRenderer.Render(new AuditPromptInput
            {
                ProjectName = project.Name,
                RepositoryPath = promptRepository,
                WorktreePath = promptWorktree,
                DefaultBranch = project.DefaultBranch,
                Scope = audit.Scope,
                FocusNote = audit.FocusNote,
                KnowledgeContext = knowledge?.Text,
                Dossier = dossier,
                OutputLanguage = outputLanguage
            });
        }
        catch (ArgumentException ex)
        {
            return await FailAsync(
                execution,
                RunFailureReason.PromptFailed,
                "The audit prompt could not be rendered: " + ex.Message);
        }

        await PersistCitationsAsync(run.Id, project.Id, knowledge, cancellationToken);
        await MarkAuditRunningAsync(audit.Id, cancellationToken);
        await UpdateRunAsync(run.Id, row => row.PromptText = prompt, cancellationToken);
        await EmitSafeAsync(
            run.Id,
            "prompt.rendered",
            new
            {
                attempt = claim.Attempt,
                characters = prompt.Length,
                mode = "audit",
                auditId = audit.Id,
                scope = audit.Scope.ToString()
            },
            cancellationToken);

        await using var heartbeat = new LeaseHeartbeat(
            claim,
            queue,
            settings,
            time,
            logger,
            cancellationToken);

        SessionResult session;
        try
        {
            session = await CreateSessionAsync(
                run,
                handle,
                claim.Task,
                agent.DisplayName,
                execution,
                heartbeat.Token);
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            return await FailAsync(
                execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost while OpenCode was creating the audit session.");
        }

        if (session.Outcome is not null)
        {
            return session.Outcome;
        }

        var created = session.Session!;

        try
        {
            await openCode.SetAgentAsync(created.Id, role.AgentName, model, heartbeat.Token);
            await openCode.PromptAsync(created.Id, prompt, heartbeat.Token);
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            return await FailAsync(
                execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost before the audit prompt was sent.");
        }
        catch (OpenCodeException ex) when (IsInfrastructureFailure(ex))
        {
            return await FailAsync(
                execution,
                RunFailureReason.Infrastructure,
                $"The worker or OpenCode lane could not start the audit: {ex.Message}");
        }
        catch (OpenCodeException ex)
        {
            return await FailAsync(
                execution,
                RunFailureReason.OpenCodeFailed,
                $"OpenCode could not start the audit: {ex.Message}");
        }

        await MarkRetryGuidanceAppliedAsync(claim, cancellationToken);

        if (heartbeat.Failure is not null || heartbeat.LeaseLost)
        {
            return await FailAsync(
                execution,
                heartbeat.LeaseLost ? RunFailureReason.LeaseLost : RunFailureReason.Unexpected,
                heartbeat.LeaseLost
                    ? "The task lease was lost before the audit started waiting."
                    : $"The lease heartbeat failed: {heartbeat.Failure!.Message}");
        }

        await EmitSafeAsync(
            run.Id,
            "prompt.sent",
            new
            {
                sessionId = created.Id,
                agent = role.AgentName,
                model = model?.Id,
                characters = prompt.Length,
                mode = "audit"
            },
            cancellationToken);

        if (!await TryTransitionToRunningAsync(run.Id, cancellationToken))
        {
            await InterruptOnceAsync(execution);
            var stored = await LoadRunAsync(run.Id, CancellationToken.None);
            return RunOutcome.FromRun(stored);
        }

        await MarkAgentWorkingAsync(run.Id, run.AgentInstanceId, claim.Task, CancellationToken.None);

        var wait = await WaitForIdleAsync(
            claim,
            execution,
            created.Id,
            handle,
            heartbeat,
            settings,
            cancellationToken);
        if (wait is not null)
        {
            return wait;
        }

        OpenCodeMessages messages;
        OpenCodeStats stats;
        try
        {
            messages = await openCode.GetMessagesAsync(created.Id, heartbeat.Token);
            stats = await openCode.GetStatsAsync(created.Id, heartbeat.Token);
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            return await FailAsync(
                execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost while collecting the audit result.");
        }
        catch (OpenCodeException ex) when (IsInfrastructureFailure(ex))
        {
            return await FailAsync(
                execution,
                RunFailureReason.Infrastructure,
                $"The worker or OpenCode lane could not collect the audit result: {ex.Message}");
        }
        catch (OpenCodeException ex)
        {
            return await FailAsync(
                execution,
                RunFailureReason.OpenCodeFailed,
                $"The audit result could not be collected: {ex.Message}");
        }

        var evidence = new OpenCodeEvidence(messages, stats, null, null);
        evidence = await PersistEvidenceAsync(run.Id, evidence, cancellationToken);

        if (heartbeat.Failure is not null)
        {
            return await FailAsync(
                execution,
                RunFailureReason.Unexpected,
                $"The lease heartbeat failed: {heartbeat.Failure.Message}");
        }

        if (heartbeat.LeaseLost)
        {
            return await FailAsync(
                execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost after the audit became idle.");
        }

        var openCodeFailure = DescribeOpenCodeFailure(evidence, requireDiff: false);
        if (openCodeFailure is not null)
        {
            return await FailAsync(execution, RunFailureReason.OpenCodeFailed, openCodeFailure);
        }

        var parsed = AuditReportParser.Parse(messages.Summary);
        if (!parsed.Succeeded)
        {
            await PersistAuditFailureAsync(audit.Id, parsed, messages.Summary, cancellationToken);
            return await FailAsync(
                execution,
                RunFailureReason.AuditReportInvalid,
                $"The audit report was not accepted ({parsed.Error}): {parsed.Message}");
        }

        var report = parsed.Report!;
        await PersistAuditReportAsync(audit.Id, report, cancellationToken);

        AuditRemediationResult? remediation = null;
        if (audit.Mode == AuditMode.AutoCreate && auditRemediation is not null)
        {
            try
            {
                remediation = await auditRemediation.AutoCreateAsync(
                    project.Id,
                    audit.Id,
                    "audit:" + run.Id,
                    CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(
                    ex,
                    "The audit {AuditId} report was stored, but automatic remediation tasks failed; the findings remain Open.",
                    audit.Id);
            }
        }

        var refreshed = await LoadAuditReportAsync(claim.TaskId, CancellationToken.None);
        var findingCount = refreshed?.FindingCount ?? report.Findings.Count;
        var reportStatus = refreshed?.Status ?? ProjectAuditStatus.ReportReady;
        var summaryText = string.IsNullOrWhiteSpace(report.Summary)
            ? $"Audit complete with {findingCount} finding(s); the report is {reportStatus}."
            : report.Summary;

        await EmitSafeAsync(
            run.Id,
            "audit.report.stored",
            new
            {
                auditId = audit.Id,
                scope = audit.Scope.ToString(),
                mode = audit.Mode.ToString(),
                status = reportStatus.ToString(),
                findingCount,
                createdTasks = remediation?.Created ?? 0,
                existingTasks = remediation?.Existing ?? 0,
                unresolvedRoles = remediation?.RoleUnresolved ?? 0
            },
            cancellationToken);

        if (!await TrySetAuditRunSucceededAsync(
                execution,
                summaryText,
                handle.Path,
                handle.Branch,
                CancellationToken.None))
        {
            var stored = await LoadRunAsync(run.Id, CancellationToken.None);
            if (stored.Status == RunStatus.Succeeded)
            {
                return new RunOutcome
                {
                    RunId = stored.Id,
                    Status = stored.Status,
                    Summary = stored.Summary,
                    WorktreePath = stored.WorktreePath,
                    BranchName = stored.BranchName,
                    AuditCompleted = true
                };
            }

            return await FailAsync(
                execution,
                RunFailureReason.LeaseLost,
                "The audit run could not be marked succeeded under its lease.");
        }

        await EmitSafeAsync(
            run.Id,
            "run.succeeded",
            new
            {
                mode = "audit",
                auditId = audit.Id,
                status = reportStatus.ToString(),
                findingCount,
                createdTasks = remediation?.Created ?? 0,
                existingTasks = remediation?.Existing ?? 0,
                summary = summaryText,
                costUsd = stats.Cost,
                tokens = stats.Tokens,
                repository = handle.Path
            },
            CancellationToken.None);

        logger.LogInformation(
            "Audit run {RunId} for task {TaskId} stored {Count} finding(s) with status {Status}; no commit, verify, reviewer or merge.",
            run.Id,
            claim.TaskId,
            findingCount,
            reportStatus);

        return new RunOutcome
        {
            RunId = run.Id,
            Status = RunStatus.Succeeded,
            Summary = summaryText,
            WorktreePath = handle.Path,
            BranchName = handle.Branch,
            AuditCompleted = true
        };
    }

    /// <summary>
    /// Marks a finished audit run Succeeded without changing the task. The lifecycle owns the
    /// Running -> Done transition, and the row must never carry a commit: an audit is not a change.
    /// </summary>
    private async Task<bool> TrySetAuditRunSucceededAsync(
        ExecutionState execution,
        string summary,
        string? worktreePath,
        string? branch,
        CancellationToken cancellationToken)
    {
        var succeeded = RunStateMachine.Transition(RunStatus.Running, RunStatus.Succeeded).ToString();
        var endedAt = time.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "Runs"
            SET "Status" = {succeeded},
                "EndedAt" = {endedAt},
                "Summary" = {CapText(summary, 8000)},
                "WorktreePath" = {worktreePath},
                "BranchName" = {branch},
                "CommitSha" = NULL,
                "DiffStat" = NULL,
                "FailureReason" = NULL
            WHERE "Id" = {execution.RunId}
              AND "Status" = 'Running'
            """,
            cancellationToken);

        return rows == 1;
    }

    private async Task<ProjectAudit?> LoadAuditReportAsync(
        Guid auditTaskId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.ProjectAudits
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.AuditTaskId == auditTaskId, cancellationToken);
    }

    private async Task MarkAuditRunningAsync(Guid auditId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await db.ProjectAudits
            .Where(row => row.Id == auditId &&
                          row.Status != ProjectAuditStatus.Completed &&
                          row.Status != ProjectAuditStatus.Cancelled)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(row => row.Status, ProjectAuditStatus.Running)
                    .SetProperty(row => row.StartedAt, row => row.StartedAt ?? now)
                    .SetProperty(row => row.UpdatedAt, now),
                cancellationToken);
    }

    private async Task PersistAuditReportAsync(
        Guid auditId,
        AuditReport report,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var audit = await db.ProjectAudits
            .Include(row => row.Findings)
            .SingleAsync(row => row.Id == auditId, cancellationToken);

        db.AuditFindings.RemoveRange(audit.Findings);

        audit.Summary = report.Summary;
        audit.Status = ProjectAuditStatus.ReportReady;
        audit.FindingCount = report.Findings.Count;
        audit.Error = null;
        audit.StartedAt ??= now;
        audit.CompletedAt = now;
        audit.UpdatedAt = now;

        var order = 0;
        foreach (var finding in report.Findings)
        {
            db.AuditFindings.Add(new AuditFinding
            {
                ProjectId = audit.ProjectId,
                ProjectAuditId = audit.Id,
                ReportOrder = order++,
                Severity = finding.Severity,
                Area = finding.Area,
                Title = finding.Title,
                Evidence = finding.Evidence,
                Impact = finding.Impact,
                SuggestedFix = finding.SuggestedFix,
                TestGap = finding.TestGap,
                SuggestedRole = finding.SuggestedRole,
                Priority = AuditSeverityRules.PriorityFor(finding.Severity),
                Status = AuditFindingStatus.Open,
                CreatedAt = now,
                UpdatedAt = now
            });
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task PersistAuditFailureAsync(
        Guid auditId,
        AuditReportParseResult parsed,
        string? rawOutput,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var excerpt = CapText(
            KnowledgeSecretScanner.Redact(KnowledgeText.Clean(rawOutput)),
            1200);
        var error = CapText(
            $"{parsed.Error}: {parsed.Message}" +
            (string.IsNullOrWhiteSpace(excerpt) ? string.Empty : $"\nRaw excerpt: {excerpt}"),
            4000);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var audit = await db.ProjectAudits
            .Include(row => row.Findings)
            .SingleAsync(row => row.Id == auditId, cancellationToken);
        db.AuditFindings.RemoveRange(audit.Findings);
        audit.Status = ProjectAuditStatus.Failed;
        audit.Summary = string.Empty;
        audit.FindingCount = 0;
        audit.Error = error;
        audit.StartedAt ??= now;
        audit.CompletedAt = now;
        audit.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<AuditDossier> BuildAuditDossierAsync(
        Guid projectId,
        KnowledgePromptContext? knowledge,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var counts = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == projectId)
            .GroupBy(task => task.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);

        var recent = await db.Runs
            .AsNoTracking()
            .Where(run => run.Task.ProjectId == projectId)
            .OrderByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .Take(10)
            .Select(run => new
            {
                run.Task.Title,
                run.Status,
                run.FailureReason,
                run.StartedAt
            })
            .ToListAsync(cancellationToken);

        var titles = knowledge?.Citations
            .Select(citation => citation.Title)
            .Where(title => !string.IsNullOrWhiteSpace(title))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToArray() ?? [];

        return new AuditDossier(
            counts.Select(row => new AuditDossierStatus(row.Status, row.Count)).ToArray(),
            recent.Select(row => new AuditDossierRun(
                row.Title,
                row.Status,
                row.FailureReason,
                row.StartedAt)).ToArray(),
            counts.Where(row => row.Status == WorkItemStatus.Review).Sum(row => row.Count),
            counts.Where(row => row.Status == WorkItemStatus.Blocked).Sum(row => row.Count),
            titles);
    }

    /// <summary>
    /// Marks a finished orchestrator run Succeeded. This is deliberately a separate transaction
    /// from the lifecycle transaction that moves the goal and creates its children, so a crash in
    /// between leaves a Succeeded run with no commit while the goal is still Running. Lease
    /// recovery recognises exactly that shape (Succeeded, no commit) as a delegation crash and
    /// requeues the goal instead of sending it to code review. The row must therefore never carry
    /// a commit here: a commit is what distinguishes a builder success, which recovery keeps for
    /// review.
    /// </summary>
    private async Task<bool> TrySetDelegatedRunSucceededAsync(
        ExecutionState execution,
        string summary,
        string repositoryPath,
        string branch,
        CancellationToken cancellationToken)
    {
        var succeeded = RunStateMachine.Transition(RunStatus.Running, RunStatus.Succeeded).ToString();
        var endedAt = time.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "Runs"
            SET "Status" = {succeeded},
                "EndedAt" = {endedAt},
                "Summary" = {CapText(summary, 8000)},
                "WorktreePath" = {repositoryPath},
                "BranchName" = {branch},
                "CommitSha" = NULL,
                "DiffStat" = NULL,
                "FailureReason" = NULL
            WHERE "Id" = {execution.RunId}
              AND "Status" = 'Running'
            """,
            cancellationToken);

        return rows == 1;
    }

    private async Task<IReadOnlyList<AssignableRole>> LoadAssignableRolesAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var rows = await db.Agents
            .AsNoTracking()
            .Where(agent => agent.ProjectId == projectId)
            .OrderBy(agent => agent.DeskIndex)
            .ThenBy(agent => agent.Id)
            .Select(agent => new
            {
                agent.RoleId,
                agent.Role.Name,
                agent.Role.SystemPrompt
            })
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(row => row.RoleId)
            .Select(group => new AssignableRole(
                group.Key,
                group.First().Name,
                PurposeOf(group.First().SystemPrompt)))
            .Where(role => !IsOrchestratorName(role.Name) && !IsReviewerName(role.Name))
            .OrderBy(role => role.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task<IReadOnlyList<string>> LoadExistingTaskLinesAsync(
        Guid projectId,
        Guid currentTaskId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var rows = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == projectId &&
                task.Id != currentTaskId &&
                task.Status != WorkItemStatus.Cancelled)
            .OrderByDescending(task => task.CreatedAt)
            .Take(80)
            .Select(task => new { task.Title, task.Status })
            .ToListAsync(cancellationToken);

        return rows
            .Select(row => $"[{row.Status}] {row.Title}")
            .ToArray();
    }

    private static string PurposeOf(string? systemPrompt)
    {
        var cleaned = systemPrompt?.Trim() ?? string.Empty;
        if (cleaned.Length == 0)
        {
            return "Specialist agent.";
        }

        return cleaned.Length <= 200 ? cleaned : cleaned[..200];
    }

    private static bool IsOrchestrator(Role role) => IsOrchestratorName(role.Name);

    private static bool IsOrchestratorName(string? roleName) =>
        string.Equals(roleName?.Trim(), "Orchestrator", StringComparison.OrdinalIgnoreCase);

    private static bool IsReviewerName(string? roleName) =>
        string.Equals(roleName?.Trim(), "Reviewer", StringComparison.OrdinalIgnoreCase);

    private sealed record AssignableRole(Guid Id, string Name, string Purpose);

    private async Task<Resolution> ResolveAsync(TaskClaim claim, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var project = await db.Projects
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == claim.ProjectId, cancellationToken);

        if (project is null)
        {
            return Resolution.Failed(
                RunOutcome.NotStarted(
                    RunFailureReason.ProjectMissing,
                    $"Project '{claim.ProjectId}' does not exist."));
        }

        if (string.IsNullOrWhiteSpace(claim.Task.Title))
        {
            return Resolution.Failed(
                RunOutcome.NotStarted(
                    RunFailureReason.PromptFailed,
                    "Task title is empty; the run prompt cannot be rendered."));
        }

        if (string.IsNullOrWhiteSpace(claim.Task.Description))
        {
            return Resolution.Failed(
                RunOutcome.NotStarted(
                    RunFailureReason.PromptFailed,
                    "Task description is empty; the run prompt cannot be rendered."));
        }

        if (string.IsNullOrWhiteSpace(claim.Task.AcceptanceCriteria))
        {
            return Resolution.Failed(
                RunOutcome.NotStarted(
                    RunFailureReason.PromptFailed,
                    "Task acceptance criteria are empty; the run prompt cannot be rendered."));
        }

        if (claim.Task.RoleId is not { } roleId)
        {
            return Resolution.Failed(
                RunOutcome.NotStarted(
                    RunFailureReason.AgentMissing,
                    "Task has no RoleId, so no agent instance can execute it."));
        }

        var role = await db.Roles
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == roleId, cancellationToken);

        if (role is null)
        {
            return Resolution.Failed(
                RunOutcome.NotStarted(
                    RunFailureReason.AgentMissing,
                    $"Role '{roleId}' does not exist."));
        }

        // The queue reserves an idle agent of the role when it claims the task, so concurrent
        // tasks of one role use distinct agents. AssignRunAsync honours that reservation.
        if (string.IsNullOrWhiteSpace(role.AgentName))
        {
            return Resolution.Failed(
                RunOutcome.NotStarted(
                    RunFailureReason.PromptFailed,
                    "Role.AgentName is empty; OpenCode cannot select an agent."));
        }

        if (!IsOrchestrator(role)
            && claim.Task.Kind is not (TaskKind.DesignStudy or TaskKind.Audit)
            && string.IsNullOrWhiteSpace(project.VerifyCommand))
        {
            return Resolution.Failed(
                RunOutcome.NotStarted(
                    RunFailureReason.VerifyFailed,
                    "Project.VerifyCommand is not configured; execution requires a verify command before a run can start."));
        }

        return await AssignRunAsync(claim, project, role, cancellationToken);
    }

    /// <summary>
    /// A temporary agent may run only while its boost is active, and a task-set boost's agent may
    /// run only one of the tasks captured at start. Permanent agents are always eligible. This is
    /// the executor-side mirror of the queue claim guard; the executor must not pick a different
    /// temporary agent than the queue would have allowed.
    /// </summary>
    private static bool IsAgentEligibleForTask(
        AgentInstance agent,
        TemporaryBoost? boost,
        Guid taskId,
        DateTimeOffset now) =>
        AgentEligibility.IsEligible(agent, boost, taskId, now);

    /// <summary>
    /// Chooses an agent for the claimed task and inserts the run row in a single transaction.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The queue's reserved agent is the fast path. When it is still eligible the run uses exactly
    /// that agent. A legacy/hand-built claim without a reservation keeps the idle-first order and
    /// may reuse a busy agent only when every eligible agent is busy (least busy first).
    /// </para>
    /// <para>
    /// When the reservation is ineligible, the fallback must be idle (no active run, no other live
    /// claim) and its worker must have a free effective session slot. The worker is re-checked
    /// under the same transaction-scoped advisory lock the queue claim takes, so a competing claim
    /// cannot fill the lane between the check and the insert. No idle/capacity candidate returns
    /// <see cref="RunFailureReason.ActiveRunExists"/> without a run; the lifecycle applies that
    /// no-fault outcome on the infrastructure budget, so the normal agent attempt is not spent.
    /// A used fallback updates <see cref="TaskItem.ClaimedAgentId"/> under the claim lease.
    /// </para>
    /// <para>
    /// A transaction-scoped advisory lock on the project/role pair serialises the choice: two
    /// claims that start at the same moment cannot both observe the same idle agent before either
    /// run is inserted. The run insert keeps the existing claim guard (Running, owner, attempt,
    /// live lease) and the one-active-run-per-task index untouched.
    /// </para>
    /// </remarks>
    private async Task<Resolution> AssignRunAsync(
        TaskClaim claim,
        Project project,
        Role role,
        CancellationToken cancellationToken)
    {
        // Production enables NpgsqlRetryingExecutionStrategy, so the user-initiated transaction
        // runs through the context's execution strategy like every other executor transaction.
        await using var strategyDb = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyDb.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(
            async token =>
            {
                await using var db = await factory.CreateDbContextAsync(token);
                await using var transaction = await db.Database.BeginTransactionAsync(token);

                // The lock is held until commit/rollback. It covers the whole choose-and-insert
                // window, so the next claim for this role sees the run inserted here as active.
                var roleLock = $"run-agent:{claim.ProjectId:N}:{role.Id:N}";
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({roleLock}, 0))",
                    token);

                var boostNow = time.GetUtcNow();
                var allCandidates = await db.Agents
                    .AsNoTracking()
                    .Where(row => row.ProjectId == claim.ProjectId && row.RoleId == role.Id)
                    .Select(row => new AgentCandidate(
                        row,
                        db.Runs.Count(run =>
                            run.AgentInstanceId == row.Id &&
                            (run.Status == RunStatus.Starting ||
                             run.Status == RunStatus.Running ||
                             run.Status == RunStatus.WaitingForApproval)),
                        db.TaskItems.Count(task =>
                            task.ClaimedAgentId == row.Id &&
                            task.Status == WorkItemStatus.Running &&
                            task.Id != claim.TaskId)))
                    .ToListAsync(token);

                // A projection that contains an entity can silently drop Include(); load the
                // boost rows separately so the task-set guard is real, not dependent on a null nav.
                var candidateBoostIds = allCandidates
                    .Select(candidate => candidate.Agent.TemporaryBoostId)
                    .Where(id => id is not null)
                    .Select(id => id!.Value)
                    .Distinct()
                    .ToArray();
                var candidateBoosts = candidateBoostIds.Length == 0
                    ? new Dictionary<Guid, TemporaryBoost>()
                    : await db.TemporaryBoosts
                        .AsNoTracking()
                        .Where(boost => candidateBoostIds.Contains(boost.Id))
                        .ToDictionaryAsync(boost => boost.Id, token);

                // The queue reserves an agent only while it is allowed to claim the task. If a boost
                // is stopped or expires between that claim and this assignment, the claim is
                // already in flight: keep the reserved temporary agent so its run can finish
                // instead of failing the human's task with AgentMissing. Cleanup retains the row
                // for exactly this window.
                var claimedAgentId = claim.Task.ClaimedAgentId;
                var candidates = allCandidates
                    .Where(candidate =>
                        candidate.Agent.Id == claimedAgentId
                        || IsAgentEligibleForTask(
                            candidate.Agent,
                            candidate.Agent.TemporaryBoostId is { } boostId
                                ? candidateBoosts.GetValueOrDefault(boostId)
                                : null,
                            claim.TaskId,
                            boostNow))
                    .ToList();

                if (candidates.Count == 0)
                {
                    return Resolution.Failed(
                        RunOutcome.NotStarted(
                            RunFailureReason.AgentMissing,
                            $"No agent instance exists for project '{claim.ProjectId}' and role '{role.Id}'."));
                }

                var workerIds = candidates
                    .Select(candidate => candidate.Agent.WorkerId ?? project.DefaultWorkerId)
                    .Where(id => id is not null)
                    .Select(id => id!.Value)
                    .Distinct()
                    .ToList();

                var workers = await db.Workers
                    .AsNoTracking()
                    .Where(worker => workerIds.Contains(worker.Id))
                    .ToDictionaryAsync(worker => worker.Id, token);

                var now = time.GetUtcNow();
                var eligible = new List<EligibleAgent>(candidates.Count);
                RunOutcome? firstFailure = null;

                foreach (var candidate in candidates
                             .OrderBy(row => row.Agent.DeskIndex)
                             .ThenBy(row => row.Agent.Id))
                {
                    var configuredModel = string.IsNullOrWhiteSpace(candidate.Agent.Model)
                        ? role.Model
                        : candidate.Agent.Model;
                    if (!OpenCodeModelRefParser.TryParse(
                            configuredModel,
                            out var candidateModel,
                            out var modelError))
                    {
                        firstFailure ??= RunOutcome.NotStarted(
                            RunFailureReason.PromptFailed,
                            $"Agent.Model/Role.Model is not a valid model reference: {modelError}");
                        continue;
                    }

                    var candidateWorkerId = candidate.Agent.WorkerId ?? project.DefaultWorkerId;
                    if (candidateWorkerId is { } assignedWorkerId)
                    {
                        if (!workers.TryGetValue(assignedWorkerId, out var worker) ||
                            worker.RevokedAt is not null)
                        {
                            firstFailure ??= RunOutcome.NotStarted(
                                RunFailureReason.OpenCodeFailed,
                                "The assigned worker does not exist or is revoked.");
                            continue;
                        }

                        if (worker.LastSeenAt is not { } seen ||
                            now - seen > WorkerHealthPolicy.OnlineWindowFor(worker.HeartbeatSeconds))
                        {
                            firstFailure ??= RunOutcome.NotStarted(
                                RunFailureReason.OpenCodeFailed,
                                $"The assigned worker '{worker.Name}' is offline.");
                            continue;
                        }
                    }

                    eligible.Add(new EligibleAgent(
                        candidate.Agent,
                        candidate.ActiveRuns,
                        candidate.ClaimedTasks,
                        candidateModel,
                        candidateWorkerId));
                }

                if (eligible.Count == 0)
                {
                    return Resolution.Failed(
                        firstFailure ?? RunOutcome.NotStarted(
                            RunFailureReason.AgentMissing,
                            $"No agent instance can execute project '{claim.ProjectId}' role '{role.Id}'."));
                }

                // The queue reserved an idle agent atomically at claim time; use exactly that one.
                // A hand-built or legacy claim without a reservation keeps the idle-first order.
                EligibleAgent? selected;
                if (claim.Task.ClaimedAgentId is { } reservedAgentId)
                {
                    selected = eligible.FirstOrDefault(
                        candidate => candidate.Agent.Id == reservedAgentId);
                    if (selected is null)
                    {
                        // The reserved agent may have gone offline, been revoked, or lost its
                        // model since the claim. Never fail a valid claim while another healthy
                        // same-role agent can run it. The fallback must itself be idle and have a
                        // free worker lane: reusing a busy agent or a full worker here would
                        // bypass the queue's one-run-per-agent and capacity invariants (S8/R9).
                        logger.LogWarning(
                            "The agent '{ReservedAgentId}' reserved for task {TaskId} is no longer eligible; looking for an idle same-role agent with free worker capacity.",
                            reservedAgentId,
                            claim.TaskId);

                        var fallback = await ChooseIdleFallbackAsync(
                            db,
                            eligible,
                            workers,
                            claim,
                            token);
                        if (fallback.Failure is not null)
                        {
                            logger.LogWarning(
                                "No idle fallback with worker capacity is available for task {TaskId}: {Feedback}",
                                claim.TaskId,
                                fallback.Failure.Feedback);
                            return Resolution.Failed(fallback.Failure);
                        }

                        selected = fallback.Agent!;
                        logger.LogWarning(
                            "Task {TaskId} is falling back from reserved agent '{ReservedAgentId}' to idle agent '{FallbackAgentId}' on worker '{WorkerId}'.",
                            claim.TaskId,
                            reservedAgentId,
                            selected.Agent.Id,
                            selected.WorkerId);
                    }
                }
                else
                {
                    // An idle agent always wins. Only when every eligible agent is busy is one
                    // reused, and then the least busy (then lowest desk) agent is chosen.
                    selected = eligible
                        .OrderBy(candidate => candidate.ActiveRuns)
                        .ThenBy(candidate => candidate.Agent.DeskIndex)
                        .ThenBy(candidate => candidate.Agent.Id)
                        .First();
                }

                // The task row is the capacity/board source while the claim is live. A fallback
                // agent (or a legacy claim without a reservation) must move ClaimedAgentId under
                // the same lease guard as the run insert; otherwise the queue counts the session
                // against the stale reserved agent and the board shows the wrong owner (R9).
                if (selected.Agent.Id != claim.Task.ClaimedAgentId)
                {
                    var claimedAt = time.GetUtcNow();
                    var runningTask = WorkItemStatus.Running.ToString();
                    var reassigned = await db.Database.ExecuteSqlInterpolatedAsync(
                        $"""
                        UPDATE "TaskItems"
                        SET "ClaimedAgentId" = {selected.Agent.Id}
                        WHERE "Id" = {claim.TaskId}
                          AND "Status" = {runningTask}
                          AND "LeaseOwner" = {claim.LeaseOwner}
                          AND "Attempts" = {claim.Attempt}
                          AND "LeaseUntil" > {claimedAt}
                        """,
                        token);

                    if (reassigned != 1)
                    {
                        await transaction.RollbackAsync(CancellationToken.None);
                        logger.LogWarning(
                            "Task {TaskId} attempt {Attempt} no longer matches its live claim; ClaimedAgentId was not updated to {AgentId} and no run was inserted.",
                            claim.TaskId,
                            claim.Attempt,
                            selected.Agent.Id);

                        return Resolution.Failed(
                            RunOutcome.NotStarted(
                                RunFailureReason.LeaseLost,
                                "The task claim is no longer current; the task is not Running under this owner/attempt with a live lease."));
                    }
                }

                Run? run;
                try
                {
                    run = await InsertRunAsync(db, claim, selected.Agent, selected.WorkerId, token);
                }
                catch (Exception ex) when (IsConstraintViolation(ex, "ux_runs_active_task"))
                {
                    logger.LogWarning(
                        "Task {TaskId} already has an active run; attempt {Attempt} was not started.",
                        claim.TaskId,
                        claim.Attempt);

                    return Resolution.Failed(
                        RunOutcome.NotStarted(
                            RunFailureReason.ActiveRunExists,
                            "Another run is already active for this task."));
                }
                catch (Exception ex) when (IsConstraintViolation(ex, "ux_runs_task_attempt"))
                {
                    // The queue gives a new attempt number, so a collision means the durable state
                    // is inconsistent (for example a hand-written claim). Starting would corrupt
                    // evidence.
                    logger.LogWarning(
                        ex,
                        "Task {TaskId} already has a run with attempt {Attempt}; the attempt was not started.",
                        claim.TaskId,
                        claim.Attempt);

                    return Resolution.Failed(
                        RunOutcome.NotStarted(
                            RunFailureReason.Unexpected,
                            $"Attempt {claim.Attempt} already has a run for this task."));
                }
                catch (PostgresException ex)
                {
                    // A PostgreSQL data error is not an outage. Return a typed outcome rather than
                    // throwing through the supervisor loop.
                    logger.LogWarning(
                        ex,
                        "Run row for task {TaskId} attempt {Attempt} could not be inserted: {Message}",
                        claim.TaskId,
                        claim.Attempt,
                        ex.MessageText);

                    return Resolution.Failed(
                        RunOutcome.NotStarted(
                            RunFailureReason.Unexpected,
                            $"The run row could not be inserted: {ex.MessageText}"));
                }
                catch (DbUpdateException ex) when (ex.InnerException is PostgresException postgres)
                {
                    logger.LogWarning(
                        ex,
                        "Run row for task {TaskId} attempt {Attempt} could not be inserted: {Message}",
                        claim.TaskId,
                        claim.Attempt,
                        postgres.MessageText);

                    return Resolution.Failed(
                        RunOutcome.NotStarted(
                            RunFailureReason.Unexpected,
                            $"The run row could not be inserted: {postgres.MessageText}"));
                }

                if (run is null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    logger.LogWarning(
                        "Task {TaskId} attempt {Attempt} no longer matches its live claim; the run was not inserted.",
                        claim.TaskId,
                        claim.Attempt);

                    return Resolution.Failed(
                        RunOutcome.NotStarted(
                            RunFailureReason.LeaseLost,
                            "The task claim is no longer current; the task is not Running under this owner/attempt with a live lease."));
                }

                await transaction.CommitAsync(CancellationToken.None);

                return new Resolution(
                    project,
                    role,
                    selected.Agent,
                    selected.Model,
                    null,
                    selected.WorkerId,
                    run);
            },
            cancellationToken);
    }

    /// <summary>
    /// Chooses the fallback agent when the queue's reserved agent is no longer eligible.
    /// </summary>
    /// <remarks>
    /// A fallback is only valid when the agent has no active run and no other live claim, and its
    /// worker still has a free effective session slot. The worker advisory lock is the same lock the
    /// queue's claim takes, so the load read and a competing claim/assignment cannot both pass. The
    /// pre-lock scan only skips obviously full workers; after taking the lock the worker, agent and
    /// load are re-read. A failed re-check returns a typed no-fault outcome for the lifecycle to
    /// requeue on the infrastructure budget instead of inserting a run that would overcommit.
    /// </remarks>
    private async Task<FallbackSelection> ChooseIdleFallbackAsync(
        AtriumDbContext db,
        IReadOnlyList<EligibleAgent> eligible,
        IReadOnlyDictionary<Guid, WorkerNode> workers,
        TaskClaim claim,
        CancellationToken cancellationToken)
    {
        var idle = eligible
            .Where(candidate => candidate.ActiveRuns == 0 && candidate.ClaimedTasks == 0)
            .OrderBy(candidate => candidate.Agent.DeskIndex)
            .ThenBy(candidate => candidate.Agent.Id)
            .ToList();
        var now = time.GetUtcNow();

        if (idle.Count == 0)
        {
            return FallbackSelection.Failed(
                "The reserved agent is no longer eligible and every same-role agent already has an active run or live claim; the task was not started.");
        }

        foreach (var candidate in idle)
        {
            if (candidate.WorkerId is not { } workerId)
            {
                // Server-local OpenCode is bounded by the roster, not a worker session lane.
                return FallbackSelection.Selected(candidate);
            }

            if (!workers.TryGetValue(workerId, out var worker))
            {
                continue;
            }

            var capacity = WorkerHardwareCapacity.EffectiveOrDefault(
                worker.EffectiveSessionCapacity,
                worker.RecommendedSessionCapacity);
            var load = await CountWorkerLoadAsync(db, workerId, claim.TaskId, cancellationToken);
            if (load >= capacity)
            {
                continue;
            }

            // The queue claim takes this same transaction-scoped lock before counting the worker.
            // Take only this one worker's lock: a failed re-check returns to the queue instead of
            // taking another worker's lock and creating a lock-order cycle.
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({workerId.ToString("D")}, 0))",
                cancellationToken);

            // The snapshot before the lock is only a hint. Re-read the worker's current cap, the
            // candidate's live work and the worker load under the lock; another claim may have
            // filled the lane while this transaction waited.
            var lockedWorker = await db.Workers
                .AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == workerId, cancellationToken);
            if (lockedWorker is null ||
                lockedWorker.RevokedAt is not null ||
                lockedWorker.LastSeenAt is not { } seen ||
                now - seen > TimeSpan.FromSeconds(WorkerTokens.OnlineSeconds))
            {
                return FallbackSelection.Failed(
                    $"The fallback worker for agent '{candidate.Agent.DisplayName}' no longer exists, is revoked or is offline; the task was not started.");
            }

            capacity = WorkerHardwareCapacity.EffectiveOrDefault(
                lockedWorker.EffectiveSessionCapacity,
                lockedWorker.RecommendedSessionCapacity);
            var candidateBusy = await db.Runs
                    .AsNoTracking()
                    .AnyAsync(
                        run => run.AgentInstanceId == candidate.Agent.Id &&
                               (run.Status == RunStatus.Starting ||
                                run.Status == RunStatus.Running ||
                                run.Status == RunStatus.WaitingForApproval),
                        cancellationToken)
                || await db.TaskItems
                    .AsNoTracking()
                    .AnyAsync(
                        task => task.ClaimedAgentId == candidate.Agent.Id &&
                                task.Status == WorkItemStatus.Running &&
                                task.Id != claim.TaskId,
                        cancellationToken);
            if (candidateBusy)
            {
                return FallbackSelection.Failed(
                    $"The fallback agent '{candidate.Agent.DisplayName}' is no longer idle; the task was not started.");
            }

            load = await CountWorkerLoadAsync(db, workerId, claim.TaskId, cancellationToken);
            if (load >= capacity)
            {
                return FallbackSelection.Failed(
                    $"The fallback worker '{lockedWorker.Name}' has no free effective session capacity ({load} of {capacity} in use); the task was not started.");
            }

            return FallbackSelection.Selected(candidate);
        }

        return FallbackSelection.Failed(
            "The reserved agent is no longer eligible and no idle same-role agent has a worker with free effective session capacity; the task was not started.");
    }

    /// <summary>
    /// Counts the live work a worker's effective session cap covers: distinct tasks with a live
    /// claim resolving to the worker plus active runs that target it. A task claimed but not yet
    /// inserted as a run counts once, so the claim-to-run window cannot oversubscribe the worker.
    /// The current claim is excluded because it will occupy the slot this assignment is deciding.
    /// </summary>
    private static async Task<int> CountWorkerLoadAsync(
        AtriumDbContext db,
        Guid workerId,
        Guid excludeTaskId,
        CancellationToken cancellationToken)
    {
        var defaultProjectIds = await db.Projects
            .AsNoTracking()
            .Where(project => project.DefaultWorkerId == workerId)
            .Select(project => project.Id)
            .ToListAsync(cancellationToken);

        var agentIds = await db.Agents
            .AsNoTracking()
            .Where(agent => agent.WorkerId == workerId ||
                            (agent.WorkerId == null && defaultProjectIds.Contains(agent.ProjectId)))
            .Select(agent => agent.Id)
            .ToListAsync(cancellationToken);

        List<Guid> claimedTaskIds = agentIds.Count == 0
            ? []
            : await db.TaskItems
                .AsNoTracking()
                .Where(task => task.Status == WorkItemStatus.Running &&
                               task.Id != excludeTaskId &&
                               task.ClaimedAgentId != null &&
                               agentIds.Contains(task.ClaimedAgentId.Value))
                .Select(task => task.Id)
                .ToListAsync(cancellationToken);

        if (defaultProjectIds.Count > 0)
        {
            var unclaimedDefaultTaskIds = await db.TaskItems
                .AsNoTracking()
                .Where(task => task.Status == WorkItemStatus.Running &&
                               task.Id != excludeTaskId &&
                               task.ClaimedAgentId == null &&
                               defaultProjectIds.Contains(task.ProjectId))
                .Select(task => task.Id)
                .ToListAsync(cancellationToken);
            claimedTaskIds.AddRange(unclaimedDefaultTaskIds);
        }

        var runTaskIds = await db.Runs
            .AsNoTracking()
            .Where(run => run.WorkerId == workerId &&
                          run.TaskId != excludeTaskId &&
                          (run.Status == RunStatus.Starting ||
                           run.Status == RunStatus.Running ||
                           run.Status == RunStatus.WaitingForApproval))
            .Select(run => run.TaskId)
            .Distinct()
            .ToListAsync(cancellationToken);

        return claimedTaskIds.Union(runTaskIds).Count();
    }

    private async Task<Run?> InsertRunAsync(
        AtriumDbContext db,
        TaskClaim claim,
        AgentInstance agent,
        Guid? workerId,
        CancellationToken cancellationToken)
    {
        var runId = Guid.CreateVersion7();
        var startedAt = time.GetUtcNow();
        var starting = RunStatus.Starting.ToString();
        var running = WorkItemStatus.Running.ToString();

        // A claim is a snapshot. Insert only while the task is still Running at the exact
        // attempt/owner and with a live lease; a stale claim after Review/Ready must not create a
        // Starting run that could adopt the worktree.
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "Runs" ("Id", "TaskId", "AgentInstanceId", "WorkerId", "Status", "Attempt", "StartedAt", "CostUsd", "Tokens")
            SELECT {runId}, {claim.TaskId}, {agent.Id}, {workerId}, {starting}, {claim.Attempt}, {startedAt}, 0, 0
            FROM "TaskItems"
            WHERE "Id" = {claim.TaskId}
              AND "Status" = {running}
              AND "LeaseOwner" = {claim.LeaseOwner}
              AND "Attempts" = {claim.Attempt}
              AND "LeaseUntil" > {startedAt}
            """,
            cancellationToken);

        if (inserted != 1)
        {
            return null;
        }

        return await db.Runs
            .AsNoTracking()
            .SingleAsync(row => row.Id == runId, cancellationToken);
    }

    /// <summary>
    /// The latest durable worktree state for this task when it says the previous checkout is unsafe
    /// to reuse. Lease recovery writes <see cref="WorktreeEventTypes.Unsafe"/> when it could not
    /// interrupt the orphaned OpenCode session; a later created/reused/recreated/retained event
    /// clears it. Only earlier attempts are considered, so the current run can never match itself.
    /// </summary>
    private async Task<UnsafeWorktree?> LoadUnsafeWorktreeAsync(
        TaskClaim claim,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var latest = await db.RunEvents
            .AsNoTracking()
            .Where(row => row.Run.TaskId == claim.TaskId &&
                          row.Run.Attempt < claim.Attempt &&
                          WorktreeEventTypes.All.Contains(row.Type))
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .Select(row => new { row.Type, row.PayloadJson })
            .FirstOrDefaultAsync(cancellationToken);

        if (latest is null ||
            !string.Equals(latest.Type, WorktreeEventTypes.Unsafe, StringComparison.Ordinal))
        {
            return null;
        }

        UnsafeWorktreePayload? payload = null;
        try
        {
            payload = JsonSerializer.Deserialize<UnsafeWorktreePayload>(latest.PayloadJson, JsonOptions);
        }
        catch (JsonException)
        {
            // A corrupt marker still means "unsafe"; fall back to the resolved checkout.
        }

        return new UnsafeWorktree(
            payload?.WorktreePath,
            payload?.Branch,
            payload?.WorkerId);
    }

    private async Task<Run?> LoadPreviousRunAsync(TaskClaim claim, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        return await db.Runs
            .AsNoTracking()
            .Where(row => row.TaskId == claim.TaskId &&
                          row.Attempt < claim.Attempt &&
                          (row.Status == RunStatus.Failed || row.Status == RunStatus.TimedOut))
            .OrderByDescending(row => row.Attempt)
            .ThenByDescending(row => row.StartedAt)
            .ThenByDescending(row => row.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The latest commit a reviewer saw for this task. A retry must keep that commit in the
    /// retained branch; when it is gone the worktree is recreated from the current base and the
    /// stale branch is kept for audit instead of blocking the run.
    /// </summary>
    private async Task<string?> LoadLatestReviewedCommitAsync(
        Guid taskId,
        int attempt,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        return await db.Runs
            .AsNoTracking()
            .Where(row => row.TaskId == taskId &&
                          row.Attempt < attempt &&
                          row.Status == RunStatus.Succeeded &&
                          row.CommitSha != null)
            .OrderByDescending(row => row.Attempt)
            .ThenByDescending(row => row.StartedAt)
            .ThenByDescending(row => row.Id)
            .Select(row => row.CommitSha)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Returns the most recent human rejection for this task, formatted for the retry prompt. The
    /// feedback lives on the durable <c>review.decision</c> approval, so the executor does not need
    /// a new task or run column and a rejected task always carries the reviewer's evidence into its
    /// next attempt. A task with no rejection returns <see langword="null"/>.
    /// </summary>
    private async Task<string?> LoadPreviousReviewFeedbackAsync(
        TaskClaim claim,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var rejection = await db.Approvals
            .AsNoTracking()
            .Where(row => row.Kind == ReviewSchema.DecisionKind &&
                          row.Status == ApprovalStatus.Rejected &&
                          row.Run.TaskId == claim.TaskId)
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .Select(row => row.PayloadJson)
            .FirstOrDefaultAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(rejection))
        {
            return null;
        }

        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(rejection);
        if (payload is null)
        {
            return "The previous attempt was rejected at review. The rejection evidence could not be read.";
        }

        var reviewerErrored = payload.ReviewerVerdict == ReviewVerdict.Error;
        var integrationRemediation = string.Equals(
            payload.ErrorCode,
            "IntegrationRemediation",
            StringComparison.Ordinal);
        var lines = new List<string>
        {
            integrationRemediation
                ? "The reviewer approved the previous attempt, but it could not be integrated into the default branch. The branch and worktree were kept; rebase or merge the current default branch into the task branch, resolve the conflicts, and make the verify command pass on the merged tree."
                : reviewerErrored
                    ? "The previous attempt passed the build, but the reviewer failed; the task was returned to the queue for another attempt."
                    : "The previous attempt was rejected at review and must be revised."
        };

        if (integrationRemediation)
        {
            if (!string.IsNullOrWhiteSpace(payload.RemediationDetail))
            {
                lines.Add(payload.RemediationDetail.Trim());
            }
            else if (!string.IsNullOrWhiteSpace(payload.Error))
            {
                lines.Add("Integration evidence: " + payload.Error.Trim());
            }
        }

        if (!string.IsNullOrWhiteSpace(payload.Feedback))
        {
            lines.Add("Human feedback: " + payload.Feedback.Trim());
        }

        if (!integrationRemediation && payload.ReviewerVerdict is { } verdict)
        {
            lines.Add("Reviewer verdict: " + verdict);
        }

        if (!string.IsNullOrWhiteSpace(payload.ReviewerErrorCode) ||
            !string.IsNullOrWhiteSpace(payload.ReviewerError))
        {
            lines.Add("Reviewer error: " +
                (string.IsNullOrWhiteSpace(payload.ReviewerErrorCode) ? string.Empty : payload.ReviewerErrorCode + " — ") +
                (payload.ReviewerError ?? string.Empty));
        }

        if (!string.IsNullOrWhiteSpace(payload.ReviewerSummary))
        {
            lines.Add("Reviewer summary: " + payload.ReviewerSummary.Trim());
        }

        if (payload.ReviewerFindings.Count > 0)
        {
            lines.Add("Reviewer findings:");
            foreach (var finding in payload.ReviewerFindings.Take(10))
            {
                var message = finding.Message.Length <= 300
                    ? finding.Message
                    : finding.Message[..300] + "…";
                lines.Add($"- [{finding.Severity}] {finding.Location} — {message}");
            }

            if (payload.ReviewerFindings.Count > 10)
            {
                lines.Add($"- …and {payload.ReviewerFindings.Count - 10} more finding(s); see the run review.");
            }
        }

        if (!string.IsNullOrWhiteSpace(payload.ReviewerFeedback))
        {
            lines.Add("Reviewer feedback: " + payload.ReviewerFeedback.Trim());
        }

        // Keep the whole block under the builder prompt's 4 KB feedback tail so the human feedback
        // and the verdict survive instead of being cut from the front.
        return CapText(string.Join("\n", lines), FeedbackCapBytes - 512);
    }

    private async Task<WorktreeResult> EnsureWorktreeAsync(
        Run run,
        Project project,
        TaskItem task,
        ExecutionState execution,
        UnsafeWorktree? unsafeWorktree,
        CancellationToken cancellationToken)
    {
        WorktreeHandle handle;
        try
        {
            // Resolve is deterministic and has no worktree side effect. Persist the handle with
            // CancellationToken.None before git runs; a crash after creation can then adopt or
            // recreate the worktree on the next attempt instead of wedging on DuplicateBranch.
            handle = await worktrees.ResolveHandleAsync(
                project,
                task,
                cancellationToken,
                run.WorkerId);
        }
        catch (WorktreeException ex)
        {
            return new WorktreeResult(
                null,
                await FailAsync(
                    execution,
                    ClassifyWorktreeFailure(ex),
                    DescribeWorktreeFailure(ex)));
        }

        await UpdateRunAsync(
            run.Id,
            row =>
            {
                row.WorktreePath = CapIdentifier(handle.Path, 1024);
                row.BranchName = CapIdentifier(handle.Branch, 255);
            },
            CancellationToken.None);

        if (unsafeWorktree is not null)
        {
            // The branch is kept: only the checkout that an orphaned session may still hold is
            // discarded. The marker names the exact checkout, which may be registered under an
            // older worktree root. Removing it first means Ensure recreates the deterministic path
            // from the kept branch instead of adopting the unsafe tree.
            var targets = new List<WorktreeHandle>();
            if (!string.IsNullOrWhiteSpace(unsafeWorktree.Path))
            {
                targets.Add(new WorktreeHandle(
                    unsafeWorktree.Path,
                    unsafeWorktree.Branch ?? handle.Branch,
                    handle.BaseRef,
                    unsafeWorktree.WorkerId ?? handle.WorkerId));
            }

            if (!targets.Any(target =>
                    WorktreePathComparer.AreEquivalent(target.Path, handle.Path)))
            {
                targets.Add(handle);
            }

            foreach (var target in targets)
            {
                try
                {
                    await worktrees.RemoveAsync(target, force: true, cancellationToken);
                }
                catch (WorktreeException ex) when (
                    ex.Reason is WorktreeFailureReason.InvalidRepository or WorktreeFailureReason.WorktreeNotFound)
                {
                    // This checkout is already gone; Ensure recreates it from the kept branch.
                }
                catch (WorktreeException ex)
                {
                    return new WorktreeResult(
                        null,
                        await FailAsync(
                            execution,
                            ClassifyWorktreeFailure(ex),
                            "The previous attempt's checkout is unsafe because its OpenCode session could not be interrupted, and the checkout could not be removed: " +
                            DescribeWorktreeFailure(ex)));
                }
            }
        }

        WorktreeEnsureResult ensured;
        try
        {
            // A retained branch must still contain the commit that was previously reviewed. When
            // it does not, the worktree service keeps the stale branch for audit and recreates the
            // task branch from the current base instead of blocking every retry on a stale HEAD.
            var reviewedCommitSha = await LoadLatestReviewedCommitAsync(
                run.TaskId,
                run.Attempt,
                cancellationToken);

            ensured = await worktrees.EnsureWithResultAsync(
                project,
                task,
                cancellationToken,
                run.WorkerId,
                reviewedCommitSha);
        }
        catch (WorktreeException ex)
        {
            return new WorktreeResult(
                null,
                await FailAsync(
                    execution,
                    ClassifyWorktreeFailure(ex),
                    DescribeWorktreeFailure(ex)));
        }

        handle = ensured.Handle;

        if (unsafeWorktree is not null && ensured.Kind == WorktreeEnsureKind.Adopted)
        {
            // The unsafe checkouts were removed, but another registration on the same branch
            // survived. Never adopt it after recovery declared the worktree unsafe.
            return new WorktreeResult(
                null,
                await FailAsync(
                    execution,
                    RunFailureReason.WorktreeFailed,
                    $"The recovered checkout '{handle.Path}' is still registered after the unsafe reset; refusing to reuse it."));
        }

        await UpdateRunAsync(
            run.Id,
            row =>
            {
                row.WorktreePath = CapIdentifier(handle.Path, 1024);
                row.BranchName = CapIdentifier(handle.Branch, 255);
            },
            CancellationToken.None);

        var eventType = ensured.Kind switch
        {
            WorktreeEnsureKind.Created => WorktreeEventTypes.Created,
            WorktreeEnsureKind.Adopted => WorktreeEventTypes.Reused,
            WorktreeEnsureKind.Recreated => WorktreeEventTypes.Recreated,
            _ => throw new ArgumentOutOfRangeException(nameof(ensured))
        };

        await EmitSafeAsync(
            run.Id,
            eventType,
            new { path = handle.Path, branch = handle.Branch, baseRef = handle.BaseRef },
            cancellationToken);

        return new WorktreeResult(handle, null);
    }

    private async Task<PromptResult> RenderPromptAsync(
        Project project,
        TaskItem task,
        string worktreePath,
        string repositoryPath,
        int attempt,
        Run? previous,
        string? previousReviewFeedback,
        string evidencePath,
        ApprovedDesignContract? approvedDesign,
        CancellationToken cancellationToken)
    {
        var outputLanguage = await ResolveOutputLanguageAsync("builder", cancellationToken);
        var knowledge = await BuildKnowledgeAsync(
            new KnowledgePromptRequest(
                project.Id,
                task.RoleId,
                task.Title,
                task.Description,
                task.AcceptanceCriteria),
            cancellationToken);

        DesignLabPrompt? designLab = null;
        if (task.Kind == TaskKind.DesignStudy)
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var study = await db.DesignStudies
                .AsNoTracking()
                .Where(row => row.TaskId == task.Id)
                .Select(row => new { row.Id, row.AdapterKey, row.VariantCount })
                .SingleOrDefaultAsync(cancellationToken);
            if (study is not null)
            {
                designLab = new DesignLabPrompt(
                    study.Id.ToString("N"),
                    DesignStudioLayout.StudyFolder(study.Id),
                    study.AdapterKey,
                    study.VariantCount);
            }
        }

        try
        {
            var text = TaskPromptRenderer.Render(new TaskPromptInput
            {
                ProjectName = project.Name,
                RepositoryPath = repositoryPath,
                BaseBranch = project.DefaultBranch,
                WorktreePath = worktreePath,
                EvidencePath = evidencePath,
                TaskTitle = task.Title,
                TaskDescription = task.Description,
                AcceptanceCriteria = task.AcceptanceCriteria,
                VerifyCommand = project.VerifyCommand,
                Attempt = attempt,
                PreviousFailureReason = previousReviewFeedback is null
                    ? previous?.FailureReason
                    : "ReviewRejected",
                PreviousFeedback = previousReviewFeedback ?? previous?.Feedback,
                RetryGuidance = task.RetryGuidancePending ? task.RetryGuidance : null,
                RetryGuidanceActor = task.RetryGuidancePending ? task.RetryGuidanceActor : null,
                AutonomyRules = task.AutonomySessionId is null
                    ? null
                    : AutonomyPrompt.Rules,
                RoleKnowledge = knowledge?.RoleSection,
                ProjectKnowledge = knowledge?.ProjectSection,
                Citations = knowledge?.Citations ?? [],
                OutputLanguage = outputLanguage,
                DesignLab = designLab,
                ApprovedDesign = approvedDesign
            });

            return new PromptResult(text, null, knowledge);
        }
        catch (ArgumentException ex)
        {
            return new PromptResult(null, ex.Message, knowledge);
        }
    }

    /// <summary>
    /// Loads the bounded knowledge block for one prompt. Knowledge is evidence, not a prerequisite:
    /// a read failure is logged and the run continues without it instead of failing the task.
    /// </summary>
    private async Task<KnowledgePromptContext?> BuildKnowledgeAsync(
        KnowledgePromptRequest request,
        CancellationToken cancellationToken)
    {
        if (knowledge is null)
        {
            return null;
        }

        try
        {
            var context = await knowledge.BuildPromptContextAsync(request, cancellationToken);
            return context.HasContent ? context : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "Knowledge for project {ProjectId} could not be read; the prompt continues without it.",
                request.ProjectId);
            return null;
        }
    }

    /// <summary>Persists the citation evidence for a run; a citation failure never fails the run.</summary>
    private async Task PersistCitationsAsync(
        Guid runId,
        Guid projectId,
        KnowledgePromptContext? context,
        CancellationToken cancellationToken)
    {
        if (knowledge is null || context is null || context.Citations.Count == 0)
        {
            return;
        }

        try
        {
            await knowledge.RecordCitationsAsync(runId, projectId, context, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "Knowledge citations for run {RunId} could not be persisted; the run continues.",
                runId);
        }
    }

    /// <summary>
    /// Reads the operator's persisted output language for a prompt that produces prose a person
    /// reads. A missing or broken setting leaves the prompt in English instead of failing the run,
    /// and the reason names the surface so the log is actionable.
    /// </summary>
    private async Task<string?> ResolveOutputLanguageAsync(string surface, CancellationToken cancellationToken)
    {
        try
        {
            return await (language ?? EnglishLanguageSettingSource.Instance)
                .GetLanguageAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "The persisted output language could not be read; the {Surface} prompt falls back to English.",
                surface);
            return null;
        }
    }

    private async Task<SessionResult> CreateSessionAsync(
        Run run,
        WorktreeHandle handle,
        TaskItem task,
        string agentDisplayName,
        ExecutionState execution,
        CancellationToken cancellationToken)
    {
        OpenCodeCreatedSession created;
        try
        {
            created = await openCode.CreateSessionAsync(
                handle.Path,
                $"{agentDisplayName} · {task.Title}",
                OpenCodeSessionKind.Run,
                cancellationToken);
        }
        catch (OpenCodeException ex) when (IsInfrastructureFailure(ex))
        {
            return new SessionResult(
                null,
                await FailAsync(
                    execution,
                    RunFailureReason.Infrastructure,
                    $"The worker or OpenCode lane did not create the session: {ex.Message}"));
        }
        catch (OpenCodeException ex)
        {
            return new SessionResult(
                null,
                await FailAsync(
                    execution,
                    RunFailureReason.OpenCodeFailed,
                    $"OpenCode could not create a session: {ex.Message}"));
        }

        // The session exists from this point on. Every terminal failure now owns exactly one
        // interrupt attempt, recorded as a session.interrupt event.
        execution.Session = new SessionInterruptState(created.Id);

        if (created.Id.Length > 200)
        {
            // Never truncate the id: later calls need the exact value. Treat a contract-breaking
            // id as an OpenCode failure and interrupt the session once.
            return new SessionResult(
                created,
                await FailAsync(
                    execution,
                    RunFailureReason.OpenCodeFailed,
                    $"OpenCode returned a session id of {created.Id.Length} characters; the Run.OpenCodeSessionId column allows 200."));
        }

        // Persist the id before anything else: create has no idempotency key, so a blind retry
        // would create a second session.
        await UpdateRunAsync(
            run.Id,
            row => row.OpenCodeSessionId = created.Id,
            CancellationToken.None);

        await EmitSafeAsync(
            run.Id,
            "session.created",
            new
            {
                sessionId = created.Id,
                requestedDirectory = handle.Path,
                directory = created.Directory,
                title = created.Title
            },
            CancellationToken.None);

        if (!WorktreePathComparer.AreEquivalent(handle.Path, created.Directory))
        {
            return new SessionResult(
                created,
                await FailAsync(
                    execution,
                    RunFailureReason.SessionDirectory,
                    $"OpenCode created session '{created.Id}' in '{created.Directory}' instead of the worktree '{handle.Path}'."));
        }

        return new SessionResult(created, null);
    }

    private async Task<RunOutcome?> WaitForIdleAsync(
        TaskClaim claim,
        ExecutionState execution,
        string sessionId,
        WorktreeHandle handle,
        LeaseHeartbeat heartbeat,
        SupervisorOptions settings,
        CancellationToken callerToken)
    {
        var timeout = TimeSpan.FromSeconds(settings.RunTimeoutSeconds);
        using var waitTimeout = new CancellationTokenSource(timeout);
        using var waitToken = CancellationTokenSource.CreateLinkedTokenSource(
            heartbeat.Token,
            waitTimeout.Token);
        using var budgetAbort = CancellationTokenSource.CreateLinkedTokenSource(waitToken.Token);

        var timedOut = false;
        OpenCodeException? failure = null;
        LoopBudgetDecision? budgetStop = null;

        // The API deadline is a backstop beyond the executor-owned timeout. The executor
        // interrupts explicitly when its token fires, which keeps "interrupt once" observable.
        var waitTask = openCode.WaitAsync(
            sessionId,
            DateTimeOffset.UtcNow + timeout + TimeSpan.FromMinutes(5),
            budgetAbort.Token);

        // Live budget polling uses the lease heartbeat cadence: the same interval that proves the
        // worker is alive is frequent enough to stop an overspending session without waiting for
        // the run timeout. Time comes from TimeProvider so tests drive it deterministically.
        var pollInterval = TimeSpan.FromTicks(
            Math.Max(1, TimeSpan.FromSeconds(settings.LeaseSeconds).Ticks / 2));

        while (!waitTask.IsCompleted)
        {
            Task completed;
            try
            {
                completed = await Task.WhenAny(
                    waitTask,
                    Task.Delay(pollInterval, time, waitToken.Token));
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (completed == waitTask || waitToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                budgetStop = await PollLiveBudgetAsync(claim, execution, sessionId, heartbeat.Token);
            }
            catch (OperationCanceledException) when (heartbeat.Token.IsCancellationRequested)
            {
                break;
            }

            if (budgetStop is { Exhausted: true })
            {
                budgetAbort.Cancel();
                break;
            }
        }

        if (budgetStop is { Exhausted: true } exhausted)
        {
            // The session is still running and the accrued cost is already persisted by the poll.
            // Cancelling the waiter and interrupting once is the whole stop sequence; FailAsync
            // sees the recorded interrupt and never sends a second one.
            try
            {
                await waitTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OpenCodeException or OperationCanceledException)
            {
                // The waiter was cancelled by this budget stop; its outcome is not a second failure.
            }

            await InterruptOnceAsync(execution);
            await CollectPartialEvidenceAsync(execution.RunId, sessionId, handle);
            return await FailAsync(execution, RunFailureReason.BudgetExhausted, exhausted.Detail);
        }

        try
        {
            await waitTask.ConfigureAwait(false);
        }
        catch (OpenCodeTimeoutException)
        {
            timedOut = true;
        }
        catch (OperationCanceledException) when (waitTimeout.IsCancellationRequested &&
                                                  !heartbeat.Token.IsCancellationRequested)
        {
            timedOut = true;
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            // Handled after the catch blocks so every lease-loss path produces one outcome.
        }
        catch (OpenCodeException ex)
        {
            failure = ex;
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            // A graceful shutdown cancels the caller token. It is infrastructure/recovery shaped:
            // classify it like a lost lease instead of a genuine executor failure, and write the
            // terminal run with None so the task can be requeued.
            return await FailShutdownAsync(execution);
        }
        catch (OperationCanceledException)
        {
            return await FailAsync(execution,
                RunFailureReason.Unexpected,
                "The run was cancelled before the OpenCode session became idle.");
        }

        if (heartbeat.Failure is not null)
        {
            return await FailAsync(execution,
                RunFailureReason.Unexpected,
                $"The lease heartbeat failed while waiting: {heartbeat.Failure.Message}");
        }

        if (heartbeat.LeaseLost)
        {
            await InterruptOnceAsync(execution);
            await CollectPartialEvidenceAsync(execution.RunId, sessionId, handle);
            return await FailAsync(execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost while the OpenCode session was running.");
        }

        if (failure is not null)
        {
            // The agent may still be running when the wait call fails. Stop it and collect the
            // partial transcript, stats, diff and working-tree evidence before the terminal write.
            await InterruptOnceAsync(execution);
            await CollectPartialEvidenceAsync(execution.RunId, sessionId, handle);

            return IsInfrastructureFailure(failure)
                ? await FailAsync(execution,
                    RunFailureReason.Infrastructure,
                    $"The worker or OpenCode lane stopped responding while the run was active: {failure.Message}")
                : await FailAsync(execution,
                    RunFailureReason.OpenCodeFailed,
                    $"OpenCode stopped responding while the run was active: {failure.Message}");
        }

        if (timedOut)
        {
            // The executor is the only interrupt owner. Exactly one attempt is made here;
            // TimeoutAsync sees the recorded attempt and does not send a second one.
            await InterruptOnceAsync(execution);
            await CollectPartialEvidenceAsync(execution.RunId, sessionId, handle);

            return await TimeoutAsync(
                execution,
                $"The run did not become idle within {settings.RunTimeoutSeconds} seconds.");
        }

        return null;
    }

    /// <summary>
    /// Reads the live session stats, persists the accrued cost on the run row and evaluates the
    /// task, project and daily budgets with that cost added to the terminal-run totals. A stats
    /// read failure is best-effort: the real wait/evidence path will surface a broken lane, and a
    /// poll must never turn a healthy run into a different failure.
    /// </summary>
    private async Task<LoopBudgetDecision?> PollLiveBudgetAsync(
        TaskClaim claim,
        ExecutionState execution,
        string sessionId,
        CancellationToken cancellationToken)
    {
        OpenCodeStats stats;
        try
        {
            stats = await openCode.GetStatsAsync(sessionId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OpenCodeException ex)
        {
            logger.LogDebug(
                ex,
                "The live budget poll for run {RunId} could not read OpenCode stats; the next poll will retry.",
                execution.RunId);
            return null;
        }

        await PersistLiveStatsAsync(execution.RunId, stats, cancellationToken);
        return await EvaluateLiveBudgetAsync(claim, stats.Cost, cancellationToken);
    }

    /// <summary>Writes the live session cost and tokens so a budget stop keeps the partial spend.</summary>
    private async Task PersistLiveStatsAsync(
        Guid runId,
        OpenCodeStats stats,
        CancellationToken cancellationToken) =>
        await UpdateRunAsync(
            runId,
            row =>
            {
                row.CostUsd = stats.Cost;
                row.Tokens = stats.Tokens;
                row.UsageJson = SerializeUsage(stats);
            },
            cancellationToken);

    /// <summary>
    /// The combined task/project/daily decision for a live run. The run itself is still active, so
    /// it is excluded from every terminal-run sum and its live cost is added exactly once.
    /// </summary>
    private async Task<LoopBudgetDecision> EvaluateLiveBudgetAsync(
        TaskClaim claim,
        decimal liveCostUsd,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var project = await db.Projects
            .AsNoTracking()
            .Where(row => row.Id == claim.ProjectId)
            .Select(row => new { row.BudgetUsd, row.DailyBudgetUsd })
            .SingleOrDefaultAsync(cancellationToken);

        if (project is null)
        {
            return LoopBudgetDecision.None;
        }

        var terminalRuns = db.Runs
            .AsNoTracking()
            .Where(run => run.Task.ProjectId == claim.ProjectId
                && TerminalRunStatuses.Contains(run.Status));

        var totalSpent = await terminalRuns.SumAsync(
            run => run.CostUsd + run.ReviewCostUsd,
            cancellationToken);

        decimal spentToday = 0m;
        if (project.DailyBudgetUsd is not null)
        {
            var now = time.GetUtcNow();
            var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
            var dayEnd = dayStart.AddDays(1);

            spentToday = await terminalRuns
                .Where(run => run.StartedAt >= dayStart && run.StartedAt < dayEnd)
                .SumAsync(run => run.CostUsd + run.ReviewCostUsd, cancellationToken);
        }

        var taskSpent = await db.Runs
            .AsNoTracking()
            .Where(run => run.TaskId == claim.TaskId
                && TerminalRunStatuses.Contains(run.Status))
            .SumAsync(run => run.CostUsd + run.ReviewCostUsd, cancellationToken);

        var taskBudget = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.Id == claim.TaskId)
            .Select(task => task.BudgetUsd)
            .SingleOrDefaultAsync(cancellationToken);

        // Count this run's live cost exactly once: raise its own reservation to the accrued cost
        // (so other ticks and processes see it), then add only the other active reservations.
        await _budgets.TrueUpAsync(claim, liveCostUsd, cancellationToken);
        var reserved = await _budgets.ReadOutstandingAsync(
            claim.ProjectId,
            time.GetUtcNow(),
            claim.TaskId,
            claim.Attempt,
            cancellationToken);

        return LoopBudgetCalculator.Evaluate(
            totalSpent + liveCostUsd,
            reserved.OthersUsd,
            project.BudgetUsd,
            spentToday + liveCostUsd,
            reserved.OthersTodayUsd,
            project.DailyBudgetUsd,
            taskSpent + liveCostUsd,
            taskBudget);
    }

    private async Task<RunOutcome?> RunDesignAsync(
        ExecutionState execution,
        TaskClaim claim,
        Project project,
        WorktreeHandle handle,
        Run run,
        string commitSha,
        LeaseHeartbeat heartbeat)
    {
        if (designRuns is null)
        {
            return await FailAsync(
                execution,
                RunFailureReason.VerifyFailed,
                "The design renderer is not configured, so a design task cannot be verified with the project verify command. Register the Design Studio renderer service.");
        }

        DesignRunOutcome result;
        try
        {
            result = await designRuns.RunAsync(
                new DesignRunContext(project, claim.Task, handle, run, commitSha),
                heartbeat.Token);
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            return await FailAsync(
                execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost while the design variants were rendering.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(
                ex,
                "The design render pipeline threw for task {TaskId} run {RunId}.",
                claim.TaskId,
                run.Id);
            return await FailAsync(
                execution,
                RunFailureReason.VerifyFailed,
                "The design render pipeline failed unexpectedly: " + ex.GetType().Name + ": " + ex.Message);
        }

        if (!result.Succeeded)
        {
            return await FailAsync(
                execution,
                result.Infrastructure ? RunFailureReason.Infrastructure : RunFailureReason.VerifyFailed,
                result.Feedback ?? "The design variant could not be rendered.");
        }

        return null;
    }

    private static string VerifyFailureDetail(
        CommandResult result,
        TimeSpan timeout,
        int durationMs,
        VerifyFailureClass classification)
    {
        var metadata = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"exitCode={result.ExitCode}, timedOut={(result.TimedOut ? "true" : "false")}, durationMs={durationMs}");
        if (result.InfrastructureFailure)
        {
            return $"The verify command could not run through the worker lane ({metadata}).";
        }

        if (result.TimedOut)
        {
            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"The verify command timed out after {timeout.TotalSeconds:0} seconds ({metadata}).");
        }

        if (classification == VerifyFailureClass.Infrastructure)
        {
            return $"The verify build could not copy a worktree DLL because a stale test host still holds it (MSB3026/MSB3027) ({metadata}).";
        }

        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"The verify command exited with code {result.ExitCode} ({metadata}).");
    }

    private async Task<RunOutcome?> RunVerifyAsync(
        ExecutionState execution,
        Project project,
        WorktreeHandle handle,
        LeaseHeartbeat heartbeat)
    {
        var runId = execution.RunId;
        var commandLine = project.VerifyCommand?.Trim();

        if (string.IsNullOrWhiteSpace(commandLine))
        {
            await UpdateRunAsync(
                runId,
                row => row.VerifyCommand = null,
                CancellationToken.None);

            await EmitSafeAsync(
                runId,
                "verify.failed",
                new { configured = false, reason = "Project.VerifyCommand is empty." },
                CancellationToken.None);

            return await FailAsync(execution,
                RunFailureReason.VerifyFailed,
                "Project.VerifyCommand is not configured, so the run cannot be verified.");
        }

        var timeout = TimeSpan.FromSeconds(options.Value.VerifyTimeoutSeconds);
        CommandResult result;

        try
        {
            result = await commands.RunAsync(
                commandLine,
                handle.Path,
                timeout,
                environment: null,
                heartbeat.Token);
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            return await FailAsync(execution,
                RunFailureReason.LeaseLost,
                "The task lease was lost while the verify command was running.");
        }
        catch (CommandExecutionException ex)
        {
            var failedCommand = VerifyDiagnostics.Bound(commandLine, 2048);
            await UpdateRunAsync(
                runId,
                row => row.VerifyCommand = failedCommand,
                CancellationToken.None);

            var failureMessage = VerifyDiagnostics.Bound(ex.Message, FeedbackCapBytes);
            var failureFeedback = VerifyDiagnostics.Bound(
                $"The verify command could not run: {ex.Message}",
                FeedbackCapBytes);
            await EmitSafeAsync(
                runId,
                "verify.failed",
                new
                {
                    command = failedCommand,
                    failure = ex.Kind.ToString(),
                    message = failureMessage,
                    exitCode = (int?)null,
                    durationMs = 0,
                    timedOut = false,
                    truncated = false,
                    feedback = failureFeedback,
                    stdout = string.Empty,
                    stderr = string.Empty
                },
                CancellationToken.None);

            return await FailAsync(execution,
                RunFailureReason.VerifyFailed,
                failureFeedback);
        }

        var durationMs = (int)Math.Min(int.MaxValue, result.Duration.TotalMilliseconds);
        var storedCommand = VerifyDiagnostics.Bound(commandLine, 2048);
        var storedStdout = VerifyDiagnostics.Bound(result.Stdout, VerifyStreamCapBytes);
        var storedStderr = VerifyDiagnostics.Bound(result.Stderr, VerifyStreamCapBytes);

        await UpdateRunAsync(
            runId,
            row =>
            {
                row.VerifyCommand = storedCommand;
                row.VerifyExitCode = result.ExitCode;
                row.VerifyStdout = storedStdout;
                row.VerifyStderr = storedStderr;
                row.VerifyDurationMs = durationMs;
            },
            CancellationToken.None);

        if (!result.Succeeded)
        {
            // A disappeared worker/OpenCode lane, a timeout and a stale testhost holding a worktree
            // DLL are infrastructure, not task failures. The task goes back to Ready on its
            // infrastructure budget and retries when the worker is healthy; a genuine compile or
            // test failure keeps VerifyFailed and returns the verify evidence to the builder.
            var classification = VerifyFailureClassifier.Classify(result);
            var detail = VerifyFailureDetail(result, timeout, durationMs, classification);
            // Build errors commonly land on stdout and assertions/stack traces can land on either
            // stream. Keep prioritized, redacted excerpts from both, drop the NuGet audit warning
            // flood and give the builder the actual exit code, duration and timeout flag.
            var feedback = VerifyDiagnostics.Build(detail, result.Stdout, result.Stderr, FeedbackCapBytes);
            var payload = new
            {
                command = storedCommand,
                failure = classification == VerifyFailureClass.Infrastructure
                    ? "Infrastructure"
                    : nameof(VerifyFailureClass.VerifyFailed),
                exitCode = result.ExitCode,
                durationMs,
                timedOut = result.TimedOut,
                truncated = result.Truncated,
                feedback,
                stdout = VerifyDiagnostics.BuildStreamExcerpt(result.Stdout, FeedbackCapBytes),
                stderr = VerifyDiagnostics.BuildStreamExcerpt(result.Stderr, FeedbackCapBytes)
            };

            await EmitSafeAsync(runId, "verify.failed", payload, CancellationToken.None);
            if (result.TimedOut)
            {
                await EmitSafeAsync(runId, "verify.timed_out", payload, CancellationToken.None);
            }

            return await FailAsync(
                execution,
                classification == VerifyFailureClass.Infrastructure
                    ? RunFailureReason.Infrastructure
                    : RunFailureReason.VerifyFailed,
                feedback);
        }

        await EmitSafeAsync(
            runId,
            "verify.completed",
            new
            {
                command = storedCommand,
                exitCode = result.ExitCode,
                durationMs,
                timedOut = result.TimedOut,
                truncated = result.Truncated
            },
            CancellationToken.None);

        return null;
    }

    private async Task<OpenCodeEvidence> CollectEvidenceAsync(
        string sessionId,
        WorktreeHandle handle,
        bool bestEffort,
        CancellationToken cancellationToken)
    {
        if (!bestEffort)
        {
            var messages = await openCode.GetMessagesAsync(sessionId, cancellationToken);
            var stats = await openCode.GetStatsAsync(sessionId, cancellationToken);
            var diff = await openCode.GetDiffAsync(sessionId, cancellationToken);
            var diffStat = await worktrees.DiffStatAsync(handle, cancellationToken);
            return new OpenCodeEvidence(messages, stats, diff, diffStat);
        }

        using var timeout = new CancellationTokenSource(EvidenceTimeout);
        using var token = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token);

        OpenCodeMessages? partialMessages = null;
        OpenCodeStats? partialStats = null;
        OpenCodeDiff? partialDiff = null;
        string? partialDiffStat = null;

        try
        {
            partialMessages = await openCode.GetMessagesAsync(sessionId, token.Token);
        }
        catch (Exception ex) when (ex is OpenCodeException or OperationCanceledException)
        {
            logger.LogDebug(ex, "Partial OpenCode messages could not be collected.");
        }

        try
        {
            partialStats = await openCode.GetStatsAsync(sessionId, token.Token);
        }
        catch (Exception ex) when (ex is OpenCodeException or OperationCanceledException)
        {
            logger.LogDebug(ex, "Partial OpenCode stats could not be collected.");
        }

        try
        {
            partialDiff = await openCode.GetDiffAsync(sessionId, token.Token);
        }
        catch (Exception ex) when (ex is OpenCodeException or OperationCanceledException)
        {
            logger.LogDebug(ex, "Partial OpenCode diff could not be collected.");
        }

        try
        {
            partialDiffStat = await worktrees.DiffStatAsync(handle, token.Token);
        }
        catch (Exception ex) when (ex is WorktreeException or OperationCanceledException)
        {
            logger.LogDebug(ex, "Partial worktree diff could not be collected.");
        }

        return new OpenCodeEvidence(partialMessages, partialStats, partialDiff, partialDiffStat);
    }

    private async Task CollectPartialEvidenceAsync(
        Guid runId,
        string sessionId,
        WorktreeHandle handle)
    {
        OpenCodeEvidence evidence;
        try
        {
            evidence = await CollectEvidenceAsync(sessionId, handle, bestEffort: true, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Best-effort collection must never replace the failure that stopped the run.
            logger.LogDebug(ex, "Partial evidence for run {RunId} could not be collected.", runId);
            return;
        }

        try
        {
            await PersistEvidenceAsync(runId, evidence, CancellationToken.None);
        }
        catch (Exception ex) when (!IsDatabaseUnavailable(ex))
        {
            logger.LogWarning(ex, "Partial evidence for run {RunId} could not be persisted.", runId);
        }
    }

    private async Task<OpenCodeEvidence> PersistEvidenceAsync(
        Guid runId,
        OpenCodeEvidence evidence,
        CancellationToken cancellationToken)
    {
        await UpdateRunAsync(
            runId,
            row =>
            {
                if (!string.IsNullOrWhiteSpace(evidence.Messages?.Summary))
                {
                    row.Summary = evidence.Messages.Summary;
                }

                if (evidence.Stats is not null)
                {
                    row.CostUsd = evidence.Stats.Cost;
                    row.Tokens = evidence.Stats.Tokens;
                    row.UsageJson = SerializeUsage(evidence.Stats);
                }

                if (!string.IsNullOrWhiteSpace(evidence.DiffStat))
                {
                    row.DiffStat = CapText(evidence.DiffStat, DiffStatCap);
                }
            },
            cancellationToken);

        return evidence;
    }

    private static string? DescribeOpenCodeFailure(OpenCodeEvidence evidence, bool requireDiff = true)
    {
        if (evidence.Messages is null)
        {
            return "OpenCode messages were not collected.";
        }

        var idle = evidence.Messages.Messages
            .LastOrDefault(message => string.Equals(message.Type, "idle", StringComparison.Ordinal));

        if (idle is null)
        {
            return "OpenCode reported idle without an idle message; success cannot be proven.";
        }

        if (idle.Error is not null)
        {
            return $"OpenCode idle error {idle.Error.Type}: {idle.Error.Message}";
        }

        if (!string.Equals(idle.Outcome, "succeeded", StringComparison.Ordinal))
        {
            return $"OpenCode idle outcome was '{idle.Outcome ?? "(missing)"}'.";
        }

        var sessionOutcome = evidence.Stats?.Session.Outcome;
        if (string.Equals(sessionOutcome, "failed", StringComparison.Ordinal) ||
            string.Equals(sessionOutcome, "interrupted", StringComparison.Ordinal))
        {
            return $"OpenCode session outcome was '{sessionOutcome}'.";
        }

        if (evidence.Stats is null)
        {
            return "OpenCode stats were not collected.";
        }

        if (requireDiff && evidence.Diff is null)
        {
            return "OpenCode diff was not collected.";
        }

        return null;
    }

    private static bool IsInfrastructureFailure(OpenCodeException exception) =>
        exception is OpenCodeUnavailableException or OpenCodeTimeoutException;

    /// <summary>
    /// A worktree command that timed out in the worker lane never reached the agent, so it is an
    /// infrastructure failure. Every other typed worktree failure stays a normal run failure.
    /// </summary>
    private static RunFailureReason ClassifyWorktreeFailure(WorktreeException exception) =>
        exception.Reason is WorktreeFailureReason.Timeout or WorktreeFailureReason.WorkerUnavailable
            ? RunFailureReason.Infrastructure
            : RunFailureReason.WorktreeFailed;

    private async Task<RunOutcome> FailAsync(
        ExecutionState execution,
        RunFailureReason reason,
        string feedback)
    {
        var capped = CapText(feedback, FeedbackCapBytes);

        await InterruptOnceAsync(execution);

        var update = await TrySetFailedAsync(
            execution.RunId,
            reason,
            capped,
            CancellationToken.None);

        if (!update.Changed)
        {
            logger.LogWarning(
                "Run {RunId} was no longer active when it tried to fail with {Reason}; keeping the stored {Status} outcome.",
                execution.RunId,
                reason,
                update.Run.Status);

            return RunOutcome.FromRun(update.Run);
        }

        await EmitSafeAsync(
            execution.RunId,
            "run.failed",
            new
            {
                reason = reason.ToString(),
                feedback = capped,
                worktreePath = update.Run.WorktreePath,
                branch = update.Run.BranchName,
                interruptAttempted = execution.Session?.Attempted ?? false,
                interruptSucceeded = execution.Session?.Succeeded,
                interruptError = execution.Session?.Error
            },
            CancellationToken.None);

        logger.LogWarning(
            "Run {RunId} failed with {Reason}: {Feedback}",
            execution.RunId,
            reason,
            capped);

        return RunOutcome.FromRun(update.Run);
    }

    private async Task<RunOutcome> TimeoutAsync(ExecutionState execution, string feedback)
    {
        var capped = CapText(feedback, FeedbackCapBytes);

        await InterruptOnceAsync(execution);

        var update = await TrySetTimedOutAsync(
            execution.RunId,
            capped,
            CancellationToken.None);

        if (!update.Changed)
        {
            logger.LogWarning(
                "Run {RunId} was no longer active when it timed out; keeping the stored {Status} outcome.",
                execution.RunId,
                update.Run.Status);

            return RunOutcome.FromRun(update.Run);
        }

        await EmitSafeAsync(
            execution.RunId,
            "run.timeout",
            new
            {
                reason = RunFailureReason.Timeout.ToString(),
                feedback = capped,
                worktreePath = update.Run.WorktreePath,
                branch = update.Run.BranchName,
                interruptAttempted = execution.Session?.Attempted ?? false,
                interruptSucceeded = execution.Session?.Succeeded,
                interruptError = execution.Session?.Error
            },
            CancellationToken.None);

        logger.LogWarning("Run {RunId} timed out: {Feedback}", execution.RunId, capped);

        return RunOutcome.FromRun(update.Run);
    }

    private async Task<RunOutcome> FailUnexpectedAsync(ExecutionState execution, Exception error) =>
        await FailAsync(
            execution,
            RunFailureReason.Unexpected,
            $"{error.GetType().Name}: {error.Message}");

    /// <summary>
    /// Ends a run interrupted by graceful host shutdown. The run is persisted as an infrastructure
    /// failure with <see cref="CancellationToken.None"/>; the lifecycle then requeues it on the
    /// separate infrastructure budget, giving the agent attempt back exactly like lease recovery.
    /// </summary>
    private async Task<RunOutcome> FailShutdownAsync(ExecutionState execution) =>
        await FailAsync(execution, RunFailureReason.Infrastructure, ShutdownFeedback);

    private async Task<TerminalUpdate> TrySetFailedAsync(
        Guid runId,
        RunFailureReason reason,
        string feedback,
        CancellationToken cancellationToken)
    {
        ValidateFailureTransition(RunStatus.Starting);
        ValidateFailureTransition(RunStatus.Running);
        ValidateFailureTransition(RunStatus.WaitingForApproval);

        var endedAt = time.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var affected = await db.Runs
            .Where(row => row.Id == runId &&
                          (row.Status == RunStatus.Starting ||
                           row.Status == RunStatus.Running ||
                           row.Status == RunStatus.WaitingForApproval))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(row => row.Status, RunStatus.Failed)
                    .SetProperty(row => row.EndedAt, endedAt)
                    .SetProperty(row => row.FailureReason, reason.ToString())
                    .SetProperty(row => row.Feedback, feedback),
                cancellationToken);

        return new TerminalUpdate(
            affected == 1,
            await db.Runs.AsNoTracking().SingleAsync(row => row.Id == runId, cancellationToken));
    }

    private async Task<TerminalUpdate> TrySetTimedOutAsync(
        Guid runId,
        string feedback,
        CancellationToken cancellationToken)
    {
        if (!RunStateMachine.CanTransition(RunStatus.Running, RunStatus.TimedOut))
        {
            throw new InvalidOperationException("Running cannot transition to TimedOut.");
        }

        var endedAt = time.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var affected = await db.Runs
            .Where(row => row.Id == runId && row.Status == RunStatus.Running)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(row => row.Status, RunStatus.TimedOut)
                    .SetProperty(row => row.EndedAt, endedAt)
                    .SetProperty(row => row.FailureReason, RunFailureReason.Timeout.ToString())
                    .SetProperty(row => row.Feedback, feedback),
                cancellationToken);

        return new TerminalUpdate(
            affected == 1,
            await db.Runs.AsNoTracking().SingleAsync(row => row.Id == runId, cancellationToken));
    }

    private async Task<TerminalUpdate> TrySetSucceededAsync(
        TaskClaim claim,
        ExecutionState execution,
        string commitSha,
        CancellationToken cancellationToken)
    {
        var review = TaskStateMachine.Transition(
            WorkItemStatus.Running,
            WorkItemStatus.Review).ToString();
        var runningTask = WorkItemStatus.Running.ToString();
        var succeededRun = RunStateMachine.Transition(
            RunStatus.Running,
            RunStatus.Succeeded).ToString();
        var endedAt = time.GetUtcNow();

        // Production enables NpgsqlRetryingExecutionStrategy. A user-initiated transaction must
        // run through the context's execution strategy; the task CAS and the run CAS commit as one
        // retriable unit. The post-commit run read stays outside the strategy: a retry after a
        // committed-but-unacknowledged success must not turn the stored Succeeded row into a loss.
        await using var strategyDb = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyDb.Database.CreateExecutionStrategy();

        var changed = await strategy.ExecuteAsync(
            async ct =>
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                await using var transaction = await db.Database.BeginTransactionAsync(ct);

                // Lock order matches queue recovery (task first, then run) to avoid a deadlock
                // between an expiry recovery and the success transaction. The task update is
                // rolled back if the run update below does not match.
                var taskRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "TaskItems"
                    SET "Status" = {review},
                        "LeaseOwner" = NULL,
                        "LeaseUntil" = NULL,
                        "ClaimedAgentId" = NULL,
                        "StopReason" = NULL,
                        "StopDetail" = NULL
                    WHERE "Id" = {claim.TaskId}
                      AND "Status" = {runningTask}
                      AND "LeaseOwner" = {claim.LeaseOwner}
                      AND "Attempts" = {claim.Attempt}
                      AND "LeaseUntil" > {endedAt}
                    """,
                    ct);

                if (taskRows != 1)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return false;
                }

                var runRows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "Runs"
                    SET "Status" = {succeededRun},
                        "EndedAt" = {endedAt},
                        "CommitSha" = {commitSha},
                        "FailureReason" = NULL
                    WHERE "Id" = {execution.RunId}
                      AND "Status" = 'Running'
                    """,
                    ct);

                if (runRows != 1)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return false;
                }

                await transaction.CommitAsync(CancellationToken.None);
                return true;
            },
            cancellationToken);

        return new TerminalUpdate(
            changed,
            await LoadRunAsync(execution.RunId, CancellationToken.None));
    }

    private static void ValidateFailureTransition(RunStatus from)
    {
        if (!RunStateMachine.CanTransition(from, RunStatus.Failed))
        {
            throw new InvalidOperationException($"{from} cannot transition to Failed.");
        }
    }

    private async Task InterruptOnceAsync(ExecutionState execution)
    {
        if (execution.Session is null)
        {
            try
            {
                var run = await LoadRunAsync(execution.RunId, CancellationToken.None);
                if (!string.IsNullOrWhiteSpace(run.OpenCodeSessionId))
                {
                    execution.Session = new SessionInterruptState(run.OpenCodeSessionId);
                }
            }
            catch (Exception ex) when (!IsDatabaseUnavailable(ex))
            {
                logger.LogWarning(
                    ex,
                    "The OpenCode session for run {RunId} could not be looked up before interrupting.",
                    execution.RunId);
                return;
            }
        }

        var session = execution.Session;
        if (session is null || session.Attempted)
        {
            return;
        }

        session.Attempted = true;

        try
        {
            using var timeout = new CancellationTokenSource(InterruptTimeout);
            await openCode.InterruptAsync(session.SessionId, timeout.Token);
            session.Succeeded = true;
        }
        catch (Exception ex)
        {
            session.Succeeded = false;
            session.Error = ex.Message;
            logger.LogWarning(
                ex,
                "OpenCode session {SessionId} for run {RunId} could not be interrupted.",
                session.SessionId,
                execution.RunId);
        }

        await EmitSafeAsync(
            execution.RunId,
            "session.interrupt",
            new
            {
                sessionId = session.SessionId,
                attempted = true,
                succeeded = session.Succeeded,
                error = session.Error
            },
            CancellationToken.None);
    }

    private async Task<Run> LoadRunAsync(Guid runId, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Runs.AsNoTracking().SingleAsync(row => row.Id == runId, cancellationToken);
    }

    private async Task<Run> UpdateRunAsync(
        Guid runId,
        Action<Run> update,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var run = await db.Runs.SingleAsync(row => row.Id == runId, cancellationToken);
        update(run);
        await db.SaveChangesAsync(cancellationToken);
        return run;
    }

    /// <summary>
    /// Applies a pending human retry note to this attempt only, after the prompt carrying it has
    /// been accepted by OpenCode. The update is guarded by the same lease attempt that produced the
    /// prompt, so a stale executor cannot clear guidance a newer claim is waiting to render. A task
    /// without a pending note is left untouched. Calling this before delivery would consume the
    /// note on a failed session or prompt; both the builder and orchestrator paths call it only
    /// after a successful <c>PromptAsync</c>, so a failure leaves the note pending for the next claim.
    /// </summary>
    private async Task MarkRetryGuidanceAppliedAsync(
        TaskClaim claim,
        CancellationToken cancellationToken)
    {
        if (!claim.Task.RetryGuidancePending || string.IsNullOrWhiteSpace(claim.Task.RetryGuidance))
        {
            return;
        }

        var appliedAt = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await db.TaskItems
            .Where(row => row.Id == claim.TaskId &&
                          row.Attempts == claim.Attempt &&
                          row.RetryGuidancePending)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(row => row.RetryGuidancePending, false)
                    .SetProperty(row => row.RetryGuidanceAppliedAt, appliedAt),
                cancellationToken);
    }

    private async Task<bool> TryTransitionToRunningAsync(
        Guid runId,
        CancellationToken cancellationToken)
    {
        if (!RunStateMachine.CanTransition(RunStatus.Starting, RunStatus.Running))
        {
            throw new InvalidOperationException("Starting cannot transition to Running.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var affected = await db.Runs
            .Where(row => row.Id == runId && row.Status == RunStatus.Starting)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.Status, RunStatus.Running),
                cancellationToken);

        return affected == 1;
    }

    /// <summary>
    /// Publishes the active run on the agent row in one durable conditional update. It is called
    /// only after the prompt is accepted and the run is <see cref="RunStatus.Running"/>, so a
    /// configuration, worktree or session failure before that point leaves the agent untouched.
    /// The run-status predicate makes a concurrent recovery win: if the run is no longer Running,
    /// no Working state is written. The lifecycle overwrites this state with Idle or Error and
    /// clears <c>CurrentTask</c> when the run reaches its terminal outcome.
    /// </summary>
    private async Task MarkAgentWorkingAsync(
        Guid runId,
        Guid agentId,
        TaskItem task,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var currentTask = task.Title.Length <= CurrentTaskCap
            ? task.Title
            : task.Title[..CurrentTaskCap];

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Agents
            .Where(agent => agent.Id == agentId &&
                            db.Runs.Any(run => run.Id == runId && run.Status == RunStatus.Running))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(agent => agent.State, AgentState.Working)
                    .SetProperty(agent => agent.CurrentTask, (string?)currentTask)
                    .SetProperty(agent => agent.StateChangedAt, now),
                cancellationToken);

        if (rows != 1)
        {
            var agentExists = await db.Agents
                .AsNoTracking()
                .AnyAsync(agent => agent.Id == agentId, cancellationToken);

            if (!agentExists)
            {
                logger.LogWarning(
                    "Agent {AgentId} no longer exists; run {RunId} cannot publish its Working state.",
                    agentId,
                    runId);
                return;
            }

            logger.LogWarning(
                "Run {RunId} was no longer Running when it tried to mark agent {AgentId} Working; the stored state was kept.",
                runId,
                agentId);
            return;
        }

        logger.LogDebug(
            "Agent {AgentId} is Working on task {TaskId} ({Title}) for run {RunId}.",
            agentId,
            task.Id,
            currentTask,
            runId);
    }

    private async Task EmitSafeAsync(
        Guid runId,
        string type,
        object? payload,
        CancellationToken cancellationToken)
    {
        try
        {
            await events.EmitAsync(runId, type, payload, cancellationToken);
        }
        catch (Exception ex)
        {
            // The run row is the primary evidence. A failed event write is logged and must not
            // turn a finished run into a different outcome or hide the real failure.
            logger.LogWarning(ex, "Run event {EventType} for run {RunId} could not be persisted.", type, runId);
        }
    }

    private static string SerializeUsage(OpenCodeStats stats) =>
        JsonSerializer.Serialize(
            new
            {
                total = stats.Total,
                sessionCount = stats.SessionCount,
                session = new
                {
                    id = stats.Session.SessionId,
                    usage = stats.Session.Usage,
                    outcome = stats.Session.Outcome
                }
            },
            JsonOptions);

    private static string DescribeWorktreeFailure(WorktreeException exception)
    {
        var builder = new StringBuilder(exception.Message);
        builder.Append(" (").Append(exception.Reason).Append(')');

        if (!string.IsNullOrWhiteSpace(exception.GitStderr))
        {
            builder.Append('\n').Append(exception.GitStderr.Trim());
        }

        return builder.ToString();
    }

    private static bool IsConstraintViolation(Exception exception, string constraint)
    {
        var postgres = exception switch
        {
            PostgresException direct => direct,
            DbUpdateException { InnerException: PostgresException inner } => inner,
            _ => null
        };

        return postgres is not null &&
               string.Equals(postgres.SqlState, PostgresErrorCodes.UniqueViolation, StringComparison.Ordinal) &&
               string.Equals(postgres.ConstraintName, constraint, StringComparison.Ordinal);
    }

    /// <summary>
    /// A PostgreSQL data error is a constraint violation, not an outage. Only failures that
    /// cannot be attributed to the data (connection loss, timeout, store failure) escape the
    /// executor so the next tick can retry against a healthy database.
    /// </summary>
    private static bool IsDatabaseUnavailable(Exception exception) => exception switch
    {
        PostgresException => false,
        NpgsqlException => true,
        DbUpdateException update => update.InnerException is null || IsDatabaseUnavailable(update.InnerException),
        DbException => true,
        _ => false
    };

    internal static string CapIdentifier(string? value, int maxCharacters)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxCharacters ? value : value[..maxCharacters];
    }

    internal static string CapText(string? value, int maxBytes)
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

    private sealed record Resolution(
        Project? Project,
        Role? Role,
        AgentInstance? Agent,
        OpenCodeModelRef? Model,
        RunOutcome? Failure,
        Guid? WorkerId = null,
        Run? Run = null)
    {
        public static Resolution Failed(RunOutcome failure) =>
            new(null, null, null, null, failure);
    }

    private sealed record AgentCandidate(AgentInstance Agent, int ActiveRuns, int ClaimedTasks);

    private sealed record EligibleAgent(
        AgentInstance Agent,
        int ActiveRuns,
        int ClaimedTasks,
        OpenCodeModelRef? Model,
        Guid? WorkerId);

    private sealed record FallbackSelection(EligibleAgent? Agent, RunOutcome? Failure)
    {
        public static FallbackSelection Selected(EligibleAgent agent) => new(agent, null);

        public static FallbackSelection Failed(string feedback) =>
            new(null, RunOutcome.NotStarted(RunFailureReason.ActiveRunExists, feedback));
    }

    private sealed record WorktreeResult(WorktreeHandle? Handle, RunOutcome? Outcome);

    /// <summary>
    /// The checkout named by a previous attempt's <c>worktree.unsafe</c> marker. A null path means
    /// the marker predates the payload fields; the executor then removes its resolved checkout.
    /// </summary>
    private sealed record UnsafeWorktree(string? Path, string? Branch, Guid? WorkerId);

    private sealed record UnsafeWorktreePayload(string? WorktreePath, string? Branch, Guid? WorkerId);

    private sealed record TerminalUpdate(bool Changed, Run Run);

    private sealed class ExecutionState(Guid runId)
    {
        public Guid RunId { get; } = runId;

        public SessionInterruptState? Session { get; set; }
    }

    private sealed class SessionInterruptState(string sessionId)
    {
        public string SessionId { get; } = sessionId;

        public bool Attempted { get; set; }

        public bool Succeeded { get; set; }

        public string? Error { get; set; }
    }

    private sealed record PromptResult(
        string? Text,
        string? Error,
        KnowledgePromptContext? Knowledge = null);

    private sealed record SessionResult(OpenCodeCreatedSession? Session, RunOutcome? Outcome);

    private sealed record OpenCodeEvidence(
        OpenCodeMessages? Messages,
        OpenCodeStats? Stats,
        OpenCodeDiff? Diff,
        string? DiffStat);
}
