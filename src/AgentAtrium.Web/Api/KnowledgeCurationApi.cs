using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Security;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Web.Api;

/// <summary>A curated knowledge entry as the project API returns it.</summary>
public sealed record KnowledgeEntryResponse(
    Guid Id,
    Guid ProjectId,
    string Scope,
    Guid? RoleId,
    string Title,
    string Body,
    string Status,
    bool Pinned,
    string[] Tags,
    string SourceKind,
    Guid? SourceTaskId,
    Guid? SourceRunId,
    string Author,
    string? ApprovedBy,
    DateTimeOffset? ApprovedAt,
    Guid? RevisionOfEntryId,
    Guid? SupersededById,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ReviewAfter,
    int Version);

public sealed record KnowledgeEntryCreateRequest(
    string Title,
    string Body,
    string? Scope,
    Guid? RoleId,
    string[]? Tags,
    string? SourceKind,
    Guid? SourceTaskId,
    Guid? SourceRunId);

public sealed record KnowledgeEntryEditRequest(
    string Title,
    string Body,
    string[]? Tags,
    DateTimeOffset? ReviewAfter);

public sealed record KnowledgeEntryRejectRequest(string? Reason);

public sealed record KnowledgeEntryPinRequest(bool Pinned);

public sealed record KnowledgeEntrySupersedeRequest(Guid ReplacementEntryId, string? Reason = null);

public sealed record KnowledgeEntryVersionResponse(
    int Version,
    string Kind,
    string Title,
    string Body,
    string[] Tags,
    string Author,
    DateTimeOffset CreatedAt);

public sealed record KnowledgeEntryAuditResponse(
    string Action,
    string Actor,
    string? Detail,
    Guid? RelatedEntryId,
    DateTimeOffset CreatedAt);

public sealed record KnowledgeEntryHistoryResponse(
    KnowledgeEntryResponse Entry,
    KnowledgeEntryVersionResponse[] Versions,
    KnowledgeEntryAuditResponse[] Audits);

/// <summary>
/// Project-scoped curation API over <see cref="IKnowledgeCurationService"/>. Every route names its
/// project and checks <see cref="IProjectAccess"/> first; a member of project A therefore cannot
/// list, read, search, edit, approve, reject, pin, archive, supersede or read history for project
/// B, and a foreign entry id is a 404 instead of a leaked row. The actor and the approval identity
/// are resolved server-side from the authenticated account, never from the request body.
/// </summary>
public static class KnowledgeCurationApi
{
    private const int MaxListLimit = 200;

    public static IEndpointRouteBuilder MapKnowledgeCurationApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/knowledge/{projectId:guid}");

        group.MapGet("/entries", async (
            Guid projectId,
            string? scope,
            Guid? roleId,
            int? limit,
            HttpContext context,
            IKnowledgeCurationService knowledge,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            if (!TryParseScope(scope, out var parsedScope))
            {
                return InvalidScope();
            }

            return await GuardAsync(async () =>
            {
                var entries = await knowledge.ListActiveAsync(
                    projectId,
                    parsedScope,
                    roleId,
                    cancellationToken);
                return Results.Ok(entries
                    .Take(NormalizeLimit(limit))
                    .Select(ToResponse)
                    .ToArray());
            });
        });

        group.MapGet("/entries/search", async (
            Guid projectId,
            string? q,
            string? scope,
            Guid? roleId,
            int? limit,
            HttpContext context,
            IKnowledgeCurationService knowledge,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            if (!TryParseScope(scope, out var parsedScope))
            {
                return InvalidScope();
            }

            return await GuardAsync(async () =>
            {
                var entries = await knowledge.SearchAsync(
                    new KnowledgeSearchRequest
                    {
                        ProjectId = projectId,
                        Query = q,
                        Scope = parsedScope,
                        RoleId = roleId,
                        Limit = NormalizeLimit(limit)
                    },
                    cancellationToken);
                return Results.Ok(entries.Select(ToResponse).ToArray());
            });
        });

        group.MapGet("/inbox", async (
            Guid projectId,
            string? scope,
            Guid? roleId,
            int? limit,
            HttpContext context,
            IKnowledgeCurationService knowledge,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            if (!TryParseScope(scope, out var parsedScope))
            {
                return InvalidScope();
            }

            return await GuardAsync(async () =>
            {
                var entries = await knowledge.ListProposedAsync(
                    projectId,
                    parsedScope,
                    roleId,
                    cancellationToken);
                return Results.Ok(entries
                    .Take(NormalizeLimit(limit))
                    .Select(ToResponse)
                    .ToArray());
            });
        });

        group.MapGet("/entries/{entryId:guid}", async (
            Guid projectId,
            Guid entryId,
            HttpContext context,
            IKnowledgeCurationService knowledge,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            return await GuardAsync(async () =>
            {
                var entry = await knowledge.GetAsync(projectId, entryId, cancellationToken);
                return entry is null ? Results.NotFound() : Results.Ok(ToResponse(entry));
            });
        });

