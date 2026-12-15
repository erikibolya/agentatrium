using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Knowledge;

/// <summary>
/// The only read/write boundary for project knowledge. Every method takes the caller's project id
/// and refuses a document that belongs to another project, so a forged id cannot leak or mutate
/// data. Prompt building is bounded and deterministic; citations are persisted separately.
/// </summary>
public interface IKnowledgeService
{
    /// <summary>
    /// Builds the bounded, ordered knowledge block for one prompt. Role scope is selected by
    /// <paramref name="roleId"/>; project scope is always included. Only active documents are
    /// selected. The result is a pure function of persisted state for identical ids.
    /// </summary>
    Task<KnowledgePromptContext> BuildPromptContextAsync(
        Guid projectId,
        Guid? roleId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Builds the bounded knowledge block for one prompt with task-aware relevance. Pinned entries
    /// always win, then tag/full-text/vector relevance, then the entry id. A request without task
    /// text falls back to the plain pinned-then-id selection.
    /// </summary>
    Task<KnowledgePromptContext> BuildPromptContextAsync(
        KnowledgePromptRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Reads one document inside the project. A document of another project returns null.</summary>
    Task<KnowledgeDocumentView?> GetAsync(
        Guid projectId,
        Guid documentId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists documents inside the project, optionally filtered by status.</summary>
    Task<IReadOnlyList<KnowledgeDocumentView>> ListAsync(
        Guid projectId,
        KnowledgeStatus? status = null,
        CancellationToken cancellationToken = default);

    /// <summary>The proposal inbox for one project: proposed documents only, oldest first.</summary>
    Task<IReadOnlyList<KnowledgeDocumentView>> ListProposalsAsync(
        Guid projectId,
        CancellationToken cancellationToken = default);

    /// <summary>The revision history for one stable key inside the project, newest first.</summary>
    Task<IReadOnlyList<KnowledgeHistoryItem>> ListHistoryAsync(
        Guid projectId,
        string key,
        CancellationToken cancellationToken = default);

    /// <summary>Creates a proposed document. A secret-bearing body is refused and no row is written.</summary>
    Task<KnowledgeWriteResult> ProposeAsync(
        Guid projectId,
        KnowledgeProposalInput input,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Edits a document. An active edit re-embeds the body immediately and keeps the document
    /// active; a proposed edit stays proposed.
    /// </summary>
    Task<KnowledgeWriteResult> UpdateAsync(
        Guid projectId,
        Guid documentId,
        KnowledgeUpdateInput input,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Activates a proposed document. Only a human actor may activate; an agent is refused and the
    /// row stays proposed. Activation stamps <c>ReviewAfter</c>, supersedes the named predecessor
    /// and embeds the body.
    /// </summary>
    Task<KnowledgeWriteResult> ApproveAsync(
        Guid projectId,
        Guid documentId,
        string actor,
        CancellationToken cancellationToken = default);

    /// <summary>Rejects a proposed document with a reason. Agents cannot decide a proposal.</summary>
    Task<KnowledgeWriteResult> RejectAsync(
        Guid projectId,
        Guid documentId,
        string actor,
        string reason,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Disables an active document so the next prompt no longer injects it. Only a human actor may
    /// disable active knowledge; the row and its supersede history are retained.
    /// </summary>
    Task<KnowledgeWriteResult> DisableAsync(
        Guid projectId,
        Guid documentId,
        string actor,
        CancellationToken cancellationToken = default);

    /// <summary>Citation counts per document inside one project, for the human knowledge page.</summary>
    Task<IReadOnlyDictionary<Guid, int>> CountCitationsAsync(
        Guid projectId,
        IReadOnlyCollection<Guid> documentIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ranks active documents for one query. Embeddings are used when they are available;
    /// a disabled or unreachable provider, or a missing vector, degrades to full-text without
    /// failing the call.
    /// </summary>
    Task<KnowledgeSearchResult> SearchAsync(
        Guid projectId,
        string query,
        int limit = 5,
        CancellationToken cancellationToken = default);

    /// <summary>Persists the citations for one run. Duplicate (run, document) pairs are ignored.</summary>
    Task RecordCitationsAsync(
        Guid runId,
        Guid projectId,
        KnowledgePromptContext context,
        CancellationToken cancellationToken = default);

    /// <summary>Reads the persisted citations for one run, ordered by creation time and id.</summary>
    Task<IReadOnlyList<KnowledgeCitationView>> ListCitationsAsync(
        Guid runId,
        CancellationToken cancellationToken = default);
}
