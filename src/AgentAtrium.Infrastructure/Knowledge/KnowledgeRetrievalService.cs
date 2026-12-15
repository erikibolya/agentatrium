using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.Knowledge;

/// <summary>
/// Hybrid retrieval over curated knowledge entries. PostgreSQL full-text (generated tsvector) and
/// an optional portable vector are fused with reciprocal-rank fusion. The project id is a hard
/// filter on every query, so a caller can never see another project's rows. A failed embedding is
/// a typed condition on the result, never an exception and never a reason to drop full-text hits.
/// </summary>
public sealed class KnowledgeRetrievalService(
    IDbContextFactory<AtriumDbContext> factory,
    IEmbeddingClient? embeddings = null,
    ILogger<KnowledgeRetrievalService>? logger = null,
    IOptions<KnowledgeRetrievalOptions>? options = null) : IKnowledgeRetrievalService
{
    private const int FusionRankConstant = 60;
    private readonly KnowledgeRetrievalOptions _options = options?.Value ?? new KnowledgeRetrievalOptions();

    public async Task<KnowledgeRetrievalResult> SearchAsync(
        KnowledgeRetrievalRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var limit = Math.Clamp(request.Limit, 1, Math.Max(1, _options.MaxResults));
        var candidateLimit = Math.Clamp(Math.Max(_options.CandidateLimit, limit), 1, 500);
        var query = request.Query?.Trim() ?? string.Empty;
        var tags = KnowledgeContent.NormalizeTags(request.Tags);
        var tagJson = JsonSerializer.Serialize(tags);
        var scopeText = request.Scope?.ToString();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var fullTextIds = string.IsNullOrEmpty(query)
            ? await ListIdsAsync(
                db,
                request.ProjectId,
                scopeText,
                request.RoleId,
                tagJson,
                candidateLimit,
                cancellationToken)
            : await FullTextIdsAsync(
                db,
                request.ProjectId,
                scopeText,
                request.RoleId,
                tagJson,
                query,
                candidateLimit,
                cancellationToken);

        if (string.IsNullOrEmpty(query))
        {
            return await BuildListResultAsync(
                db,
                request.ProjectId,
                fullTextIds,
                limit,
                cancellationToken);
        }

        var vectorCandidates = new List<VectorCandidate>();
        EmbeddingFailure? condition = null;

        if (embeddings is null)
        {
            condition = new EmbeddingFailure(
                EmbeddingFailureKind.Disabled,
                "No embedding client is configured.");
        }
        else if (!embeddings.Enabled)
        {
            condition = new EmbeddingFailure(
                EmbeddingFailureKind.Disabled,
                "The embedding provider is disabled.");
        }
        else
        {
            EmbeddingResult? embedded = null;
            try
            {
                embedded = await embeddings.EmbedAsync(query, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                condition = new EmbeddingFailure(
                    EmbeddingFailureKind.Unreachable,
                    "The embedding provider failed: " + ex.Message);
                logger?.LogWarning(
                    ex,
                    "Knowledge retrieval is using full text for project {ProjectId} because the query embedding call threw.",
                    request.ProjectId);
            }

            if (embedded is null)
            {
                condition ??= new EmbeddingFailure(
                    EmbeddingFailureKind.InvalidResponse,
                    "The embedding provider returned no result.");
            }
            else if (!embedded.Succeeded)
            {
                condition = embedded.Failure ?? new EmbeddingFailure(
                    EmbeddingFailureKind.InvalidResponse,
                    "The embedding provider returned no result.");
                logger?.LogWarning(
                    "Knowledge retrieval is using full text for project {ProjectId} because the query could not be embedded ({Kind}): {Message}",
                    request.ProjectId,
                    condition.Kind,
                    condition.Message);
            }
            else if (embedded.Vectors.Count != 1 || embedded.Vectors[0].Count == 0)
            {
                condition = new EmbeddingFailure(
                    EmbeddingFailureKind.InvalidResponse,
                    "The embedding provider did not return exactly one non-empty query vector.");
            }
            else
            {
                var queryVector = embedded.Vectors[0];
                if (embeddings.Dimensions > 0 && queryVector.Count != embeddings.Dimensions)
                {
                    condition = new EmbeddingFailure(
                        EmbeddingFailureKind.DimensionMismatch,
                        $"The query vector has {queryVector.Count} dimensions; {embeddings.Dimensions} are configured.");
                }
                else
                {
                    (vectorCandidates, condition) = await LoadVectorCandidatesAsync(
                        db,
                        request.ProjectId,
                        scopeText,
                        request.RoleId,
                        tagJson,
                        queryVector,
                        candidateLimit,
                        cancellationToken);
                }
            }
        }

        var entryIds = fullTextIds.Concat(vectorCandidates.Select(candidate => candidate.EntryId))
            .Distinct()
            .ToList();

        if (entryIds.Count == 0)
        {
            return new KnowledgeRetrievalResult(
                Array.Empty<KnowledgeRetrievalHit>(),
                "full-text",
                condition);
        }

        var entries = await db.KnowledgeEntries
            .AsNoTracking()
            .Where(entry => entry.ProjectId == request.ProjectId && entryIds.Contains(entry.Id))
            .ToListAsync(cancellationToken);
        var byId = entries.ToDictionary(entry => entry.Id);

        var fused = new Dictionary<Guid, Fusion>();

        for (var index = 0; index < fullTextIds.Count; index++)
        {
            var id = fullTextIds[index];
            if (!byId.ContainsKey(id))
            {
                continue;
            }

            var rank = index + 1;
            var item = GetOrAdd(fused, id);
            item.FullTextScore = 1.0 / rank;
            item.FullTextRank = rank;
            item.MatchedFullText = true;
        }

        var orderedVectors = vectorCandidates
            .OrderByDescending(candidate => candidate.Similarity)
            .ThenBy(candidate => candidate.EntryId)
            .ToList();
        for (var index = 0; index < orderedVectors.Count; index++)
        {
            var candidate = orderedVectors[index];
            var rank = index + 1;
            var item = GetOrAdd(fused, candidate.EntryId);
            item.VectorScore = candidate.Similarity;
            item.VectorRank = rank;
            item.MatchedVector = true;
        }

        var hits = fused.Values
            .Select(item =>
            {
                var score = 0.0;
                if (item.MatchedFullText)
                {
                    score += 1.0 / (FusionRankConstant + item.FullTextRank);
                }

                if (item.MatchedVector)
                {
                    score += 1.0 / (FusionRankConstant + item.VectorRank);
                }

                var entry = byId[item.EntryId];
                return new KnowledgeRetrievalHit(
                    item.EntryId,
                    entry.Title,
                    score,
                    item.FullTextScore,
                    item.VectorScore,
                    item.MatchedFullText,
                    item.MatchedVector);
            })
            .OrderByDescending(hit => hit.Score)
            .ThenBy(hit => hit.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(hit => hit.EntryId)
            .Take(limit)
            .ToArray();

        var mode = fullTextIds.Count > 0 && vectorCandidates.Count > 0
            ? "hybrid"
            : vectorCandidates.Count > 0
                ? "vector"
                : "full-text";

        if (vectorCandidates.Count == 0 && condition is null)
        {
            logger?.LogDebug(
                "Knowledge retrieval used full text only for project {ProjectId}; no stored vector passed the {Threshold} threshold.",
                request.ProjectId,
                _options.SimilarityThreshold);
        }

        return new KnowledgeRetrievalResult(hits, mode, condition);
    }

    private async Task<KnowledgeRetrievalResult> BuildListResultAsync(
        AtriumDbContext db,
        Guid projectId,
        IReadOnlyList<Guid> ids,
        int limit,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return KnowledgeRetrievalResult.Empty("list");
        }

        var entries = await db.KnowledgeEntries
            .AsNoTracking()
            .Where(entry => entry.ProjectId == projectId && ids.Contains(entry.Id))
            .ToListAsync(cancellationToken);
        var byId = entries.ToDictionary(entry => entry.Id);

        var hits = ids
            .Where(byId.ContainsKey)
            .Take(limit)
            .Select(id => new KnowledgeRetrievalHit(
                id,
                byId[id].Title,
                0,
                0,
                0,
                MatchedFullText: false,
                MatchedVector: false))
            .ToArray();
        return new KnowledgeRetrievalResult(hits, "list", null);
    }

    private async Task<(List<VectorCandidate>, EmbeddingFailure?)> LoadVectorCandidatesAsync(
        AtriumDbContext db,
        Guid projectId,
        string? scopeText,
        Guid? roleId,
        string tagJson,
        IReadOnlyList<float> queryVector,
        int candidateLimit,
        CancellationToken cancellationToken)
    {
        var model = embeddings?.Model ?? string.Empty;

        var anyVector = await AnyVectorAsync(
            db,
            projectId,
            scopeText,
            roleId,
            tagJson,
            cancellationToken);
        if (!anyVector)
        {
            return (new List<VectorCandidate>(), null);
        }

        var modelMismatch = !string.IsNullOrEmpty(model) &&
                            await AnyVectorWithOtherModelAsync(
                                db,
                                projectId,
                                scopeText,
                                roleId,
                                tagJson,
                                model,
                                cancellationToken);

        if (await SupportsPgVectorAsync(db, cancellationToken))
        {
            try
            {
                var ids = await PgVectorIdsAsync(
                    db,
                    projectId,
                    scopeText,
                    roleId,
                    tagJson,
                    model,
                    queryVector,
                    candidateLimit,
                    cancellationToken);
                if (ids.Count > 0)
                {
                    // pgvector selects the bounded, thresholded candidate ids in distance order.
                    // Compute the reported similarity from the stored vector itself so VectorScore
                    // is the real cosine value rather than a value derived from row position.
                    var matched = await ComputeSimilaritiesAsync(
                        db,
                        projectId,
                        ids,
                        queryVector,
                        cancellationToken);
                    if (matched.Count > 0)
                    {
                        return (
                            matched,
                            modelMismatch
                                ? new EmbeddingFailure(
                                    EmbeddingFailureKind.ModelMismatch,
                                    $"At least one stored vector was not produced by the configured model '{model}'.")
                                : null);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException ||
                                       !cancellationToken.IsCancellationRequested)
            {
                // The extension may be installed without a usable cast on an older server. The
                // portable real[] path below is always available, so fall back instead of failing.
                logger?.LogWarning(
                    ex,
                    "pgvector similarity failed for project {ProjectId}; computing cosine similarity in the app.",
                    projectId);
            }
        }

        var candidateIds = await AppVectorCandidateIdsAsync(
            db,
            projectId,
            scopeText,
            roleId,
            tagJson,
            model,
            candidateLimit,
            cancellationToken);
        if (candidateIds.Count == 0)
        {
            var currentModelVectors = await AnyVectorAsync(
                db,
                projectId,
                scopeText,
                roleId,
                tagJson,
                cancellationToken,
                model);
            if (!currentModelVectors)
            {
                return (new List<VectorCandidate>(), new EmbeddingFailure(
                    EmbeddingFailureKind.ModelMismatch,
                    $"No stored vector was produced by the configured model '{model}'."));
            }

            return (new List<VectorCandidate>(), modelMismatch
                ? new EmbeddingFailure(
                    EmbeddingFailureKind.ModelMismatch,
                    $"At least one stored vector was not produced by the configured model '{model}'.")
                : null);
        }

        var entries = await db.KnowledgeEntries
            .AsNoTracking()
            .Where(entry => entry.ProjectId == projectId && candidateIds.Contains(entry.Id))
            .ToListAsync(cancellationToken);
        var byId = entries.ToDictionary(entry => entry.Id);

        var candidates = new List<VectorCandidate>();
        var dimensionMismatch = false;
        foreach (var id in candidateIds)
        {
            if (!byId.TryGetValue(id, out var entry) || entry.EmbeddingVector is not { Length: > 0 } vector)
            {
                continue;
            }

            if (vector.Length != queryVector.Count)
            {
                dimensionMismatch = true;
                continue;
            }

            var similarity = Cosine(queryVector, vector);
            if (similarity >= _options.SimilarityThreshold)
            {
                candidates.Add(new VectorCandidate(id, similarity));
            }
        }

        if (candidates.Count == 0 && dimensionMismatch)
        {
            return (candidates, new EmbeddingFailure(
                EmbeddingFailureKind.DimensionMismatch,
                $"Stored vectors do not match the {queryVector.Count}-dimension query vector."));
        }

        if (dimensionMismatch)
        {
            return (candidates, new EmbeddingFailure(
                EmbeddingFailureKind.DimensionMismatch,
                "At least one stored vector did not match the query vector dimensions and was skipped."));
        }

        return (candidates, modelMismatch
            ? new EmbeddingFailure(
                EmbeddingFailureKind.ModelMismatch,
                $"At least one stored vector was not produced by the configured model '{model}'.")
            : null);
    }

    private static Fusion GetOrAdd(Dictionary<Guid, Fusion> fused, Guid id)
    {
        if (!fused.TryGetValue(id, out var item))
        {
            item = new Fusion(id);
            fused[id] = item;
        }

        return item;
    }

    private static async Task<List<Guid>> FullTextIdsAsync(
        AtriumDbContext db,
        Guid projectId,
        string? scopeText,
        Guid? roleId,
        string tagJson,
        string query,
        int limit,
        CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value"
            FROM "KnowledgeEntries"
            WHERE "ProjectId" = {projectId}
              AND "Status" = 'Active'
              AND ({scopeText}::text IS NULL OR "Scope" = {scopeText})
              AND ({roleId}::uuid IS NULL OR "RoleId" = {roleId})
              AND ({tagJson}::jsonb = '[]'::jsonb OR "Tags" @> {tagJson}::jsonb)
              AND "SearchVector" @@ websearch_to_tsquery('simple', {query})
            ORDER BY ts_rank("SearchVector", websearch_to_tsquery('simple', {query})) DESC,
                     "Pinned" DESC,
                     "UpdatedAt" DESC,
                     "Id"
            LIMIT {limit}
            """).ToListAsync(cancellationToken);

    private static async Task<List<Guid>> ListIdsAsync(
        AtriumDbContext db,
        Guid projectId,
        string? scopeText,
        Guid? roleId,
        string tagJson,
        int limit,
        CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value"
            FROM "KnowledgeEntries"
            WHERE "ProjectId" = {projectId}
              AND "Status" = 'Active'
              AND ({scopeText}::text IS NULL OR "Scope" = {scopeText})
              AND ({roleId}::uuid IS NULL OR "RoleId" = {roleId})
              AND ({tagJson}::jsonb = '[]'::jsonb OR "Tags" @> {tagJson}::jsonb)
            ORDER BY "Pinned" DESC,
                     "UpdatedAt" DESC,
                     "Id"
            LIMIT {limit}
            """).ToListAsync(cancellationToken);

    private static async Task<List<Guid>> AppVectorCandidateIdsAsync(
        AtriumDbContext db,
        Guid projectId,
        string? scopeText,
        Guid? roleId,
        string tagJson,
        string model,
        int limit,
        CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value"
            FROM "KnowledgeEntries"
            WHERE "ProjectId" = {projectId}
              AND "Status" = 'Active'
              AND ({scopeText}::text IS NULL OR "Scope" = {scopeText})
              AND ({roleId}::uuid IS NULL OR "RoleId" = {roleId})
              AND ({tagJson}::jsonb = '[]'::jsonb OR "Tags" @> {tagJson}::jsonb)
              AND "EmbeddingVector" IS NOT NULL
              AND "EmbeddingModel" = {model}
            ORDER BY "UpdatedAt" DESC,
                     "Id"
            LIMIT {limit}
            """).ToListAsync(cancellationToken);

    private static async Task<List<VectorCandidate>> ComputeSimilaritiesAsync(
        AtriumDbContext db,
        Guid projectId,
        IReadOnlyList<Guid> ids,
        IReadOnlyList<float> queryVector,
        CancellationToken cancellationToken)
    {
        var entries = await db.KnowledgeEntries
            .AsNoTracking()
            .Where(entry => entry.ProjectId == projectId && ids.Contains(entry.Id))
            .ToListAsync(cancellationToken);
        var byId = entries.ToDictionary(entry => entry.Id);

        var candidates = new List<VectorCandidate>(ids.Count);
        foreach (var id in ids)
        {
            if (!byId.TryGetValue(id, out var entry) ||
                entry.EmbeddingVector is not { Length: > 0 } vector ||
                vector.Length != queryVector.Count)
            {
                continue;
            }

            candidates.Add(new VectorCandidate(id, Cosine(queryVector, vector)));
        }

        return candidates;
    }

    private async Task<List<Guid>> PgVectorIdsAsync(
        AtriumDbContext db,
        Guid projectId,
        string? scopeText,
        Guid? roleId,
        string tagJson,
        string model,
        IReadOnlyList<float> queryVector,
        int limit,
        CancellationToken cancellationToken)
    {
        var vectorExpression = BuildPgVectorExpression(queryVector);
        var sql = new StringBuilder()
            .AppendLine("SELECT \"Id\" AS \"Value\"")
            .AppendLine("FROM \"KnowledgeEntries\"")
            .AppendLine("WHERE \"ProjectId\" = {0}")
            .AppendLine("  AND \"Status\" = 'Active'");

        var parameters = new List<object?> { projectId };
        if (scopeText is not null)
        {
            sql.AppendLine($"  AND \"Scope\" = {{{parameters.Count}}}");
            parameters.Add(scopeText);
        }

        if (roleId is not null)
        {
            sql.AppendLine($"  AND \"RoleId\" = {{{parameters.Count}}}");
            parameters.Add(roleId.Value);
        }

        if (!string.IsNullOrEmpty(tagJson) && tagJson != "[]")
        {
            sql.AppendLine($"  AND \"Tags\" @> {{{parameters.Count}}}::jsonb");
            parameters.Add(tagJson);
        }

        sql.AppendLine("  AND \"EmbeddingVector\" IS NOT NULL");
        sql.AppendLine($"  AND \"EmbeddingModel\" = {{{parameters.Count}}}");
        parameters.Add(model);
        sql.AppendLine($"  AND (1 - (\"EmbeddingVector\"::vector <=> {vectorExpression})) >= {{{parameters.Count}}}");
        parameters.Add(_options.SimilarityThreshold);
        sql.AppendLine($"ORDER BY \"EmbeddingVector\"::vector <=> {vectorExpression}, \"Id\"");
        sql.AppendLine($"LIMIT {{{parameters.Count}}}");
        parameters.Add(limit);

        return await db.Database
            .SqlQueryRaw<Guid>(sql.ToString(), parameters.Cast<object>().ToArray())
            .ToListAsync(cancellationToken);
    }

    private static async Task<bool> AnyVectorAsync(
        AtriumDbContext db,
        Guid projectId,
        string? scopeText,
        Guid? roleId,
        string tagJson,
        CancellationToken cancellationToken,
        string? model = null) =>
        await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1
                FROM "KnowledgeEntries"
                WHERE "ProjectId" = {projectId}
                  AND "Status" = 'Active'
                  AND ({scopeText}::text IS NULL OR "Scope" = {scopeText})
                  AND ({roleId}::uuid IS NULL OR "RoleId" = {roleId})
                  AND ({tagJson}::jsonb = '[]'::jsonb OR "Tags" @> {tagJson}::jsonb)
                  AND "EmbeddingVector" IS NOT NULL
                  AND ({model}::text IS NULL OR "EmbeddingModel" = {model})
            ) AS "Value"
            """).SingleAsync(cancellationToken);

    private static async Task<bool> AnyVectorWithOtherModelAsync(
        AtriumDbContext db,
        Guid projectId,
        string? scopeText,
        Guid? roleId,
        string tagJson,
        string model,
        CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1
                FROM "KnowledgeEntries"
                WHERE "ProjectId" = {projectId}
                  AND "Status" = 'Active'
                  AND ({scopeText}::text IS NULL OR "Scope" = {scopeText})
                  AND ({roleId}::uuid IS NULL OR "RoleId" = {roleId})
                  AND ({tagJson}::jsonb = '[]'::jsonb OR "Tags" @> {tagJson}::jsonb)
                  AND "EmbeddingVector" IS NOT NULL
                  AND ("EmbeddingModel" IS NULL OR "EmbeddingModel" <> {model})
            ) AS "Value"
            """).SingleAsync(cancellationToken);

    private static async Task<bool> SupportsPgVectorAsync(
        AtriumDbContext db,
        CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'vector') AS "Value"
            """).SingleAsync(cancellationToken);

    private static string BuildPgVectorExpression(IReadOnlyList<float> vector)
    {
        var values = string.Join(
            ",",
            vector.Select(value =>
            {
                if (!float.IsFinite(value))
                {
                    throw new ArgumentException("The embedding vector contains a non-finite value.", nameof(vector));
                }

                return value.ToString("R", CultureInfo.InvariantCulture);
            }));
        return $"CAST(ARRAY[{values}] AS real[])::vector";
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

    private sealed class Fusion(Guid entryId)
    {
        public Guid EntryId { get; } = entryId;
        public double FullTextScore { get; set; }
        public double VectorScore { get; set; }
        public int FullTextRank { get; set; }
        public int VectorRank { get; set; }
        public bool MatchedFullText { get; set; }
        public bool MatchedVector { get; set; }
    }

    private sealed record VectorCandidate(Guid EntryId, double Similarity);
}
