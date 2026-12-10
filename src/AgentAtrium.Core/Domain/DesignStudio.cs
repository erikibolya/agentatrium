namespace AgentAtrium.Core.Domain;

/// <summary>
/// The lifecycle of one design study. A study is created as a draft and can only reach the queue
/// after an administrator approves its brief; rejection and cancellation close it without an
/// implementation task.
/// </summary>
public enum DesignStudyStatus
{
    Draft,
    BriefApproved,
    Generating,
    Review,
    RevisionRequested,
    Approved,
    Rejected,
    Cancelled
}

/// <summary>The state of one rendered design variant.</summary>
public enum DesignVariantStatus
{
    Pending,
    Rendered,
    Invalid,
    Selected,
    Rejected
}

/// <summary>Who wrote a design comment or made a design decision.</summary>
public enum DesignCommentAuthorKind
{
    Human,
    Agent
}

/// <summary>The durable decision recorded for a study or a variant.</summary>
public enum DesignDecisionKind
{
    Approve,
    RequestRevision,
    Reject,
    Cancel
}

/// <summary>
/// A visual change in its design phase. The study owns the brief and the variants; its
/// <see cref="TaskId"/> points at the design task, which stays in <see cref="WorkItemStatus.Backlog"/>
/// until the brief is approved. An approved study creates exactly one implementation task, linked
/// back through <see cref="TaskItem.SourceDesignStudyId"/> and <see cref="ImplementationTaskId"/>.
/// </summary>
public sealed class DesignStudy
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;

    /// <summary>The design task itself. It is the task the Designer role runs against.</summary>
    public Guid TaskId { get; set; }
    public TaskItem Task { get; set; } = null!;

    public string Title { get; set; } = string.Empty;

    /// <summary>Markdown brief: problem, current state, goals, constraints, viewports, references.</summary>
    public string Brief { get; set; } = string.Empty;
    public DateTimeOffset? BriefApprovedAt { get; set; }
    public Guid? BriefApprovedBy { get; set; }

    public DesignStudyStatus Status { get; set; } = DesignStudyStatus.Draft;
    public int Round { get; set; } = 1;
    public int MaxRounds { get; set; } = 3;
    public int VariantCount { get; set; } = 3;

    public Guid? SelectedVariantId { get; set; }
    public string? SelectedVariantHash { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public Guid? ApprovedBy { get; set; }

    /// <summary>The one implementation task created by an approval. Unique when present.</summary>
    public Guid? ImplementationTaskId { get; set; }
    public TaskItem? ImplementationTask { get; set; }

    /// <summary>The retained design branch; it is never merged into production.</summary>
    public string? BranchName { get; set; }

    /// <summary>The approved design commit the implementation task starts from.</summary>
    public string? BaseCommit { get; set; }
    public bool BranchRetained { get; set; }

    /// <summary>The project-native adapter, for example <c>blazor-static</c>.</summary>
    public string AdapterKey { get; set; } = "blazor-static";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<DesignVariant> Variants { get; set; } = [];
    public List<DesignComment> Comments { get; set; } = [];
    public List<DesignDecision> Decisions { get; set; } = [];
    public List<TaskItem> SourceTasks { get; set; } = [];
}

/// <summary>One rendered direction of a round.</summary>
public sealed class DesignVariant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StudyId { get; set; }
    public DesignStudy Study { get; set; } = null!;

    public int Round { get; set; } = 1;

    /// <summary>Zero-based slot in the round; three slots exist per round.</summary>
    public int Index { get; set; }

    public string Name { get; set; } = string.Empty;
    public string Rationale { get; set; } = string.Empty;

    /// <summary>Repo-relative component path written by the Designer.</summary>
    public string? ComponentPath { get; set; }

    /// <summary>Artifact-store-relative HTML path.</summary>
    public string? RenderPath { get; set; }

    /// <summary>Artifact-store-relative stylesheet path.</summary>
    public string? CssPath { get; set; }

    /// <summary>SHA-256 over the rendered HTML, CSS and component source.</summary>
    public string? ContentHash { get; set; }

    public DesignVariantStatus Status { get; set; } = DesignVariantStatus.Pending;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A human or agent note on a study, optionally scoped to one variant.</summary>
public sealed class DesignComment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StudyId { get; set; }
    public DesignStudy Study { get; set; } = null!;

    /// <summary>Null for a study-level note. A revision note may target one variant.</summary>
    public Guid? VariantId { get; set; }
    public DesignVariant? Variant { get; set; }

    public int Round { get; set; } = 1;
    public Guid? AuthorAccountId { get; set; }
    public DesignCommentAuthorKind AuthorKind { get; set; } = DesignCommentAuthorKind.Human;
    public string Body { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ResolvedAt { get; set; }
}

/// <summary>
/// The audit row for a brief, revision, rejection or approval decision. Approval is written in the
/// same transaction as the variant selection and the design task transition.
/// </summary>
public sealed class DesignDecision
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StudyId { get; set; }
    public DesignStudy Study { get; set; } = null!;

    public Guid? VariantId { get; set; }
    public int Round { get; set; } = 1;
    public DesignDecisionKind Decision { get; set; }
    public Guid? ActorAccountId { get; set; }
    public string? Note { get; set; }

    /// <summary>The approved variant content hash, frozen with the decision.</summary>
    public string? VariantHash { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
