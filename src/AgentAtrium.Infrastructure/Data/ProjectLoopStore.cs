using AgentAtrium.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Infrastructure.Data;

/// <summary>
/// Reads and stops the durable supervisor loop row for a project. Creation is idempotent: the
/// insert uses <c>ON CONFLICT ("ProjectId") DO NOTHING</c>, so two supervisors that race for the
/// same project both end up with the one row the unique index allows.
/// </summary>
/// <remarks>
/// The store never tracks an entity across calls. <see cref="GetOrCreateAsync"/> returns a
/// <b>detached</b> row and <see cref="TryStopAsync"/> is a conditional UPDATE, so mutating a
/// returned entity and expecting an automatic save loses the change. Start and pause transitions
/// still belong to M2.12; the M2.4 loop only needs to stop a loop whose queue has drained.
/// </remarks>
public sealed class ProjectLoopStore(IDbContextFactory<AtriumDbContext> factory, TimeProvider time)
{
    /// <summary>
    /// Returns the loop row for <paramref name="projectId"/>, inserting a Stopped row first when
    /// none exists.
    /// </summary>
    /// <returns>
    /// A <b>detached</b> entity. The context that read it is disposed before this method returns,
    /// so mutating the result and expecting an automatic save loses the change. Reload the row
    /// after <see cref="TryStopAsync"/> to observe a transition.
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
            VALUES ({Guid.CreateVersion7()}, {projectId}, {LoopStatus.Stopped.ToString()}, {time.GetUtcNow()}, {ProjectLoopActors.Supervisor})
            ON CONFLICT ("ProjectId") DO NOTHING
            """,
            cancellationToken);

        return await db.ProjectLoops
            .AsNoTracking()
            .SingleAsync(x => x.ProjectId == projectId, cancellationToken);
    }

    /// <summary>
    /// Stops a <see cref="LoopStatus.Running"/> loop with <paramref name="reason"/> and
    /// <paramref name="detail"/>, recording <paramref name="now"/> and the supervisor actor.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when this call moved the row from Running to Stopped;
    /// <see langword="false"/> when the row was already stopped or paused, when it does not exist,
    /// or when another writer changed it first.
    /// </returns>
    /// <remarks>
    /// The transition is a single conditional UPDATE (<c>WHERE "Status" = 'Running'</c>), so it is
    /// idempotent: a second call changes nothing. A human transition committed first is never
    /// overwritten; the supervisor never overwrites a row that is no longer Running. The update is
    /// deliberately not expressed through the detached entity from
    /// <see cref="GetOrCreateAsync"/>; reload the row afterwards.
    /// </remarks>
    public async Task<bool> TryStopAsync(
        Guid projectId,
        LoopStopReason reason,
        string detail,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var affected = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "ProjectLoops"
            SET "Status" = {LoopStatus.Stopped.ToString()},
                "StopReason" = {reason.ToString()},
                "StopDetail" = {detail},
                "UpdatedAt" = {now},
                "UpdatedBy" = {ProjectLoopActors.Supervisor}
            WHERE "ProjectId" = {projectId}
              AND "Status" = {LoopStatus.Running.ToString()}
            """,
            cancellationToken);

        return affected == 1;
    }
}
