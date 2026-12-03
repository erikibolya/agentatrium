using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>A minimal project entry for the project switcher and board default.</summary>
public sealed record ProjectOption(Guid Id, string Name);

/// <summary>
/// Reads the active project list without loading a full board snapshot. The switcher is present
/// on every page, so this stays a cheap two-column query.
/// </summary>
/// <remarks>
/// An archived project is read-only history and is invisible here: it is not offered as a
/// switcher entry, a board default or a delete replacement. Restore is the only path back.
/// </remarks>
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
            .Where(project => project.ArchivedAt == null)
            .OrderBy(project => project.CreatedAt)
            .ThenBy(project => project.Id)
            .Select(project => new ProjectOption(project.Id, project.Name))
            .ToListAsync(cancellationToken);
    }
}
