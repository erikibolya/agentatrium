using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Infrastructure.Data;

/// <summary>
/// The deployment readiness verdict. It never carries an exception message or connection detail:
/// the gate only needs to know whether the schema is current, not why the database is unreachable.
/// </summary>
public sealed record DatabaseReadiness(
    bool Ready,
    string Status,
    int AppliedMigrations,
    int PendingMigrations);

/// <summary>
/// Answers whether the process can serve requests against a migrated schema. The liveness probe
/// stays static; this is the probe the deploy gate and operators use after a restart. A pending
/// migration is a not-ready state, because serving an old schema is exactly the failure the gate
/// must not report as a successful deploy.
/// </summary>
public sealed class DatabaseReadinessProbe(IDbContextFactory<AtriumDbContext> factory)
{
    public const string Ok = "ok";
    public const string DatabaseUnreachable = "database-unreachable";
    public const string MigrationsPending = "migrations-pending";

    public async Task<DatabaseReadiness> CheckAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            if (!await db.Database.CanConnectAsync(cancellationToken))
            {
                return new DatabaseReadiness(false, DatabaseUnreachable, 0, 0);
            }

            var applied = (await db.Database.GetAppliedMigrationsAsync(cancellationToken)).Count();
            var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).Count();
            return pending == 0
                ? new DatabaseReadiness(true, Ok, applied, 0)
                : new DatabaseReadiness(false, MigrationsPending, applied, pending);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A readiness response must not leak SQL, host names or credentials, and a cancelled
            // request is not evidence about the database.
            return new DatabaseReadiness(false, DatabaseUnreachable, 0, 0);
        }
    }
}
