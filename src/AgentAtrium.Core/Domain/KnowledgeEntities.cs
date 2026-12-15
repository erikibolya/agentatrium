using AgentAtrium.Core.Knowledge;

namespace AgentAtrium.Core.Domain;

/// <summary>
/// One knowledge document. A document belongs to exactly one project; role-scoped documents also
/// name one role. Only an <see cref="KnowledgeStatus.Active"/> document is eligible for a prompt.
/// Superseding keeps the old row as history instead of deleting it, so every prompt remains
/// explainable.
/// </summary>
public sealed class KnowledgeDocument
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;

    public KnowledgeScope Scope { get; set; } = KnowledgeScope.Project;

    /// <summary>Required for <see cref="KnowledgeScope.Role"/>; null for project knowledge.</summary>
    public Guid? RoleId { get; set; }
    public Role? Role { get; set; }

    /// <summary>
    /// Stable revision key inside a project and scope. A superseding revision reuses the key so
    /// history can be reconstructed without following pointers back to the first row.
    /// </summary>
    public string Key { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;

    /// <summary>
    /// A pinned entry is injected before every unpinned entry in the same scope, subject to the
    /// prompt caps. Pinning is curation intent, not a guarantee that the body is always complete.
    /// </summary>
    public bool Pinned { get; set; }

    /// <summary>Normalized lowercase tags used for task-relevant retrieval.</summary>
    public List<string> Tags { get; set; } = [];

    public KnowledgeStatus Status { get; set; } = KnowledgeStatus.Proposed;

    public string CreatedBy { get; set; } = KnowledgeActors.Human;
    public string? ApprovedBy { get; set; }
    public string? RejectionReason { get; set; }

    public Guid? SupersedesDocumentId { get; set; }
    public KnowledgeDocument? Supersedes { get; set; }
    public Guid? SupersededByDocumentId { get; set; }
    public KnowledgeDocument? SupersededBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ActivatedAt { get; set; }

    /// <summary>When the human should review the guideline again. Set on activation.</summary>
    public DateTimeOffset? ReviewAfter { get; set; }

    /// <summary>SHA-256 of the body the stored embedding describes; null when no vector is stored.</summary>
    public string? EmbeddingContentHash { get; set; }

    /// <summary>The vector serialized as a JSON array. Null when the provider is disabled or failed.</summary>
    public string? EmbeddingJson { get; set; }

    /// <summary><c>Ready</c>, <c>Unavailable</c> or <c>NotRequested</c>.</summary>
    public string EmbeddingStatus { get; set; } = "NotRequested";
    public DateTimeOffset? EmbeddedAt { get; set; }

    public List<KnowledgeCitation> Citations { get; set; } = [];
}

/// <summary>
/// Durable evidence that a run used one knowledge document. The excerpt is copied at prompt time
/// so the run detail page still shows what the agent saw after the document is edited or
/// superseded. A run cites a document at most once.
/// </summary>
public sealed class KnowledgeCitation
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid RunId { get; set; }
    public Run Run { get; set; } = null!;
    public Guid DocumentId { get; set; }
    public KnowledgeDocument Document { get; set; } = null!;

    /// <summary>
    /// The curated entry this citation resolves to when the injected knowledge came from the
    /// curation store. Legacy citations written before curated entries keep this null and resolve
    /// through their document id, or render without an entry link when neither row exists.
    /// </summary>
    public Guid? EntryId { get; set; }
    public KnowledgeEntry? Entry { get; set; }

    public Guid ProjectId { get; set; }
    public KnowledgeScope Scope { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Excerpt { get; set; } = string.Empty;

    /// <summary>The prompt marker (for example K1) and version snapshot at injection time.</summary>
    public string Marker { get; set; } = string.Empty;
    public int EntryVersion { get; set; } = 1;

    /// <summary>Optional source snapshot recorded with the citation, when one existed.</summary>
    public Guid? SourceTaskId { get; set; }
    public Guid? SourceRunId { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
