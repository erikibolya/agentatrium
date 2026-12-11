using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Web.Services;

/// <summary>Result of an approve or reject decision; the persisted study is authoritative.</summary>
public sealed record DesignDecisionResult(
    bool Succeeded,
    DesignStudyView? Study,
    Guid? ImplementationTaskId,
    DesignError Error,
    string? Message)
{
    public static DesignDecisionResult Ok(DesignStudyView study, Guid? implementationTaskId) =>
        new(true, study, implementationTaskId, DesignError.None, null);

    public static DesignDecisionResult Failed(DesignError error, string message) =>
        new(false, null, null, error, message);
}

/// <summary>
/// The D4 approval and rejection transaction. An approval writes one decision, freezes the study,
/// moves the design task to Done without a merge and creates exactly one implementation task from
/// the approved variant. It is idempotent on <see cref="DesignStudy.ImplementationTaskId"/>.
/// </summary>
public interface IDesignDecisionService
{
    /// <summary>
    /// Approves one rendered variant. A repeat returns the existing implementation task without a
    /// second decision, transition or task.
    /// </summary>
    Task<DesignDecisionResult> ApproveVariantAsync(
        Guid projectId,
        Guid studyId,
        Guid variantId,
        string? note = null,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default);

    /// <summary>Rejects the study without an implementation task. A repeat is a no-op.</summary>
    Task<DesignDecisionResult> RejectAsync(
        Guid projectId,
        Guid studyId,
        Guid? variantId = null,
        string? note = null,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class DesignDecisionService(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time,
    IWorktreeService? worktrees = null,
    IRunEventSink? events = null,
    IProjectAccess? access = null,
    ILogger<DesignDecisionService>? logger = null,
    IKnowledgeService? knowledge = null,
    SupervisorSignal? signal = null,
    SupervisorEvents? supervisorEvents = null) : IDesignDecisionService
{
    public const string ApprovedEventType = "design.approved";
    public const string ImplementationCreatedEventType = "design.implementation_created";
    public const string KnowledgeProposedEventType = "design.knowledge_proposed";
    private const int MaxNoteLength = 4000;
    private const int ImplementationTaskMaxAttempts = 3;

    public async Task<DesignDecisionResult> ApproveVariantAsync(
        Guid projectId,
        Guid studyId,
        Guid variantId,
        string? note = null,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.ManageProject, cancellationToken))
        {
            return NotFound();
        }

        var trimmedNote = (note ?? string.Empty).Trim();
        if (trimmedNote.Length > MaxNoteLength)
        {
            return DesignDecisionResult.Failed(DesignError.InvalidInput, UiText.Design.NoteTooLong);
        }

        string? normalizedNote = trimmedNote.Length == 0 ? null : trimmedNote;

        // The provider uses EnableRetryOnFailure in production. Every transaction must run through
        // its execution strategy with a fresh context per attempt; the old direct BeginTransaction
        // threw before the approval could commit. The per-study advisory lock is acquired inside the
        // transaction so concurrent approvals, rejects and revisions serialize on the study row.
        await using var strategyDb = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyDb.Database.CreateExecutionStrategy();
        var execution = await strategy.ExecuteAsync(
            async token => await ApproveOnceAsync(
                projectId,
                studyId,
                variantId,
                normalizedNote,
                actorAccountId,
                token),
            cancellationToken);

        if (!execution.Committed)
        {
            return execution.Result;
        }

        // The durable decision is committed. Re-read the graph for the post-commit side effects so
        // a retried attempt never carries an aborted context into the worktree/event writers.
        await using var sideEffectsDb = await factory.CreateDbContextAsync(cancellationToken);
        var approved = await sideEffectsDb.DesignStudies
            .Include(row => row.Project)
            .Include(row => row.Task)
            .Include(row => row.Variants)
            .Include(row => row.Comments)
            .Include(row => row.Decisions)
            .SingleAsync(row => row.Id == studyId && row.ProjectId == projectId, cancellationToken);
        var approvedTask = await sideEffectsDb.TaskItems
            .SingleAsync(row => row.Id == approved.ImplementationTaskId, cancellationToken);
        var approvedVariant = approved.Variants.Single(row => row.Id == approved.SelectedVariantId);
        var approvedRun = await sideEffectsDb.Runs.AsNoTracking()
            .Where(run => run.TaskId == approved.TaskId && run.Status == RunStatus.Succeeded)
            .OrderByDescending(run => run.EndedAt ?? run.StartedAt)
            .ThenByDescending(run => run.Id)
            .FirstOrDefaultAsync(cancellationToken);

        signal?.Signal();
        supervisorEvents?.NotifyChanged();

        await PruneDesignWorktreeAsync(approved, approvedRun, cancellationToken);
        await EmitDecisionEventsAsync(approved, approvedVariant, approvedTask, approvedRun, cancellationToken);
        await ProposeKnowledgeAsync(
            approved,
            approvedVariant,
            approved.SelectedVariantHash ?? string.Empty,
            approvedRun,
            cancellationToken);

        logger?.LogInformation(
            "Design study {StudyId} approved variant {VariantId} with hash {Hash}; implementation task {TaskId} starts at {BaseBranch}@{BaseCommit}.",
            approved.Id,
            approvedVariant.Id,
            approved.SelectedVariantHash,
            approvedTask.Id,
            approved.BranchName,
            approved.BaseCommit);

        return execution.Result;
    }

