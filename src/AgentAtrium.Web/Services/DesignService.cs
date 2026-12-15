using System.Text;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Localization;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>Typed design errors, returned as stable machine codes.</summary>
public enum DesignError
{
    None,
    DesignNotFound,
    BriefNotApproved,
    BriefRequired,
    AlreadyDecided,
    RoundLimit,
    VariantLimit,
    VariantNotFound,
    VariantNotRendered,
    RevisionNoteRequired,
    CommentRequired,
    InvalidInput,
    DesignerUnavailable,
    ProgrammerUnavailable,
    DesignBranchMissing,
    PreviewUnavailable,
    PreviewStopFailed,
    VariantRebuildFailed
}

public static class DesignErrorCodes
{
    public static string Code(this DesignError error) => error switch
    {
        DesignError.None => "none",
        DesignError.DesignNotFound => "design_not_found",
        DesignError.BriefNotApproved => "brief_not_approved",
        DesignError.BriefRequired => "brief_required",
        DesignError.AlreadyDecided => "already_decided",
        DesignError.RoundLimit => "round_limit",
        DesignError.VariantLimit => "variant_limit",
        DesignError.VariantNotFound => "variant_not_found",
        DesignError.VariantNotRendered => "variant_not_rendered",
        DesignError.RevisionNoteRequired => "revision_note_required",
        DesignError.CommentRequired => "comment_required",
        DesignError.InvalidInput => "validation",
        DesignError.DesignerUnavailable => "designer_unavailable",
        DesignError.ProgrammerUnavailable => "programmer_unavailable",
        DesignError.DesignBranchMissing => "design_branch_missing",
        DesignError.PreviewUnavailable => "preview_unavailable",
        DesignError.PreviewStopFailed => "preview_stop_failed",
        DesignError.VariantRebuildFailed => "variant_rebuild_failed",
        _ => "unknown"
    };
}

/// <summary>The persisted study as services and the minimal brief panel read it.</summary>
public sealed record DesignStudyView(
    Guid Id,
    Guid ProjectId,
    Guid TaskId,
    string Title,
    string Brief,
    DesignStudyStatus Status,
    int Round,
    int MaxRounds,
    int VariantCount,
    Guid? SelectedVariantId,
    string? SelectedVariantHash,
    DateTimeOffset? BriefApprovedAt,
    Guid? BriefApprovedBy,
    Guid? ImplementationTaskId,
    string AdapterKey,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>The brief is writable only while the study is a draft.</summary>
    public bool CanEditBrief => Status == DesignStudyStatus.Draft;

    /// <summary>Brief approval is the one admin action available from the draft.</summary>
    public bool CanApproveBrief => Status == DesignStudyStatus.Draft;
}

/// <summary>One row of the project-level Design list.</summary>
public sealed record DesignListItem(
    Guid StudyId,
    Guid TaskId,
    Guid ProjectId,
    string Title,
    DesignStudyStatus Status,
    int Round,
    int MaxRounds,
    int MaxVariants,
    int CurrentVariantCount,
    string? OwnerName,
    Guid? SelectedVariantId,
    DateTimeOffset UpdatedAt);

/// <summary>Whether a variant's static preview artifact can be embedded right now.</summary>
public enum DesignPreviewAvailability
{
    Available,
    NotRendered,
    Missing
}

/// <summary>One rendered variant as the studio card reads it.</summary>
public sealed record DesignVariantView(
    Guid Id,
    int Round,
    int Index,
    string Name,
    string Rationale,
    DesignVariantStatus Status,
    string? RenderPath,
    string? ContentHash,
    bool PreviewAvailable = false)
{
    /// <summary>
    /// Only a rendered or approved variant whose stored <c>index.html</c> actually exists under
    /// the artifact root has a static preview to embed. The studio never points an iframe at a
    /// missing artifact that would answer with JSON.
    /// </summary>
    public bool IsPreviewable =>
        PreviewAvailable
        && Status is DesignVariantStatus.Rendered or DesignVariantStatus.Selected
        && !string.IsNullOrWhiteSpace(RenderPath);

    /// <summary>A rendered variant whose stored artifacts are missing can be rebuilt from source.</summary>
    public bool CanRebuild => Status is DesignVariantStatus.Rendered or DesignVariantStatus.Selected;

    /// <summary>
    /// Server-reported availability: <see cref="DesignPreviewAvailability.Available"/> has the
    /// static artifact, <see cref="DesignPreviewAvailability.Missing"/> was rendered but its file
    /// disappeared (rebuildable), and <see cref="DesignPreviewAvailability.NotRendered"/> has no
    /// preview yet. Default when callers do not supply PreviewAvailable: NotRendered.
    /// </summary>
    public DesignPreviewAvailability PreviewAvailability =>
        IsPreviewable
            ? DesignPreviewAvailability.Available
            : CanRebuild
                ? DesignPreviewAvailability.Missing
                : DesignPreviewAvailability.NotRendered;
}

