using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>One supersede-chain row shown in the human knowledge page.</summary>
public sealed record KnowledgeRevisionView(
    Guid Id,
    string Title,
    KnowledgeStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ActivatedAt);

/// <summary>
/// One fixed section of the human knowledge page. A canonical role that is not in the global role
/// library still gets a section, so the page can explain that no role guideline exists yet.
/// </summary>
public sealed record KnowledgeGuidelineSectionView(
    string SectionId,
    string StableKey,
    Guid? RoleId,
    string? RoleName,
    KnowledgeDocumentView? Active,
    int CitationCount,
    IReadOnlyList<KnowledgeRevisionView> Revisions);

/// <summary>The read model for the project knowledge page.</summary>
public sealed record KnowledgePageView(
    Guid ProjectId,
    string ProjectName,
    bool IsArchived,
    IReadOnlyList<KnowledgeGuidelineSectionView> Sections,
    IReadOnlyList<KnowledgeDocumentView> Proposals);

/// <summary>Read-only aggregation for the human knowledge page. Every read is project-scoped.</summary>
public interface IKnowledgePageService
{
    Task<KnowledgePageView?> GetAsync(
        Guid projectId,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class KnowledgePageService(
    IDbContextFactory<AtriumDbContext> factory,
    IKnowledgeService knowledge,
    IProjectDirectory projects) : IKnowledgePageService
{
    public async Task<KnowledgePageView?> GetAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        var project = await projects.GetBasicAsync(projectId, cancellationToken);
        if (project is null)
        {
            return null;
        }

        var active = await knowledge.ListAsync(projectId, KnowledgeStatus.Active, cancellationToken);
        var proposals = await knowledge.ListProposalsAsync(projectId, cancellationToken);
        var citationCounts = await knowledge.CountCitationsAsync(
            projectId,
            active.Select(document => document.Id).ToArray(),
            cancellationToken);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var roles = await db.Roles
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var sections = new List<KnowledgeGuidelineSectionView>
        {
            await BuildSectionAsync(
                projectId,
                KnowledgeAutoCuratorKeys.ProjectGuidelines,
                "project",
                role: null,
                roleName: null,
                active,
                citationCounts,
                cancellationToken)
        };

        foreach (var roleName in KnowledgeAutoCuratorKeys.CanonicalRoleNames)
        {
            var role = roles.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, roleName, StringComparison.OrdinalIgnoreCase));
            var key = KnowledgeAutoCuratorKeys.RoleKey(roleName)!;
            sections.Add(await BuildSectionAsync(
                projectId,
                key,
                roleName.ToLowerInvariant(),
                role,
                roleName,
                active,
                citationCounts,
                cancellationToken));
        }

        return new KnowledgePageView(
            project.Id,
            project.Name,
            project.IsArchived,
            sections,
            proposals);
    }

    private async Task<KnowledgeGuidelineSectionView> BuildSectionAsync(
        Guid projectId,
        string stableKey,
        string sectionId,
        Role? role,
        string? roleName,
        IReadOnlyList<KnowledgeDocumentView> active,
        IReadOnlyDictionary<Guid, int> citationCounts,
        CancellationToken cancellationToken)
    {
        var candidates = active
            .Where(document => string.Equals(document.Key, stableKey, StringComparison.Ordinal))
            .Where(document => role is null
                ? document.Scope == KnowledgeScope.Project && document.RoleId is null
                : document.Scope == KnowledgeScope.Role && document.RoleId == role.Id)
            .OrderByDescending(document => document.UpdatedAt)
            .ThenByDescending(document => document.Id)
            .ToArray();

        var current = candidates.FirstOrDefault();
        var history = await knowledge.ListHistoryAsync(projectId, stableKey, cancellationToken);
        var revisions = history
            .Take(8)
            .Select(item => new KnowledgeRevisionView(
                item.Id,
                item.Title,
                item.Status,
                item.CreatedAt,
                item.ActivatedAt))
            .ToArray();

        return new KnowledgeGuidelineSectionView(
            sectionId,
            stableKey,
            role?.Id,
            role?.Name ?? roleName,
            current,
            current is null ? 0 : citationCounts.GetValueOrDefault(current.Id),
            revisions);
    }
}
