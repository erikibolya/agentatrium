using System.Data.Common;
using System.Text;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Prompts;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Executes exactly one claimed task attempt and leaves a persisted, evidence-complete run.
/// </summary>
/// <remarks>
/// <para>
/// The executor owns the run and its evidence only. It never moves the task, never changes an
/// agent instance and never reviews or merges; those decisions belong to M2.11 and later.
/// </para>
/// <para>
/// Checkpoints are persisted before the next external call: the run row first, then the worktree,
/// prompt, session, prompt-send, idle result, diff, verify result and terminal status. A crash
/// leaves the latest durable checkpoint plus the run's events for recovery.
/// </para>
/// <para>
/// Agent selection is deliberately simple in M2.10: the first <see cref="AgentInstance"/> of the
/// task's project and role ordered by <see cref="AgentInstance.DeskIndex"/> (then id). Explicit
/// task-to-agent assignment is a follow-up.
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
    IOptions<SupervisorOptions> options,
    TimeProvider time,
    ILogger<RunExecutor> logger)
{
    internal const int FeedbackCapBytes = 4 * 1024;
    internal const int VerifyStreamCapBytes = 64 * 1024;
    internal const int DiffStatCap = 4000;

    private static readonly TimeSpan EvidenceTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan InterruptTimeout = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Runs one attempt for <paramref name="claim"/>. The returned outcome is a value; the run row
    /// is already terminal on every path that created one.
    /// </summary>
    public async Task<RunOutcome> ExecuteAsync(
        TaskClaim claim,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);

        var resolution = await ResolveAsync(claim, cancellationToken);
        if (resolution.Failure is not null)
        {
            return resolution.Failure;
        }

        var project = resolution.Project!;
        var role = resolution.Role!;
        var agent = resolution.Agent!;

        Run run;
        try
        {
            run = await InsertRunAsync(claim, agent, cancellationToken);
        }
        catch (DbUpdateException ex) when (IsConstraintViolation(ex, "ux_runs_active_task"))
        {
            logger.LogWarning(
                "Task {TaskId} already has an active run; attempt {Attempt} was not started.",
                claim.TaskId,
                claim.Attempt);

            return RunOutcome.NotStarted(
                RunFailureReason.ActiveRunExists,
                "Another run is already active for this task.");
        }
        catch (DbUpdateException ex) when (IsConstraintViolation(ex, "ux_runs_task_attempt"))
        {
            // The queue gives a new attempt number, so a collision means the durable state is
            // inconsistent (for example a hand-written claim). Starting would corrupt evidence.
            logger.LogWarning(
                ex,
                "Task {TaskId} already has a run with attempt {Attempt}; the attempt was not started.",
                claim.TaskId,
                claim.Attempt);

            return RunOutcome.NotStarted(
                RunFailureReason.Unexpected,
                $"Attempt {claim.Attempt} already has a run for this task.");
        }

        await EmitSafeAsync(
            run.Id,
            "run.started",
            new
            {
                taskId = claim.TaskId,
                attempt = claim.Attempt,
                agentInstanceId = agent.Id,
                startedAt = run.StartedAt
            },
            cancellationToken);

        try
        {
            return await ExecuteRunAsync(claim, project, role, run, cancellationToken);
        }
        catch (Exception ex) when (!IsDatabaseUnavailable(ex))
        {
            logger.LogError(ex, "Run {RunId} for task {TaskId} failed unexpectedly.", run.Id, claim.TaskId);
            return await FailUnexpectedAsync(run.Id, ex);
        }
    }

    private async Task<RunOutcome> ExecuteRunAsync(
        TaskClaim claim,
        Project project,
        Role role,
        Run run,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var previous = await LoadPreviousRunAsync(claim, cancellationToken);

        var worktree = await EnsureWorktreeAsync(run, project, claim.Task, previous, cancellationToken);
        if (worktree.Outcome is not null)
        {
            return worktree.Outcome;
        }

        var handle = worktree.Handle!;
        var lease = TimeSpan.FromSeconds(settings.LeaseSeconds);

        // Checkpoint 4: the claim may already be stale when the worktree finally exists.
        if (!await queue.RenewAsync(claim, time.GetUtcNow() + lease, cancellationToken))
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.LeaseLost,
                "The task lease could not be renewed before the OpenCode session started.");
        }

        var prompt = RenderPrompt(project, claim.Task, handle, claim.Attempt, previous);
        if (prompt.Error is not null)
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.PromptFailed,
                "The task prompt could not be rendered: " + prompt.Error);
        }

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
            session = await CreateSessionAsync(run, handle, claim.Task, heartbeat.Token);
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.LeaseLost,
                "The task lease was lost while OpenCode was creating the session.");
        }

        if (session.Outcome is not null)
        {
            return session.Outcome;
        }

        var created = session.Session!;

        if (string.IsNullOrWhiteSpace(role.AgentName))
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.PromptFailed,
                "Role.AgentName is empty; OpenCode cannot select an agent.");
        }

        if (!OpenCodeModelRefParser.TryParse(role.Model, out var model, out var modelError))
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.PromptFailed,
                $"Role.Model is not a valid model reference: {modelError}");
        }

        try
        {
            await openCode.SetAgentAsync(created.Id, role.AgentName, model, heartbeat.Token);
            await openCode.PromptAsync(created.Id, prompt.Text!, heartbeat.Token);
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.LeaseLost,
                "The task lease was lost before the prompt was sent.");
        }
        catch (OpenCodeException ex)
        {
            await TryInterruptAsync(created.Id);

            return await FailAsync(
                run.Id,
                RunFailureReason.OpenCodeFailed,
                $"OpenCode could not start the run: {ex.Message}");
        }

        if (heartbeat.Failure is not null)
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.Unexpected,
                $"The lease heartbeat failed: {heartbeat.Failure.Message}");
        }

        if (heartbeat.LeaseLost)
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.LeaseLost,
                "The task lease was lost before the run started waiting.");
        }

        await TransitionRunAsync(run.Id, RunStatus.Running, cancellationToken);
        await EmitSafeAsync(
            run.Id,
            "prompt.sent",
            new
            {
                sessionId = created.Id,
                agent = role.AgentName,
                model = model?.Id,
                characters = prompt.Text!.Length
            },
            cancellationToken);

        var wait = await WaitForIdleAsync(run.Id, created.Id, handle, heartbeat, settings);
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
            return await FailAsync(
                run.Id,
                RunFailureReason.LeaseLost,
                "The task lease was lost while collecting the OpenCode result.");
        }
        catch (OpenCodeException ex)
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.OpenCodeFailed,
                $"OpenCode result could not be collected: {ex.Message}");
        }
        catch (WorktreeException ex)
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.WorktreeFailed,
                $"The run diff could not be collected: {DescribeWorktreeFailure(ex)}");
        }

        evidence = await PersistEvidenceAsync(run.Id, evidence, cancellationToken);

        if (heartbeat.Failure is not null)
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.Unexpected,
                $"The lease heartbeat failed: {heartbeat.Failure.Message}");
        }

        if (heartbeat.LeaseLost)
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.LeaseLost,
                "The task lease was lost after the session became idle.");
        }

        var openCodeFailure = DescribeOpenCodeFailure(evidence);
        if (openCodeFailure is not null)
        {
            return await FailAsync(run.Id, RunFailureReason.OpenCodeFailed, openCodeFailure);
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
                return await FailAsync(
                    run.Id,
                    RunFailureReason.LeaseLost,
                    "The task lease was lost while collecting committed-work evidence.");
            }
            catch (WorktreeException ex)
            {
                return await FailAsync(
                    run.Id,
                    RunFailureReason.WorktreeFailed,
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
            return await FailAsync(
                run.Id,
                RunFailureReason.EmptyDiff,
                $"The run produced no changes in worktree '{handle.Path}'.");
        }

        var verify = await RunVerifyAsync(run.Id, project, handle, heartbeat);
        if (verify is not null)
        {
            return verify;
        }

        if (heartbeat.Failure is not null)
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.Unexpected,
                $"The lease heartbeat failed: {heartbeat.Failure.Message}");
        }

        if (heartbeat.LeaseLost)
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.LeaseLost,
                "The task lease was lost before the run could be finalized.");
        }

        string commitSha;
        try
        {
            // The executor commits only what the agent left uncommitted. An agent that already
            // committed is fine: HEAD is then the run's commit.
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
                return await FailAsync(
                    run.Id,
                    RunFailureReason.WorktreeFailed,
                    $"The run commit could not be resolved: {DescribeWorktreeFailure(headFailure)}");
            }
        }
        catch (OperationCanceledException) when (heartbeat.LeaseLost)
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.LeaseLost,
                "The task lease was lost before the run commit was recorded.");
        }
        catch (WorktreeException ex)
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.WorktreeFailed,
                $"The run could not be committed: {DescribeWorktreeFailure(ex)}");
        }

        await UpdateRunAsync(run.Id, row => row.CommitSha = commitSha, CancellationToken.None);

        if (heartbeat.LeaseLost)
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.LeaseLost,
                "The task lease was lost before the run was marked succeeded.");
        }

        var cleanupFailure = await RemoveWorktreeAsync(run.Id, handle);
        if (cleanupFailure is not null)
        {
            logger.LogWarning(
                "Worktree {WorktreePath} for run {RunId} could not be removed: {Failure}",
                handle.Path,
                run.Id,
                cleanupFailure);
        }

        if (heartbeat.LeaseLost)
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.LeaseLost,
                "The task lease was lost during worktree cleanup.");
        }

        if (heartbeat.Failure is not null)
        {
            return await FailAsync(
                run.Id,
                RunFailureReason.Unexpected,
                $"The lease heartbeat failed during worktree cleanup: {heartbeat.Failure.Message}");
        }

        var succeeded = await UpdateRunAsync(
            run.Id,
            row =>
            {
                row.Status = RunStateMachine.Transition(row.Status, RunStatus.Succeeded);
                row.EndedAt = time.GetUtcNow();
                row.FailureReason = null;
            },
            CancellationToken.None);

        await EmitSafeAsync(
            run.Id,
            "run.succeeded",
            new
            {
                commitSha,
                diffStat = succeeded.DiffStat,
                summary = succeeded.Summary,
                costUsd = succeeded.CostUsd,
                tokens = succeeded.Tokens,
                worktreeRemoved = cleanupFailure is null,
                worktreePath = handle.Path,
                branch = handle.Branch
            },
            CancellationToken.None);

        logger.LogInformation(
            "Run {RunId} for task {TaskId} succeeded with commit {CommitSha}.",
            run.Id,
            claim.TaskId,
            commitSha);

        return RunOutcome.FromRun(succeeded);
    }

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

        var agent = await db.Agents
            .AsNoTracking()
            .Where(row => row.ProjectId == claim.ProjectId && row.RoleId == roleId)
            .OrderBy(row => row.DeskIndex)
            .ThenBy(row => row.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (agent is null)
        {
            return Resolution.Failed(
                RunOutcome.NotStarted(
                    RunFailureReason.AgentMissing,
                    $"No agent instance exists for project '{claim.ProjectId}' and role '{roleId}'."));
        }

        return new Resolution(project, role, agent, null);
    }

    private async Task<Run> InsertRunAsync(
        TaskClaim claim,
        AgentInstance agent,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var run = new Run
        {
            TaskId = claim.TaskId,
            AgentInstanceId = agent.Id,
            Status = RunStatus.Starting,
            Attempt = claim.Attempt,
            StartedAt = time.GetUtcNow()
        };

        db.Runs.Add(run);
        await db.SaveChangesAsync(cancellationToken);
        return run;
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

    private async Task<WorktreeResult> EnsureWorktreeAsync(
        Run run,
        Project project,
        TaskItem task,
        Run? previous,
        CancellationToken cancellationToken)
    {
        // The M2.6 contract: a failed run keeps its worktree and branch, and a retry reuses them
        // instead of calling CreateAsync again. The base ref is not persisted on Run, so the
        // project default is the documented approximation for committed-work evidence.
        if (previous is not null &&
            !string.IsNullOrWhiteSpace(previous.WorktreePath) &&
            Directory.Exists(previous.WorktreePath))
        {
            var reused = new WorktreeHandle(
                previous.WorktreePath,
                string.IsNullOrWhiteSpace(previous.BranchName)
                    ? "atrium/" + task.Id.ToString("N")
                    : previous.BranchName,
                project.DefaultBranch);

            await UpdateRunAsync(
                run.Id,
                row =>
                {
                    row.WorktreePath = reused.Path;
                    row.BranchName = reused.Branch;
                },
                cancellationToken);

            await EmitSafeAsync(
                run.Id,
                "worktree.reused",
                new
                {
                    path = reused.Path,
                    branch = reused.Branch,
                    baseRef = reused.BaseRef,
                    previousRunId = previous.Id
                },
                cancellationToken);

            return new WorktreeResult(reused, null);
        }

        WorktreeHandle handle;
        try
        {
            handle = await worktrees.CreateAsync(project, task, cancellationToken);
        }
        catch (WorktreeException ex)
        {
            return new WorktreeResult(
                null,
                await FailAsync(
                    run.Id,
                    RunFailureReason.WorktreeFailed,
                    DescribeWorktreeFailure(ex)));
        }

        await UpdateRunAsync(
            run.Id,
            row =>
            {
                row.WorktreePath = handle.Path;
                row.BranchName = handle.Branch;
            },
            cancellationToken);

        await EmitSafeAsync(
            run.Id,
            "worktree.created",
            new { path = handle.Path, branch = handle.Branch, baseRef = handle.BaseRef },
            cancellationToken);

        return new WorktreeResult(handle, null);
    }

    private static PromptResult RenderPrompt(
        Project project,
        TaskItem task,
        WorktreeHandle handle,
        int attempt,
        Run? previous)
    {
        try
        {
            var text = TaskPromptRenderer.Render(new TaskPromptInput
            {
                ProjectName = project.Name,
                RepositoryPath = project.RepoPath,
                BaseBranch = project.DefaultBranch,
                WorktreePath = handle.Path,
                TaskTitle = task.Title,
                TaskDescription = task.Description,
                AcceptanceCriteria = task.AcceptanceCriteria,
                VerifyCommand = project.VerifyCommand,
                Attempt = attempt,
                PreviousFailureReason = previous?.FailureReason,
                PreviousFeedback = previous?.Feedback
            });

            return new PromptResult(text, null);
        }
        catch (ArgumentException ex)
        {
            return new PromptResult(null, ex.Message);
        }
    }

    private async Task<SessionResult> CreateSessionAsync(
        Run run,
        WorktreeHandle handle,
        TaskItem task,
        CancellationToken cancellationToken)
    {
        OpenCodeCreatedSession created;
        try
        {
            created = await openCode.CreateSessionAsync(handle.Path, task.Title, cancellationToken);
        }
        catch (OpenCodeException ex)
        {
            return new SessionResult(
                null,
                await FailAsync(
                    run.Id,
                    RunFailureReason.OpenCodeFailed,
                    $"OpenCode could not create a session: {ex.Message}"));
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

        if (!DirectoriesMatch(handle.Path, created.Directory))
        {
            await TryInterruptAsync(created.Id);

            return new SessionResult(
                created,
                await FailAsync(
                    run.Id,
                    RunFailureReason.SessionDirectory,
                    $"OpenCode created session '{created.Id}' in '{created.Directory}' instead of the worktree '{handle.Path}'."));
        }

        return new SessionResult(created, null);
    }

    private async Task<RunOutcome?> WaitForIdleAsync(
        Guid runId,
        string sessionId,
        WorktreeHandle handle,
        LeaseHeartbeat heartbeat,
        SupervisorOptions settings)
    {
        var timeout = TimeSpan.FromSeconds(settings.RunTimeoutSeconds);
        using var waitTimeout = new CancellationTokenSource(timeout);
        using var waitToken = CancellationTokenSource.CreateLinkedTokenSource(
            heartbeat.Token,
            waitTimeout.Token);

        var timedOut = false;
        var apiInterrupted = false;
        OpenCodeException? failure = null;

        try
        {
            // The API deadline is a backstop beyond the executor-owned timeout. The executor
            // interrupts explicitly when its token fires, which keeps "interrupt once" observable.
            await openCode.WaitAsync(
                sessionId,
                DateTimeOffset.UtcNow + timeout + TimeSpan.FromMinutes(5),
                waitToken.Token);
        }
        catch (OpenCodeTimeoutException)
        {
            timedOut = true;
            apiInterrupted = true;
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
        catch (OperationCanceledException)
        {
            return await FailAsync(
                runId,
                RunFailureReason.Unexpected,
                "The run was cancelled before the OpenCode session became idle.");
        }

        if (heartbeat.Failure is not null)
        {
            return await FailAsync(
                runId,
                RunFailureReason.Unexpected,
                $"The lease heartbeat failed while waiting: {heartbeat.Failure.Message}");
        }

        if (heartbeat.LeaseLost)
        {
            await TryInterruptAsync(sessionId);
            await CollectPartialEvidenceAsync(runId, sessionId, handle);
            return await FailAsync(
                runId,
                RunFailureReason.LeaseLost,
                "The task lease was lost while the OpenCode session was running.");
        }

        if (failure is not null)
        {
            return await FailAsync(
                runId,
                RunFailureReason.OpenCodeFailed,
                $"OpenCode stopped responding while the run was active: {failure.Message}");
        }

        if (timedOut)
        {
            if (!apiInterrupted)
            {
                await TryInterruptAsync(sessionId);
            }

            await CollectPartialEvidenceAsync(runId, sessionId, handle);

            return await TimeoutAsync(
                runId,
                $"The run did not become idle within {settings.RunTimeoutSeconds} seconds.");
        }

        return null;
    }

    private async Task<RunOutcome?> RunVerifyAsync(
        Guid runId,
        Project project,
        WorktreeHandle handle,
        LeaseHeartbeat heartbeat)
    {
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

            return await FailAsync(
                runId,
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
            return await FailAsync(
                runId,
                RunFailureReason.LeaseLost,
                "The task lease was lost while the verify command was running.");
        }
        catch (CommandExecutionException ex)
        {
            await UpdateRunAsync(
                runId,
                row => row.VerifyCommand = CapText(commandLine, 2048),
                CancellationToken.None);

            await EmitSafeAsync(
                runId,
                "verify.failed",
                new
                {
                    command = commandLine,
                    failure = ex.Kind.ToString(),
                    message = ex.Message
                },
                CancellationToken.None);

            return await FailAsync(
                runId,
                RunFailureReason.VerifyFailed,
                $"The verify command could not run: {ex.Message}");
        }

        var durationMs = (int)Math.Min(int.MaxValue, result.Duration.TotalMilliseconds);

        await UpdateRunAsync(
            runId,
            row =>
            {
                row.VerifyCommand = CapText(commandLine, 2048);
                row.VerifyExitCode = result.ExitCode;
                row.VerifyStdout = CapText(result.Stdout, VerifyStreamCapBytes);
                row.VerifyStderr = CapText(result.Stderr, VerifyStreamCapBytes);
                row.VerifyDurationMs = durationMs;
            },
            CancellationToken.None);

        if (!result.Succeeded)
        {
            var detail = result.TimedOut
                ? $"The verify command timed out after {timeout.TotalSeconds:0} seconds."
                : $"The verify command exited with code {result.ExitCode}.";

            await EmitSafeAsync(
                runId,
                "verify.failed",
                new
                {
                    command = commandLine,
                    exitCode = result.ExitCode,
                    durationMs,
                    timedOut = result.TimedOut,
                    stderr = CapText(result.Stderr, FeedbackCapBytes)
                },
                CancellationToken.None);

            var feedback = detail + "\n" + result.Stderr;
            return await FailAsync(runId, RunFailureReason.VerifyFailed, feedback);
        }

        await EmitSafeAsync(
            runId,
            "verify.completed",
            new
            {
                command = commandLine,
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

    private static string? DescribeOpenCodeFailure(OpenCodeEvidence evidence)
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

        if (evidence.Diff is null)
        {
            return "OpenCode diff was not collected.";
        }

        return null;
    }

    private async Task<RunOutcome> FailAsync(
        Guid runId,
        RunFailureReason reason,
        string feedback)
    {
        var capped = CapText(feedback, FeedbackCapBytes);
        var endedAt = time.GetUtcNow();

        Run updated;
        try
        {
            updated = await UpdateRunAsync(
                runId,
                row =>
                {
                    row.Status = RunStateMachine.Transition(row.Status, RunStatus.Failed);
                    row.EndedAt = endedAt;
                    row.FailureReason = reason.ToString();
                    row.Feedback = capped;
                },
                CancellationToken.None);
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Cannot transition", StringComparison.Ordinal))
        {
            // A terminal row is already evidence; never invent a second transition.
            logger.LogWarning(ex, "Run {RunId} was already terminal when it failed.", runId);
            updated = await LoadRunAsync(runId, CancellationToken.None);
        }

        await EmitSafeAsync(
            runId,
            "run.failed",
            new
            {
                reason = reason.ToString(),
                feedback = capped,
                worktreePath = updated.WorktreePath,
                branch = updated.BranchName
            },
            CancellationToken.None);

        logger.LogWarning(
            "Run {RunId} failed with {Reason}: {Feedback}",
            runId,
            reason,
            capped);

        return RunOutcome.FromRun(updated);
    }

    private async Task<RunOutcome> TimeoutAsync(Guid runId, string feedback)
    {
        var capped = CapText(feedback, FeedbackCapBytes);
        var endedAt = time.GetUtcNow();

        var updated = await UpdateRunAsync(
            runId,
            row =>
            {
                row.Status = RunStateMachine.Transition(row.Status, RunStatus.TimedOut);
                row.EndedAt = endedAt;
                row.FailureReason = RunFailureReason.Timeout.ToString();
                row.Feedback = capped;
            },
            CancellationToken.None);

        await EmitSafeAsync(
            runId,
            "run.timeout",
            new
            {
                reason = RunFailureReason.Timeout.ToString(),
                feedback = capped,
                worktreePath = updated.WorktreePath,
                branch = updated.BranchName
            },
            CancellationToken.None);

        logger.LogWarning("Run {RunId} timed out: {Feedback}", runId, capped);

        return RunOutcome.FromRun(updated);
    }

    private async Task<RunOutcome> FailUnexpectedAsync(Guid runId, Exception error)
    {
        await TryInterruptForRunAsync(runId);

        return await FailAsync(
            runId,
            RunFailureReason.Unexpected,
            $"{error.GetType().Name}: {error.Message}");
    }

    private async Task<string?> RemoveWorktreeAsync(Guid runId, WorktreeHandle handle)
    {
        try
        {
            await worktrees.RemoveAsync(handle, force: false, CancellationToken.None);
            return null;
        }
        catch (Exception ex) when (ex is WorktreeException or OperationCanceledException)
        {
            var reason = ex is WorktreeException worktree ? worktree.Reason.ToString() : "Cancelled";
            var detail = ex is WorktreeException worktreeFailure
                ? DescribeWorktreeFailure(worktreeFailure)
                : ex.Message;

            await EmitSafeAsync(
                runId,
                "worktree.cleanup_failed",
                new { path = handle.Path, branch = handle.Branch, reason, detail },
                CancellationToken.None);

            return reason + ": " + detail;
        }
    }

    private async Task TryInterruptAsync(string sessionId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(InterruptTimeout);
            await openCode.InterruptAsync(sessionId, timeout.Token);
        }
        catch (Exception ex) when (ex is OpenCodeException or OperationCanceledException)
        {
            logger.LogWarning(ex, "OpenCode session {SessionId} could not be interrupted.", sessionId);
        }
    }

    private async Task TryInterruptForRunAsync(Guid runId)
    {
        string? sessionId;
        try
        {
            var run = await LoadRunAsync(runId, CancellationToken.None);
            sessionId = run.OpenCodeSessionId;
        }
        catch (Exception ex) when (!IsDatabaseUnavailable(ex))
        {
            logger.LogWarning(ex, "The OpenCode session for run {RunId} could not be looked up.", runId);
            return;
        }

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            await TryInterruptAsync(sessionId);
        }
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

    private async Task TransitionRunAsync(
        Guid runId,
        RunStatus status,
        CancellationToken cancellationToken)
    {
        await UpdateRunAsync(
            runId,
            row => row.Status = RunStateMachine.Transition(row.Status, status),
            cancellationToken);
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

    private static bool DirectoriesMatch(string expected, string actual)
    {
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(actual))
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return string.Equals(
            TrimDirectorySeparators(expected),
            TrimDirectorySeparators(actual),
            comparison);
    }

    private static string TrimDirectorySeparators(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool IsConstraintViolation(DbUpdateException exception, string constraint) =>
        exception.InnerException is PostgresException postgres &&
        string.Equals(postgres.SqlState, PostgresErrorCodes.UniqueViolation, StringComparison.Ordinal) &&
        string.Equals(postgres.ConstraintName, constraint, StringComparison.Ordinal);

    private static bool IsDatabaseUnavailable(Exception exception) =>
        exception is DbException or DbUpdateException;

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
        RunOutcome? Failure)
    {
        public static Resolution Failed(RunOutcome failure) =>
            new(null, null, null, failure);
    }

    private sealed record WorktreeResult(WorktreeHandle? Handle, RunOutcome? Outcome);

    private sealed record PromptResult(string? Text, string? Error);

    private sealed record SessionResult(OpenCodeCreatedSession? Session, RunOutcome? Outcome);

    private sealed record OpenCodeEvidence(
        OpenCodeMessages? Messages,
        OpenCodeStats? Stats,
        OpenCodeDiff? Diff,
        string? DiffStat);
}