/// <summary>One persisted comment with the author label the studio displays.</summary>
public sealed record DesignCommentView(
    Guid Id,
    Guid? VariantId,
    int Round,
    string? AuthorName,
    DesignCommentAuthorKind AuthorKind,
    string Body,
    DateTimeOffset CreatedAt);

/// <summary>
/// The full Design Studio read model: the study, every round's variants and the comments. The page
/// derives its own permissions from <see cref="IProjectAccess"/>; this record never grants one.
/// </summary>
public sealed record DesignStudioView(
    DesignStudyView Study,
    IReadOnlyList<DesignVariantView> Variants,
    IReadOnlyList<DesignCommentView> Comments,
    KnowledgeStatus? KnowledgeProposalStatus = null)
{
    public IReadOnlyList<DesignVariantView> CurrentRoundVariants =>
        Variants.Where(variant => variant.Round == Study.Round)
            .OrderBy(variant => variant.Index)
            .ToArray();

    public bool RoundLimitReached => Study.Round >= Study.MaxRounds;

    public bool IsInReview => Study.Status == DesignStudyStatus.Review;

    public bool CanRequestRevision => IsInReview && !RoundLimitReached;

    public DesignVariantView? SelectedVariant => Study.SelectedVariantId is { } id
        ? Variants.FirstOrDefault(variant => variant.Id == id)
        : null;

    public IReadOnlyList<DesignCommentView> CommentsFor(Guid? variantId) =>
        Comments.Where(comment => comment.VariantId == variantId)
            .OrderBy(comment => comment.CreatedAt)
            .ThenBy(comment => comment.Id)
            .ToArray();
}

/// <summary>The fields a direct form or intake supplies to open a design study.</summary>
public sealed class DesignCreateInput
{
    public string Title { get; set; } = string.Empty;
    public string Brief { get; set; } = string.Empty;
    public string AcceptanceCriteria { get; set; } = string.Empty;
    public int Priority { get; set; } = 2;
    public decimal? BudgetUsd { get; set; }
}

/// <summary>One variant write from the render pipeline.</summary>
public sealed class DesignVariantInput
{
    public int? Round { get; set; }
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Rationale { get; set; } = string.Empty;
    public string? ComponentPath { get; set; }
    public string? RenderPath { get; set; }
    public string? CssPath { get; set; }
    public string? ContentHash { get; set; }
    public DesignVariantStatus Status { get; set; } = DesignVariantStatus.Rendered;
}

/// <summary>Result of one design operation; <see cref="Study"/> is the authoritative row.</summary>
public sealed record DesignOperationResult(
    bool Succeeded,
    DesignStudyView? Study,
    DesignError Error,
    string? Message)
{
    public static DesignOperationResult Ok(DesignStudyView study) =>
        new(true, study, DesignError.None, null);

    public static DesignOperationResult Failed(DesignError error, string message) =>
        new(false, null, error, message);
}

/// <summary>
/// The Design Studio domain service for the first slice: create a study with a Backlog design
/// task, edit and approve the brief, request a bounded revision, reject or cancel, and add or
/// select rendered variants. It never merges and never creates the implementation task; that
/// handoff is the later approval phase.
/// </summary>
public interface IDesignService
{
    Task<DesignOperationResult> CreateAsync(
        Guid projectId,
        DesignCreateInput input,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default);

    Task<DesignOperationResult> UpdateBriefAsync(
        Guid projectId,
        Guid studyId,
        string brief,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default);

    Task<DesignOperationResult> ApproveBriefAsync(
        Guid projectId,
        Guid studyId,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default);

    Task<DesignOperationResult> RequestRevisionAsync(
        Guid projectId,
        Guid studyId,
        string? note,
        Guid? variantId = null,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default);

    Task<DesignOperationResult> RejectAsync(
        Guid projectId,
        Guid studyId,
        string? note = null,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default);

