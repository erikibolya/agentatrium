using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Infrastructure.Knowledge;

/// <summary>
/// EF Core implementation of the knowledge curation service. Every query starts from the supplied
/// project id, so a caller can never observe or mutate another project's entries. The service owns
/// the lifecycle rules: proposed rows are invisible to injection reads, approvals are hybrid by
/// scope, and version/audit rows are append-only.
/// </summary>
public sealed class KnowledgeCurationService(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider timeProvider,
    IEmbeddingClient? embeddings = null,
    ILogger<KnowledgeCurationService>? logger = null) : IKnowledgeCurationService
{
    private const float SearchTitleSimilarityThreshold = 0.3f;

    public async Task<KnowledgeProposeResult> ProposeAsync(
        KnowledgeProposeRequest request,
        CancellationToken cancellationToken = default)
    {
        ValidateScope(request.Scope, request.RoleId);

        var title = ValidateTitle(request.Title);
        var normalizedTitle = KnowledgeContent.NormalizeTitle(title);
        var body = KnowledgeContent.SanitizeMarkdown(request.Body);
        var tags = KnowledgeContent.NormalizeTags(request.Tags);
        EnsureBodyAndSafety(title, body, tags);
        var contentHash = KnowledgeContent.ComputeHash(normalizedTitle, body, tags);

        var actor = request.Actor ?? throw new KnowledgeValidationException("An actor is required.");
        var now = timeProvider.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await EnsureProjectAsync(db, request.ProjectId, cancellationToken);
        await EnsureProjectWriteAccessAsync(db, request.ProjectId, actor, cancellationToken);
        await EnsureRoleExistsAsync(db, request.Scope, request.RoleId, cancellationToken);

        var duplicate = request.RevisionOfEntryId is { } revisionOfId
            ? await LoadRevisionTargetAsync(db, request, revisionOfId, cancellationToken)
            : await FindDuplicateAsync(
                db,
                request.ProjectId,
                request.Scope,
                request.RoleId,
                normalizedTitle,
                excludeEntryId: null,
                cancellationToken);

        if (request.RevisionOfEntryId is null &&
            duplicate is not null &&
            duplicate.Status == KnowledgeStatus.Proposed &&
            string.Equals(duplicate.NormalizedTitle, normalizedTitle, StringComparison.Ordinal) &&
            string.Equals(duplicate.ContentHash, contentHash, StringComparison.Ordinal))
        {
            // A retried or repeated identical proposal is idempotent; no second proposed row.
            // When the title matches but the content changed, a new revision proposal is created
            // below so the new body and tags are not silently discarded.
            return new KnowledgeProposeResult(
                await LoadHistoryTreeAsync(db, duplicate.Id, cancellationToken),
                IsRevisionProposal: true,
                duplicate.Id);
        }

        var entry = new KnowledgeEntry
        {
            ProjectId = request.ProjectId,
            Scope = request.Scope,
            RoleId = request.Scope == KnowledgeScope.Role ? request.RoleId : null,
            Title = title,
            NormalizedTitle = normalizedTitle,
            Body = body,
            Tags = tags,
            Status = KnowledgeStatus.Proposed,
            Pinned = request.Pinned,
            SourceKind = request.SourceKind,
            SourceTaskId = request.SourceTaskId,
            SourceRunId = request.SourceRunId,
            Author = actor.Name.Trim(),
            AuthorAccountId = actor.AccountId,
            CreatedAt = now,
            UpdatedAt = now,
            ReviewAfter = request.ReviewAfter,
            RevisionOfEntryId = duplicate?.Id,
            ContentHash = contentHash,
            Version = 1
        };

        db.KnowledgeEntries.Add(entry);
        AppendVersion(db, entry, KnowledgeVersionKind.Created, actor.Name, now);
        AppendAudit(
            db,
            entry,
            duplicate is null ? KnowledgeAuditAction.Proposed : KnowledgeAuditAction.RevisionProposed,
            actor,
            now,
            duplicate is null ? null : $"Revision of {duplicate.Id}",
            duplicate?.Id);

        await db.SaveChangesAsync(cancellationToken);

        var saved = await LoadHistoryTreeAsync(db, entry.Id, cancellationToken);
        return new KnowledgeProposeResult(saved, duplicate is not null, duplicate?.Id);
    }

    public async Task<KnowledgeEntry> EditAsync(
        KnowledgeEditRequest request,
        CancellationToken cancellationToken = default)
    {
        var title = ValidateTitle(request.Title);
        var normalizedTitle = KnowledgeContent.NormalizeTitle(title);
        var body = KnowledgeContent.SanitizeMarkdown(request.Body);
        var tags = KnowledgeContent.NormalizeTags(request.Tags);
        EnsureBodyAndSafety(title, body, tags);

        var actor = request.Actor ?? throw new KnowledgeValidationException("An actor is required.");
        var now = timeProvider.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var entry = await LoadEntryAsync(db, request.ProjectId, request.EntryId, cancellationToken);
        await EnsureProjectWriteAccessAsync(db, request.ProjectId, actor, cancellationToken);

        if (entry.Status is KnowledgeStatus.Archived or KnowledgeStatus.Superseded)
        {
            throw new KnowledgeConflictException(
                $"A {entry.Status} knowledge entry cannot be edited.");
        }

        // Role scope is unique by project and role, not by title: editing the pending revision of
        // the role's one entry is allowed. An edit proposal keeps the entry identity its approval
        // will supersede, so it is not checked against the live row's title either.
        if (entry.Scope == KnowledgeScope.Project && entry.RevisionOfEntryId is null)
        {
            var duplicate = await FindDuplicateAsync(
                db,
                request.ProjectId,
                entry.Scope,
                entry.RoleId,
                normalizedTitle,
                excludeEntryId: entry.Id,
                cancellationToken);
            if (duplicate is not null)
            {
                throw new KnowledgeConflictException(
                    $"The title conflicts with knowledge entry {duplicate.Id}; propose a revision instead.");
            }
        }

        var newContentHash = KnowledgeContent.ComputeHash(normalizedTitle, body, tags);
        var contentChanged = !string.Equals(entry.ContentHash, newContentHash, StringComparison.Ordinal);

        entry.Title = title;
        entry.NormalizedTitle = normalizedTitle;
        entry.Body = body;
        entry.Tags = tags;
        entry.ReviewAfter = request.ReviewAfter;
        entry.UpdatedAt = now;
        entry.ContentHash = newContentHash;
        entry.Version += 1;

        if (contentChanged)
        {
            // Drop the old vector in the same transaction as the new body. If the process stops
            // before the post-commit embedding follow-up runs, retrieval sees no vector for this
            // entry and uses full text instead of scoring the old vector against the new content.
            entry.EmbeddingVector = null;
            entry.EmbeddingModel = null;
            entry.EmbeddingStatus = "NotRequested";
            entry.EmbeddingFailure = null;
            entry.EmbeddingError = null;
            entry.EmbeddedAt = null;
        }

        AppendVersion(db, entry, KnowledgeVersionKind.Edited, actor.Name, now);
        AppendAudit(db, entry, KnowledgeAuditAction.Edited, actor, now);

        await db.SaveChangesAsync(cancellationToken);

        // Only an active entry is retrievable, and only changed content invalidates its vector.
        // An unchanged edit keeps the existing vector and does not call the provider again. The
        // refresh runs after the edit is durable, so a slow provider can neither delay nor undo it.
        if (entry.Status == KnowledgeStatus.Active && contentChanged)
        {
            await TryEmbedPersistedAsync(request.ProjectId, entry.Id, cancellationToken);
        }

        return await LoadHistoryTreeAsync(db, entry.Id, cancellationToken);
    }

    public async Task<KnowledgeEntry> ApproveAsync(
        Guid projectId,
        Guid entryId,
        KnowledgeActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var now = timeProvider.GetUtcNow();

        // The supersede and activate steps use two saves inside one transaction. The first save
        // frees the active role/title uniqueness slot before the replacement becomes active, and
        // a failure after the first save rolls the supersede back.
        var activated = false;
        await using var strategyDb = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyDb.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async ct =>
        {
            activated = false;
            await using var db = await factory.CreateDbContextAsync(ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            var entry = await LoadEntryAsync(db, projectId, entryId, ct);
            if (entry.Status == KnowledgeStatus.Active)
            {
                // Repeating an approval is idempotent. It must not call the provider again or
                // replace an already-stored vector with a failure condition.
                await transaction.RollbackAsync(ct);
                return;
            }

            if (entry.Status != KnowledgeStatus.Proposed)
            {
                throw new KnowledgeConflictException(
                    $"Only a proposed knowledge entry can be approved; it is {entry.Status}.");
            }

            await EnsureCanDecideAsync(db, entry, actor, ct);

            // Approving a revision replaces the original active row without deleting it.
            var superseded = await FindActiveConflictAsync(db, entry, ct);
            if (superseded is not null)
            {
                SupersedeRow(db, superseded, entry, actor, now, "Replaced by approved revision");
                await db.SaveChangesAsync(ct);
            }

            entry.Status = KnowledgeStatus.Active;
            entry.ApprovedBy = actor.Name.Trim();
            entry.ApprovedAt = now;
            entry.UpdatedAt = now;
            entry.Version += 1;
            AppendVersion(db, entry, KnowledgeVersionKind.Approved, actor.Name, now);
            AppendAudit(db, entry, KnowledgeAuditAction.Approved, actor, now, relatedEntryId: superseded?.Id);

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            activated = true;
        }, cancellationToken);

        // Activation is durable before the provider is called. A slow or unavailable embedding
        // host must never hold the approval transaction open or roll the approval back; the
        // follow-up records the typed condition on the active row instead. Only the transition
        // from Proposed to Active embeds; an already-active row is left exactly as it was.
        if (activated)
        {
            await TryEmbedPersistedAsync(projectId, entryId, cancellationToken);
        }

        await using var resultDb = await factory.CreateDbContextAsync(cancellationToken);
        return await LoadHistoryTreeAsync(resultDb, entryId, cancellationToken, projectId);
    }

    public async Task<KnowledgeEntry> RejectAsync(
        Guid projectId,
        Guid entryId,
        KnowledgeActor actor,
        string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var now = timeProvider.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var entry = await LoadEntryAsync(db, projectId, entryId, cancellationToken);

        if (entry.Status != KnowledgeStatus.Proposed)
        {
            throw new KnowledgeConflictException(
                $"Only a proposed knowledge entry can be rejected; it is {entry.Status}.");
        }

        await EnsureCanDecideAsync(db, entry, actor, cancellationToken);

        entry.Status = KnowledgeStatus.Archived;
        entry.UpdatedAt = now;
        entry.Version += 1;
        AppendVersion(db, entry, KnowledgeVersionKind.Rejected, actor.Name, now);
        AppendAudit(db, entry, KnowledgeAuditAction.Rejected, actor, now, TruncateDetail(reason));

        await db.SaveChangesAsync(cancellationToken);
        return await LoadHistoryTreeAsync(db, entry.Id, cancellationToken);
    }

    public async Task<KnowledgeEntry> PinAsync(
        Guid projectId,
        Guid entryId,
        bool pinned,
        KnowledgeActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var now = timeProvider.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var entry = await LoadEntryAsync(db, projectId, entryId, cancellationToken);
        await EnsureProjectWriteAccessAsync(db, projectId, actor, cancellationToken);

        if (entry.Status is KnowledgeStatus.Archived or KnowledgeStatus.Superseded)
        {
            throw new KnowledgeConflictException(
                $"A {entry.Status} knowledge entry cannot be pinned.");
        }

        entry.Pinned = pinned;
        entry.UpdatedAt = now;
        AppendAudit(
            db,
            entry,
            pinned ? KnowledgeAuditAction.Pinned : KnowledgeAuditAction.Unpinned,
            actor,
            now);

        await db.SaveChangesAsync(cancellationToken);
        return await LoadHistoryTreeAsync(db, entry.Id, cancellationToken);
    }

    public async Task<KnowledgeEntry> ArchiveAsync(
        Guid projectId,
        Guid entryId,
        KnowledgeActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var now = timeProvider.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var entry = await LoadEntryAsync(db, projectId, entryId, cancellationToken);
        await EnsureProjectWriteAccessAsync(db, projectId, actor, cancellationToken);

        if (entry.Status == KnowledgeStatus.Archived)
        {
            return await LoadHistoryTreeAsync(db, entry.Id, cancellationToken);
        }

        entry.Status = KnowledgeStatus.Archived;
        entry.Pinned = false;
        entry.UpdatedAt = now;
        entry.Version += 1;
        AppendVersion(db, entry, KnowledgeVersionKind.Archived, actor.Name, now);
        AppendAudit(db, entry, KnowledgeAuditAction.Archived, actor, now);

        await db.SaveChangesAsync(cancellationToken);
        return await LoadHistoryTreeAsync(db, entry.Id, cancellationToken);
    }

    public async Task<KnowledgeEntry> RestoreAsync(
        Guid projectId,
        Guid entryId,
        KnowledgeActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var now = timeProvider.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var entry = await LoadEntryAsync(db, projectId, entryId, cancellationToken);
        await EnsureProjectWriteAccessAsync(db, projectId, actor, cancellationToken);

        if (entry.Status == KnowledgeStatus.Active)
        {
            return await LoadHistoryTreeAsync(db, entry.Id, cancellationToken);
        }

        if (entry.Status != KnowledgeStatus.Archived || entry.ApprovedAt is null)
        {
            throw new KnowledgeConflictException(
                "Only an archived approved entry can be restored.");
        }

        entry.Status = KnowledgeStatus.Active;
        entry.UpdatedAt = now;
        entry.Version += 1;
        AppendVersion(db, entry, KnowledgeVersionKind.Restored, actor.Name, now);
        AppendAudit(db, entry, KnowledgeAuditAction.Restored, actor, now);

        await db.SaveChangesAsync(cancellationToken);
        return await LoadHistoryTreeAsync(db, entry.Id, cancellationToken);
    }

    public async Task<KnowledgeEntry> ConfirmReviewAsync(
        Guid projectId,
        Guid entryId,
        DateTimeOffset? reviewAfter,
        string? note,
        KnowledgeActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var now = timeProvider.GetUtcNow();

        if (reviewAfter is { } due && due < new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero))
        {
            throw new KnowledgeValidationException(
                "The next review date must be today or later.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var entry = await LoadEntryAsync(db, projectId, entryId, cancellationToken);
        await EnsureProjectWriteAccessAsync(db, projectId, actor, cancellationToken);

        if (entry.Status != KnowledgeStatus.Active)
        {
            throw new KnowledgeConflictException(
                "Only an approved entry can be reviewed.");
        }

        entry.ReviewAfter = reviewAfter;
        entry.UpdatedAt = now;
        AppendAudit(db, entry, KnowledgeAuditAction.ReviewConfirmed, actor, now, TruncateDetail(note));

        await db.SaveChangesAsync(cancellationToken);
        return await LoadHistoryTreeAsync(db, entry.Id, cancellationToken);
    }

    public async Task<KnowledgeEntry> SupersedeAsync(        Guid projectId,
        Guid entryId,
        Guid replacementEntryId,
        KnowledgeActor actor,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var now = timeProvider.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var entry = await LoadEntryAsync(db, projectId, entryId, cancellationToken);
        await EnsureProjectWriteAccessAsync(db, projectId, actor, cancellationToken);

        if (entryId == replacementEntryId)
        {
            throw new KnowledgeValidationException("A knowledge entry cannot supersede itself.");
        }

        var replacement = await LoadEntryAsync(db, projectId, replacementEntryId, cancellationToken);
        if (replacement.Status != KnowledgeStatus.Active)
        {
            throw new KnowledgeConflictException(
                $"A knowledge entry can only be superseded by an active entry; the replacement is {replacement.Status}.");
        }

        if (entry.Status == KnowledgeStatus.Superseded && entry.SupersededById == replacement.Id)
        {
            return await LoadHistoryTreeAsync(db, entry.Id, cancellationToken);
        }

        SupersedeRow(
            db,
            entry,
            replacement,
            actor,
            now,
            string.IsNullOrWhiteSpace(reason)
                ? $"Superseded by {replacement.Id}"
                : $"Superseded by {replacement.Id}: {reason.Trim()}");
        await db.SaveChangesAsync(cancellationToken);
        return await LoadHistoryTreeAsync(db, entry.Id, cancellationToken);
    }

    public async Task<KnowledgeHistory> GetHistoryAsync(
        Guid projectId,
        Guid entryId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var entry = await LoadHistoryTreeAsync(db, entryId, cancellationToken, projectId);
        return new KnowledgeHistory(entry, entry.Versions, entry.Audits);
    }

    public async Task<KnowledgeEntry?> GetAsync(
        Guid projectId,
        Guid entryId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.KnowledgeEntries
            .AsNoTracking()
            .Include(x => x.Versions)
            .Include(x => x.Audits)
            .SingleOrDefaultAsync(
                x => x.ProjectId == projectId && x.Id == entryId,
                cancellationToken);
    }

    public async Task<KnowledgeEntry?> GetActiveAsync(
        Guid projectId,
        Guid entryId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await ActiveQuery(db, projectId)
            .Where(x => x.Id == entryId)
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<KnowledgeEntry>> ListActiveAsync(
        Guid projectId,
        KnowledgeScope? scope = null,
        Guid? roleId = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var query = ActiveQuery(db, projectId);
        if (scope is { } selectedScope)
        {
            query = query.Where(x => x.Scope == selectedScope);
        }

        if (roleId is { } selectedRole)
        {
            query = query.Where(x => x.RoleId == selectedRole);
        }

        return await query
            .OrderByDescending(x => x.Pinned)
            .ThenByDescending(x => x.UpdatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<KnowledgeEntry>> ListProposedAsync(
        Guid projectId,
        KnowledgeScope? scope = null,
        Guid? roleId = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var query = db.KnowledgeEntries
            .AsNoTracking()
            .Where(x => x.ProjectId == projectId && x.Status == KnowledgeStatus.Proposed);

        if (scope is { } selectedScope)
        {
            query = query.Where(x => x.Scope == selectedScope);
        }

        if (roleId is { } selectedRole)
        {
            query = query.Where(x => x.RoleId == selectedRole);
        }

        return await query
            .OrderByDescending(x => x.UpdatedAt)
            .ThenByDescending(x => x.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<KnowledgeEntry>> SearchAsync(
        KnowledgeSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var limit = Math.Clamp(request.Limit, 1, 200);
        var query = request.Query?.Trim();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(query))
        {
            var listed = ActiveQuery(db, request.ProjectId);
            if (request.Scope is { } scope)
            {
                listed = listed.Where(x => x.Scope == scope);
            }

            if (request.RoleId is { } roleId)
            {
                listed = listed.Where(x => x.RoleId == roleId);
            }

            return await listed
                .OrderByDescending(x => x.Pinned)
                .ThenByDescending(x => x.UpdatedAt)
                .Take(limit)
                .ToListAsync(cancellationToken);
        }

        var trigram = await TrigramAvailableAsync(db, cancellationToken);
        var ids = await SearchIdsAsync(
            db,
            request.ProjectId,
            query,
            request.Scope,
            request.RoleId,
            limit,
            trigram,
            cancellationToken);

        if (ids.Count == 0)
        {
            return [];
        }

        var entries = await ActiveQuery(db, request.ProjectId)
            .Where(x => ids.Contains(x.Id))
            .ToListAsync(cancellationToken);
        var byId = entries.ToDictionary(x => x.Id);
        return ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
    }

    private static IQueryable<KnowledgeEntry> ActiveQuery(AtriumDbContext db, Guid projectId) =>
        db.KnowledgeEntries
            .AsNoTracking()
            .Where(x => x.ProjectId == projectId && x.Status == KnowledgeStatus.Active);

    private async Task<List<Guid>> SearchIdsAsync(
        AtriumDbContext db,
        Guid projectId,
        string query,
        KnowledgeScope? scope,
        Guid? roleId,
        int limit,
        bool trigram,
        CancellationToken cancellationToken)
    {
        var scopeText = scope?.ToString();
        var roleText = roleId;

        if (trigram)
        {
            return await db.Database.SqlQuery<Guid>($"""
                SELECT "Id" AS "Value"
                FROM "KnowledgeEntries"
                WHERE "ProjectId" = {projectId}
                  AND "Status" = 'Active'
                  AND ({scopeText}::text IS NULL OR "Scope" = {scopeText})
                  AND ({roleText}::uuid IS NULL OR "RoleId" = {roleText})
                  AND (
                      "SearchVector" @@ websearch_to_tsquery('simple', {query})
                      OR "NormalizedTitle" ILIKE '%' || {query} || '%'
                      OR similarity("NormalizedTitle", {query}) >= {SearchTitleSimilarityThreshold})
                ORDER BY "Pinned" DESC,
                         ts_rank("SearchVector", websearch_to_tsquery('simple', {query})) DESC,
                         "UpdatedAt" DESC
                LIMIT {limit}
                """).ToListAsync(cancellationToken);
        }

        return await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value"
            FROM "KnowledgeEntries"
            WHERE "ProjectId" = {projectId}
              AND "Status" = 'Active'
              AND ({scopeText}::text IS NULL OR "Scope" = {scopeText})
              AND ({roleText}::uuid IS NULL OR "RoleId" = {roleText})
              AND (
                  "SearchVector" @@ websearch_to_tsquery('simple', {query})
                  OR "NormalizedTitle" ILIKE '%' || {query} || '%')
            ORDER BY "Pinned" DESC,
                     ts_rank("SearchVector", websearch_to_tsquery('simple', {query})) DESC,
                     "UpdatedAt" DESC
            LIMIT {limit}
            """).ToListAsync(cancellationToken);
    }

    private static async Task<KnowledgeEntry?> LoadRevisionTargetAsync(
        AtriumDbContext db,
        KnowledgeProposeRequest request,
        Guid revisionOfId,
        CancellationToken cancellationToken)
    {
        var target = await db.KnowledgeEntries
            .AsNoTracking()
            .SingleOrDefaultAsync(
                entry => entry.Id == revisionOfId && entry.ProjectId == request.ProjectId,
                cancellationToken)
            ?? throw new KnowledgeNotFoundException(
                $"Knowledge entry {revisionOfId} was not found in project {request.ProjectId}.");

        if (target.Status != KnowledgeStatus.Active)
        {
            throw new KnowledgeConflictException(
                "An edit proposal can only target an approved entry.");
        }

        if (target.Scope != request.Scope || target.RoleId != request.RoleId)
        {
            throw new KnowledgeValidationException(
                "An edit proposal must keep the entry scope and role.");
        }

        return target;
    }

    private async Task<KnowledgeEntry?> FindDuplicateAsync(
        AtriumDbContext db,
        Guid projectId,
        KnowledgeScope scope,
        Guid? roleId,
        string normalizedTitle,
        Guid? excludeEntryId,
        CancellationToken cancellationToken)
    {
        if (scope == KnowledgeScope.Role)
        {
            // Exactly one role entry may be active or pending for a project and role. Any
            // other proposal is a revision of that row, even when its title differs.
            return await db.KnowledgeEntries
                .AsNoTracking()
                .Where(x => x.ProjectId == projectId &&
                            x.Scope == KnowledgeScope.Role &&
                            x.RoleId == roleId &&
                            (x.Status == KnowledgeStatus.Active || x.Status == KnowledgeStatus.Proposed) &&
                            (excludeEntryId == null || x.Id != excludeEntryId))
                .OrderByDescending(x => x.Status == KnowledgeStatus.Active)
                .ThenByDescending(x => x.UpdatedAt)
                .FirstOrDefaultAsync(cancellationToken);
        }

        var exact = await db.KnowledgeEntries
            .AsNoTracking()
            .Where(x => x.ProjectId == projectId &&
                        x.Scope == KnowledgeScope.Project &&
                        (x.Status == KnowledgeStatus.Active || x.Status == KnowledgeStatus.Proposed) &&
                        x.NormalizedTitle == normalizedTitle &&
                        (excludeEntryId == null || x.Id != excludeEntryId))
            .OrderByDescending(x => x.Status == KnowledgeStatus.Active)
            .ThenByDescending(x => x.UpdatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (exact is not null)
        {
            return exact;
        }

        if (!await TrigramAvailableAsync(db, cancellationToken))
        {
            return null;
        }

        var ids = await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value"
            FROM "KnowledgeEntries"
            WHERE "ProjectId" = {projectId}
              AND "Scope" = 'Project'
              AND "Status" IN ('Active', 'Proposed')
              AND ({excludeEntryId}::uuid IS NULL OR "Id" <> {excludeEntryId})
              AND similarity("NormalizedTitle", {normalizedTitle}) >= {KnowledgeLimits.DuplicateTitleSimilarityThreshold}
            ORDER BY CASE WHEN "Status" = 'Active' THEN 0 ELSE 1 END, "UpdatedAt" DESC
            LIMIT 1
            """).ToListAsync(cancellationToken);

        return ids.Count == 0
            ? null
            : await db.KnowledgeEntries.AsNoTracking().SingleAsync(x => x.Id == ids[0], cancellationToken);
    }

    private async Task<KnowledgeEntry?> FindActiveConflictAsync(
        AtriumDbContext db,
        KnowledgeEntry entry,
        CancellationToken cancellationToken)
    {
        if (entry.RevisionOfEntryId is { } revisionOf)
        {
            var original = await db.KnowledgeEntries
                .Where(x => x.Id == revisionOf &&
                            x.ProjectId == entry.ProjectId &&
                            x.Status == KnowledgeStatus.Active)
                .SingleOrDefaultAsync(cancellationToken);
            if (original is not null)
            {
                return original;
            }
        }

        return await db.KnowledgeEntries
            .Where(x => x.ProjectId == entry.ProjectId &&
                        x.Id != entry.Id &&
                        x.Status == KnowledgeStatus.Active &&
                        x.Scope == entry.Scope &&
                        (entry.Scope == KnowledgeScope.Role
                            ? x.RoleId == entry.RoleId
                            : x.NormalizedTitle == entry.NormalizedTitle))
            .OrderByDescending(x => x.UpdatedAt)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Embeds an already-active entry in its own context after the write committed. Any failure is
    /// logged and persisted as a typed condition; it can never fail the approval or the edit.
    /// </summary>
    private async Task TryEmbedPersistedAsync(
        Guid projectId,
        Guid entryId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var entry = await db.KnowledgeEntries.FirstOrDefaultAsync(
                row => row.Id == entryId && row.ProjectId == projectId,
                cancellationToken);
            if (entry is null || entry.Status != KnowledgeStatus.Active)
            {
                return;
            }

            await TryEmbedAsync(entry, cancellationToken);

            // Write the vector only while the row still carries the content hash that was
            // embedded. A concurrent edit that lands first keeps its own (newer) content and the
            // stale vector is discarded instead of being attached to the wrong body.
            var affected = await db.KnowledgeEntries
                .Where(row => row.Id == entryId &&
                              row.ProjectId == projectId &&
                              row.Status == KnowledgeStatus.Active &&
                              row.ContentHash == entry.ContentHash)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(row => row.EmbeddingVector, entry.EmbeddingVector)
                        .SetProperty(row => row.EmbeddingModel, entry.EmbeddingModel)
                        .SetProperty(row => row.EmbeddingStatus, entry.EmbeddingStatus)
                        .SetProperty(row => row.EmbeddingFailure, entry.EmbeddingFailure)
                        .SetProperty(row => row.EmbeddingError, entry.EmbeddingError)
                        .SetProperty(row => row.EmbeddedAt, entry.EmbeddedAt),
                    cancellationToken);
            if (affected == 0)
            {
                logger?.LogDebug(
                    "Knowledge entry {EntryId} changed while it was being embedded; the stale vector was discarded.",
                    entryId);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                ex,
                "Knowledge entry {EntryId} was saved but its embedding follow-up failed; retrieval falls back to full text.",
                entryId);
        }
    }

    private async Task<bool> TryEmbedAsync(
        KnowledgeEntry entry,
        CancellationToken cancellationToken)
    {
        if (embeddings is null)
        {
            ApplyEmbeddingFailure(
                entry,
                EmbeddingFailureKind.Disabled,
                "No embedding client is configured.");
            return false;
        }

        if (!embeddings.Enabled)
        {
            ApplyEmbeddingFailure(
                entry,
                EmbeddingFailureKind.Disabled,
                "The embedding provider is disabled.");
            return false;
        }

        var text = BuildEmbeddingText(entry);
        try
        {
            var result = await embeddings.EmbedAsync(text, cancellationToken);
            if (!result.Succeeded)
            {
                var failure = result.Failure ?? new EmbeddingFailure(
                    EmbeddingFailureKind.InvalidResponse,
                    "The embedding provider returned no result.");
                ApplyEmbeddingFailure(entry, failure.Kind, failure.Message);
                return false;
            }

            if (result.Vectors.Count != 1)
            {
                ApplyEmbeddingFailure(
                    entry,
                    EmbeddingFailureKind.InvalidResponse,
                    $"The embedding provider returned {result.Vectors.Count} vectors for one entry.");
                return false;
            }

            var vector = result.Vectors[0].ToArray();
            if (vector.Length == 0)
            {
                ApplyEmbeddingFailure(
                    entry,
                    EmbeddingFailureKind.InvalidResponse,
                    "The embedding provider returned an empty vector.");
                return false;
            }

            if (embeddings.Dimensions > 0 && vector.Length != embeddings.Dimensions)
            {
                ApplyEmbeddingFailure(
                    entry,
                    EmbeddingFailureKind.DimensionMismatch,
                    $"The embedding provider returned {vector.Length} dimensions; {embeddings.Dimensions} are configured.");
                return false;
            }

            entry.EmbeddingVector = vector;
            entry.EmbeddingModel = embeddings.Model;
            entry.EmbeddingStatus = "Ready";
            entry.EmbeddingFailure = null;
            entry.EmbeddingError = null;
            entry.EmbeddedAt = timeProvider.GetUtcNow();
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                ex,
                "Knowledge entry {EntryId} could not be embedded; the entry stays stored and retrieval falls back to full text.",
                entry.Id);
            ApplyEmbeddingFailure(
                entry,
                EmbeddingFailureKind.Unreachable,
                "The embedding provider failed: " + ex.Message);
            return false;
        }
    }

    private void ApplyEmbeddingFailure(
        KnowledgeEntry entry,
        EmbeddingFailureKind kind,
        string message)
    {
        entry.EmbeddingVector = null;
        entry.EmbeddingModel = null;
        entry.EmbeddedAt = null;
        entry.EmbeddingStatus = kind.ToString();
        entry.EmbeddingFailure = kind;
        entry.EmbeddingError = message;

        logger?.LogWarning(
            "Knowledge entry {EntryId} embedding is {Kind}: {Message}. The entry stays stored and retrieval falls back to full text.",
            entry.Id,
            kind,
            message);
    }

    private static string BuildEmbeddingText(KnowledgeEntry entry)
    {
        var tags = entry.Tags.Count == 0 ? string.Empty : "\n" + string.Join(", ", entry.Tags);
        return entry.Title + "\n\n" + entry.Body + tags;
    }

    private static void SupersedeRow(
        AtriumDbContext db,
        KnowledgeEntry superseded,
        KnowledgeEntry replacement,
        KnowledgeActor actor,
        DateTimeOffset now,
        string detail)
    {
        superseded.Status = KnowledgeStatus.Superseded;
        superseded.SupersededById = replacement.Id;
        superseded.UpdatedAt = now;
        superseded.Version += 1;
        AppendVersion(db, superseded, KnowledgeVersionKind.Superseded, actor.Name, now);
        AppendAudit(
            db,
            superseded,
            KnowledgeAuditAction.Superseded,
            actor,
            now,
            detail,
            replacement.Id);
    }

    private async Task EnsureCanDecideAsync(
        AtriumDbContext db,
        KnowledgeEntry entry,
        KnowledgeActor actor,
        CancellationToken cancellationToken)
    {
        var account = await ResolveAccountAsync(db, actor, cancellationToken);
        if (account is null)
        {
            throw new KnowledgeAccessDeniedException(
                "Knowledge approval requires an authenticated human account.");
        }

        if (entry.Scope == KnowledgeScope.Project && IsAuthor(entry, actor))
        {
            throw new KnowledgeAccessDeniedException(
                "The author of a project knowledge entry cannot approve or reject it.");
        }

        if (account.Role == AccountRole.Admin)
        {
            return;
        }

        if (entry.Scope == KnowledgeScope.Role)
        {
            var canReview = await db.ProjectMemberships
                .AsNoTracking()
                .AnyAsync(
                    membership => membership.ProjectId == entry.ProjectId &&
                                  membership.AccountId == account.Id &&
                                  membership.CanReview,
                    cancellationToken);
            if (canReview)
            {
                return;
            }

            throw new KnowledgeAccessDeniedException(
                "A role knowledge entry may only be approved by a review-capable project member or an administrator.");
        }

        var project = await db.Projects
            .AsNoTracking()
            .SingleAsync(project => project.Id == entry.ProjectId, cancellationToken);
        if (project.OwnerAccountId == account.Id)
        {
            return;
        }

        throw new KnowledgeAccessDeniedException(
            "A project knowledge entry may only be approved by a project owner or an administrator.");
    }

    private async Task EnsureProjectWriteAccessAsync(
        AtriumDbContext db,
        Guid projectId,
        KnowledgeActor actor,
        CancellationToken cancellationToken)
    {
        // A system/agent actor is an internal writer and has no membership row.
        if (actor.AccountId is null)
        {
            return;
        }

        var account = await ResolveAccountAsync(db, actor, cancellationToken);
        if (account is null)
        {
            throw new KnowledgeAccessDeniedException("The acting account does not exist.");
        }

        if (account.Role == AccountRole.Admin)
        {
            return;
        }

        var project = await db.Projects
            .AsNoTracking()
            .SingleAsync(project => project.Id == projectId, cancellationToken);
        if (project.OwnerAccountId == account.Id)
        {
            return;
        }

        var isMember = await db.ProjectMemberships
            .AsNoTracking()
            .AnyAsync(
                membership => membership.ProjectId == projectId && membership.AccountId == account.Id,
                cancellationToken);
        if (!isMember)
        {
            throw new KnowledgeAccessDeniedException(
                "The acting account is not a member of this project.");
        }
    }

    private static async Task<Account?> ResolveAccountAsync(
        AtriumDbContext db,
        KnowledgeActor actor,
        CancellationToken cancellationToken)
    {
        if (actor.AccountId is not { } accountId)
        {
            return null;
        }

        return await db.Accounts
            .AsNoTracking()
            .SingleOrDefaultAsync(account => account.Id == accountId, cancellationToken);
    }

    private static bool IsAuthor(KnowledgeEntry entry, KnowledgeActor actor)
    {
        if (entry.AuthorAccountId is { } authorId && actor.AccountId is { } actorId)
        {
            return authorId == actorId;
        }

        return string.Equals(entry.Author, actor.Name, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task EnsureProjectAsync(
        AtriumDbContext db,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        if (!await db.Projects.AsNoTracking().AnyAsync(project => project.Id == projectId, cancellationToken))
        {
            throw new KnowledgeNotFoundException($"Project {projectId} was not found.");
        }
    }

    private static async Task EnsureRoleExistsAsync(
        AtriumDbContext db,
        KnowledgeScope scope,
        Guid? roleId,
        CancellationToken cancellationToken)
    {
        if (scope != KnowledgeScope.Role || roleId is not { } id)
        {
            return;
        }

        if (!await db.Roles.AsNoTracking().AnyAsync(role => role.Id == id, cancellationToken))
        {
            throw new KnowledgeValidationException($"Role {id} was not found.");
        }
    }

    private static async Task<KnowledgeEntry> LoadEntryAsync(
        AtriumDbContext db,
        Guid projectId,
        Guid entryId,
        CancellationToken cancellationToken) =>
        await db.KnowledgeEntries.SingleOrDefaultAsync(
            entry => entry.ProjectId == projectId && entry.Id == entryId,
            cancellationToken)
        ?? throw new KnowledgeNotFoundException(
            $"Knowledge entry {entryId} was not found in project {projectId}.");

    private static async Task<KnowledgeEntry> LoadHistoryTreeAsync(
        AtriumDbContext db,
        Guid entryId,
        CancellationToken cancellationToken,
        Guid? projectId = null)
    {
        var entry = await db.KnowledgeEntries
            .AsNoTracking()
            .Include(x => x.Versions)
            .Include(x => x.Audits)
            .SingleOrDefaultAsync(
                x => x.Id == entryId && (projectId == null || x.ProjectId == projectId),
                cancellationToken);

        if (entry is null)
        {
            throw new KnowledgeNotFoundException($"Knowledge entry {entryId} was not found.");
        }

        entry.Versions = entry.Versions.OrderBy(x => x.Version).ToList();
        entry.Audits = entry.Audits.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToList();
        return entry;
    }

    private static async Task<bool> TrigramAvailableAsync(
        AtriumDbContext db,
        CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'pg_trgm') AS "Value"
            """).SingleAsync(cancellationToken);

    private static void AppendVersion(
        AtriumDbContext db,
        KnowledgeEntry entry,
        KnowledgeVersionKind kind,
        string author,
        DateTimeOffset now)
    {
        var version = new KnowledgeEntryVersion
        {
            Entry = entry,
            KnowledgeEntryId = entry.Id,
            Version = entry.Version,
            Kind = kind,
            Title = entry.Title,
            NormalizedTitle = entry.NormalizedTitle,
            Body = entry.Body,
            Tags = entry.Tags.ToList(),
            ContentHash = entry.ContentHash,
            Author = author.Trim(),
            CreatedAt = now
        };
        entry.Versions.Add(version);

        // A new child of an already tracked entry is not reliably discovered as Added when its
        // application-assigned uuid key is non-default; add it explicitly.
        db.KnowledgeEntryVersions.Add(version);
    }

    private static void AppendAudit(
        AtriumDbContext db,
        KnowledgeEntry entry,
        KnowledgeAuditAction action,
        KnowledgeActor actor,
        DateTimeOffset now,
        string? detail = null,
        Guid? relatedEntryId = null)
    {
        var audit = new KnowledgeEntryAudit
        {
            Entry = entry,
            KnowledgeEntryId = entry.Id,
            Action = action,
            Actor = actor.Name.Trim(),
            Detail = TruncateDetail(detail),
            RelatedEntryId = relatedEntryId,
            CreatedAt = now
        };
        entry.Audits.Add(audit);
        db.KnowledgeEntryAudits.Add(audit);
    }

    private static string? TruncateDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return null;
        }

        var trimmed = detail.Trim();
        return trimmed.Length <= KnowledgeLimits.MaxAuditDetailLength
            ? trimmed
            : trimmed[..KnowledgeLimits.MaxAuditDetailLength];
    }

    private static void ValidateScope(KnowledgeScope scope, Guid? roleId)
    {
        if (scope == KnowledgeScope.Role && roleId is null)
        {
            throw new KnowledgeValidationException("A role knowledge entry requires a role id.");
        }

        if (scope == KnowledgeScope.Project && roleId is not null)
        {
            throw new KnowledgeValidationException("A project knowledge entry cannot carry a role id.");
        }
    }

    private static string ValidateTitle(string title)
    {
        var trimmed = title?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new KnowledgeValidationException("A knowledge title is required.");
        }

        if (trimmed.Length > KnowledgeLimits.MaxTitleLength)
        {
            throw new KnowledgeValidationException(
                $"A knowledge title may not exceed {KnowledgeLimits.MaxTitleLength} characters.");
        }

        return trimmed;
    }

    private static void EnsureBodyAndSafety(string title, string body, IReadOnlyList<string> tags)
    {
        if (body.Length == 0)
        {
            throw new KnowledgeValidationException("A knowledge body is required.");
        }

        KnowledgeSecretScanner.EnsureSafe(title, body, string.Join('\n', tags));
    }
}
