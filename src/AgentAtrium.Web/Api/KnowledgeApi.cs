using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Web.Api;

/// <summary>A persisted knowledge document as the API returns it.</summary>
public sealed record KnowledgeDocumentResponse(
    Guid Id,
    string Scope,
    Guid? RoleId,
    string Key,
    string Title,
    string Body,
    string Status,
    string CreatedBy,
    string? ApprovedBy,
    string? RejectionReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ReviewAfter,
    bool IsStale,
    string EmbeddingStatus,
    bool HasEmbedding,
    bool Pinned,
    string[] Tags);

public sealed record KnowledgeProposalRequest(
    string Title,
    string Body,
    string? Scope,
    Guid? RoleId,
    Guid? SupersedesDocumentId,
    string? Key,
    string[]? Tags = null,
    bool Pinned = false);

public sealed record KnowledgeUpdateRequest(
    string Title,
    string Body,
    Guid? SupersedesDocumentId,
    string[]? Tags = null,
    bool? Pinned = null);

public sealed record KnowledgeRejectRequest(string? Reason);

public sealed record KnowledgeHistoryResponse(
    Guid Id,
    string Key,
    string Title,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? ReviewAfter,
    bool IsStale,
    Guid? SupersedesDocumentId,
    Guid? SupersededByDocumentId);

public sealed record KnowledgeSearchHitResponse(Guid Id, string Title, double Score);

public sealed record KnowledgeSearchResponse(string Mode, KnowledgeSearchHitResponse[] Hits);

public sealed record KnowledgeRetrievalHitResponse(
    Guid Id,
    string Title,
    double Score,
    double FullTextScore,
    double VectorScore,
    bool MatchedFullText,
    bool MatchedVector);

public sealed record KnowledgeRetrievalResponse(
    string Mode,
    KnowledgeRetrievalHitResponse[] Hits,
    string? EmbeddingCondition,
    string? EmbeddingMessage);

public sealed record KnowledgeErrorResponse(string Error, string Message);

/// <summary>
/// Human and agent proposal surface for project knowledge. Every route names the project, and the
/// service scopes the lookup; a document id from another project is a 404. Only a human principal
/// can approve or reject, so an agent cannot activate its own proposal.
/// </summary>
public static class KnowledgeApi
{
    public static IEndpointRouteBuilder MapKnowledgeApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/knowledge/{projectId:guid}");

        group.MapGet("/proposals", async (
            Guid projectId,
            HttpContext context,
            IKnowledgeService knowledge,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var proposals = await knowledge.ListProposalsAsync(projectId, cancellationToken);
            return Results.Ok(proposals.Select(ToResponse).ToArray());
        });

        group.MapPost("/proposals", async (
            Guid projectId,
            KnowledgeProposalRequest request,
            HttpContext context,
            IKnowledgeService knowledge,
            ICurrentAccount accounts,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.SubmitTask,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            if (!TryParseScope(request.Scope, out var scope))
            {
                return Results.BadRequest(new KnowledgeErrorResponse(
                    "invalid_scope",
                    "Scope must be 'Role' or 'Project'."));
            }

            var identity = await accounts.GetAsync(cancellationToken);
            var result = await knowledge.ProposeAsync(
                projectId,
                new KnowledgeProposalInput(
                    request.Title,
                    request.Body,
                    scope,
                    identity is { IsMachine: true } ? "agent:mcp" : "human",
                    request.RoleId,
                    request.SupersedesDocumentId,
                    request.Key,
                    request.Tags,
                    request.Pinned),
                cancellationToken);

            return await ToResult(result, knowledge, projectId, cancellationToken);
        });

        group.MapPost("/proposals/{documentId:guid}/approve", async (
            Guid projectId,
            Guid documentId,
            HttpContext context,
            IKnowledgeService knowledge,
            ICurrentAccount accounts,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ReviewDecision,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var identity = await accounts.GetAsync(cancellationToken);
            var actor = identity is null
                ? string.Empty
                : identity.IsMachine
                    ? "agent:mcp"
                    : KnowledgeActors.Human;

            var result = await knowledge.ApproveAsync(projectId, documentId, actor, cancellationToken);
            return await ToResult(result, knowledge, projectId, cancellationToken);
        });

        group.MapPost("/proposals/{documentId:guid}/reject", async (
            Guid projectId,
            Guid documentId,
            KnowledgeRejectRequest request,
            HttpContext context,
            IKnowledgeService knowledge,
            ICurrentAccount accounts,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ReviewDecision,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var identity = await accounts.GetAsync(cancellationToken);
            var actor = identity is null
                ? string.Empty
                : identity.IsMachine
                    ? "agent:mcp"
                    : KnowledgeActors.Human;

            var result = await knowledge.RejectAsync(
                projectId,
                documentId,
                actor,
                request.Reason ?? string.Empty,
                cancellationToken);
            return await ToResult(result, knowledge, projectId, cancellationToken);
        });

        group.MapPost("/documents/{documentId:guid}/disable", async (
            Guid projectId,
            Guid documentId,
            HttpContext context,
            IKnowledgeService knowledge,
            ICurrentAccount accounts,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.SubmitTask,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var identity = await accounts.GetAsync(cancellationToken);
            var actor = identity is null
                ? string.Empty
                : identity.IsMachine
                    ? "agent:mcp"
                    : KnowledgeActors.Human;

            var result = await knowledge.DisableAsync(projectId, documentId, actor, cancellationToken);
            return await ToResult(result, knowledge, projectId, cancellationToken);
        });

