using Npgsql;
using Testcontainers.PostgreSql;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// Owns the single PostgreSQL 17 container for the whole test assembly.
/// </summary>
/// <remarks>
/// xUnit creates one collection fixture per collection. Keeping the container in static state
/// means every collection leases a database on the same server instead of paying for its own
/// container start. Each fixture gets its own database, so two collections can run in parallel
/// without truncating each other's tables.
///
/// The container is disposed once when the test host exits. Testcontainers' Ryuk reaper is the
/// backstop when the host is killed before the exit handler runs.
/// </remarks>
internal static class PostgresServer
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static volatile PostgreSqlContainer? _container;
    private static int _startCount;

    static PostgresServer()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DisposeAtExit();
    }

    /// <summary>Number of times the PostgreSQL container has been started in this assembly. Must stay 1.</summary>
    public static int StartCount => Volatile.Read(ref _startCount);

    /// <summary>The container's Docker id, handy for asserting that fixtures share one server.</summary>
    public static string ContainerId { get; private set; } = string.Empty;

    /// <summary>Connection string for the container's default database, used for CREATE/DROP DATABASE.</summary>
    public static string AdminConnectionString { get; private set; } = string.Empty;

    public static async Task<string> CreateDatabaseAsync(CancellationToken cancellationToken = default)
    {
        _ = await GetContainerAsync(cancellationToken);

        // The name is generated here, never taken from test input, so quoting it is safe.
        var databaseName = $"atrium_test_{Guid.NewGuid():N}";

        await using var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE \"{databaseName}\"";
        await command.ExecuteNonQueryAsync(cancellationToken);

        return databaseName;
    }

    private static async Task<PostgreSqlContainer> GetContainerAsync(CancellationToken cancellationToken)
    {
        if (_container is { } running)
        {
            return running;
        }

        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (_container is null)
            {
                var container = new PostgreSqlBuilder("postgres:17")
                    .WithDatabase("atrium")
                    .WithUsername("atrium")
                    .WithPassword("atrium")
                    .Build();

                await container.StartAsync(cancellationToken);

                _container = container;
                ContainerId = container.Id;
                AdminConnectionString = container.GetConnectionString();
                Interlocked.Increment(ref _startCount);
            }

            return _container;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task DisposeAsync()
    {
        await Gate.WaitAsync();
        try
        {
            if (_container is null)
            {
                return;
            }

            var container = _container;
            _container = null;
            await container.DisposeAsync();
        }
        finally
        {
            Gate.Release();
        }
    }

    private static void DisposeAtExit()
    {
        try
        {
            Task.Run(DisposeAsync).Wait(TimeSpan.FromSeconds(10));
        }
        catch (Exception)
        {
            // Ryuk removes the container when the process is gone even if this timed out.
        }
    }
}
