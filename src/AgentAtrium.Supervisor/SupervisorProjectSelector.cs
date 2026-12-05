using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Resolves the projects the supervisor runs. A project loop that a human started is scheduled;
/// the parameterless selector keeps the historical single-project behaviour for callers that need
/// a default board (the oldest project, tie-broken by id).
/// </summary>
/// <remarks>
/// The supervisor now ticks every project whose <see cref="ProjectLoop.Status"/> is Running, not
/// only the oldest one. Recovery uses every project, independent of the loop status, so an expired
/// lease is reclaimed even in a project a human paused or stopped.
/// </remarks>
internal static class SupervisorProjectSelector
{
    /// <summary>The default board project: the oldest project, tie-broken by id.</summary>
    public static async Task<Guid?> FindProjectIdAsync(
        IDbContextFactory<AtriumDbContext> factory,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        // Archived projects are read-only history: the supervisor must never select one, even
        // when it is the oldest row. With no active project the loop has nothing to run.
        return await db.Projects
            .AsNoTracking()
            .Where(project => project.ArchivedAt == null)
            .OrderBy(project => project.CreatedAt)
            .ThenBy(project => project.Id)
            .Select(project => (Guid?)project.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>Every project with a Running loop, oldest project first.</summary>
    public static async Task<IReadOnlyList<Guid>> FindRunningProjectIdsAsync(
        IDbContextFactory<AtriumDbContext> factory,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        return await db.ProjectLoops
            .AsNoTracking()
            .Where(loop => loop.Status == LoopStatus.Running)
            .Join(
                db.Projects.AsNoTracking().Where(project => project.ArchivedAt == null),
                loop => loop.ProjectId,
                project => project.Id,
                (loop, project) => new { ProjectId = loop.ProjectId, project.CreatedAt })
            .OrderBy(row => row.CreatedAt)
            .ThenBy(row => row.ProjectId)
            .Select(row => row.ProjectId)
            .ToListAsync(cancellationToken);
    }

    /// <summary>Every project, oldest first, for lease recovery independent of loop status.</summary>
    public static async Task<IReadOnlyList<Guid>> FindProjectIdsAsync(
        IDbContextFactory<AtriumDbContext> factory,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        return await db.Projects
            .AsNoTracking()
            .Where(project => project.ArchivedAt == null)
            .OrderBy(project => project.CreatedAt)
            .ThenBy(project => project.Id)
            .Select(project => project.Id)
            .ToListAsync(cancellationToken);
    }
}
