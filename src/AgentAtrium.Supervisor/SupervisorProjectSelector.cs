using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Resolves the project the supervisor runs. It is shared by <see cref="SupervisorLoop"/> and
/// <see cref="SupervisorRecovery"/> so a claim and a lease recovery always act on the same
/// project.
/// </summary>
/// <remarks>
/// The dashboard currently shows the oldest project; a project selector is still missing. Until it
/// exists, every supervisor activity is scoped to that one project and other projects are not
/// scheduled or recovered.
/// </remarks>
internal static class SupervisorProjectSelector
{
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
}