    private sealed record ApproveExecution(DesignDecisionResult Result, bool Committed);

    private async Task<ApproveExecution> ApproveOnceAsync(
        Guid projectId,
        Guid studyId,
        Guid variantId,
        string? normalizedNote,
        Guid? actorAccountId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AcquireStudyLockAsync(db, studyId, cancellationToken);

        var study = await db.DesignStudies
            .Include(row => row.Project)
            .Include(row => row.Task)
            .Include(row => row.Variants)
            .Include(row => row.Comments)
            .Include(row => row.Decisions)
            .SingleOrDefaultAsync(row => row.Id == studyId && row.ProjectId == projectId, cancellationToken);
        if (study is null)
        {
            return new ApproveExecution(NotFound(), false);
        }

        // The implementation task id is the idempotency key: one study, one task, one decision.
        if (study.ImplementationTaskId is { } existingTaskId)
        {
            return new ApproveExecution(DesignDecisionResult.Ok(ToView(study), existingTaskId), false);
        }

        if (study.Status == DesignStudyStatus.Approved)
        {
            return new ApproveExecution(
                DesignDecisionResult.Failed(DesignError.AlreadyDecided, UiText.Design.StudyDecided),
                false);
        }

        if (study.Status is DesignStudyStatus.Rejected or DesignStudyStatus.Cancelled)
        {
            return new ApproveExecution(
                DesignDecisionResult.Failed(DesignError.AlreadyDecided, UiText.Design.StudyDecided),
                false);
        }

        if (study.Status != DesignStudyStatus.Review)
        {
            return new ApproveExecution(
                DesignDecisionResult.Failed(DesignError.InvalidInput, UiText.Design.ReviewRequiredForApproval),
                false);
        }

        var variant = study.Variants.FirstOrDefault(row => row.Id == variantId && row.Round == study.Round);
        if (variant is null)
        {
            return new ApproveExecution(
                DesignDecisionResult.Failed(DesignError.VariantNotFound, UiText.Design.VariantNotFound),
                false);
        }

        if (variant.Status is not (DesignVariantStatus.Rendered or DesignVariantStatus.Selected))
        {
            return new ApproveExecution(
                DesignDecisionResult.Failed(DesignError.VariantNotRendered, UiText.Design.VariantNotRendered),
                false);
        }

        var contentHash = string.IsNullOrWhiteSpace(variant.ContentHash)
            ? study.SelectedVariantHash
            : variant.ContentHash;
        if (string.IsNullOrWhiteSpace(contentHash))
        {
            return new ApproveExecution(
                DesignDecisionResult.Failed(DesignError.VariantNotRendered, UiText.Design.VariantNotRendered),
                false);
        }

        var programmerRoleId = await db.Agents.AsNoTracking()
            .Where(agent => agent.ProjectId == projectId && agent.Role.Name == "Programmer")
            .OrderBy(agent => agent.DeskIndex)
            .ThenBy(agent => agent.Id)
            .Select(agent => (Guid?)agent.RoleId)
            .FirstOrDefaultAsync(cancellationToken);
        if (programmerRoleId is null)
        {
            return new ApproveExecution(
                DesignDecisionResult.Failed(
                    DesignError.ProgrammerUnavailable,
                    UiText.Design.ProgrammerUnavailable),
                false);
        }

        // The design commit is the run that produced the rendered round. The study may already
        // carry it; otherwise this is the latest successful design run.
        var designRun = await db.Runs.AsNoTracking()
            .Where(run => run.TaskId == study.TaskId && run.Status == RunStatus.Succeeded)
            .OrderByDescending(run => run.EndedAt ?? run.StartedAt)
            .ThenByDescending(run => run.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var baseBranch = FirstNonBlank(study.BranchName, designRun?.BranchName);
        var baseCommit = FirstNonBlank(study.BaseCommit, designRun?.CommitSha);
        if (baseBranch is null || baseCommit is null)
        {
            return new ApproveExecution(
                DesignDecisionResult.Failed(
                    DesignError.DesignBranchMissing,
                    UiText.Design.DesignBranchMissing),
                false);
        }

        var actor = await ResolveActorAsync(actorAccountId, cancellationToken);
        var now = time.GetUtcNow();

        var implementationTask = new TaskItem
        {
            ProjectId = projectId,
            RoleId = programmerRoleId,
            Kind = TaskKind.Implementation,
            SourceDesignStudyId = study.Id,
            ParentTaskId = study.Task.ParentTaskId,
            BaseBranch = baseBranch,
            BaseCommit = baseCommit,
            Title = DesignImplementationContract.BuildTitle(study.Title),
            Description = DesignImplementationContract.BuildDescription(
                study.Title,
                study.Brief,
                variant.Name,
                variant.Rationale,
                variant.ComponentPath,
                contentHash,
                ApprovedDesignLayout.Directory),
            AcceptanceCriteria = DesignImplementationContract.BuildAcceptanceCriteria(study.Project.VerifyCommand),
            Status = WorkItemStatus.Ready,
            Priority = study.Task.Priority,
            Attempts = 0,
            AgentAttempts = 0,
            MaxAttempts = ImplementationTaskMaxAttempts,
            WorkScope = study.Task.WorkScope,
            BudgetUsd = study.Task.BudgetUsd,
            OwnerAccountId = actor,
            CreatedByAccountId = actor,
            CreatedAt = now,
            AvailableAt = now
        };

        if (!TryMove(study.Task, WorkItemStatus.Done, now, out var transitionError))
        {
            return new ApproveExecution(
                DesignDecisionResult.Failed(DesignError.InvalidInput, transitionError),
                false);
        }

        study.Status = DesignStudyStatus.Approved;
        study.SelectedVariantId = variant.Id;
        study.SelectedVariantHash = contentHash;
        study.ApprovedAt = now;
        study.ApprovedBy = actor;
        study.BranchName = baseBranch;
        study.BaseCommit = baseCommit;
        study.BranchRetained = true;
        study.ImplementationTask = implementationTask;
        study.UpdatedAt = now;

        variant.Status = DesignVariantStatus.Selected;

        db.TaskItems.Add(implementationTask);
        db.DesignDecisions.Add(new DesignDecision
        {
            StudyId = study.Id,
            VariantId = variant.Id,
            Round = study.Round,
            Decision = DesignDecisionKind.Approve,
            ActorAccountId = actor,
            Note = normalizedNote,
            VariantHash = contentHash,
            CreatedAt = now
        });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);

            // The per-study lock makes this a backstop, not the normal path. A concurrent approval
            // that won the unique fence returns its task instead of creating a second one.
            await using var reload = await factory.CreateDbContextAsync(cancellationToken);
            var existing = await reload.DesignStudies
                .AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == studyId, cancellationToken);
            if (existing?.ImplementationTaskId is { } winner)
            {
                return new ApproveExecution(DesignDecisionResult.Ok(ToView(existing), winner), false);
            }

