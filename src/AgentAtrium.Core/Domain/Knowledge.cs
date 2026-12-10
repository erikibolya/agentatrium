using AgentAtrium.Core.Knowledge;

namespace AgentAtrium.Core.Domain;

/// <summary>
/// The two ways knowledge is scoped in a project. A project entry is shared by everybody who can
/// read the project; a role entry belongs to exactly one role and is unique per project and role.
/// </summary>
public enum KnowledgeScope
{
    Project = 0,
    Role = 1
}

/// <summary>
/// The curation lifecycle. A proposed entry is never injected into agent context; only an active
/// entry is. Superseded and archived rows stay in the database as history and are never deleted by
/// the curation service.
/// </summary>
public enum KnowledgeStatus
{
    Proposed = 0,
    Active = 1,
    Superseded = 2,
    Archived = 3,

    /// <summary>Used by the document store; a rejected proposal is kept as history.</summary>
    Rejected = 4
}

/// <summary>Where a knowledge entry came from. Source task/run ids are recorded when applicable.</summary>
public enum KnowledgeSourceKind
{
    Manual = 0,
    Task = 1,
    Run = 2,
    Import = 3,
    System = 4
}

/// <summary>Why an immutable version row was appended.</summary>
public enum KnowledgeVersionKind
{
    Created = 0,
    Edited = 1,
    Approved = 2,
    Rejected = 3,
    Archived = 4,
    Superseded = 5,
    RevisionProposed = 6,
    Restored = 7
}

/// <summary>Every state-changing action is recorded in an immutable audit row.</summary>
public enum KnowledgeAuditAction
{
    Proposed = 0,
    Edited = 1,
    Approved = 2,
    Rejected = 3,
    Pinned = 4,
    Unpinned = 5,
    Archived = 6,
    Superseded = 7,
    RevisionProposed = 8,
    Restored = 9,
    ReviewConfirmed = 10
}

public static class KnowledgeLimits
{
    public const int MaxTitleLength = 200;
    public const int MaxBodyLength = 20_000;
    public const int MaxAuthorLength = 200;
    public const int MaxApprovedByLength = 200;
    public const int MaxActorNameLength = 200;
    public const int MaxTagLength = 64;
    public const int MaxTags = 32;
    public const int MaxAuditDetailLength = 2_000;

    /// <summary>
    /// Trigram similarity above which two project-scope titles are treated as the same topic. A
    /// match becomes a revision proposal instead of a second active entry.
    /// </summary>
    public const float DuplicateTitleSimilarityThreshold = 0.65f;
}

/// <summary>
/// One curated knowledge entry. The row carries the current content and status; every content
/// change is also appended to <see cref="Versions"/> and every action to <see cref="Audits"/>.
/// </summary>
public sealed class KnowledgeEntry
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;

    public KnowledgeScope Scope { get; set; }

    /// <summary>Required for <see cref="KnowledgeScope.Role"/> and null for project scope.</summary>
    public Guid? RoleId { get; set; }
    public Role? Role { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary>Lower-cased, whitespace-collapsed title used for exact and trigram dedupe.</summary>
    public string NormalizedTitle { get; set; } = string.Empty;

    /// <summary>Sanitized markdown body, capped at <see cref="KnowledgeLimits.MaxBodyLength"/>.</summary>
    public string Body { get; set; } = string.Empty;

    /// <summary>Free-form tags stored as a jsonb string array.</summary>
    public List<string> Tags { get; set; } = [];

    public KnowledgeStatus Status { get; set; } = KnowledgeStatus.Proposed;
    public bool Pinned { get; set; }
    public KnowledgeSourceKind SourceKind { get; set; } = KnowledgeSourceKind.Manual;
    public Guid? SourceTaskId { get; set; }
    public Guid? SourceRunId { get; set; }

    /// <summary>Display name of the author. The account id is stored separately for self-approval checks.</summary>
    public string Author { get; set; } = string.Empty;
    public Guid? AuthorAccountId { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public string? ApprovedBy { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }

    /// <summary>The replacement entry when this row was superseded. The row itself is retained.</summary>
    public Guid? SupersededById { get; set; }
    public KnowledgeEntry? SupersededBy { get; set; }

    /// <summary>The active entry this proposed row would revise when it is approved (dedupe link).</summary>
    public Guid? RevisionOfEntryId { get; set; }
    public KnowledgeEntry? RevisionOf { get; set; }

    /// <summary>When the entry should be reviewed again; advisory only.</summary>
    public DateTimeOffset? ReviewAfter { get; set; }

    /// <summary>SHA-256 of the normalized title, sanitized body and normalized tags.</summary>
    public string ContentHash { get; set; } = string.Empty;

    /// <summary>
    /// Portable vector stored as PostgreSQL <c>real[]</c>. It is written only for active entries
    /// whose current content hash matches the content the provider embedded; null means the
    /// retrieval degrades to full text for this entry.
    /// </summary>
    public float[]? EmbeddingVector { get; set; }

    /// <summary>The model that produced <see cref="EmbeddingVector"/>.</summary>
    public string? EmbeddingModel { get; set; }

    /// <summary><c>NotRequested</c>, <c>Ready</c> or the typed failure name.</summary>
    public string EmbeddingStatus { get; set; } = "NotRequested";

    /// <summary>The typed reason the last embedding attempt failed, or null after success.</summary>
    public EmbeddingFailureKind? EmbeddingFailure { get; set; }

    /// <summary>Human-readable detail for <see cref="EmbeddingFailure"/>.</summary>
    public string? EmbeddingError { get; set; }

    /// <summary>When <see cref="EmbeddingVector"/> was last refreshed.</summary>
    public DateTimeOffset? EmbeddedAt { get; set; }

    /// <summary>Current content version. Starts at 1 and grows with every appended version row.</summary>
    public int Version { get; set; } = 1;

    public List<KnowledgeEntryVersion> Versions { get; set; } = [];
    public List<KnowledgeEntryAudit> Audits { get; set; } = [];
}

/// <summary>
/// An immutable snapshot of one entry content version. Version rows are append-only; the service
/// never updates or deletes them.
/// </summary>
public sealed class KnowledgeEntryVersion
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid KnowledgeEntryId { get; set; }
    public KnowledgeEntry Entry { get; set; } = null!;
    public int Version { get; set; }
    public KnowledgeVersionKind Kind { get; set; }
    public string Title { get; set; } = string.Empty;
    public string NormalizedTitle { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = [];
    public string ContentHash { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>An immutable record of who did what and when. Rows are never updated or deleted.</summary>
public sealed class KnowledgeEntryAudit
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid KnowledgeEntryId { get; set; }
    public KnowledgeEntry Entry { get; set; } = null!;
    public KnowledgeAuditAction Action { get; set; }
    public string Actor { get; set; } = string.Empty;
    public string? Detail { get; set; }
    public Guid? RelatedEntryId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
