using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// A database created on the shared test container and dropped again on dispose. Migration tests
/// use it when they must control the migration history (apply Initial, insert old-shaped rows,
/// then apply M2) instead of using the collection database the fixture already migrated.
/// </summary>
internal sealed class TemporaryDatabase : IAsyncDisposable
{
    private readonly string _adminConnectionString;
    private readonly string _databaseName;

    private TemporaryDatabase(string adminConnectionString, string databaseName, string connectionString)
    {
        _adminConnectionString = adminConnectionString;
        _databaseName = databaseName;
        ConnectionString = connectionString;
    }

    public string ConnectionString { get; }

    public static async Task<TemporaryDatabase> CreateAsync(
        string fixtureConnectionString,
        CancellationToken cancellationToken = default)
    {
        // Connect to the fixture's database to create a sibling database on the same server.
        // Pooling is off so dropping the database never races a pooled connection.
        var adminConnectionString = new NpgsqlConnectionStringBuilder(fixtureConnectionString)
        {
            Pooling = false
        }.ConnectionString;

        // The name is generated here, never taken from test input, so quoting it is safe.
        var databaseName = $"atrium_migration_{Guid.NewGuid():N}";

        await using (var connection = new NpgsqlConnection(adminConnectionString))
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE \"{databaseName}\"";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var connectionString = new NpgsqlConnectionStringBuilder(adminConnectionString)
        {
            Database = databaseName
        }.ConnectionString;

        return new TemporaryDatabase(adminConnectionString, databaseName, connectionString);
    }

    public AtriumDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<AtriumDbContext>()
            .UseNpgsql(ConnectionString)
            .Options;

        return new AtriumDbContext(options);
    }

    public IDbContextFactory<AtriumDbContext> CreateFactory()
    {
        var options = new DbContextOptionsBuilder<AtriumDbContext>()
            .UseNpgsql(ConnectionString)
            .Options;

        return new FixedDbContextFactory(options);
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();

        try
        {
            await using var connection = new NpgsqlConnection(_adminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"DROP DATABASE IF EXISTS \"{_databaseName}\" WITH (FORCE)";
            await command.ExecuteNonQueryAsync();
        }
        catch (Exception)
        {
            // Cleanup must not fail the test. The container is removed at process exit.
        }
    }

    private sealed class FixedDbContextFactory(DbContextOptions<AtriumDbContext> options)
        : IDbContextFactory<AtriumDbContext>
    {
        public AtriumDbContext CreateDbContext() => new(options);
    }
}
