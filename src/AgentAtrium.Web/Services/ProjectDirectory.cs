using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>A minimal project entry for the global project switcher.</summary>
public sealed record ProjectOption(Guid Id, string Name);

/// <summary>
/// Reads the project list for the navigation without loading a full board snapshot. The switcher
/// is present on every page, so this must stay a cheap two-column query.
/// </summary>
public interface IProjectDirectory
{
    Task<IReadOnlyList<ProjectOption>> ListAsync(CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class ProjectDirectory(IDbContextFactory<AtriumDbContext> factory) : IProjectDirectory
{
    public async Task<IReadOnlyList<ProjectOption>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        return await db.Projects
            .AsNoTracking()
            .OrderBy(project => project.CreatedAt)
            .ThenBy(project => project.Id)
            .Select(project => new ProjectOption(project.Id, project.Name))
            .ToListAsync(cancellationToken);
    }
}