    Task<DesignOperationResult> CancelAsync(
        Guid projectId,
        Guid studyId,
        string? note = null,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes one rendered variant. Called by the design pipeline, not by a human surface. A
    /// repeated write for the same study/round/index returns the existing row.
    /// </summary>
    Task<DesignOperationResult> AddVariantAsync(
        Guid projectId,
        Guid studyId,
        DesignVariantInput input,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Selects one rendered variant and freezes the study. Idempotent: a repeat returns the same
    /// approved study without a second decision or transition. Implementation-task creation is
    /// the later handoff phase and is deliberately not done here.
    /// </summary>
    Task<DesignOperationResult> ApproveVariantAsync(
        Guid projectId,
        Guid studyId,
        Guid variantId,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default);

    Task<DesignStudyView?> GetAsync(
        Guid projectId,
        Guid studyId,
        CancellationToken cancellationToken = default);

    Task<DesignStudyView?> GetByTaskAsync(
        Guid projectId,
        Guid taskId,
        CancellationToken cancellationToken = default);

    /// <summary>Project-level Design list, newest update first. A non-member gets an empty list.</summary>
    Task<IReadOnlyList<DesignListItem>> ListAsync(
        Guid projectId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The studio read model for one study: variants, comments and author labels. A study the
    /// caller cannot read is indistinguishable from a missing study.
    /// </summary>
    Task<DesignStudioView?> GetStudioAsync(
        Guid studyId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a human comment, optionally scoped to one variant. Reading the project is enough to
    /// comment; only approve, reject and revision stay behind <see cref="ProjectCapability.ManageProject"/>.
    /// </summary>
    Task<DesignOperationResult> AddCommentAsync(
        Guid projectId,
        Guid studyId,
        string body,
        Guid? variantId = null,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class DesignService(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time,
    IProjectAccess? access = null,
    IDesignDecisionService? decisions = null,
    SupervisorSignal? signal = null,
    SupervisorEvents? supervisorEvents = null,
    IDesignArtifactStore? artifacts = null) : IDesignService
{
    public const int DefaultMaxRounds = 3;
    public const int DefaultVariantCount = 3;
    public const int DesignTaskMaxAttempts = 5;
    public const string DefaultAdapterKey = "blazor-static";

    private const int MaxTitleLength = 200;
    private const int MaxBriefLength = 20000;
    private const int MaxNoteLength = 4000;
    private const int MaxNameLength = 200;
    private const int MaxRationaleLength = 2000;
    private const int MaxPathLength = 500;
    private const int MaxHashLength = 64;

    public async Task<DesignOperationResult> CreateAsync(
        Guid projectId,
        DesignCreateInput input,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!await access.AllowsAsync(projectId, ProjectCapability.SubmitTask, cancellationToken))
        {
            return NotFound();
        }

        var title = input.Title.Trim();
        var brief = input.Brief.Trim();
        var acceptance = input.AcceptanceCriteria.Trim();

        if (title.Length is 0 or > MaxTitleLength)
        {
            return Failed(DesignError.InvalidInput, UiText.Design.TitleInvalid);
        }

        if (brief.Length > MaxBriefLength)
        {
            return Failed(DesignError.InvalidInput, UiText.Design.BriefTooLong);
        }

        if (acceptance.Length > 2000)
        {
            return Failed(DesignError.InvalidInput, UiText.Messages.TaskAcceptanceInvalid);
        }

        if (input.Priority is < 1 or > 5)
        {
            return Failed(DesignError.InvalidInput, UiText.Messages.PriorityRange);
        }

        if (input.BudgetUsd is < 0m)
        {
            return Failed(DesignError.InvalidInput, UiText.Messages.BudgetNotNegative);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        if (!await db.Projects.AsNoTracking().AnyAsync(project => project.Id == projectId, cancellationToken))
        {
            return NotFound();
        }

        // The design task always runs as the Designer role. A project without that roster cannot
        // open a study; the direct form and Aria show the typed error instead of a fake role.
        var designerRoleId = await db.Agents.AsNoTracking()
            .Where(agent => agent.ProjectId == projectId && agent.Role.Name == "Designer")
            .OrderBy(agent => agent.DeskIndex)
            .ThenBy(agent => agent.Id)
            .Select(agent => (Guid?)agent.RoleId)
            .FirstOrDefaultAsync(cancellationToken);

        if (designerRoleId is null)
        {
            return Failed(DesignError.DesignerUnavailable, UiText.Design.DesignerUnavailable);
        }

        var actor = await ResolveActorAsync(actorAccountId, cancellationToken);
        var now = time.GetUtcNow();
        var task = new TaskItem
        {
            ProjectId = projectId,
            RoleId = designerRoleId,
            Kind = TaskKind.DesignStudy,
            Title = title,
            Description = brief,
            AcceptanceCriteria = string.IsNullOrWhiteSpace(acceptance)
                ? UiText.Design.DefaultAcceptanceCriteria
                : acceptance,
            Status = WorkItemStatus.Backlog,
            Priority = input.Priority,
            Attempts = 0,
            MaxAttempts = DesignTaskMaxAttempts,
            BudgetUsd = input.BudgetUsd,
            OwnerAccountId = actor,
            CreatedByAccountId = actor,
            CreatedAt = now,
            AvailableAt = now
        };
        var study = new DesignStudy
        {
            ProjectId = projectId,
            Task = task,
            Title = title,
            Brief = brief,
            Status = DesignStudyStatus.Draft,
            Round = 1,
            MaxRounds = DefaultMaxRounds,
            VariantCount = DefaultVariantCount,
            AdapterKey = DefaultAdapterKey,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.TaskItems.Add(task);
        db.DesignStudies.Add(study);
        await db.SaveChangesAsync(cancellationToken);

        // Creation is not claimable yet (the study is a Draft and its task is Backlog), but the
        // signal keeps the board and any waiting supervisor pass in sync with the new row.
        NotifySupervisor();

        return DesignOperationResult.Ok(ToView(study));
    }

    public async Task<DesignOperationResult> UpdateBriefAsync(
        Guid projectId,
        Guid studyId,
        string brief,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.ManageProject, cancellationToken))
        {
            return NotFound();
        }

        var normalized = (brief ?? string.Empty).Trim();
        if (normalized.Length > MaxBriefLength)
        {
            return Failed(DesignError.InvalidInput, UiText.Design.BriefTooLong);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var study = await db.DesignStudies
            .Include(row => row.Task)
            .SingleOrDefaultAsync(row => row.Id == studyId && row.ProjectId == projectId, cancellationToken);
        if (study is null)
        {
            return NotFound();
        }

        if (study.Status != DesignStudyStatus.Draft)
        {
            return Failed(DesignError.AlreadyDecided, UiText.Design.BriefLocked);
        }

        var now = time.GetUtcNow();
        study.Brief = normalized;
        study.Task.Description = normalized;
        study.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        return DesignOperationResult.Ok(ToView(study));
    }

    public async Task<DesignOperationResult> ApproveBriefAsync(
        Guid projectId,
        Guid studyId,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.ManageProject, cancellationToken))
        {
            return NotFound();
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var study = await db.DesignStudies
            .Include(row => row.Task)
            .SingleOrDefaultAsync(row => row.Id == studyId && row.ProjectId == projectId, cancellationToken);
        if (study is null)
        {
            return NotFound();
        }

        // A repeated approval is the same decision: keep the row, task and brief as they are.
        if (study.Status is DesignStudyStatus.BriefApproved
            or DesignStudyStatus.Generating
            or DesignStudyStatus.Review
            or DesignStudyStatus.RevisionRequested)
        {
            return DesignOperationResult.Ok(ToView(study));
        }

        if (study.Status != DesignStudyStatus.Draft)
        {
            return Failed(DesignError.AlreadyDecided, UiText.Design.StudyDecided);
        }

        if (string.IsNullOrWhiteSpace(study.Brief))
        {
            return Failed(DesignError.BriefRequired, UiText.Design.BriefRequired);
        }

        if (!TryMove(study.Task, WorkItemStatus.Ready, time.GetUtcNow(), out var transition))
        {
            return Failed(DesignError.AlreadyDecided, transition);
        }

        var actor = await ResolveActorAsync(actorAccountId, cancellationToken);
        var now = time.GetUtcNow();
        study.Status = DesignStudyStatus.BriefApproved;
        study.BriefApprovedAt = now;
        study.BriefApprovedBy = actor;
        study.Task.Description = study.Brief;
        study.Task.AvailableAt = now;
        study.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        // The approval is what makes the design task claimable. A busy supervisor pool may be
        // waiting for an in-flight pipeline with a free slot; the signal (and the worker's own
        // claim probe) starts the Designer in the same pass, and the live board re-reads at once.
        NotifySupervisor();

        return DesignOperationResult.Ok(ToView(study));
    }

    public async Task<DesignOperationResult> RequestRevisionAsync(
        Guid projectId,
        Guid studyId,
        string? note,
        Guid? variantId = null,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.ManageProject, cancellationToken))
        {
            return NotFound();
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var study = await db.DesignStudies
            .Include(row => row.Task)
            .Include(row => row.Comments)
            .SingleOrDefaultAsync(row => row.Id == studyId && row.ProjectId == projectId, cancellationToken);
        if (study is null)
        {
            return NotFound();
        }

        if (study.Status is DesignStudyStatus.Rejected or DesignStudyStatus.Cancelled or DesignStudyStatus.Approved)
        {
            return Failed(DesignError.AlreadyDecided, UiText.Design.StudyDecided);
        }

        if (study.Status != DesignStudyStatus.Review)
        {
            return Failed(DesignError.InvalidInput, UiText.Design.ReviewRequiredForRevision);
        }

        if (study.Round >= study.MaxRounds)
        {
            return Failed(DesignError.RoundLimit, UiText.Design.RoundLimit);
        }

        if (variantId is { } requestedVariant &&
            !await db.DesignVariants.AnyAsync(
                variant => variant.Id == requestedVariant
                    && variant.StudyId == study.Id
                    && variant.Round == study.Round,
                cancellationToken))
        {
            return Failed(DesignError.VariantNotFound, UiText.Design.VariantNotFound);
        }

        var normalizedNote = (note ?? string.Empty).Trim();
        if (normalizedNote.Length > MaxNoteLength)
        {
            return Failed(DesignError.InvalidInput, UiText.Design.NoteTooLong);
        }

        var hasUnresolvedComment = study.Comments.Any(comment => comment.ResolvedAt is null);
        if (normalizedNote.Length == 0 && !hasUnresolvedComment)
        {
            return Failed(DesignError.RevisionNoteRequired, UiText.Design.RevisionNoteRequired);
        }

        if (!TryMove(study.Task, WorkItemStatus.Ready, time.GetUtcNow(), out var transition))
        {
            return Failed(DesignError.InvalidInput, transition);
        }

        var actor = await ResolveActorAsync(actorAccountId, cancellationToken);
        var now = time.GetUtcNow();
        var currentRound = study.Round;

        if (normalizedNote.Length > 0)
        {
            // Explicit Add: a new row inside a navigation collection can otherwise be tracked as
            // Modified because its Guid key is already set, and SaveChanges would update nothing.
            db.DesignComments.Add(new DesignComment
            {
                StudyId = study.Id,
                VariantId = variantId,
                Round = currentRound,
                AuthorAccountId = actor,
                AuthorKind = DesignCommentAuthorKind.Human,
                Body = normalizedNote,
                CreatedAt = now
            });
        }

        db.DesignDecisions.Add(new DesignDecision
        {
            StudyId = study.Id,
            VariantId = variantId,
            Round = currentRound,
            Decision = DesignDecisionKind.RequestRevision,
            ActorAccountId = actor,
            Note = normalizedNote.Length > 0 ? normalizedNote : null,
            CreatedAt = now
        });

        study.Round = currentRound + 1;
        study.Status = DesignStudyStatus.RevisionRequested;
        study.Task.AvailableAt = now;
        study.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        // A revision round is claimable immediately; it must not wait for an unrelated in-flight
        // pipeline to finish before the Designer is woken.
        NotifySupervisor();

        return DesignOperationResult.Ok(ToView(study));
    }

    public async Task<DesignOperationResult> RejectAsync(
        Guid projectId,
        Guid studyId,
        string? note = null,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default)
    {
        return await CloseAsync(
            projectId,
            studyId,
            DesignDecisionKind.Reject,
            DesignStudyStatus.Rejected,
            note,
            actorAccountId,
            cancellationToken);
    }

    public async Task<DesignOperationResult> CancelAsync(
        Guid projectId,
        Guid studyId,
        string? note = null,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default)
    {
        return await CloseAsync(
            projectId,
            studyId,
            DesignDecisionKind.Cancel,
            DesignStudyStatus.Cancelled,
            note,
            actorAccountId,
            cancellationToken);
    }

    public async Task<DesignOperationResult> AddVariantAsync(
        Guid projectId,
        Guid studyId,
        DesignVariantInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var study = await db.DesignStudies
            .Include(row => row.Task)
            .Include(row => row.Variants)
            .SingleOrDefaultAsync(row => row.Id == studyId && row.ProjectId == projectId, cancellationToken);
        if (study is null)
        {
            return NotFound();
        }

        if (study.Status is DesignStudyStatus.Approved
            or DesignStudyStatus.Rejected
            or DesignStudyStatus.Cancelled)
        {
            return Failed(DesignError.AlreadyDecided, UiText.Design.StudyDecided);
        }

        var round = input.Round ?? study.Round;
        if (round < 1 || round > study.MaxRounds)
        {
            return Failed(DesignError.RoundLimit, UiText.Design.RoundLimit);
        }

        var name = input.Name.Trim();
        var rationale = input.Rationale.Trim();
        if (name.Length is 0 or > MaxNameLength)
        {
            return Failed(DesignError.InvalidInput, UiText.Design.VariantNameInvalid);
        }

        if (rationale.Length > MaxRationaleLength)
        {
            return Failed(DesignError.InvalidInput, UiText.Design.VariantRationaleTooLong);
        }

        if (input.Index < 0 || input.Index >= study.VariantCount)
        {
            return Failed(DesignError.VariantLimit, UiText.Design.VariantLimit);
        }

        // Idempotent write: the same round and slot is the same variant, never a fourth one.
        var existing = study.Variants.FirstOrDefault(
            variant => variant.Round == round && variant.Index == input.Index);
        if (existing is not null)
        {
            return DesignOperationResult.Ok(ToView(study));
        }

        if (study.Variants.Count(variant => variant.Round == round) >= study.VariantCount)
        {
            return Failed(DesignError.VariantLimit, UiText.Design.VariantLimit);
        }

        var now = time.GetUtcNow();
        db.DesignVariants.Add(new DesignVariant
        {
            StudyId = study.Id,
            Round = round,
            Index = input.Index,
            Name = name,
            Rationale = rationale,
            ComponentPath = Truncate(input.ComponentPath, MaxPathLength),
            RenderPath = Truncate(input.RenderPath, MaxPathLength),
            CssPath = Truncate(input.CssPath, MaxPathLength),
            ContentHash = Truncate(input.ContentHash, MaxHashLength),
            Status = input.Status,
            CreatedAt = now
        });
        study.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        return DesignOperationResult.Ok(ToView(study));
    }

    public async Task<DesignOperationResult> ApproveVariantAsync(
        Guid projectId,
        Guid studyId,
        Guid variantId,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default)
    {
        // When the D4 decision service is composed (every production host), approval owns the full
        // handoff: decision, Done transition, design-branch retention and one implementation task.
        // The D1 state-only path remains for an isolated slice without a handoff service.
        if (decisions is not null)
        {
            var decision = await decisions.ApproveVariantAsync(
                projectId,
                studyId,
                variantId,
                note: null,
                actorAccountId,
                cancellationToken);
            return decision.Succeeded
                ? DesignOperationResult.Ok(decision.Study!)
                : DesignOperationResult.Failed(decision.Error, decision.Message ?? UiText.Design.ApproveVariantFailed);
        }

        if (!await access.AllowsAsync(projectId, ProjectCapability.ManageProject, cancellationToken))
        {
            return NotFound();
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var study = await db.DesignStudies
            .Include(row => row.Task)
            .Include(row => row.Variants)
            .SingleOrDefaultAsync(row => row.Id == studyId && row.ProjectId == projectId, cancellationToken);
        if (study is null)
        {
            return NotFound();
        }

        // Approval is idempotent: one study, one decision row, one task transition.
        if (study.Status == DesignStudyStatus.Approved)
        {
            return DesignOperationResult.Ok(ToView(study));
        }

        if (study.Status is DesignStudyStatus.Rejected or DesignStudyStatus.Cancelled)
        {
            return Failed(DesignError.AlreadyDecided, UiText.Design.StudyDecided);
        }

        if (study.Status != DesignStudyStatus.Review)
        {
            return Failed(DesignError.InvalidInput, UiText.Design.ReviewRequiredForApproval);
        }

        var variant = study.Variants.FirstOrDefault(
            row => row.Id == variantId && row.Round == study.Round);
        if (variant is null)
        {
            return Failed(DesignError.VariantNotFound, UiText.Design.VariantNotFound);
        }

        if (variant.Status is not (DesignVariantStatus.Rendered or DesignVariantStatus.Selected))
        {
            return Failed(DesignError.VariantNotRendered, UiText.Design.VariantNotRendered);
        }

        if (!TryMove(study.Task, WorkItemStatus.Done, time.GetUtcNow(), out var transition))
        {
            return Failed(DesignError.InvalidInput, transition);
        }

        var actor = await ResolveActorAsync(actorAccountId, cancellationToken);
        var now = time.GetUtcNow();
        var approvedHash = variant.ContentHash ?? string.Empty;

        variant.Status = DesignVariantStatus.Selected;
        study.Status = DesignStudyStatus.Approved;
        study.SelectedVariantId = variant.Id;
        study.SelectedVariantHash = approvedHash;
        study.ApprovedAt = now;
        study.ApprovedBy = actor;
        study.UpdatedAt = now;
        db.DesignDecisions.Add(new DesignDecision
        {
            StudyId = study.Id,
            VariantId = variant.Id,
            Round = study.Round,
            Decision = DesignDecisionKind.Approve,
            ActorAccountId = actor,
            VariantHash = approvedHash,
            CreatedAt = now
        });

        await db.SaveChangesAsync(cancellationToken);

        return DesignOperationResult.Ok(ToView(study));
    }

    public async Task<DesignStudyView?> GetAsync(
        Guid projectId,
        Guid studyId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.Read, cancellationToken))
        {
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var study = await db.DesignStudies
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == studyId && row.ProjectId == projectId, cancellationToken);

        return study is null ? null : ToView(study);
    }

    public async Task<DesignStudyView?> GetByTaskAsync(
        Guid projectId,
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.Read, cancellationToken))
        {
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var study = await db.DesignStudies
            .AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.ProjectId == projectId
                    && (row.TaskId == taskId || row.ImplementationTaskId == taskId),
                cancellationToken);

        return study is null ? null : ToView(study);
    }

    public async Task<IReadOnlyList<DesignListItem>> ListAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.Read, cancellationToken))
        {
            return [];
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.DesignStudies
            .AsNoTracking()
            .Where(study => study.ProjectId == projectId)
            .OrderByDescending(study => study.UpdatedAt)
            .ThenBy(study => study.Id)
            .Select(study => new
            {
                study.Id,
                study.TaskId,
                study.ProjectId,
                study.Title,
                study.Status,
                study.Round,
                study.MaxRounds,
                study.VariantCount,
                CurrentVariantCount = study.Variants.Count(variant => variant.Round == study.Round),
                OwnerName = study.Task.OwnerAccount != null
                    ? study.Task.OwnerAccount.DisplayName
                    : null,
                study.SelectedVariantId,
                study.UpdatedAt
            })
            .ToListAsync(cancellationToken);

        return rows
            .Select(row => new DesignListItem(
                row.Id,
                row.TaskId,
                row.ProjectId,
                row.Title,
                row.Status,
                row.Round,
                row.MaxRounds,
                row.VariantCount,
                row.CurrentVariantCount,
                row.OwnerName,
                row.SelectedVariantId,
                row.UpdatedAt))
            .ToArray();
    }

    public async Task<DesignStudioView?> GetStudioAsync(
        Guid studyId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var study = await db.DesignStudies
            .AsNoTracking()
            .Include(row => row.Variants)
            .Include(row => row.Comments)
            .SingleOrDefaultAsync(row => row.Id == studyId, cancellationToken);

        if (study is null
            || !await access.AllowsAsync(study.ProjectId, ProjectCapability.Read, cancellationToken))
        {
            return null;
        }

        var authorIds = study.Comments
            .Where(comment => comment.AuthorAccountId is not null)
            .Select(comment => comment.AuthorAccountId!.Value)
            .Distinct()
            .ToArray();

        var authorNames = authorIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.Accounts
                .AsNoTracking()
                .Where(account => authorIds.Contains(account.Id))
                .Select(account => new { account.Id, account.DisplayName })
                .ToDictionaryAsync(row => row.Id, row => row.DisplayName, cancellationToken);

        // Preview availability is a filesystem fact, not just row state: an old study can still
        // say Rendered while its stored artifact files are gone. Probe index.html through the
        // store so the studio never embeds an iframe that answers with JSON.
        var variants = new List<DesignVariantView>();
        foreach (var variant in study.Variants
                     .OrderBy(row => row.Round)
                     .ThenBy(row => row.Index))
        {
            var previewAvailable = false;
            if (artifacts is not null
                && variant.Status is DesignVariantStatus.Rendered or DesignVariantStatus.Selected
                && !string.IsNullOrWhiteSpace(variant.RenderPath))
            {
                var indexFile = await artifacts.OpenAsync(
                    study.ProjectId,
                    study.Id,
                    variant.Round,
                    variant.Id,
                    "index.html",
                    cancellationToken);
                if (indexFile is not null)
                {
                    // A legacy placeholder stored before output integrity existed must not be
                    // embedded as a valid preview; show the missing/rebuild state instead.
                    var storedHtml = await File.ReadAllTextAsync(
                        indexFile.Path,
                        Encoding.UTF8,
                        cancellationToken);
                    previewAvailable = !DesignRenderOutputGuard.LooksLikePlaceholder(storedHtml);
                }
            }

            variants.Add(new DesignVariantView(
                variant.Id,
                variant.Round,
                variant.Index,
                variant.Name,
                variant.Rationale,
                variant.Status,
                variant.RenderPath,
                variant.ContentHash,
                previewAvailable));
        }

        var comments = study.Comments
            .OrderBy(comment => comment.CreatedAt)
            .ThenBy(comment => comment.Id)
            .Select(comment => new DesignCommentView(
                comment.Id,
                comment.VariantId,
                comment.Round,
                comment.AuthorAccountId is { } authorId
                    ? authorNames.GetValueOrDefault(authorId)
                    : null,
                comment.AuthorKind,
                comment.Body,
                comment.CreatedAt))
            .ToArray();

        // The knowledge notice is only rendered when a proposal actually exists for this study.
        var knowledgeStatus = await db.KnowledgeDocuments
            .AsNoTracking()
            .Where(document => document.ProjectId == study.ProjectId
                && document.Key == DesignKnowledgeProposal.BuildKey(study.Id))
            .OrderByDescending(document => document.CreatedAt)
            .Select(document => (KnowledgeStatus?)document.Status)
            .FirstOrDefaultAsync(cancellationToken);

        return new DesignStudioView(ToView(study), variants.ToArray(), comments, knowledgeStatus);
    }

    public async Task<DesignOperationResult> AddCommentAsync(
        Guid projectId,
        Guid studyId,
        string body,
        Guid? variantId = null,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.Read, cancellationToken))
        {
            return NotFound();
        }

        var normalized = (body ?? string.Empty).Trim();
        if (normalized.Length == 0)
        {
            return Failed(DesignError.CommentRequired, UiText.Design.CommentRequired);
        }

        if (normalized.Length > MaxNoteLength)
        {
            return Failed(DesignError.InvalidInput, UiText.Design.NoteTooLong);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var study = await db.DesignStudies
            .Include(row => row.Task)
            .SingleOrDefaultAsync(row => row.Id == studyId && row.ProjectId == projectId, cancellationToken);
        if (study is null)
        {
            return NotFound();
        }

        if (variantId is { } requestedVariant
            && !await db.DesignVariants.AnyAsync(
                variant => variant.Id == requestedVariant && variant.StudyId == study.Id,
                cancellationToken))
        {
            return Failed(DesignError.VariantNotFound, UiText.Design.VariantNotFound);
        }

        var actor = await ResolveActorAsync(actorAccountId, cancellationToken);
        var now = time.GetUtcNow();
        db.DesignComments.Add(new DesignComment
        {
            StudyId = study.Id,
            VariantId = variantId,
            Round = study.Round,
            AuthorAccountId = actor,
            AuthorKind = DesignCommentAuthorKind.Human,
            Body = normalized,
            CreatedAt = now
        });
        study.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        return DesignOperationResult.Ok(ToView(study));
    }

    private async Task<DesignOperationResult> CloseAsync(
        Guid projectId,
        Guid studyId,
        DesignDecisionKind decision,
        DesignStudyStatus status,
        string? note,
        Guid? actorAccountId,
        CancellationToken cancellationToken)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.ManageProject, cancellationToken))
        {
            return NotFound();
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var study = await db.DesignStudies
            .Include(row => row.Task)
            .SingleOrDefaultAsync(row => row.Id == studyId && row.ProjectId == projectId, cancellationToken);
        if (study is null)
        {
            return NotFound();
        }

        // Repeating the same close is the same decision; a different close on a study that is
        // already terminal must not flip it from Rejected to Cancelled (or back).
        if (study.Status is DesignStudyStatus.Rejected or DesignStudyStatus.Cancelled)
        {
            return study.Status == status
                ? DesignOperationResult.Ok(ToView(study))
                : Failed(DesignError.AlreadyDecided, UiText.Design.StudyDecided);
        }

        if (study.Status == DesignStudyStatus.Approved)
        {
            return Failed(DesignError.AlreadyDecided, UiText.Design.BranchAlreadyApproved);
        }

        var normalizedNote = (note ?? string.Empty).Trim();
        if (normalizedNote.Length > MaxNoteLength)
        {
            return Failed(DesignError.InvalidInput, UiText.Design.NoteTooLong);
        }

        if (!TryMove(study.Task, WorkItemStatus.Cancelled, time.GetUtcNow(), out var transition))
        {
            return Failed(DesignError.InvalidInput, transition);
        }

        var actor = await ResolveActorAsync(actorAccountId, cancellationToken);
        var now = time.GetUtcNow();
        study.Status = status;
        study.UpdatedAt = now;
        db.DesignDecisions.Add(new DesignDecision
        {
            StudyId = study.Id,
            Round = study.Round,
            Decision = decision,
            ActorAccountId = actor,
            Note = normalizedNote.Length > 0 ? normalizedNote : null,
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);

        return DesignOperationResult.Ok(ToView(study));
    }

    /// <summary>
    /// Wakes the supervisor and the live board after a persisted design transition that can make
    /// work claimable. The optional dependencies keep a host-only or test slice working without a
    /// supervisor; the supervisor's own probe is the fallback while a pool pass is busy.
    /// </summary>
    private void NotifySupervisor()
    {
        signal?.Signal();
        supervisorEvents?.NotifyChanged();
    }

    private async Task<Guid?> ResolveActorAsync(Guid? actorAccountId, CancellationToken cancellationToken) =>
        actorAccountId ?? (access is null ? null : await access.GetAccountIdAsync(cancellationToken));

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

    private static DesignOperationResult NotFound() =>
        Failed(DesignError.DesignNotFound, UiText.Design.NotFound);

    private static DesignOperationResult Failed(DesignError error, string message) =>
        DesignOperationResult.Failed(error, message);

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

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
