using AgentAtrium.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentAtrium.Infrastructure.Data;

/// <summary>
/// Durable audit sink for the platform maintenance service. The unique idempotency key makes a
/// repeated tick a no-op even when the action itself was already applied by an earlier tick or
/// another app instance.
/// </summary>
public sealed class PlatformMaintenanceAuditStore(IDbContextFactory<AtriumDbContext> factory)
{
    /// <summary>Records the action once. Returns false when the key already exists.</summary>
    public async Task<bool> RecordAsync(
        PlatformMaintenanceAction action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentException.ThrowIfNullOrWhiteSpace(action.Kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(action.IdempotencyKey);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (await db.PlatformMaintenanceActions.AnyAsync(
                row => row.IdempotencyKey == action.IdempotencyKey,
                cancellationToken))
        {
            return false;
        }

        db.PlatformMaintenanceActions.Add(action);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (
            ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another instance committed the same key between the read and the insert. The audit
            // row exists either way, so the action remains idempotent.
            return false;
        }
    }

    public async Task<IReadOnlyList<PlatformMaintenanceAction>> ListAsync(
        Guid? projectId = null,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var take = Math.Clamp(limit, 1, 500);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var query = db.PlatformMaintenanceActions.AsNoTracking();
        if (projectId is { } id)
        {
            query = query.Where(action => action.ProjectId == id);
        }

        return await query
            .OrderByDescending(action => action.CreatedAt)
            .ThenByDescending(action => action.Id)
            .Take(take)
            .ToListAsync(cancellationToken);
    }
}