        group.MapGet("/entries/{entryId:guid}/history", async (
            Guid projectId,
            Guid entryId,
            HttpContext context,
            IKnowledgeCurationService knowledge,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            return await GuardAsync(async () =>
            {
                var history = await knowledge.GetHistoryAsync(projectId, entryId, cancellationToken);
                return Results.Ok(ToResponse(history));
            });
        });

        group.MapPost("/entries", CreateEntryAsync);
        group.MapPost("/entries/propose", CreateEntryAsync);

        group.MapPut("/entries/{entryId:guid}", async (
            Guid projectId,
            Guid entryId,
            KnowledgeEntryEditRequest request,
            HttpContext context,
            IKnowledgeCurationService knowledge,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.SubmitTask,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            return await GuardAsync(async () =>
            {
                var actor = await ResolveActorAsync(context, cancellationToken);
                var entry = await knowledge.EditAsync(
                    new KnowledgeEditRequest
                    {
                        ProjectId = projectId,
                        EntryId = entryId,
                        Title = request.Title,
                        Body = request.Body,
                        Tags = request.Tags ?? [],
                        ReviewAfter = request.ReviewAfter,
                        Actor = actor
                    },
                    cancellationToken);
                return Results.Ok(ToResponse(entry));
            });
        });

        group.MapPost("/entries/{entryId:guid}/approve", async (
            Guid projectId,
            Guid entryId,
            HttpContext context,
            IKnowledgeCurationService knowledge,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ReviewDecision,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            return await GuardAsync(async () =>
            {
                var actor = await ResolveHumanActorAsync(context, "Only a human can approve knowledge.", cancellationToken);
                var entry = await knowledge.ApproveAsync(projectId, entryId, actor, cancellationToken);
                return Results.Ok(ToResponse(entry));
            });
        });

        group.MapPost("/entries/{entryId:guid}/reject", async (
            Guid projectId,
            Guid entryId,
            KnowledgeEntryRejectRequest? request,
            HttpContext context,
            IKnowledgeCurationService knowledge,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.ReviewDecision,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            return await GuardAsync(async () =>
            {
                var actor = await ResolveHumanActorAsync(context, "Only a human can reject knowledge.", cancellationToken);
                var entry = await knowledge.RejectAsync(
                    projectId,
                    entryId,
                    actor,
                    request?.Reason ?? string.Empty,
                    cancellationToken);
                return Results.Ok(ToResponse(entry));
            });
        });

        group.MapPost("/entries/{entryId:guid}/pin", async (
            Guid projectId,
            Guid entryId,
            KnowledgeEntryPinRequest request,
            HttpContext context,
            IKnowledgeCurationService knowledge,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.SubmitTask,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            return await GuardAsync(async () =>
            {
                var actor = await ResolveActorAsync(context, cancellationToken);
                var entry = await knowledge.PinAsync(
                    projectId,
                    entryId,
                    request.Pinned,
                    actor,
                    cancellationToken);
                return Results.Ok(ToResponse(entry));
            });
        });

        group.MapPost("/entries/{entryId:guid}/archive", async (
            Guid projectId,
            Guid entryId,
            HttpContext context,
            IKnowledgeCurationService knowledge,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.SubmitTask,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            return await GuardAsync(async () =>
            {
                var actor = await ResolveActorAsync(context, cancellationToken);
                var entry = await knowledge.ArchiveAsync(projectId, entryId, actor, cancellationToken);
                return Results.Ok(ToResponse(entry));
            });
        });

        group.MapPost("/entries/{entryId:guid}/supersede", async (
            Guid projectId,
            Guid entryId,
            KnowledgeEntrySupersedeRequest request,
            HttpContext context,
            IKnowledgeCurationService knowledge,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeProjectAsync(
                    projectId,
                    ProjectCapability.SubmitTask,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            return await GuardAsync(async () =>
            {
                var actor = await ResolveActorAsync(context, cancellationToken);
                var entry = await knowledge.SupersedeAsync(
                    projectId,
                    entryId,
                    request.ReplacementEntryId,
                    actor,
                    request.Reason,
                    cancellationToken);
                return Results.Ok(ToResponse(entry));
            });
        });

        return app;
    }

