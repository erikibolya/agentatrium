using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// Small convenience wrapper around <see cref="PostgresFixture"/> for database tests:
/// create contexts, reset the schema and apply the demo seed.
/// </summary>
public sealed class DatabaseHarness(PostgresFixture fixture)
{
    public PostgresFixture Fixture { get; } = fixture;

    public string ConnectionString => Fixture.ConnectionString;

    public AtriumDbContext CreateDbContext() => Fixture.CreateDbContext();

    public IDbContextFactory<AtriumDbContext> CreateFactory() => Fixture.CreateFactory();

    /// <summary>Context with the production <c>EnableRetryOnFailure</c> policy.</summary>
    public AtriumDbContext CreateRetryingDbContext() => Fixture.CreateRetryingDbContext();

    /// <summary>Factory with the production <c>EnableRetryOnFailure</c> policy.</summary>
    public IDbContextFactory<AtriumDbContext> CreateRetryingFactory(
        Action<DbContextOptionsBuilder<AtriumDbContext>>? configure = null) =>
        Fixture.CreateRetryingFactory(configure);

    public Task ResetAsync(CancellationToken cancellationToken = default) =>
        Fixture.ResetAsync(cancellationToken);

    /// <summary>Applies the same demo seed the application uses on startup.</summary>
    public async Task SeedAsync(CancellationToken cancellationToken = default)
    {
        await using var db = CreateDbContext();
        await AtriumSeeder.SeedAsync(db, cancellationToken);
    }
}
