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
/// The state of one on-demand live preview instance. The static HTML snapshot stays the default
/// and the fallback; a live session is a short-lived, isolated instance of the design branch that
/// is stopped by its TTL or by an explicit human action.
/// </summary>
public enum DesignPreviewStatus
{
    /// <summary>The host is creating the isolated container/instance.</summary>
    Starting,

    /// <summary>The signed URL serves the running instance.</summary>
    Ready,

    /// <summary>Starting failed; the studio falls back to the static snapshot.</summary>
    Failed,

    /// <summary>
    /// A stop was attempted but the host did not confirm that the instance is gone. The row stays
    /// active for the reaper, which retries the stop instead of leaking a running container.
    /// </summary>
    StopFailed,

    /// <summary>Stopped by a human, by the TTL or by cleanup. The row stays as audit history.</summary>
    Stopped
}

/// <summary>
/// One live preview of a design variant. The row records only the hash of the access token, never
/// the token or the signed URL: the URL is rebuilt from the session id, the expiry and the signing
/// key when it is displayed. It also records the host instance id, the expiry and the last error.
/// Only one session per study may be active; the filtered unique index is the durable fence.
/// </summary>
public sealed class DesignPreviewSession
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid StudyId { get; set; }
    public DesignStudy Study { get; set; } = null!;

    public Guid VariantId { get; set; }
    public DesignVariant Variant { get; set; } = null!;

    public DesignPreviewStatus Status { get; set; } = DesignPreviewStatus.Starting;

    /// <summary>
    /// SHA-256 of the access token. The raw token and the signed URL are never persisted; a
    /// database copy cannot replay a preview. The URL is rebuilt from the id, expiry and key.
    /// </summary>
    public string? TokenHash { get; set; }

    /// <summary>The container/instance id at the preview host, so cleanup can stop it.</summary>
    public string? ContainerId { get; set; }

    /// <summary>Loopback-only address the platform proxy forwards to; never exposed to a browser.</summary>
    public string? InstanceUrl { get; set; }

    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? StoppedAt { get; set; }

    /// <summary>Sanitized failure reason; never contains a connection string or token.</summary>
    public string? LastError { get; set; }

    /// <summary>The human who started the preview. A member can read but not start or stop it.</summary>
    public Guid? StartedByAccountId { get; set; }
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
