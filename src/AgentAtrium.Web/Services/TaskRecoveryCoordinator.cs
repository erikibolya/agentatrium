using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Recovery;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Web.Services;

/// <summary>The durable result of creating a recovery for one blocked task.</summary>
public sealed record TaskRecoveryCreateResult(
    bool Created,
    Guid? RecoveryId,
    TaskRecoveryStatus? Status,
    string? FailureSignature,
    RecoveryEligibilityDecision Decision,
    RecoveryEligibilityReason Reason,
    string? Error);

/// <summary>The durable result of applying, finishing or cancelling a recovery.</summary>
public sealed record TaskRecoveryActionResult(
    bool Succeeded,
    Guid RecoveryId,
    TaskRecoveryStatus Status,
    TaskRecoveryAction? Action,
    bool Retried,
    string? Error);

/// <summary>The R1 recovery surface: create, apply a supplied plan, finish remediation and cancel.</summary>
public interface ITaskRecoveryService
{
    /// <summary>
    /// Creates one recovery for a blocked task when the eligibility policy allows it. A protected
    /// stop, a duplicate signature, a disabled project, an active recovery or the daily cap skip
    /// the request; a block with no run evidence creates an already-escalated row.
    /// </summary>
    Task<TaskRecoveryCreateResult> CreateRecoveryAsync(
        Guid taskId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies one supplied JSON plan to a pending recovery. A malformed or unsafe plan escalates
    /// without calling Retry. A valid retry plan calls the retry service with the guidance; a
    /// remediate plan creates Programmer sibling tasks and leaves the original task blocked.
    /// </summary>
    Task<TaskRecoveryActionResult> ApplyPlanAsync(
        Guid recoveryId,
        string planJson,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finishes a remediate recovery: retries the original once every remediation task is Done, or
    /// escalates when a remediation failed or was cancelled.
    /// </summary>
    Task<TaskRecoveryActionResult> FinishAsync(
        Guid recoveryId,
        CancellationToken cancellationToken = default);

    /// <summary>Cancels an active recovery. The blocked task stays blocked for a human.</summary>
    Task<TaskRecoveryActionResult> CancelAsync(
        Guid recoveryId,
        string actor = TaskRecoveryActors.Human,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The R1 <c>TaskRecoveryCoordinator</c> skeleton. It owns the recovery state machine and applies a
/// supplied plan; R2 will add the Orchestrator triage run that produces the plan. There is no LLM
/// call here. The retry transition is delegated to <see cref="ITaskRetryService"/>, so a recovery
/// retry has exactly the same durable effect as a human retry and still wakes the supervisor loop.
/// </summary>
public sealed class TaskRecoveryCoordinator(
    IDbContextFactory<AtriumDbContext> factory,
    ITaskRetryService retry,
    IRunEventSink events,
    TimeProvider time,
    ILogger<TaskRecoveryCoordinator> logger,
    IProjectAccess? access = null,
    IGoalStatusReconciler? goalStatus = null) : ITaskRecoveryService
{
    private readonly IGoalStatusReconciler _goalStatus =
        goalStatus ?? new GoalStatusReconciler(factory, time, NullLogger<GoalStatusReconciler>.Instance);

    public const string CreatedEventType = "recovery.created";
    public const string PlanAcceptedEventType = "recovery.plan_accepted";
    public const string RetryRequestedEventType = "recovery.retry_requested";
    public const string RemediationCreatedEventType = "recovery.remediation_created";
    public const string EscalatedEventType = "recovery.escalated";
    public const string CancelledEventType = "recovery.cancelled";

    public async Task<TaskRecoveryCreateResult> CreateRecoveryAsync(
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var snapshot = await LoadSnapshotAsync(db, taskId, cancellationToken);
        if (snapshot is null)
        {
            return Skip(null, RecoveryEligibilityReason.None, "The task no longer exists.");
        }

        if (!await access.AllowsAsync(snapshot.ProjectId, ProjectCapability.ManageLoop, cancellationToken))
        {
            return Skip(
                null,
                RecoveryEligibilityReason.None,
                "The task no longer exists.");
        }

        var signature = TaskFailureSignature.Build(
            snapshot.StopReason,
            snapshot.LatestRun,
            snapshot.DefaultBranch);
        // An applied retry has already handed the task back to the queue; only a pending/triaging
        // recovery, or an applied remediation that is still waiting for its siblings, owns it.
        var hasActiveRecovery = await db.TaskRecoveries
            .AsNoTracking()
            .AnyAsync(
                row => row.TaskId == taskId
                    && (row.Status == TaskRecoveryStatus.Pending
                        || row.Status == TaskRecoveryStatus.Triaging
                        || (row.Status == TaskRecoveryStatus.Applied
                            && row.Action == TaskRecoveryAction.Remediate)),
                cancellationToken);
        var signatureAlreadyRecovered = await db.TaskRecoveries
            .AsNoTracking()
            .AnyAsync(
                row => row.TaskId == taskId && row.FailureSignature == signature,
                cancellationToken);
        var since = time.GetUtcNow().AddDays(-1);
        var recoveriesInLastDay = await db.TaskRecoveries
            .AsNoTracking()
            .CountAsync(row => row.TaskId == taskId && row.CreatedAt >= since, cancellationToken);

        var eligibility = TaskRecoveryEligibility.Evaluate(new RecoveryEligibilityInput(
            snapshot.Status,
            snapshot.StopReason,
            snapshot.LoopStopReason,
            snapshot.AutoRecoveryEnabled,
            hasActiveRecovery,
            signatureAlreadyRecovered,
            snapshot.LatestRun is not null,
            recoveriesInLastDay,
            snapshot.RecoveryDailyCap));

        if (eligibility.Decision == RecoveryEligibilityDecision.Skip)
        {
            return Skip(
                signature,
                eligibility.Reason,
                DescribeSkip(eligibility.Reason, snapshot));
        }

        var now = time.GetUtcNow();
        var recovery = new TaskRecovery
        {
            ProjectId = snapshot.ProjectId,
            TaskId = taskId,
            Status = eligibility.ShouldEscalate ? TaskRecoveryStatus.Escalated : TaskRecoveryStatus.Pending,
            FailureSignature = signature,
            StopReason = snapshot.StopReason,
            StopDetail = snapshot.StopDetail,
            Summary = eligibility.ShouldEscalate ? DescribeNoEvidence(snapshot) : null,
            Action = eligibility.ShouldEscalate ? TaskRecoveryAction.Escalate : null,
            EscalatedAt = eligibility.ShouldEscalate ? now : null,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.TaskRecoveries.Add(recovery);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            // The unique (TaskId, FailureSignature) index is the last fence against two racing
            // recoveries of the same evidence. Treat it as a normal refusal, not an outage.
            db.Entry(recovery).State = EntityState.Detached;
            var duplicate = await db.TaskRecoveries
                .AsNoTracking()
                .AnyAsync(
                    row => row.TaskId == taskId && row.FailureSignature == signature,
                    cancellationToken);
            if (duplicate)
            {
                return Skip(
                    signature,
                    RecoveryEligibilityReason.DuplicateSignature,
                    "This failure signature is already recovered.");
            }

            logger.LogError(ex, "Task recovery for task {TaskId} could not be created.", taskId);
            return Skip(signature, RecoveryEligibilityReason.None, "The recovery could not be created.");
        }

        if (eligibility.ShouldEscalate)
        {
            await EmitAsync(
                snapshot.LatestRun?.Id,
                EscalatedEventType,
                new
                {
                    recoveryId = recovery.Id,
                    taskId,
                    projectId = snapshot.ProjectId,
                    recovery.Action,
                    recovery.Summary,
                    reason = RecoveryEligibilityReason.NoRunEvidence.ToString(),
                    escalatedAt = now
                },
                cancellationToken);
        }
        else
        {
            await EmitAsync(
                snapshot.LatestRun?.Id,
                CreatedEventType,
                new
                {
                    recoveryId = recovery.Id,
                    taskId,
                    projectId = snapshot.ProjectId,
                    recovery.FailureSignature,
                    stopReason = snapshot.StopReason?.ToString(),
                    status = recovery.Status.ToString(),
                    createdAt = now
                },
                cancellationToken);
        }

        logger.LogInformation(
            "Created task recovery {RecoveryId} for task {TaskId} with status {Status} and signature {Signature}.",
            recovery.Id,
            taskId,
            recovery.Status,
            signature);

        return new TaskRecoveryCreateResult(
            true,
            recovery.Id,
            recovery.Status,
            signature,
            eligibility.Decision,
            eligibility.Reason,
            null);
    }

    public async Task<TaskRecoveryActionResult> ApplyPlanAsync(
        Guid recoveryId,
        string planJson,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var recovery = await db.TaskRecoveries.SingleOrDefaultAsync(
            row => row.Id == recoveryId,
            cancellationToken);
        if (recovery is null)
        {
            return Failure(recoveryId, TaskRecoveryStatus.Failed, null, "The recovery no longer exists.");
        }

        if (!await access.AllowsAsync(recovery.ProjectId, ProjectCapability.ManageLoop, cancellationToken))
        {
            return Failure(recoveryId, recovery.Status, recovery.Action, "The recovery no longer exists.");
        }

        if (recovery.Status is not (TaskRecoveryStatus.Pending or TaskRecoveryStatus.Triaging))
        {
            return Failure(
                recoveryId,
                recovery.Status,
                recovery.Action,
                $"The recovery is {recovery.Status} and cannot accept a plan.");
        }

        var now = time.GetUtcNow();
        var eventRunId = recovery.TriageRunId
            ?? await LatestRunIdAsync(db, recovery.TaskId, cancellationToken);
        recovery.PlanJson = planJson;
        recovery.UpdatedAt = now;

        var parsed = TaskRecoveryPlanParser.Parse(planJson, recovery.TaskId);
        if (!parsed.Succeeded)
        {
            Escalate(recovery, $"The recovery plan was rejected: {parsed.Error}", now);
            await db.SaveChangesAsync(cancellationToken);
            await EmitAsync(
                eventRunId,
                EscalatedEventType,
                new
                {
                    recoveryId,
                    taskId = recovery.TaskId,
                    summary = recovery.Summary,
                    error = parsed.Error,
                    escalatedAt = now
                },
                cancellationToken);
            logger.LogWarning(
                "Recovery {RecoveryId} for task {TaskId} escalated because its plan was invalid: {Error}",
                recoveryId,
                recovery.TaskId,
                parsed.Error);
            return new TaskRecoveryActionResult(
                false,
                recoveryId,
                recovery.Status,
                recovery.Action,
                false,
                parsed.Error);
        }

        var plan = parsed.Plan!;
        recovery.Action = plan.Action;
        recovery.Guidance = plan.Guidance;
        recovery.Summary = plan.Summary;
        recovery.UpdatedAt = now;

        switch (plan.Action)
        {
            case TaskRecoveryAction.Retry:
                return await ApplyRetryAsync(db, recovery, plan, eventRunId, now, cancellationToken);

            case TaskRecoveryAction.Remediate:
                return await ApplyRemediationAsync(db, recovery, plan, eventRunId, now, cancellationToken);

            case TaskRecoveryAction.Escalate:
                Escalate(recovery, plan.Summary, now);
                await db.SaveChangesAsync(cancellationToken);
                await EmitPlanAcceptedAsync(eventRunId, recovery, plan, now, cancellationToken);
                await EmitEscalatedAsync(eventRunId, recovery, plan.Summary, null, now, cancellationToken);
                return new TaskRecoveryActionResult(
                    true,
                    recoveryId,
                    recovery.Status,
                    recovery.Action,
                    false,
                    null);

            default:
                Escalate(recovery, $"Unknown recovery action '{plan.Action}'.", now);
                await db.SaveChangesAsync(cancellationToken);
                return new TaskRecoveryActionResult(
                    false,
                    recoveryId,
                    recovery.Status,
                    recovery.Action,
                    false,
                    $"Unknown recovery action '{plan.Action}'.");
        }
    }

    public async Task<TaskRecoveryActionResult> FinishAsync(
        Guid recoveryId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var recovery = await db.TaskRecoveries.SingleOrDefaultAsync(
            row => row.Id == recoveryId,
            cancellationToken);
        if (recovery is null)
        {
            return Failure(recoveryId, TaskRecoveryStatus.Failed, null, "The recovery no longer exists.");
        }

        if (!await access.AllowsAsync(recovery.ProjectId, ProjectCapability.ManageLoop, cancellationToken))
        {
            return Failure(recoveryId, recovery.Status, recovery.Action, "The recovery no longer exists.");
        }

        if (recovery.Status != TaskRecoveryStatus.Applied || recovery.Action != TaskRecoveryAction.Remediate)
        {
            return Failure(
                recoveryId,
                recovery.Status,
                recovery.Action,
                "Only an applied remediation recovery can be finished.");
        }

        var eventRunId = recovery.TriageRunId
            ?? await LatestRunIdAsync(db, recovery.TaskId, cancellationToken);

        if (recovery.RemediationTaskIds.Count == 0)
        {
            var escalatedAt = time.GetUtcNow();
            Escalate(recovery, "The remediation recovery has no remediation tasks.", escalatedAt);
            await db.SaveChangesAsync(cancellationToken);
            await EmitEscalatedAsync(eventRunId, recovery, recovery.Summary!, null, escalatedAt, cancellationToken);
            return new TaskRecoveryActionResult(
                false,
                recoveryId,
                recovery.Status,
                recovery.Action,
                false,
                recovery.Summary);
        }

        var ids = recovery.RemediationTaskIds.ToList();
        var remediationTasks = await db.TaskItems
            .AsNoTracking()
            .Where(task => ids.Contains(task.Id))
            .Select(task => new { task.Id, task.Title, task.Status })
            .ToListAsync(cancellationToken);

        var missing = ids.Except(remediationTasks.Select(task => task.Id)).ToList();
        if (missing.Count > 0)
        {
            var escalatedAt = time.GetUtcNow();
            Escalate(recovery, "A remediation task no longer exists.", escalatedAt);
            await db.SaveChangesAsync(cancellationToken);
            await EmitEscalatedAsync(eventRunId, recovery, recovery.Summary!, null, escalatedAt, cancellationToken);
            return new TaskRecoveryActionResult(
                false,
                recoveryId,
                recovery.Status,
                recovery.Action,
                false,
                recovery.Summary);
        }

        // A remediation task that exhausted its own work is Blocked; a human-cancelled one is
        // Cancelled. Both mean the original task must not be retried automatically.
        var failed = remediationTasks
            .Where(task => task.Status == WorkItemStatus.Blocked)
            .ToList();
        var cancelled = remediationTasks
            .Where(task => task.Status == WorkItemStatus.Cancelled)
            .ToList();
        if (failed.Count > 0 || cancelled.Count > 0)
        {
            var escalatedAt = time.GetUtcNow();
            var detail = failed.Count > 0
                ? $"Remediation task {failed[0].Id} failed."
                : $"Remediation task {cancelled[0].Id} was cancelled.";
            Escalate(recovery, detail, escalatedAt);
            await db.SaveChangesAsync(cancellationToken);
            await EmitEscalatedAsync(eventRunId, recovery, detail, null, escalatedAt, cancellationToken);
            return new TaskRecoveryActionResult(
                false,
                recoveryId,
                recovery.Status,
                recovery.Action,
                false,
                detail);
        }

        var pending = remediationTasks
            .Where(task => task.Status != WorkItemStatus.Done)
            .Select(task => $"{task.Id} ({task.Status})")
            .ToList();
        if (pending.Count > 0)
        {
            return new TaskRecoveryActionResult(
                false,
                recoveryId,
                recovery.Status,
                recovery.Action,
                false,
                "Remediation tasks are not Done yet: " + string.Join(", ", pending));
        }

        var now = time.GetUtcNow();
        var guidance = BuildRemediationRetryGuidance(remediationTasks.Select(task => (task.Id, task.Title)));
        var retryResult = await retry.RetryBlockedAsync(
            recovery.TaskId,
            guidance,
            TaskRecoveryActors.Orchestrator,
            cancellationToken);
        if (!retryResult.Succeeded)
        {
            var detail = retryResult.Error ?? "The original task could not be retried.";
            Escalate(recovery, detail, now);
            await db.SaveChangesAsync(cancellationToken);
            await EmitEscalatedAsync(eventRunId, recovery, detail, null, now, cancellationToken);
            return new TaskRecoveryActionResult(
                false,
                recoveryId,
                recovery.Status,
                recovery.Action,
                false,
                detail);
        }

        recovery.Status = TaskRecoveryStatus.Applied;
        recovery.RetryAt = now;
        recovery.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        await EmitAsync(
            eventRunId,
            RetryRequestedEventType,
            new
            {
                recoveryId,
                taskId = recovery.TaskId,
                action = TaskRecoveryAction.Remediate.ToString(),
                guidance,
                remediationTaskIds = ids,
                succeeded = true,
                retriedAt = now
            },
            cancellationToken);

        logger.LogInformation(
            "Recovery {RecoveryId} retried task {TaskId} after remediation {RemediationTaskIds} completed.",
            recoveryId,
            recovery.TaskId,
            string.Join(",", ids));
        return new TaskRecoveryActionResult(
            true,
            recoveryId,
            recovery.Status,
            recovery.Action,
            true,
            null);
    }

    public async Task<TaskRecoveryActionResult> CancelAsync(
        Guid recoveryId,
        string actor = TaskRecoveryActors.Human,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var recovery = await db.TaskRecoveries.SingleOrDefaultAsync(
            row => row.Id == recoveryId,
            cancellationToken);
        if (recovery is null)
        {
            return Failure(recoveryId, TaskRecoveryStatus.Failed, null, "The recovery no longer exists.");
        }

        if (!await access.AllowsAsync(recovery.ProjectId, ProjectCapability.ManageLoop, cancellationToken))
        {
            return Failure(recoveryId, recovery.Status, recovery.Action, "The recovery no longer exists.");
        }

        if (recovery.Status is TaskRecoveryStatus.Applied
            or TaskRecoveryStatus.Escalated
            or TaskRecoveryStatus.Failed
            or TaskRecoveryStatus.Cancelled)
        {
            return Failure(
                recoveryId,
                recovery.Status,
                recovery.Action,
                $"The recovery is {recovery.Status} and cannot be cancelled.");
        }

        var now = time.GetUtcNow();
        var eventRunId = recovery.TriageRunId
            ?? await LatestRunIdAsync(db, recovery.TaskId, cancellationToken);
        recovery.Status = TaskRecoveryStatus.Cancelled;
        recovery.CancelledAt = now;
        recovery.Summary = $"Cancelled by {actor}.";
        recovery.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        await EmitAsync(
            eventRunId,
            CancelledEventType,
            new
            {
                recoveryId,
                taskId = recovery.TaskId,
                actor,
                cancelledAt = now
            },
            cancellationToken);

        return new TaskRecoveryActionResult(
            true,
            recoveryId,
            recovery.Status,
            recovery.Action,
            false,
            null);
    }

    private async Task<TaskRecoveryActionResult> ApplyRetryAsync(
        AtriumDbContext db,
        TaskRecovery recovery,
        TaskRecoveryPlan plan,
        Guid? eventRunId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var retryResult = await retry.RetryBlockedAsync(
            recovery.TaskId,
            plan.Guidance,
            TaskRecoveryActors.Orchestrator,
            cancellationToken);
        if (retryResult.Succeeded)
        {
            recovery.Status = TaskRecoveryStatus.Applied;
            recovery.RetryAt = now;
            recovery.AppliedAt = now;
            recovery.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            await EmitPlanAcceptedAsync(eventRunId, recovery, plan, now, cancellationToken);
            await EmitAsync(
                eventRunId,
                RetryRequestedEventType,
                new
                {
                    recoveryId = recovery.Id,
                    taskId = recovery.TaskId,
                    action = TaskRecoveryAction.Retry.ToString(),
                    guidance = plan.Guidance,
                    retriedAt = now,
                    succeeded = true
                },
                cancellationToken);
            logger.LogInformation(
                "Recovery {RecoveryId} retried blocked task {TaskId} with guidance.",
                recovery.Id,
                recovery.TaskId);
            return new TaskRecoveryActionResult(
                true,
                recovery.Id,
                recovery.Status,
                recovery.Action,
                true,
                null);
        }

        var error = retryResult.Error ?? "The retry was refused.";
        recovery.Status = TaskRecoveryStatus.Failed;
        recovery.Summary = error;
        recovery.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        await EmitPlanAcceptedAsync(eventRunId, recovery, plan, now, cancellationToken);
        await EmitAsync(
            eventRunId,
            RetryRequestedEventType,
            new
            {
                recoveryId = recovery.Id,
                taskId = recovery.TaskId,
                action = TaskRecoveryAction.Retry.ToString(),
                guidance = plan.Guidance,
                succeeded = false,
                error
            },
            cancellationToken);
        logger.LogWarning(
            "Recovery {RecoveryId} could not retry task {TaskId}: {Error}",
            recovery.Id,
            recovery.TaskId,
            error);
        return new TaskRecoveryActionResult(
            false,
            recovery.Id,
            recovery.Status,
            recovery.Action,
            false,
            error);
    }

    private async Task<TaskRecoveryActionResult> ApplyRemediationAsync(
        AtriumDbContext db,
        TaskRecovery recovery,
        TaskRecoveryPlan plan,
        Guid? eventRunId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var blocked = await db.TaskItems
            .AsNoTracking()
            .SingleOrDefaultAsync(task => task.Id == recovery.TaskId, cancellationToken);
        if (blocked is null || blocked.Status != WorkItemStatus.Blocked)
        {
            var detail = blocked is null
                ? "The blocked task no longer exists."
                : "The task is no longer blocked, so remediation is not needed.";
            Escalate(recovery, detail, now);
            await db.SaveChangesAsync(cancellationToken);
            await EmitPlanAcceptedAsync(eventRunId, recovery, plan, now, cancellationToken);
            await EmitEscalatedAsync(eventRunId, recovery, detail, null, now, cancellationToken);
            return new TaskRecoveryActionResult(
                false,
                recovery.Id,
                recovery.Status,
                recovery.Action,
                false,
                detail);
        }

        // The recovery programmer is a shared role. A team-scoped Programmer belongs to one team
        // of one project and must never be borrowed or make the shared lookup ambiguous.
        var programmer = await db.Roles
            .AsNoTracking()
            .Where(role => role.TeamId == null)
            .SingleOrDefaultAsync(
                role => role.Name == TaskRecoveryPlanParser.ProgrammerRole,
                cancellationToken);
        if (programmer is null)
        {
            var detail = $"The {TaskRecoveryPlanParser.ProgrammerRole} role is missing.";
            Escalate(recovery, detail, now);
            await db.SaveChangesAsync(cancellationToken);
            await EmitPlanAcceptedAsync(eventRunId, recovery, plan, now, cancellationToken);
            await EmitEscalatedAsync(eventRunId, recovery, detail, null, now, cancellationToken);
            return new TaskRecoveryActionResult(
                false,
                recovery.Id,
                recovery.Status,
                recovery.Action,
                false,
                detail);
        }

        var created = new List<TaskItem>();
        foreach (var remediation in plan.Remediation)
        {
            var task = new TaskItem
            {
                ProjectId = blocked.ProjectId,
                RoleId = programmer.Id,
                Title = remediation.Title,
                Description = remediation.Description,
                AcceptanceCriteria = remediation.AcceptanceCriteria,
                Status = WorkItemStatus.Ready,
                Priority = remediation.Priority,
                MaxAttempts = remediation.MaxAttempts,
                ParentTaskId = blocked.ParentTaskId,
                DependsOnTaskIds = [],
                OwnerAccountId = blocked.OwnerAccountId,
                CreatedAt = now,
                AvailableAt = now
            };
            db.TaskItems.Add(task);
            created.Add(task);
        }

        await db.SaveChangesAsync(cancellationToken);

        recovery.Status = TaskRecoveryStatus.Applied;
        recovery.RemediationTaskIds = created.Select(task => task.Id).ToList();
        recovery.AppliedAt = now;
        recovery.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        // A new child under an existing goal must reopen that goal immediately; the rule is
        // idempotent and the supervisor tick repeats it.
        try
        {
            await _goalStatus.ReconcileForTaskAsync(blocked.Id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Parent-goal reconciliation after creating remediation tasks for {TaskId} failed; the supervisor tick retries the same rule.",
                blocked.Id);
        }

        await EmitPlanAcceptedAsync(eventRunId, recovery, plan, now, cancellationToken);
        await EmitAsync(
            eventRunId,
            RemediationCreatedEventType,
            new
            {
                recoveryId = recovery.Id,
                taskId = recovery.TaskId,
                remediationTaskIds = recovery.RemediationTaskIds,
                titles = created.Select(task => task.Title).ToList(),
                createdAt = now
            },
            cancellationToken);

        logger.LogInformation(
            "Recovery {RecoveryId} created {Count} remediation tasks for blocked task {TaskId}.",
            recovery.Id,
            created.Count,
            recovery.TaskId);
        return new TaskRecoveryActionResult(
            true,
            recovery.Id,
            recovery.Status,
            recovery.Action,
            false,
            null);
    }

    private async Task<BlockedTaskSnapshot?> LoadSnapshotAsync(
        AtriumDbContext db,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        var task = await db.TaskItems
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == taskId, cancellationToken);
        if (task is null)
        {
            return null;
        }

        var project = await db.Projects
            .AsNoTracking()
            .Where(candidate => candidate.Id == task.ProjectId)
            .Select(candidate => new
            {
                candidate.DefaultBranch,
                candidate.AutoRecoveryEnabled,
                candidate.RecoveryDailyCap
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (project is null)
        {
            return null;
        }

        var latestRun = await db.Runs
            .AsNoTracking()
            .Where(run => run.TaskId == taskId)
            .OrderByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .FirstOrDefaultAsync(cancellationToken);
        var loopStopReason = await db.ProjectLoops
            .AsNoTracking()
            .Where(loop => loop.ProjectId == task.ProjectId)
            .Select(loop => loop.StopReason)
            .FirstOrDefaultAsync(cancellationToken);

        return new BlockedTaskSnapshot(
            task.ProjectId,
            task.Status,
            task.StopReason,
            task.StopDetail,
            project.DefaultBranch,
            project.AutoRecoveryEnabled,
            project.RecoveryDailyCap,
            latestRun,
            loopStopReason);
    }

    private static Task<Guid?> LatestRunIdAsync(
        AtriumDbContext db,
        Guid taskId,
        CancellationToken cancellationToken) =>
        db.Runs
            .AsNoTracking()
            .Where(run => run.TaskId == taskId)
            .OrderByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .Select(run => (Guid?)run.Id)
            .FirstOrDefaultAsync(cancellationToken);

    private async Task EmitPlanAcceptedAsync(
        Guid? runId,
        TaskRecovery recovery,
        TaskRecoveryPlan plan,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await EmitAsync(
            runId,
            PlanAcceptedEventType,
            new
            {
                recoveryId = recovery.Id,
                taskId = recovery.TaskId,
                action = plan.Action.ToString(),
                summary = plan.Summary,
                guidance = plan.Guidance,
                remediationCount = plan.Remediation.Count,
                acceptedAt = now
            },
            cancellationToken);
    }

    private async Task EmitEscalatedAsync(
        Guid? runId,
        TaskRecovery recovery,
        string summary,
        string? reason,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await EmitAsync(
            runId,
            EscalatedEventType,
            new
            {
                recoveryId = recovery.Id,
                taskId = recovery.TaskId,
                summary,
                reason,
                escalatedAt = now
            },
            cancellationToken);
    }

    private async Task EmitAsync(
        Guid? runId,
        string type,
        object payload,
        CancellationToken cancellationToken)
    {
        if (runId is not { } id)
        {
            // A block without a run has no timeline to attach to yet. The recovery row remains the
            // durable record; R2 attaches the events to the triage run.
            logger.LogDebug(
                "Recovery event {EventType} was not attached because the block has no run.",
                type);
            return;
        }

        try
        {
            await events.EmitAsync(id, type, payload, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The recovery row is the durable decision; a timeline failure must not undo it.
            logger.LogWarning(
                ex,
                "Recovery event {EventType} for run {RunId} could not be persisted.",
                type,
                id);
        }
    }

    private static void Escalate(TaskRecovery recovery, string summary, DateTimeOffset now)
    {
        recovery.Status = TaskRecoveryStatus.Escalated;
        recovery.Action = TaskRecoveryAction.Escalate;
        recovery.Summary = summary;
        recovery.EscalatedAt = now;
        recovery.UpdatedAt = now;
    }

    private static string BuildRemediationRetryGuidance(IEnumerable<(Guid Id, string Title)> tasks)
    {
        var lines = tasks.Select(task => $"- {task.Id:N}: {task.Title}").ToList();
        var guidance = "The remediation tasks are Done; apply their fix:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, lines);
        return guidance.Length <= TaskRecoveryPlanParser.MaxGuidanceChars
            ? guidance
            : guidance[..TaskRecoveryPlanParser.MaxGuidanceChars];
    }

    private static string DescribeNoEvidence(BlockedTaskSnapshot snapshot) =>
        $"The blocked task has no run evidence to triage; a human must inspect it. Stop reason: {snapshot.StopReason?.ToString() ?? "None"}.";

    private static string DescribeSkip(RecoveryEligibilityReason reason, BlockedTaskSnapshot snapshot) =>
        reason switch
        {
            RecoveryEligibilityReason.TaskNotBlocked => "Only a blocked task can be recovered.",
            RecoveryEligibilityReason.ProjectDisabled => "Automatic recovery is disabled for this project.",
            RecoveryEligibilityReason.ActiveRecovery => "An active recovery already owns this task.",
            RecoveryEligibilityReason.ProtectedStop =>
                $"The stop reason {snapshot.StopReason?.ToString() ?? snapshot.LoopStopReason?.ToString() ?? "None"} is protected and is never retried automatically.",
            RecoveryEligibilityReason.DuplicateSignature =>
                "This failure signature is already recovered.",
            RecoveryEligibilityReason.DailyCapReached =>
                $"The task reached its daily recovery cap of {snapshot.RecoveryDailyCap}.",
            _ => "The task is not eligible for automatic recovery."
        };

    private static TaskRecoveryCreateResult Skip(
        string? signature,
        RecoveryEligibilityReason reason,
        string error) =>
        new(false, null, null, signature, RecoveryEligibilityDecision.Skip, reason, error);

    private static TaskRecoveryActionResult Failure(
        Guid recoveryId,
        TaskRecoveryStatus status,
        TaskRecoveryAction? action,
        string error) =>
        new(false, recoveryId, status, action, false, error);

    private sealed record BlockedTaskSnapshot(
        Guid ProjectId,
        WorkItemStatus Status,
        TaskStopReason? StopReason,
        string? StopDetail,
        string DefaultBranch,
        bool AutoRecoveryEnabled,
        int RecoveryDailyCap,
        Run? LatestRun,
        LoopStopReason? LoopStopReason);
}