        group.MapGet("/documents/{documentId:guid}", async (
            Guid projectId,
            Guid documentId,
            HttpContext context,
            IKnowledgeService knowledge,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var document = await knowledge.GetAsync(projectId, documentId, cancellationToken);
            return document is null ? Results.NotFound() : Results.Ok(ToResponse(document));
        });

        group.MapPut("/documents/{documentId:guid}", async (
            Guid projectId,
            Guid documentId,
            KnowledgeUpdateRequest request,
            HttpContext context,
            IKnowledgeService knowledge,
            ICurrentAccount accounts,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.SubmitTask,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var identity = await accounts.GetAsync(cancellationToken);
            var result = await knowledge.UpdateAsync(
                projectId,
                documentId,
                new KnowledgeUpdateInput(
                    request.Title,
                    request.Body,
                    identity is { IsMachine: true } ? "agent:mcp" : "human",
                    request.SupersedesDocumentId,
                    request.Tags,
                    request.Pinned),
                cancellationToken);

            return await ToResult(result, knowledge, projectId, cancellationToken);
        });

        group.MapGet("/history", async (
            Guid projectId,
            string key,
            HttpContext context,
            IKnowledgeService knowledge,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var history = await knowledge.ListHistoryAsync(projectId, key, cancellationToken);
            return Results.Ok(history
                .Select(item => new KnowledgeHistoryResponse(
                    item.Id,
                    item.Key,
                    item.Title,
                    item.Status.ToString(),
                    item.CreatedAt,
                    item.ActivatedAt,
                    item.ReviewAfter,
                    item.IsStale,
                    item.SupersedesDocumentId,
                    item.SupersededByDocumentId))
                .ToArray());
        });

        group.MapGet("/search", async (
            Guid projectId,
            string? q,
            HttpContext context,
            IKnowledgeService knowledge,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var result = await knowledge.SearchAsync(projectId, q ?? string.Empty, 5, cancellationToken);
            return Results.Ok(new KnowledgeSearchResponse(
                result.Mode,
                result.Hits
                    .Select(hit => new KnowledgeSearchHitResponse(hit.DocumentId, hit.Title, hit.Score))
                    .ToArray()));
        });

        group.MapGet("/entries/hybrid-search", async (
            Guid projectId,
            string? q,
            string? tags,
            int? limit,
            HttpContext context,
            IKnowledgeRetrievalService retrieval,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var requestedTags = string.IsNullOrWhiteSpace(tags)
                ? Array.Empty<string>()
                : tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var result = await retrieval.SearchAsync(
                new KnowledgeRetrievalRequest
                {
                    ProjectId = projectId,
                    Query = q,
                    Tags = requestedTags,
                    Limit = limit ?? 10
                },
                cancellationToken);

            return Results.Ok(new KnowledgeRetrievalResponse(
                result.Mode,
                result.Hits
                    .Select(hit => new KnowledgeRetrievalHitResponse(
                        hit.EntryId,
                        hit.Title,
                        hit.Score,
                        hit.FullTextScore,
                        hit.VectorScore,
                        hit.MatchedFullText,
                        hit.MatchedVector))
                    .ToArray(),
                result.EmbeddingCondition?.Kind.ToString(),
                result.EmbeddingCondition?.Message));
        });

        return app;
    }

    private static async Task<IResult> ToResult(
        KnowledgeWriteResult result,
        IKnowledgeService knowledge,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        if (result.Succeeded && result.DocumentId is { } documentId)
        {
            var document = await knowledge.GetAsync(projectId, documentId, cancellationToken);
            return document is null
                ? Results.NotFound()
                : Results.Ok(ToResponse(document));
        }

        if (result.Succeeded)
        {
            return Results.Ok();
        }

        return result.Error switch
        {
            KnowledgeError.NotFound or KnowledgeError.CrossProject =>
                Results.NotFound(new KnowledgeErrorResponse(result.Error.ToString(), result.Message ?? "The knowledge document is not available.")),
            KnowledgeError.AgentCannotActivate =>
                Results.Json(
                    new KnowledgeErrorResponse(result.Error.ToString(), result.Message ?? "Only a human can activate knowledge."),
                    statusCode: StatusCodes.Status403Forbidden),
            KnowledgeError.SecretDetected or KnowledgeError.Invalid or KnowledgeError.BodyTooLarge
                or KnowledgeError.RoleRequired =>
                Results.BadRequest(new KnowledgeErrorResponse(result.Error.ToString(), result.Message ?? "The knowledge request was refused.")),
            _ => Results.Conflict(new KnowledgeErrorResponse(result.Error.ToString(), result.Message ?? "The knowledge request could not be applied."))
        };
    }

    private static bool TryParseScope(string? value, out KnowledgeScope scope)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            scope = KnowledgeScope.Project;
            return true;
        }

        return Enum.TryParse(value, ignoreCase: true, out scope) && Enum.IsDefined(scope);
    }

    private static KnowledgeDocumentResponse ToResponse(KnowledgeDocumentView document) =>
        new(
            document.Id,
            document.Scope.ToString(),
            document.RoleId,
            document.Key,
            document.Title,
            document.Body,
            document.Status.ToString(),
            document.CreatedBy,
            document.ApprovedBy,
            document.RejectionReason,
            document.CreatedAt,
            document.UpdatedAt,
            document.ReviewAfter,
            document.IsStale,
            document.EmbeddingStatus,
            document.HasEmbedding,
            document.Pinned,
            document.Tags?.ToArray() ?? []);
}
