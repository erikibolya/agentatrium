using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// Starts the assembly-wide PostgreSQL 17 container, migrates a private database for this
/// collection and hands out contexts against it.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private const string ResetSql = """
        TRUNCATE TABLE "Projects", "Roles", "Agents", "TaskItems", "Runs", "RunEvents", "Approvals"
        RESTART IDENTITY CASCADE;
        """;

    private DbContextOptions<AtriumDbContext>? _options;

    /// <summary>Connection string for this collection's database.</summary>
    public string ConnectionString { get; private set; } = string.Empty;

    /// <summary>Name of this collection's database inside the shared container.</summary>
    public string DatabaseName { get; private set; } = string.Empty;

    /// <summary>Docker id of the shared container; equal for every fixture in the assembly.</summary>
    public string ContainerId => PostgresServer.ContainerId;

    public async Task InitializeAsync()
    {
        // One database per xUnit collection on one container per assembly. Tests inside a
        // collection run sequentially, so they can share a database; a parallel collection
        // gets its own database and cannot truncate rows under another collection's tests.
        DatabaseName = await PostgresServer.CreateDatabaseAsync();

        ConnectionString = new NpgsqlConnectionStringBuilder(PostgresServer.AdminConnectionString)
        {
            Database = DatabaseName
        }.ConnectionString;

        _options = new DbContextOptionsBuilder<AtriumDbContext>()
            .UseNpgsql(ConnectionString)
            .Options;

        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();
    }

    public AtriumDbContext CreateDbContext()
    {
        if (_options is null)
        {
            throw new InvalidOperationException("The Postgres fixture has not been initialized.");
        }

        return new AtriumDbContext(_options);
    }

    public IDbContextFactory<AtriumDbContext> CreateFactory()
    {
        if (_options is null)
        {
            throw new InvalidOperationException("The Postgres fixture has not been initialized.");
        }

        return new FixedDbContextFactory(_options);
    }

    /// <summary>
    /// Empties every AgentAtrium table without tearing down the schema. Truncate is much faster
    /// than recreating the database; tests in one collection run sequentially so the shared
    /// database is safe. Each test resets, which also makes every test class start clean.
    /// </summary>
    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        await using var db = CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(ResetSql, cancellationToken);
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrEmpty(DatabaseName))
        {
            return;
        }

        try
        {
            await using var connection = new NpgsqlConnection(PostgresServer.AdminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"DROP DATABASE IF EXISTS \"{DatabaseName}\" WITH (FORCE)";
            await command.ExecuteNonQueryAsync();
        }
        catch (Exception)
        {
            // Cleanup must not fail the run. The container is removed at process exit, and
            // Ryuk removes it even when the host is killed.
        }
    }

    private sealed class FixedDbContextFactory(DbContextOptions<AtriumDbContext> options)
        : IDbContextFactory<AtriumDbContext>
    {
        public AtriumDbContext CreateDbContext() => new(options);
    }
}
