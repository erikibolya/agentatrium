using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.Knowledge;

/// <summary>
/// Owns knowledge reads and writes. Every query is scoped to one project; a document id from
/// another project is treated as missing for reads and as a refused cross-project write for
/// mutations. Prompt building is bounded by <see cref="KnowledgeCaps"/>; project entries are ordered
/// by pinned, then task relevance, then <c>Id</c>, and role entries by pinned then <c>Id</c>, so the
/// same persisted state always produces the same prompt.
/// </summary>
public sealed partial class KnowledgeService(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time,
    IEmbeddingProvider? embeddings = null,
    ILogger<KnowledgeService>? logger = null,
    IOptions<KnowledgeOptions>? options = null) : IKnowledgeService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Common English words never used for ranking. Without this every ordinary document would
    /// match "the" or "and" and be selected as task-relevant, consuming the project cap.
    /// </summary>
    private static readonly HashSet<string> Stopwords = new(StringComparer.Ordinal)
    {
        "a", "about", "after", "again", "against", "all", "also", "am", "an", "and", "any",
        "are", "as", "at", "be", "because", "been", "before", "being", "below", "between",
        "both", "but", "by", "can", "could", "did", "do", "does", "doing", "down", "during",
        "each", "few", "for", "from", "further", "had", "has", "have", "having", "he", "her",
        "here", "hers", "him", "his", "how", "i", "if", "in", "into", "is", "it", "its",
        "itself", "just", "me", "more", "most", "my", "no", "nor", "not", "now", "of", "off",
        "on", "once", "only", "or", "other", "our", "ours", "out", "over", "own", "same",
        "she", "should", "so", "some", "such", "than", "that", "the", "their", "theirs",
        "them", "then", "there", "these", "they", "this", "those", "through", "to", "too",
        "under", "until", "up", "very", "was", "we", "were", "what", "when", "where", "which",
        "while", "who", "whom", "why", "will", "with", "would", "you", "your", "yours"
    };

    private readonly KnowledgeOptions _options = options?.Value ?? new KnowledgeOptions();

    public Task<KnowledgePromptContext> BuildPromptContextAsync(
        Guid projectId,
        Guid? roleId,
        CancellationToken cancellationToken = default) =>
        BuildPromptContextAsync(new KnowledgePromptRequest(projectId, roleId), cancellationToken);

    public async Task<KnowledgePromptContext> BuildPromptContextAsync(
        KnowledgePromptRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var documents = await db.KnowledgeDocuments
            .AsNoTracking()
            .Where(document => document.ProjectId == request.ProjectId &&
                               document.Status == KnowledgeStatus.Active &&
                               (document.Scope == KnowledgeScope.Project ||
                                (request.RoleId != null &&
                                 document.Scope == KnowledgeScope.Role &&
                                 document.RoleId == request.RoleId)))
            .ToListAsync(cancellationToken);

        if (documents.Count == 0)
        {
            return KnowledgePromptContext.Empty;
        }

        var tokens = BuildRetrievalTokens(request);
        var queryText = BuildRetrievalText(request);
        var vectorScores = await TryScoreVectorsAsync(documents, queryText, request.ProjectId, cancellationToken);

        var selected = documents
            .Select(document => new ScoredDocument(
                document,
                ScoreDocument(document, tokens, vectorScores),
                IsReviewFailurePattern(document)))
            .Where(item => IsSelected(item, tokens.Count > 0, request))
            .ToList();

        if (selected.Count == 0)
        {
            return KnowledgePromptContext.Empty;
        }

        var citations = new List<KnowledgePromptCitation>();
        var truncated = false;

        // Role knowledge belongs to the role, not to one task: it is ordered by pinned then id only,
        // so two agents holding the same role receive byte-identical role blocks regardless of their
        // task text. Task relevance must never reorder it or change which entries survive the cap.
        // Project knowledge is task-aware: pinned first, then relevance, then the id tie-break, so
        // the same persisted state always renders the same prompt bytes.
        var roleDocuments = selected
            .Where(item => item.Document.Scope == KnowledgeScope.Role)
            .OrderByDescending(item => IsEffectivelyPinned(item.Document))
            .ThenBy(item => item.Document.Id)
            .Select(item => item.Document)
            .ToList();
        var projectDocuments = selected
            .Where(item => item.Document.Scope == KnowledgeScope.Project)
            .OrderByDescending(item => IsEffectivelyPinned(item.Document))
            .ThenByDescending(item => item.Score)
            .ThenBy(item => item.Document.Id)
            .Select(item => item.Document)
            .ToList();

        // The 8 KB total budget covers the complete injected block, including the framing heading,
        // the untrusted-data guard and the joining newlines. The project scope gets whatever the
        // role scope and the framing leave, which is always under the 4 KB per-scope cap because
        // the framing is only a few hundred bytes.
        var bodyBudget = KnowledgeCaps.BodyBudgetBytes;

        var roleSection = BuildSection(
            KnowledgeCaps.RoleHeading,
            roleDocuments,
            Math.Min(KnowledgeCaps.PerScopeBytes, bodyBudget),
            citations,
            ref truncated);
        var roleBytes = KnowledgeText.Utf8Length(roleSection);
        var projectSection = BuildSection(
            KnowledgeCaps.ProjectHeading,
            projectDocuments,
            Math.Min(KnowledgeCaps.PerScopeBytes, Math.Max(0, bodyBudget - roleBytes)),
            citations,
            ref truncated);
        var projectBytes = KnowledgeText.Utf8Length(projectSection);

        if (roleSection.Length == 0 && projectSection.Length == 0)
        {
            return KnowledgePromptContext.Empty;
        }

        var text = new StringBuilder();
        text.Append(KnowledgeCaps.Heading).Append('\n').Append('\n');
        text.Append(KnowledgeCaps.Guard).Append('\n').Append('\n');
        text.Append(roleSection);
        text.Append(projectSection);

        var rendered = text.ToString();
        return new KnowledgePromptContext(
            rendered,
            citations,
            roleBytes,
            projectBytes,
            KnowledgeText.Utf8Length(rendered),
            truncated,
            roleSection,
            projectSection);
    }

    public async Task<KnowledgeDocumentView?> GetAsync(
        Guid projectId,
        Guid documentId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var document = await db.KnowledgeDocuments
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == documentId && row.ProjectId == projectId, cancellationToken);

        return document is null ? null : ToView(document);
    }

    public async Task<IReadOnlyList<KnowledgeDocumentView>> ListAsync(
        Guid projectId,
        KnowledgeStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var query = db.KnowledgeDocuments
            .AsNoTracking()
            .Where(document => document.ProjectId == projectId);

        if (status is { } selected)
        {
            query = query.Where(document => document.Status == selected);
        }

        var rows = await query
            .OrderBy(document => document.UpdatedAt)
            .ThenBy(document => document.Id)
            .ToListAsync(cancellationToken);

        return rows.Select(ToView).ToArray();
    }

    public async Task<IReadOnlyList<KnowledgeDocumentView>> ListProposalsAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        var proposals = await ListAsync(projectId, KnowledgeStatus.Proposed, cancellationToken);
        return proposals
            .OrderBy(document => document.CreatedAt)
            .ThenBy(document => document.Id)
            .ToArray();
    }

    public async Task<IReadOnlyList<KnowledgeHistoryItem>> ListHistoryAsync(
        Guid projectId,
        string key,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return [];
        }

        var normalized = key.Trim();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.KnowledgeDocuments
            .AsNoTracking()
            .Where(document => document.ProjectId == projectId && document.Key == normalized)
            .OrderByDescending(document => document.CreatedAt)
            .ThenByDescending(document => document.Id)
            .ToListAsync(cancellationToken);

        var now = time.GetUtcNow();
        return rows.Select(document => new KnowledgeHistoryItem(
            document.Id,
            document.Key,
            document.Title,
            document.Status,
            document.CreatedAt,
            document.ActivatedAt,
            document.ReviewAfter,
            document.Status == KnowledgeStatus.Active &&
            document.ReviewAfter is { } reviewAfter &&
            reviewAfter <= now,
            document.SupersedesDocumentId,
            document.SupersededByDocumentId)).ToArray();
    }

    public async Task<KnowledgeWriteResult> ProposeAsync(
        Guid projectId,
        KnowledgeProposalInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        var invalid = Validate(input.Title, input.Body, input.Scope, input.RoleId);
        if (invalid is not null)
        {
            return invalid;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        if (input.Scope == KnowledgeScope.Role &&
            !await db.Roles.AnyAsync(role => role.Id == input.RoleId, cancellationToken))
        {
            return KnowledgeWriteResult.Fail(KnowledgeError.RoleRequired,
                "A role guideline requires an existing role.");
        }

        if (input.SupersedesDocumentId is { } supersedesId)
        {
            var target = await db.KnowledgeDocuments
                .AsNoTracking()
                .FirstOrDefaultAsync(document => document.Id == supersedesId, cancellationToken);
            if (target is null)
            {
                return KnowledgeWriteResult.Fail(KnowledgeError.SupersedeTargetInvalid,
                    "The superseded document does not exist.");
            }

            if (target.ProjectId != projectId)
            {
                return KnowledgeWriteResult.Fail(KnowledgeError.CrossProject,
                    "The superseded document belongs to another project.");
            }
        }

        var now = time.GetUtcNow();
        var document = new KnowledgeDocument
        {
            ProjectId = projectId,
            Scope = input.Scope,
            RoleId = input.Scope == KnowledgeScope.Role ? input.RoleId : null,
            Key = NormalizeKey(input.Key, input.Title),
            Title = input.Title.Trim(),
            Body = KnowledgeText.Clean(input.Body),
            Pinned = input.Pinned,
            Tags = NormalizeTags(input.Tags),
            Status = KnowledgeStatus.Proposed,
            CreatedBy = NormalizeActor(input.Actor),
            SupersedesDocumentId = input.SupersedesDocumentId,
            CreatedAt = now,
            UpdatedAt = now,
            EmbeddingStatus = "NotRequested"
        };

        db.KnowledgeDocuments.Add(document);
        await db.SaveChangesAsync(cancellationToken);

        return KnowledgeWriteResult.Ok(document.Id, document.Status);
    }

    public async Task<KnowledgeWriteResult> UpdateAsync(
        Guid projectId,
        Guid documentId,
        KnowledgeUpdateInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var document = await db.KnowledgeDocuments
            .FirstOrDefaultAsync(row => row.Id == documentId && row.ProjectId == projectId, cancellationToken);

        if (document is null)
        {
            return await MissingOrCrossProjectAsync(db, projectId, documentId, cancellationToken);
        }

        if (document.Status is not (KnowledgeStatus.Proposed or KnowledgeStatus.Active))
        {
            return KnowledgeWriteResult.Fail(KnowledgeError.AlreadyDecided,
                "A superseded or rejected document cannot be edited.");
        }

        if (document.Status == KnowledgeStatus.Active &&
            (string.IsNullOrWhiteSpace(input.Actor) || KnowledgeActors.IsAgent(input.Actor)))
        {
            // Editing an active document changes the next prompt immediately. Only a human may do
            // that; an agent must propose a new revision instead of mutating approved knowledge.
            return KnowledgeWriteResult.Fail(KnowledgeError.AgentCannotActivate,
                "Only a human can edit active project knowledge.");
        }

        var invalid = Validate(input.Title, input.Body, document.Scope, document.RoleId);
        if (invalid is not null)
        {
            return invalid;
        }

        if (input.SupersedesDocumentId is { } supersedesId && supersedesId != document.SupersedesDocumentId)
        {
            var target = await db.KnowledgeDocuments
                .AsNoTracking()
                .FirstOrDefaultAsync(row => row.Id == supersedesId, cancellationToken);
            if (target is null)
            {
                return KnowledgeWriteResult.Fail(KnowledgeError.SupersedeTargetInvalid,
                    "The superseded document does not exist.");
            }

            if (target.ProjectId != projectId)
            {
                return KnowledgeWriteResult.Fail(KnowledgeError.CrossProject,
                    "The superseded document belongs to another project.");
            }

            document.SupersedesDocumentId = supersedesId;
        }

        document.Title = input.Title.Trim();
        document.Body = KnowledgeText.Clean(input.Body);
        if (input.Tags is not null)
        {
            document.Tags = NormalizeTags(input.Tags);
        }

        if (input.Pinned is { } pinned)
        {
            document.Pinned = pinned;
        }

        document.UpdatedAt = time.GetUtcNow();

        if (document.Status == KnowledgeStatus.Active)
        {
            // An active guideline is used by the next prompt, so the stored vector must describe
            // the new body immediately. A provider failure is recorded, never fatal.
            await TryEmbedAsync(db, document, cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
        return KnowledgeWriteResult.Ok(document.Id, document.Status);
    }

    public async Task<KnowledgeWriteResult> ApproveAsync(
        Guid projectId,
        Guid documentId,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(actor) || KnowledgeActors.IsAgent(actor))
        {
            return KnowledgeWriteResult.Fail(KnowledgeError.AgentCannotActivate,
                "Only a human can activate project knowledge.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var document = await db.KnowledgeDocuments
            .FirstOrDefaultAsync(row => row.Id == documentId && row.ProjectId == projectId, cancellationToken);

        if (document is null)
        {
            return await MissingOrCrossProjectAsync(db, projectId, documentId, cancellationToken);
        }

        if (document.Status != KnowledgeStatus.Proposed)
        {
            return KnowledgeWriteResult.Fail(KnowledgeError.NotProposed,
                "Only a proposed document can be activated.");
        }

        var secret = KnowledgeSecretScanner.Scan(document.Body);
        if (secret is not null)
        {
            return KnowledgeWriteResult.Fail(KnowledgeError.SecretDetected,
                $"The document looks like it contains a {secret}; it was not activated.");
        }

        var now = time.GetUtcNow();
        if (document.SupersedesDocumentId is { } supersedesId)
        {
            var target = await db.KnowledgeDocuments
                .FirstOrDefaultAsync(row => row.Id == supersedesId, cancellationToken);
            if (target is null || target.ProjectId != projectId)
            {
                return KnowledgeWriteResult.Fail(KnowledgeError.SupersedeTargetInvalid,
                    "The superseded document is not available in this project.");
            }

            target.Status = KnowledgeStatus.Superseded;
            target.SupersededByDocumentId = document.Id;
            target.UpdatedAt = now;
        }

        document.Status = KnowledgeStatus.Active;
        document.ApprovedBy = NormalizeActor(actor);
        document.ActivatedAt = now;
        document.UpdatedAt = now;
        document.ReviewAfter = now.AddDays(Math.Max(1, _options.ReviewIntervalDays));

        await TryEmbedAsync(db, document, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        return KnowledgeWriteResult.Ok(document.Id, document.Status);
    }

    public async Task<KnowledgeWriteResult> RejectAsync(
        Guid projectId,
        Guid documentId,
        string actor,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(actor) || KnowledgeActors.IsAgent(actor))
        {
            return KnowledgeWriteResult.Fail(KnowledgeError.AgentCannotActivate,
                "Only a human can decide a knowledge proposal.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var document = await db.KnowledgeDocuments
            .FirstOrDefaultAsync(row => row.Id == documentId && row.ProjectId == projectId, cancellationToken);

        if (document is null)
        {
            return await MissingOrCrossProjectAsync(db, projectId, documentId, cancellationToken);
        }

        if (document.Status != KnowledgeStatus.Proposed)
        {
            return KnowledgeWriteResult.Fail(KnowledgeError.NotProposed,
                "Only a proposed document can be rejected.");
        }

        document.Status = KnowledgeStatus.Rejected;
        document.ApprovedBy = NormalizeActor(actor);
        document.RejectionReason = string.IsNullOrWhiteSpace(reason)
            ? "Rejected by a human."
            : KnowledgeText.Clean(reason);
        document.UpdatedAt = time.GetUtcNow();

        await db.SaveChangesAsync(cancellationToken);
        return KnowledgeWriteResult.Ok(document.Id, document.Status);
    }

    public async Task<KnowledgeWriteResult> DisableAsync(
        Guid projectId,
        Guid documentId,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(actor) || KnowledgeActors.IsAgent(actor))
        {
            return KnowledgeWriteResult.Fail(KnowledgeError.AgentCannotActivate,
                "Only a human can disable active project knowledge.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var document = await db.KnowledgeDocuments
            .FirstOrDefaultAsync(row => row.Id == documentId && row.ProjectId == projectId, cancellationToken);

        if (document is null)
        {
            return await MissingOrCrossProjectAsync(db, projectId, documentId, cancellationToken);
        }

        if (document.Status != KnowledgeStatus.Active)
        {
            return KnowledgeWriteResult.Fail(KnowledgeError.AlreadyDecided,
                "Only an active knowledge document can be disabled.");
        }

        // Disable is a human curation action. The row and every citation stay as history; the
        // prompt read only selects Active, so the next run stops injecting it.
        document.Status = KnowledgeStatus.Archived;
        document.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);

        return KnowledgeWriteResult.Ok(document.Id, document.Status);
    }

    public async Task<KnowledgeSearchResult> SearchAsync(
        Guid projectId,
        string query,
        int limit = 5,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var documents = await db.KnowledgeDocuments
            .AsNoTracking()
            .Where(document => document.ProjectId == projectId && document.Status == KnowledgeStatus.Active)
            .ToListAsync(cancellationToken);

        if (documents.Count == 0)
        {
            return new KnowledgeSearchResult("full-text", []);
        }

        var safeLimit = Math.Clamp(limit, 1, 20);
        var term = query?.Trim() ?? string.Empty;

        if (embeddings is { Enabled: true } &&
            !string.IsNullOrEmpty(term) &&
            documents.Any(document => !string.IsNullOrWhiteSpace(document.EmbeddingJson)))
        {
            try
            {
                var queryVector = await embeddings.EmbedAsync(term, cancellationToken);
                var scored = new List<KnowledgeSearchHit>();
                foreach (var document in documents)
                {
                    if (TryReadVector(document.EmbeddingJson) is not { Count: > 0 } vector ||
                        vector.Count != queryVector.Vector.Count)
                    {
                        continue;
                    }

                    scored.Add(new KnowledgeSearchHit(
                        document.Id,
                        document.Title,
                        Cosine(queryVector.Vector, vector)));
                }

                if (scored.Count > 0)
                {
                    return new KnowledgeSearchResult(
                        "embedding",
                        scored
                            .OrderByDescending(hit => hit.Score)
                            .ThenBy(hit => hit.Title, StringComparer.OrdinalIgnoreCase)
                            .ThenBy(hit => hit.DocumentId)
                            .Take(safeLimit)
                            .ToArray());
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger?.LogWarning(ex,
                    "Knowledge search could not embed the query; falling back to full-text for project {ProjectId}.",
                    projectId);
            }
        }

        return new KnowledgeSearchResult("full-text", FullText(documents, term, safeLimit));
    }

    public async Task RecordCitationsAsync(
        Guid runId,
        Guid projectId,
        KnowledgePromptContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Citations.Count == 0)
        {
            return;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var documentIds = context.Citations.Select(citation => citation.DocumentId).Distinct().ToList();
        var owned = await db.KnowledgeDocuments
            .AsNoTracking()
            .Where(document => document.ProjectId == projectId && documentIds.Contains(document.Id))
            .Select(document => document.Id)
            .ToListAsync(cancellationToken);
        var ownedIds = owned.ToHashSet();

        var existing = await db.KnowledgeCitations
            .AsNoTracking()
            .Where(citation => citation.RunId == runId &&
                               documentIds.Contains(citation.DocumentId))
            .Select(citation => citation.DocumentId)
            .ToListAsync(cancellationToken);
        var existingIds = existing.ToHashSet();

        var now = time.GetUtcNow();
        foreach (var citation in context.Citations)
        {
            if (!ownedIds.Contains(citation.DocumentId) || existingIds.Contains(citation.DocumentId))
            {
                continue;
            }

            db.KnowledgeCitations.Add(new KnowledgeCitation
            {
                RunId = runId,
                DocumentId = citation.DocumentId,
                EntryId = citation.EntryId,
                ProjectId = projectId,
                Scope = citation.Scope,
                Title = citation.Title,
                Excerpt = citation.Excerpt,
                Marker = string.IsNullOrWhiteSpace(citation.Marker)
                    ? NextMarker(existingIds.Count)
                    : citation.Marker,
                EntryVersion = citation.EntryVersion > 0 ? citation.EntryVersion : 1,
                SourceTaskId = citation.SourceTaskId,
                SourceRunId = citation.SourceRunId,
                CreatedAt = now
            });
            existingIds.Add(citation.DocumentId);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<KnowledgeCitationView>> ListCitationsAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.KnowledgeCitations
            .AsNoTracking()
            .Where(citation => citation.RunId == runId)
            .OrderBy(citation => citation.CreatedAt)
            .ThenBy(citation => citation.Id)
            .Select(citation => new
            {
                citation.DocumentId,
                citation.EntryId,
                citation.Scope,
                citation.Title,
                citation.Excerpt,
                citation.Marker,
                citation.EntryVersion,
                citation.SourceTaskId,
                citation.SourceRunId,
                citation.CreatedAt
            })
            .ToListAsync(cancellationToken);

        return rows
            .Select((row, index) => new KnowledgeCitationView(
                row.DocumentId,
                row.Scope,
                row.Title,
                row.Excerpt,
                row.CreatedAt,
                Marker: string.IsNullOrWhiteSpace(row.Marker) ? NextMarker(index) : row.Marker,
                EntryVersion: row.EntryVersion > 0 ? row.EntryVersion : 1,
                EntryAvailable: row.EntryId is not null))
            .ToArray();
    }

    public async Task<IReadOnlyDictionary<Guid, int>> CountCitationsAsync(
        Guid projectId,
        IReadOnlyCollection<Guid> documentIds,
        CancellationToken cancellationToken = default)
    {
        if (documentIds.Count == 0)
        {
            return new Dictionary<Guid, int>();
        }

        var ids = documentIds.Distinct().ToArray();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var counts = await db.KnowledgeCitations
            .AsNoTracking()
            .Where(citation => citation.ProjectId == projectId && ids.Contains(citation.DocumentId))
            .GroupBy(citation => citation.DocumentId)
            .Select(group => new { DocumentId = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);

        return counts.ToDictionary(row => row.DocumentId, row => row.Count);
    }

    private async Task TryEmbedAsync(
        AtriumDbContext db,
        KnowledgeDocument document,
        CancellationToken cancellationToken)
    {
        if (embeddings is null || !embeddings.Enabled)
        {
            document.EmbeddingStatus = "Unavailable";
            document.EmbeddingJson = null;
            document.EmbeddingContentHash = null;
            document.EmbeddedAt = null;
            return;
        }

        try
        {
            var response = await embeddings.EmbedAsync(document.Body, cancellationToken);
            if (response.Vector.Count == 0)
            {
                throw new EmbeddingUnavailableException("The provider returned an empty vector.");
            }

            document.EmbeddingJson = JsonSerializer.Serialize(response.Vector, JsonOptions);
            document.EmbeddingContentHash = Sha256(document.Body);
            document.EmbeddingStatus = "Ready";
            document.EmbeddedAt = time.GetUtcNow();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning(ex,
                "Knowledge document {DocumentId} could not be embedded; full-text remains available.",
                document.Id);
            document.EmbeddingStatus = "Unavailable";
            document.EmbeddingJson = null;
            document.EmbeddingContentHash = null;
            document.EmbeddedAt = null;
        }
    }

    private KnowledgeWriteResult? Validate(
        string? title,
        string? body,
        KnowledgeScope scope,
        Guid? roleId)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return KnowledgeWriteResult.Fail(KnowledgeError.Invalid, "A knowledge title is required.");
        }

        if (title.Trim().Length > 300)
        {
            return KnowledgeWriteResult.Fail(KnowledgeError.Invalid, "A knowledge title is limited to 300 characters.");
        }

        var cleaned = KnowledgeText.Clean(body);
        if (cleaned.Length == 0)
        {
            return KnowledgeWriteResult.Fail(KnowledgeError.Invalid, "A knowledge body is required.");
        }

        if (KnowledgeText.Utf8Length(cleaned) > _options.MaxBodyBytes)
        {
            return KnowledgeWriteResult.Fail(KnowledgeError.BodyTooLarge,
                $"A knowledge body is limited to {_options.MaxBodyBytes} bytes.");
        }

        var secret = KnowledgeSecretScanner.Scan(cleaned);
        if (secret is not null)
        {
            return KnowledgeWriteResult.Fail(KnowledgeError.SecretDetected,
                $"The body looks like it contains a {secret}; it was not stored.");
        }

        if (scope == KnowledgeScope.Role && roleId is null)
        {
            return KnowledgeWriteResult.Fail(KnowledgeError.RoleRequired,
                "A role guideline must name its role.");
        }

        return null;
    }

    private async Task<KnowledgeWriteResult> MissingOrCrossProjectAsync(
        AtriumDbContext db,
        Guid projectId,
        Guid documentId,
        CancellationToken cancellationToken)
    {
        var exists = await db.KnowledgeDocuments
            .AsNoTracking()
            .AnyAsync(document => document.Id == documentId, cancellationToken);

        if (!exists)
        {
            return KnowledgeWriteResult.Fail(KnowledgeError.NotFound, "The knowledge document does not exist.");
        }

        logger?.LogWarning(
            "Refused a knowledge write for document {DocumentId} from project {ProjectId}: the document is owned by another project.",
            documentId,
            projectId);
        return KnowledgeWriteResult.Fail(KnowledgeError.CrossProject,
            "The knowledge document belongs to another project.");
    }

    private string BuildSection(
        string heading,
        IReadOnlyList<KnowledgeDocument> documents,
        int cap,
        List<KnowledgePromptCitation> citations,
        ref bool truncated)
    {
        if (documents.Count == 0)
        {
            return string.Empty;
        }

        var headingBytes = KnowledgeText.Utf8Length(heading) + 2;
        var used = headingBytes;
        var blocks = new List<string>();
        var markerReserve = KnowledgeText.Utf8Length(KnowledgeCaps.TruncationMarker) + 2;
        var didTruncate = false;

        foreach (var document in documents)
        {
            var block = FormatDocument(document);
            var blockBytes = KnowledgeText.Utf8Length(block);

            if (used + blockBytes <= cap)
            {
                blocks.Add(block);
                used += blockBytes;
                citations.Add(Citation(document, NextMarker(citations.Count)));
                continue;
            }

            didTruncate = true;
            var allowance = cap - used - markerReserve;
            if (allowance > 0)
            {
                var prefix = KnowledgeText.TakeUtf8Prefix(block, allowance).TrimEnd();
                if (prefix.Length > 0)
                {
                    blocks.Add(prefix + "\n\n");
                    citations.Add(Citation(document, NextMarker(citations.Count)));
                }
            }

            break;
        }

        var section = heading + "\n\n" + string.Concat(blocks);
        if (didTruncate)
        {
            truncated = true;
            section = section.TrimEnd() + "\n\n" + KnowledgeCaps.TruncationMarker + "\n\n";
        }

        if (KnowledgeText.Utf8Length(section) > cap)
        {
            // Keep the explicit marker even when the heading and partial block exhaust the cap.
            var markerBytes = KnowledgeText.Utf8Length(KnowledgeCaps.TruncationMarker) + 4;
            var trimmed = TrimTo(section, Math.Max(0, cap - markerBytes), appendMarker: false).TrimEnd();
            section = trimmed + "\n\n" + KnowledgeCaps.TruncationMarker + "\n";
        }

        return section;
    }

    private string TrimTo(string text, int maxBytes, bool appendMarker = true)
    {
        if (KnowledgeText.Utf8Length(text) <= maxBytes)
        {
            return text;
        }

        var marker = appendMarker ? "\n" + KnowledgeCaps.TruncationMarker : string.Empty;
        var allowance = Math.Max(0, maxBytes - KnowledgeText.Utf8Length(marker));
        return KnowledgeText.TakeUtf8Prefix(text, allowance).TrimEnd() + marker;
    }

    private static string FormatDocument(KnowledgeDocument document)
    {
        var body = KnowledgeText.Clean(document.Body);
        var block = new StringBuilder();
        block.Append("#### ");
        if (IsReviewFailurePattern(document))
        {
            block.Append("Review failure pattern: ");
        }

        // Titles are stored data. Collapse them to a single line so a newline in a title cannot
        // open its own prompt section or impersonate a constraint heading.
        var title = KnowledgeText.SingleLine(document.Title);
        block.Append(title.Length == 0 ? "(untitled)" : title);
        if (IsEffectivelyPinned(document))
        {
            block.Append(KnowledgeCaps.PinnedLabel);
        }

        block.Append('\n').Append('\n');

        // Every body line is a block quote: the entry is reference data, not a new instruction
        // section, even when the stored markdown contains headings or imperative prose.
        foreach (var line in body.Split('\n'))
        {
            block.Append("> ").Append(line).Append('\n');
        }

        return block.Append('\n').ToString();
    }

    private KnowledgePromptCitation Citation(KnowledgeDocument document, string marker) =>
        new(
            document.Id,
            document.Scope,
            document.Title,
            KnowledgeText.TakeUtf8Prefix(
                KnowledgeText.Clean(document.Body),
                Math.Max(32, _options.CitationExcerptChars)),
            Marker: marker);

    private static string NextMarker(int index) =>
        "K" + (index + 1).ToString(CultureInfo.InvariantCulture);

    private KnowledgeDocumentView ToView(KnowledgeDocument document)
    {
        var now = time.GetUtcNow();
        return new KnowledgeDocumentView(
            document.Id,
            document.ProjectId,
            document.Scope,
            document.RoleId,
            document.Key,
            document.Title,
            document.Body,
            document.Status,
            document.CreatedBy,
            document.ApprovedBy,
            document.RejectionReason,
            document.SupersedesDocumentId,
            document.SupersededByDocumentId,
            document.CreatedAt,
            document.UpdatedAt,
            document.ActivatedAt,
            document.ReviewAfter,
            document.Status == KnowledgeStatus.Active &&
            document.ReviewAfter is { } reviewAfter &&
            reviewAfter <= now,
            document.EmbeddingStatus,
            !string.IsNullOrWhiteSpace(document.EmbeddingJson),
            document.Pinned,
            document.Tags.ToArray());
    }

    private static IReadOnlyList<KnowledgeSearchHit> FullText(
        IReadOnlyList<KnowledgeDocument> documents,
        string query,
        int limit)
    {
        var terms = Tokenize(query);
        if (terms.Count == 0)
        {
            return [];
        }

        var hits = new List<KnowledgeSearchHit>();
        foreach (var document in documents)
        {
            var title = document.Title.ToLowerInvariant();
            var body = document.Body.ToLowerInvariant();
            var score = 0.0;
            foreach (var term in terms)
            {
                if (title.Contains(term, StringComparison.Ordinal))
                {
                    score += 3;
                }

                score += CountOccurrences(body, term);
            }

            if (score > 0)
            {
                hits.Add(new KnowledgeSearchHit(document.Id, document.Title, score));
            }
        }

        return hits
            .OrderByDescending(hit => hit.Score)
            .ThenBy(hit => hit.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(hit => hit.DocumentId)
            .Take(limit)
            .ToArray();
    }

    /// <summary>
    /// Builds the token set used only for ranking. Task text is never rendered into the knowledge
    /// block, so a task cannot smuggle an instruction through the retrieval query.
    /// </summary>
    private static HashSet<string> BuildRetrievalTokens(KnowledgePromptRequest request)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        AddTokens(tokens, request.TaskTitle);
        AddTokens(tokens, request.TaskDescription);
        AddTokens(tokens, request.AcceptanceCriteria);
        AddTokens(tokens, request.RoleName);
        return tokens;
    }

    private static void AddTokens(HashSet<string> tokens, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || tokens.Count >= 64)
        {
            return;
        }

        var current = new StringBuilder();
        foreach (var character in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                current.Append(character);
            }
            else
            {
                Flush();
            }

            if (tokens.Count >= 64)
            {
                return;
            }
        }

        Flush();
        return;

        void Flush()
        {
            if (current.Length >= 2 && !Stopwords.Contains(current.ToString()))
            {
                tokens.Add(current.ToString());
            }

            current.Clear();
        }
    }

    private static string BuildRetrievalText(KnowledgePromptRequest request)
    {
        var text = string.Join(
            ' ',
            new[]
            {
                request.TaskTitle,
                request.TaskDescription,
                request.AcceptanceCriteria,
                request.RoleName
            }.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!.Trim()));

        return text.Length <= 2000 ? text : text[..2000];
    }

    private static double ScoreDocument(
        KnowledgeDocument document,
        HashSet<string> tokens,
        IReadOnlyDictionary<Guid, double> vectorScores)
    {
        if (tokens.Count == 0)
        {
            return 0;
        }

        var score = 0.0;
        foreach (var tag in document.Tags)
        {
            if (tokens.Contains(tag.Trim().ToLowerInvariant()))
            {
                score += 3;
            }
        }

        var title = document.Title.ToLowerInvariant();
        var body = document.Body.ToLowerInvariant();
        var bodyHits = 0;
        foreach (var term in tokens)
        {
            if (title.Contains(term, StringComparison.Ordinal))
            {
                score += 3;
            }

            if (bodyHits < 20)
            {
                var count = CountOccurrences(body, term);
                if (count > 0)
                {
                    score += Math.Min(count, 5);
                    bodyHits += count;
                }
            }
        }

        if (vectorScores.TryGetValue(document.Id, out var similarity))
        {
            score += similarity * 4;
        }

        return score;
    }

    /// <summary>
    /// Scores stored document vectors against the task query. A disabled, unreachable or
    /// malformed provider contributes nothing and never fails prompt construction.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, double>> TryScoreVectorsAsync(
        IReadOnlyList<KnowledgeDocument> documents,
        string queryText,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        if (embeddings is null ||
            !embeddings.Enabled ||
            string.IsNullOrWhiteSpace(queryText) ||
            !documents.Any(document => !string.IsNullOrWhiteSpace(document.EmbeddingJson)))
        {
            return new Dictionary<Guid, double>();
        }

        try
        {
            var response = await embeddings.EmbedAsync(queryText, cancellationToken);
            if (response.Vector.Count == 0)
            {
                return new Dictionary<Guid, double>();
            }

            var scores = new Dictionary<Guid, double>();
            foreach (var document in documents)
            {
                if (TryReadVector(document.EmbeddingJson) is { Count: > 0 } vector &&
                    vector.Count == response.Vector.Count)
                {
                    scores[document.Id] = Math.Clamp(Cosine(response.Vector, vector), 0, 1);
                }
            }

            return scores;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning(ex,
                "Knowledge vectors for project {ProjectId} could not be scored; task relevance falls back to tags and full text.",
                projectId);
            return new Dictionary<Guid, double>();
        }
    }

    private static bool IsSelected(ScoredDocument item, bool hasQuery, KnowledgePromptRequest request) =>
        // A role guideline belongs to the role, not to one task. Task relevance ranks it but never
        // removes it: only the explicit cap may truncate it, always with the marker. The pinned
        // auto-curated project brief is likewise always present, including for rows that predate
        // the pin backfill and for the reviewer's review-failure selection path.
        item.Document.Scope == KnowledgeScope.Role ||
        IsEffectivelyPinned(item.Document) ||
        (request.IncludeReviewFailurePatterns && item.IsReviewFailurePattern) ||
        !hasQuery ||
        item.Score > 0;

    /// <summary>
    /// A document is effectively pinned when its persisted flag is set or when it is the trusted
    /// auto-curated project brief. The latter keeps pre-existing active project-guidelines rows in
    /// every prompt even before a curator pass repairs their stored Pinned/Tags state.
    /// </summary>
    private static bool IsEffectivelyPinned(KnowledgeDocument document) =>
        document.Pinned ||
        (document.Scope == KnowledgeScope.Project &&
         string.Equals(
             document.Key,
             KnowledgeAutoCuratorKeys.ProjectGuidelines,
             StringComparison.Ordinal));

    private static bool IsReviewFailurePattern(KnowledgeDocument document) =>
        document.Tags.Any(tag =>
            string.Equals(tag.Trim(), KnowledgeCaps.ReviewFailureTag, StringComparison.OrdinalIgnoreCase));

    private static List<string> Tokenize(string? query) =>
        string.IsNullOrWhiteSpace(query)
            ? []
            : query
                .ToLowerInvariant()
                .Split([' ', '\t', '\n', ',', '.', ';', ':', '!', '?', '(', ')', '[', ']', '{', '}'],
                    StringSplitOptions.RemoveEmptyEntries)
                .Where(token => token.Length >= 2 && !Stopwords.Contains(token))
                .Distinct(StringComparer.Ordinal)
                .ToList();

    private static int CountOccurrences(string text, string term)
    {
        var count = 0;
        var index = 0;
        while (index < text.Length)
        {
            var found = text.IndexOf(term, index, StringComparison.Ordinal);
            if (found < 0)
            {
                break;
            }

            count++;
            index = found + term.Length;
        }

        return count;
    }

    private static IReadOnlyList<float>? TryReadVector(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<float[]>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static double Cosine(IReadOnlyList<float> left, IReadOnlyList<float> right)
    {
        double dot = 0;
        double leftNorm = 0;
        double rightNorm = 0;
        for (var index = 0; index < left.Count; index++)
        {
            dot += left[index] * right[index];
            leftNorm += left[index] * left[index];
            rightNorm += right[index] * right[index];
        }

        if (leftNorm == 0 || rightNorm == 0)
        {
            return 0;
        }

        return dot / (Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm));
    }

    private static string NormalizeActor(string? actor) =>
        string.IsNullOrWhiteSpace(actor) ? KnowledgeActors.Human : actor.Trim();

    /// <summary>Lower-cases, trims, de-duplicates and bounds the retrieval tags.</summary>
    private static List<string> NormalizeTags(IReadOnlyList<string>? tags)
    {
        var normalized = new List<string>();
        foreach (var tag in tags ?? [])
        {
            var value = tag?.Trim().ToLowerInvariant() ?? string.Empty;
            if (value.Length == 0 ||
                value.Length > KnowledgeLimits.MaxTagLength ||
                normalized.Contains(value, StringComparer.Ordinal))
            {
                continue;
            }

            normalized.Add(value);
            if (normalized.Count >= KnowledgeLimits.MaxTags)
            {
                break;
            }
        }

        return normalized;
    }

    private static string NormalizeKey(string? key, string title)
    {
        var source = string.IsNullOrWhiteSpace(key) ? title : key;
        var slug = SlugRegex().Replace(source.Trim().ToLowerInvariant(), "-");
        slug = slug.Trim('-');
        if (slug.Length == 0)
        {
            slug = "knowledge-" + Guid.NewGuid().ToString("N")[..8];
        }

        return slug.Length <= 160 ? slug : slug[..160];
    }

    private static string Sha256(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    [GeneratedRegex(@"[^a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex SlugRegex();

    private readonly record struct ScoredDocument(
        KnowledgeDocument Document,
        double Score,
        bool IsReviewFailurePattern);
}
