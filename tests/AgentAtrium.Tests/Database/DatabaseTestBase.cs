namespace AgentAtrium.Tests.Database;

/// <summary>
/// Base class for database tests. Each test starts against an empty schema, so a failure leaves
/// no rows for the next test and every test class starts clean. Concrete classes must also carry
/// <c>[Collection(DatabaseCollection.Name)]</c>.
/// </summary>
public abstract class DatabaseTestBase(PostgresFixture fixture) : IAsyncLifetime
{
    protected PostgresFixture Fixture { get; } = fixture;

    protected DatabaseHarness Database { get; } = new(fixture);

    public Task InitializeAsync() => Database.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;
}