    private static async Task<IResult> CreateEntryAsync(
        Guid projectId,
        KnowledgeEntryCreateRequest request,
        HttpContext context,
        IKnowledgeCurationService knowledge,
        CancellationToken cancellationToken)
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
            return InvalidScope();
        }

        var createScope = scope ?? KnowledgeScope.Project;

        if (!TryParseSourceKind(request.SourceKind, out var sourceKind))
        {
            return Results.BadRequest(new KnowledgeErrorResponse(
                "invalid_source",
                "Source must be Manual, Task, Run, Import or System."));
        }

        return await GuardAsync(async () =>
        {
            var actor = await ResolveActorAsync(context, cancellationToken);
            var result = await knowledge.ProposeAsync(
                new KnowledgeProposeRequest
                {
                    ProjectId = projectId,
                    Scope = createScope,
                    RoleId = request.RoleId,
                    Title = request.Title,
                    Body = request.Body,
                    Tags = request.Tags ?? [],
                    SourceKind = sourceKind,
                    SourceTaskId = request.SourceTaskId,
                    SourceRunId = request.SourceRunId,
                    Actor = actor
                },
                cancellationToken);
            return Results.Ok(ToResponse(result.Entry));
        });
    }

    private static async Task<KnowledgeActor> ResolveActorAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var access = context.RequestServices.GetService<IProjectAccess>();
        if (access is null)
        {
            // Isolated endpoint tests have no access service; production always does.
            return new KnowledgeActor(KnowledgeActors.Human);
        }

        var accountId = await access.GetAccountIdAsync(cancellationToken)
            ?? throw new KnowledgeAccessDeniedException(
                "Knowledge writes require an authenticated human account.");
        var accounts = context.RequestServices.GetRequiredService<AccountManager>();
        var account = await accounts.FindByIdAsync(accountId, cancellationToken)
            ?? throw new KnowledgeAccessDeniedException("The acting account does not exist.");
        return new KnowledgeActor(account.DisplayName, account.Id);
    }

    private static async Task<KnowledgeActor> ResolveHumanActorAsync(
        HttpContext context,
        string message,
        CancellationToken cancellationToken)
    {
        var account = await context.RequestServices
            .GetRequiredService<ICurrentAccount>()
            .GetAsync(cancellationToken);
        if (account is null || account.IsMachine)
        {
            throw new KnowledgeAccessDeniedException(message);
        }

        return await ResolveActorAsync(context, cancellationToken);
    }

    private static async Task<IResult> GuardAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (KnowledgeSecretException exception)
        {
            return Results.BadRequest(new KnowledgeErrorResponse("secret_detected", exception.Message));
        }
        catch (KnowledgeValidationException exception)
        {
            return Results.BadRequest(new KnowledgeErrorResponse("invalid", exception.Message));
        }
        catch (KnowledgeNotFoundException exception)
        {
            return Results.NotFound(new KnowledgeErrorResponse("not_found", exception.Message));
        }
        catch (KnowledgeAccessDeniedException exception)
        {
            return Results.Json(
                new KnowledgeErrorResponse("forbidden", exception.Message),
                statusCode: StatusCodes.Status403Forbidden);
        }
        catch (KnowledgeConflictException exception)
        {
            return Results.Conflict(new KnowledgeErrorResponse("conflict", exception.Message));
        }
    }

    private static IResult InvalidScope() =>
        Results.BadRequest(new KnowledgeErrorResponse(
            "invalid_scope",
            "Scope must be 'Role' or 'Project'."));

    private static int NormalizeLimit(int? limit) =>
        limit is null or <= 0 ? MaxListLimit : Math.Min(limit.Value, MaxListLimit);

    private static bool TryParseScope(string? value, out KnowledgeScope? scope)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            scope = null;
            return true;
        }

        if (Enum.TryParse<KnowledgeScope>(value, ignoreCase: true, out var parsed) &&
            Enum.IsDefined(parsed))
        {
            scope = parsed;
            return true;
        }

        scope = null;
        return false;
    }

    private static bool TryParseSourceKind(string? value, out KnowledgeSourceKind sourceKind)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            sourceKind = KnowledgeSourceKind.Manual;
            return true;
        }

        return Enum.TryParse(value, ignoreCase: true, out sourceKind) &&
               Enum.IsDefined(sourceKind);
    }

    private static KnowledgeEntryResponse ToResponse(KnowledgeEntry entry) =>
        new(
            entry.Id,
            entry.ProjectId,
            entry.Scope.ToString(),
            entry.RoleId,
            entry.Title,
            entry.Body,
            entry.Status.ToString(),
            entry.Pinned,
            entry.Tags.ToArray(),
            entry.SourceKind.ToString(),
            entry.SourceTaskId,
            entry.SourceRunId,
            entry.Author,
            entry.ApprovedBy,
            entry.ApprovedAt,
            entry.RevisionOfEntryId,
            entry.SupersededById,
            entry.CreatedAt,
            entry.UpdatedAt,
            entry.ReviewAfter,
            entry.Version);

    private static KnowledgeEntryHistoryResponse ToResponse(KnowledgeHistory history) =>
        new(
            ToResponse(history.Entry),
            history.Versions
                .Select(version => new KnowledgeEntryVersionResponse(
                    version.Version,
                    version.Kind.ToString(),
                    version.Title,
                    version.Body,
                    version.Tags.ToArray(),
                    version.Author,
                    version.CreatedAt))
                .ToArray(),
            history.Audits
                .Select(audit => new KnowledgeEntryAuditResponse(
                    audit.Action.ToString(),
                    audit.Actor,
                    audit.Detail,
                    audit.RelatedEntryId,
                    audit.CreatedAt))
                .ToArray());
}
