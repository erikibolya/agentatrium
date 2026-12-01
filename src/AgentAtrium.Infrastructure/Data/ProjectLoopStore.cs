using AgentAtrium.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Infrastructure.Data;

/// <summary>
/// Reads the durable supervisor loop row for a project. Creation is idempotent: the insert uses
/// <c>ON CONFLICT ("ProjectId") DO NOTHING</c>, so two supervisors that race for the same project
/// both end up with the one row the unique index allows.
/// </summary>
/// <remarks>
/// The store deliberately has no start/pause/stop transitions. Those belong to the supervisor loop
/// milestone; this type only guarantees that a project always has a loop row to act on.
/// </remarks>
public sealed class ProjectLoopStore(IDbContextFactory<AtriumDbContext> factory)
{
    /// <summary>
    /// Returns the loop row for <paramref name="projectId"/>, inserting a Stopped row first when
    /// none exists.
    /// </summary>
    /// <returns>
    /// A <b>detached</b> entity. The context that read it is disposed before this method returns,
    /// so mutating the result and expecting an automatic save loses the change. A caller that
    /// wants to update the loop must attach the entity to its own context, or load and update the
    /// row there. Loop transitions and their persistence belong to M2.12.
    /// </returns>
    public async Task<ProjectLoop> GetOrCreateAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        // One statement under READ COMMITTED: the loser of a race blocks on the unique index and
        // then does nothing, so no exception and no duplicate row. The following read always sees
        // the row because the conflicting insert committed before it is released.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "ProjectLoops" ("Id", "ProjectId", "Status", "UpdatedAt", "UpdatedBy")
            VALUES ({Guid.CreateVersion7()}, {projectId}, {LoopStatus.Stopped.ToString()}, {DateTimeOffset.UtcNow}, {ProjectLoopActors.Supervisor})
            ON CONFLICT ("ProjectId") DO NOTHING
            """,
            cancellationToken);

        return await db.ProjectLoops
            .AsNoTracking()
            .SingleAsync(x => x.ProjectId == projectId, cancellationToken);
    }
}
