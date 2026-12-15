using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Knowledge;

/// <summary>
/// The human or system identity performing a curation action. <see cref="AccountId"/> is set for
/// an authenticated human; a system or agent actor has no account and can never approve.
/// </summary>
public sealed record KnowledgeActor(string Name, Guid? AccountId = null)
{
    public static KnowledgeActor System(string name) => new(name, null);
}

/// <summary>Input for proposing a new project- or role-scoped knowledge entry.</summary>
public sealed record KnowledgeProposeRequest
{
    public required Guid ProjectId { get; init; }
    public required KnowledgeScope Scope { get; init; }
    public Guid? RoleId { get; init; }
    public required string Title { get; init; }
    public required string Body { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public bool Pinned { get; init; }
    public KnowledgeSourceKind SourceKind { get; init; } = KnowledgeSourceKind.Manual;
    public Guid? SourceTaskId { get; init; }
    public Guid? SourceRunId { get; init; }
    public DateTimeOffset? ReviewAfter { get; init; }
    public required KnowledgeActor Actor { get; init; }

    /// <summary>
    /// When set, the new proposal is an edit of this approved entry. Approval replaces the entry
    /// through the normal supersede path instead of creating a second live entry.
    /// </summary>
    public Guid? RevisionOfEntryId { get; init; }
}

/// <summary>Input for appending a new version to an existing entry.</summary>
public sealed record KnowledgeEditRequest
{
    public required Guid ProjectId { get; init; }
    public required Guid EntryId { get; init; }
    public required string Title { get; init; }
    public required string Body { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public DateTimeOffset? ReviewAfter { get; init; }
    public required KnowledgeActor Actor { get; init; }
}

/// <summary>
/// Result of a proposal. A near-duplicate title (or an existing role entry) becomes a revision
/// proposal linked to the original instead of a second active entry.
/// </summary>
public sealed record KnowledgeProposeResult(
    KnowledgeEntry Entry,
    bool IsRevisionProposal,
    Guid? RevisionOfEntryId);

/// <summary>Filters for the active-only knowledge search.</summary>
public sealed record KnowledgeSearchRequest
{
    public required Guid ProjectId { get; init; }
    public string? Query { get; init; }
    public KnowledgeScope? Scope { get; init; }
    public Guid? RoleId { get; init; }
    public int Limit { get; init; } = 50;
}

/// <summary>The immutable version and audit trail of one entry.</summary>
public sealed record KnowledgeHistory(
    KnowledgeEntry Entry,
    IReadOnlyList<KnowledgeEntryVersion> Versions,
    IReadOnlyList<KnowledgeEntryAudit> Audits);

/// <summary>
/// Server-side curation for project knowledge. Every method is scoped by project id; no method
/// returns another project's rows. Proposed entries are never returned by active/injection reads.
/// </summary>
public interface IKnowledgeCurationService
{
    Task<KnowledgeProposeResult> ProposeAsync(
        KnowledgeProposeRequest request,
        CancellationToken cancellationToken = default);

    Task<KnowledgeEntry> EditAsync(
        KnowledgeEditRequest request,
        CancellationToken cancellationToken = default);

    Task<KnowledgeEntry> ApproveAsync(
        Guid projectId,
        Guid entryId,
        KnowledgeActor actor,
        CancellationToken cancellationToken = default);

    Task<KnowledgeEntry> RejectAsync(
        Guid projectId,
        Guid entryId,
        KnowledgeActor actor,
        string reason,
        CancellationToken cancellationToken = default);

    Task<KnowledgeEntry> PinAsync(
        Guid projectId,
        Guid entryId,
        bool pinned,
        KnowledgeActor actor,
        CancellationToken cancellationToken = default);

    Task<KnowledgeEntry> ArchiveAsync(
        Guid projectId,
        Guid entryId,
        KnowledgeActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>Returns an archived entry to the active state. The caller enforces admin-only.</summary>
    Task<KnowledgeEntry> RestoreAsync(
        Guid projectId,
        Guid entryId,
        KnowledgeActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a human review of an active entry and optionally moves the next review date. It
    /// never writes a content version; the audit row is the review record.
    /// </summary>
    Task<KnowledgeEntry> ConfirmReviewAsync(
        Guid projectId,
        Guid entryId,
        DateTimeOffset? reviewAfter,
        string? note,
        KnowledgeActor actor,
        CancellationToken cancellationToken = default);

    Task<KnowledgeEntry> SupersedeAsync(
        Guid projectId,
        Guid entryId,
        Guid replacementEntryId,
        KnowledgeActor actor,
        string? reason = null,
        CancellationToken cancellationToken = default);

    Task<KnowledgeHistory> GetHistoryAsync(
        Guid projectId,
        Guid entryId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns one entry in this project regardless of status, or null when not in scope.</summary>
    Task<KnowledgeEntry?> GetAsync(
        Guid projectId,
        Guid entryId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns one active entry in this project, or null. Proposed rows are excluded.</summary>
    Task<KnowledgeEntry?> GetActiveAsync(
        Guid projectId,
        Guid entryId,
        CancellationToken cancellationToken = default);

    /// <summary>Active entries only, pinned first, newest first.</summary>
    Task<IReadOnlyList<KnowledgeEntry>> ListActiveAsync(
        Guid projectId,
        KnowledgeScope? scope = null,
        Guid? roleId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The curation inbox: proposed entries only, newest first. A proposed row is never returned by
    /// active or injection reads; this is the only list that shows it.
    /// </summary>
    Task<IReadOnlyList<KnowledgeEntry>> ListProposedAsync(
        Guid projectId,
        KnowledgeScope? scope = null,
        Guid? roleId = null,
        CancellationToken cancellationToken = default);

    /// <summary>Full-text and trigram search over active entries only.</summary>
    Task<IReadOnlyList<KnowledgeEntry>> SearchAsync(
        KnowledgeSearchRequest request,
        CancellationToken cancellationToken = default);
}