            throw;
        }

        return new ApproveExecution(
            DesignDecisionResult.Ok(ToView(study), implementationTask.Id),
            true);
    }

    public async Task<DesignDecisionResult> RejectAsync(
        Guid projectId,
        Guid studyId,
        Guid? variantId = null,
        string? note = null,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.ManageProject, cancellationToken))
        {
            return NotFound();
        }

        var trimmedNote = (note ?? string.Empty).Trim();
        if (trimmedNote.Length > MaxNoteLength)
        {
            return DesignDecisionResult.Failed(DesignError.InvalidInput, UiText.Design.NoteTooLong);
        }

        string? normalizedNote = trimmedNote.Length == 0 ? null : trimmedNote;

        await using var strategyDb = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyDb.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(
            async token => await RejectOnceAsync(
                projectId,
                studyId,
                variantId,
                normalizedNote,
                actorAccountId,
                token),
            cancellationToken);

        if (result.Succeeded)
        {
            // A rejection does not create work, but it changes what the board must show.
            supervisorEvents?.NotifyChanged();
        }

        return result;
    }

    private async Task<DesignDecisionResult> RejectOnceAsync(
        Guid projectId,
        Guid studyId,
        Guid? variantId,
        string? normalizedNote,
        Guid? actorAccountId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AcquireStudyLockAsync(db, studyId, cancellationToken);

        var study = await db.DesignStudies
            .Include(row => row.Task)
            .SingleOrDefaultAsync(row => row.Id == studyId && row.ProjectId == projectId, cancellationToken);
        if (study is null)
        {
            return NotFound();
        }

        if (study.Status == DesignStudyStatus.Rejected)
        {
            return DesignDecisionResult.Ok(ToView(study), study.ImplementationTaskId);
        }

        if (study.Status is DesignStudyStatus.Approved or DesignStudyStatus.Cancelled)
        {
            return DesignDecisionResult.Failed(DesignError.AlreadyDecided, UiText.Design.StudyDecided);
        }

        if (variantId is { } requestedVariant
            && !await db.DesignVariants.AnyAsync(
                variant => variant.Id == requestedVariant && variant.StudyId == study.Id,
                cancellationToken))
        {
            return DesignDecisionResult.Failed(DesignError.VariantNotFound, UiText.Design.VariantNotFound);
        }

        var actor = await ResolveActorAsync(actorAccountId, cancellationToken);
        var now = time.GetUtcNow();

        if (!TryMove(study.Task, WorkItemStatus.Cancelled, now, out var transitionError))
        {
            return DesignDecisionResult.Failed(DesignError.InvalidInput, transitionError);
        }

        study.Status = DesignStudyStatus.Rejected;
        study.UpdatedAt = now;

        db.DesignDecisions.Add(new DesignDecision
        {
            StudyId = study.Id,
            VariantId = variantId,
            Round = study.Round,
            Decision = DesignDecisionKind.Reject,
            ActorAccountId = actor,
            Note = normalizedNote,
            CreatedAt = now
        });

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return DesignDecisionResult.Ok(ToView(study), study.ImplementationTaskId);
    }

    /// <summary>
    /// Serializes approve/reject/revision decisions on one study row. The lock is transaction
    /// scoped, so it is released by the commit or by the aborted attempt; it is the same key for
    /// every decision path.
    /// </summary>
    private static Task AcquireStudyLockAsync(
        AtriumDbContext db,
        Guid studyId,
        CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({"design-study:" + studyId.ToString("N")}, 0))",
            cancellationToken);

    private async Task PruneDesignWorktreeAsync(
        DesignStudy study,
        Run? designRun,
        CancellationToken cancellationToken)
    {
        if (worktrees is null
            || designRun is null
            || string.IsNullOrWhiteSpace(designRun.WorktreePath))
        {
            return;
        }

        var handle = new WorktreeHandle(
            designRun.WorktreePath,
            designRun.BranchName ?? study.BranchName ?? string.Empty,
            study.Project.DefaultBranch,
            designRun.WorkerId);

        try
        {
            await worktrees.RemoveAsync(handle, force: true, cancellationToken);
            logger?.LogInformation(
                "Pruned the design worktree {Worktree} for study {StudyId}; the branch {Branch} is retained.",
                handle.Path,
                study.Id,
                handle.Branch);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The branch is the durable artifact. A stale checkout is cleaned up by the retention
            // job later and must not roll back an otherwise valid approval.
            logger?.LogWarning(
                ex,
                "The design worktree {Worktree} for study {StudyId} could not be pruned after approval.",
                handle.Path,
                study.Id);
        }
    }

    private async Task EmitDecisionEventsAsync(
        DesignStudy study,
        DesignVariant variant,
        TaskItem implementationTask,
        Run? designRun,
        CancellationToken cancellationToken)
    {
        if (events is null || designRun is null)
        {
            return;
        }

        try
        {
            await events.EmitAsync(
                designRun.Id,
                ApprovedEventType,
                new
                {
                    projectId = study.ProjectId,
                    studyId = study.Id,
                    variantId = variant.Id,
                    round = study.Round,
                    contentHash = study.SelectedVariantHash,
                    implementationTaskId = implementationTask.Id,
                    approvedBy = study.ApprovedBy
                },
                cancellationToken);

            await events.EmitAsync(
                designRun.Id,
                ImplementationCreatedEventType,
                new
                {
                    projectId = study.ProjectId,
                    studyId = study.Id,
                    implementationTaskId = implementationTask.Id,
                    kind = implementationTask.Kind.ToString(),
                    roleId = implementationTask.RoleId,
                    parentTaskId = implementationTask.ParentTaskId,
                    baseBranch = implementationTask.BaseBranch,
                    baseCommit = implementationTask.BaseCommit
                },
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(
                ex,
                "The design decision events for study {StudyId} could not be written.",
                study.Id);
        }
    }

    private async Task<Guid?> ResolveActorAsync(Guid? actorAccountId, CancellationToken cancellationToken) =>
        actorAccountId ?? (access is null ? null : await access.GetAccountIdAsync(cancellationToken));

    private async Task ProposeKnowledgeAsync(
        DesignStudy study,
        DesignVariant approved,
        string contentHash,
        Run? designRun,
        CancellationToken cancellationToken)
    {
        if (knowledge is null)
        {
            return;
        }

        var key = DesignKnowledgeProposal.BuildKey(study.Id);
        try
        {
            await using (var db = await factory.CreateDbContextAsync(cancellationToken))
            {
                if (await db.KnowledgeDocuments
                        .AsNoTracking()
                        .AnyAsync(
                            document => document.ProjectId == study.ProjectId && document.Key == key,
                            cancellationToken))
                {
                    // Approval is idempotent and one direction proposes one entry; a re-run must
                    // not create a second proposal for the same study.
                    return;
                }
            }

            var rejected = study.Variants
                .Where(variant => variant.Id != approved.Id)
                .OrderBy(variant => variant.Round)
                .ThenBy(variant => variant.Index)
                .Select(variant =>
                    $"{variant.Name} (round {variant.Round}): {variant.Rationale}")
                .Take(10)
                .ToArray();

            var feedback = study.Decisions
                .Where(decision => decision.Decision == DesignDecisionKind.RequestRevision
                    && !string.IsNullOrWhiteSpace(decision.Note))
                .OrderBy(decision => decision.CreatedAt)
                .Select(decision => $"Revision round {decision.Round}: {decision.Note}")
                .Concat(study.Comments
                    .Where(comment => comment.VariantId != approved.Id
                        && !string.IsNullOrWhiteSpace(comment.Body))
                    .OrderBy(comment => comment.CreatedAt)
                    .Select(comment => $"Comment round {comment.Round}: {comment.Body}"))
                .Take(20)
                .ToArray();

            var body = DesignKnowledgeProposal.BuildBody(new DesignKnowledgeInputs(
                study.Title,
                study.Brief,
                study.Round,
                approved.Name,
                approved.Rationale,
                contentHash,
                rejected,
                feedback));

            var proposal = await knowledge.ProposeAsync(
                study.ProjectId,
                new KnowledgeProposalInput(
                    DesignKnowledgeProposal.BuildTitle(study.Title),
                    body,
                    KnowledgeScope.Project,
                    DesignKnowledgeProposal.Actor,
                    Key: key),
                cancellationToken);

            if (!proposal.Succeeded)
            {
                logger?.LogInformation(
                    "The design knowledge proposal for study {StudyId} was refused by the knowledge policy ({Error}).",
                    study.Id,
                    proposal.Error);
                return;
            }

            if (events is not null && designRun is not null && proposal.DocumentId is { } documentId)
            {
                await events.EmitAsync(
                    designRun.Id,
                    KnowledgeProposedEventType,
                    new
                    {
                        projectId = study.ProjectId,
                        studyId = study.Id,
                        documentId,
                        status = proposal.Status?.ToString()
                    },
                    cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Knowledge capture is a durable preference signal, not a condition of approval. The
            // approval already committed; a capture failure is logged and never rolled back.
            logger?.LogWarning(
                ex,
                "The design knowledge proposal for study {StudyId} could not be written.",
                study.Id);
        }
    }

    private static bool TryMove(
        TaskItem task,
        WorkItemStatus target,
        DateTimeOffset now,
        out string error)
    {
        if (task.Status == target)
        {
            error = string.Empty;
            return true;
        }

        if (!TaskStateMachine.CanTransition(task.Status, target))
        {
            error = $"Task '{task.Title}' is {task.Status} and cannot move to {target}.";
            return false;
        }

        task.Status = TaskStateMachine.Transition(task.Status, target);
        if (TaskStateMachine.IsTerminal(target))
        {
            task.CompletedAt = now;
        }

        error = string.Empty;
        return true;
    }

    private static string? FirstNonBlank(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static DesignDecisionResult NotFound() =>
        DesignDecisionResult.Failed(DesignError.DesignNotFound, UiText.Design.NotFound);

    private static DesignStudyView ToView(DesignStudy study) =>
        new(
            study.Id,
            study.ProjectId,
            study.TaskId,
            study.Title,
            study.Brief,
            study.Status,
            study.Round,
            study.MaxRounds,
            study.VariantCount,
            study.SelectedVariantId,
            study.SelectedVariantHash,
            study.BriefApprovedAt,
            study.BriefApprovedBy,
            study.ImplementationTaskId,
            study.AdapterKey,
            study.CreatedAt,
            study.UpdatedAt);
}
