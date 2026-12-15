using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Resolves the server-side knowledge access decision for one project. The pages render from it and
/// <see cref="KnowledgeCurationUiService"/> re-checks it before every mutation, so an absent button
/// is never the only protection.
/// </summary>
public sealed class KnowledgeAccessService(
    IDbContextFactory<AtriumDbContext> factory,
    IProjectAccess? access = null)
{
    public async Task<KnowledgeAccess> GetAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects
            .AsNoTracking()
            .Where(row => row.Id == projectId)
            .Select(row => new { row.Id, row.ArchivedAt })
            .SingleOrDefaultAsync(cancellationToken);
        if (project is null)
        {
            return KnowledgeAccess.Denied("knowledge.project_not_found");
        }

        var archived = project.ArchivedAt is not null;

        if (access is null)
        {
            // A host without the authorization service is a read-only test surface: no admin, no
            // reviewer, no writes. Production always registers IProjectAccess.
            return KnowledgeAccess.ReadOnly(false, false, archived);
        }

        var decision = await access.CheckAsync(
            projectId,
            ProjectCapability.Read,
            cancellationToken);
        if (!decision.Allowed)
        {
            return decision.Error switch
            {
                ProjectAccessError.NotAuthenticated => KnowledgeAccess.Denied("knowledge.unauthorized"),
                ProjectAccessError.ProjectNotFound or ProjectAccessError.NotMember =>
                    KnowledgeAccess.Denied("knowledge.project_not_found"),
                _ => KnowledgeAccess.Denied("knowledge.forbidden")
            };
        }

        var actor = await ReadActorAsync(cancellationToken);
        return KnowledgeAccess.ReadOnly(
            decision.IsAdmin,
            decision.CanReview,
            archived,
            actor.Name,
            actor.AccountId);
    }

    private async Task<(string? Name, Guid? AccountId)> ReadActorAsync(
        CancellationToken cancellationToken)
    {
        if (access is null)
        {
            return (null, null);
        }

        var accountId = await access.GetAccountIdAsync(cancellationToken);
        if (accountId is not { } id)
        {
            return (null, null);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var name = await db.Accounts
            .AsNoTracking()
            .Where(row => row.Id == id)
            .Select(row => row.DisplayName)
            .SingleOrDefaultAsync(cancellationToken);
        return (name, id);
    }
}
