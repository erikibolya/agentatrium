using Npgsql;
using Testcontainers.PostgreSql;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// A fully initialized PostgreSQL server. The container and the values derived from it are
/// published together, so a caller can never observe a container without its connection data.
/// </summary>
internal sealed record PostgresServerHandle(
    PostgreSqlContainer Container,
    string ContainerId,
    string AdminConnectionString);

/// <summary>
/// Owns the single PostgreSQL 17 container for the whole test assembly.
/// </summary>
/// <remarks>
/// xUnit creates one collection fixture per collection. Keeping the container in static state
/// means every collection leases a database on the same server instead of paying for its own
/// container start. Each fixture gets its own database, so two collections can run in parallel
/// without truncating each other's tables.
///
/// A <see cref="Lazy{T}"/> task starts the container exactly once. The result is a single
/// immutable <see cref="PostgresServerHandle"/>; there is no window where the container is visible
/// before its connection string or container id are available.
///
/// The container is disposed once when the test host exits. Testcontainers' Ryuk reaper is the
/// backstop when the host is killed before the exit handler runs.
/// </remarks>
internal static class PostgresServer
{
    // The concurrent two-full-suite isolation proof starts two extra containers while the host
    // also runs the outer verify suite; under that load Docker can take longer than two minutes
    // to hand back a ready server, which used to surface as a spurious collection-fixture timeout.
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(10);

    private static readonly Lazy<Task<PostgresServerHandle>> Start = new(
        StartContainerAsync,
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static int _startCount;

    static PostgresServer()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DisposeAtExit();
    }

    /// <summary>Number of times the PostgreSQL container has been started in this assembly. Must stay 1.</summary>
    public static int StartCount => Volatile.Read(ref _startCount);

    public static Task<PostgresServerHandle> GetAsync(CancellationToken cancellationToken = default) =>
        Start.Value.WaitAsync(cancellationToken);

    public static async Task<string> CreateDatabaseAsync(
        PostgresServerHandle server,
        CancellationToken cancellationToken = default)
    {
        // The name is generated here, never taken from test input, so quoting it is safe.
        var databaseName = $"atrium_test_{Guid.NewGuid():N}";

        await using var connection = new NpgsqlConnection(server.AdminConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE \"{databaseName}\"";
        await command.ExecuteNonQueryAsync(cancellationToken);

        return databaseName;
    }

    private static async Task<PostgresServerHandle> StartContainerAsync()
    {
        var container = new PostgreSqlBuilder("postgres:17")
            .WithDatabase("atrium")
            .WithUsername("atrium")
            .WithPassword("atrium")
            .Build();

        using var timeout = new CancellationTokenSource(StartupTimeout);
        try
        {
            // Bound both the provider's wait strategy and a Docker daemon that stops responding.
            await container.StartAsync(timeout.Token)
                .WaitAsync(StartupTimeout + DisposeTimeout, CancellationToken.None);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            await DisposeContainerAsync(container);
            throw new TimeoutException(
                $"The PostgreSQL test container did not start within {StartupTimeout.TotalMinutes:0} minutes.");
        }
        catch (TimeoutException)
        {
            await DisposeContainerAsync(container);
            throw new TimeoutException(
                $"The PostgreSQL test container did not start within {StartupTimeout.TotalMinutes:0} minutes.");
        }

        Interlocked.Increment(ref _startCount);
        return new PostgresServerHandle(container, container.Id, container.GetConnectionString());
    }

    private static async Task DisposeAsync()
    {
        if (!Start.IsValueCreated)
        {
            return;
        }

        PostgresServerHandle server;
        try
        {
            server = await Start.Value;
        }
        catch (Exception)
        {
            // The start task already cleaned up after itself.
            return;
        }

        await DisposeContainerAsync(server.Container);
    }

    private static async Task DisposeContainerAsync(PostgreSqlContainer container)
    {
        try
        {
            await container.DisposeAsync().AsTask().WaitAsync(DisposeTimeout);
        }
        catch (Exception)
        {
            // Ryuk removes the container when the process is gone even if this timed out.
        }
    }

    private static void DisposeAtExit()
    {
        try
        {
            Task.Run(DisposeAsync).Wait(DisposeTimeout + TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
            // Ryuk removes the container when the process is gone even if this timed out.
        }
    }
}
