using AgentAtrium.Core.Domain;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// Durable concurrency setting: validation happens before any write, a successful write survives a
/// new service provider, and a missing row falls back to the configured default.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class SupervisorSettingsStoreTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task Get_WithoutARow_UsesTheConfiguredDefault()
    {
        var store = CreateStore(maxConcurrentRuns: 4);

        var view = await store.GetAsync();

        Assert.Equal(4, view.MaxConcurrentRuns);
        Assert.Null(view.UpdatedAt);
        Assert.Null(view.UpdatedBy);
    }

    [Fact]
    public async Task Set_ValidValue_PersistsAndSurvivesARestartedServiceProvider()
    {
        var first = CreateStore();

        var result = await first.SetMaxConcurrentRunsAsync(7, ProjectLoopActors.Human);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(7, result.Settings!.MaxConcurrentRuns);
        Assert.Equal(Now, result.Settings.UpdatedAt);
        Assert.Equal(ProjectLoopActors.Human, result.Settings.UpdatedBy);

        // A second store/provider stands in for a process restart; the value must come from
        // PostgreSQL, not from memory.
        var restarted = CreateStore(maxConcurrentRuns: 2);
        var view = await restarted.GetAsync();

        Assert.Equal(7, view.MaxConcurrentRuns);
        Assert.Equal(Now, view.UpdatedAt);
        Assert.Equal(ProjectLoopActors.Human, view.UpdatedBy);

        await using var db = Database.CreateDbContext();
        var row = await db.SupervisorSettings.AsNoTracking().SingleAsync();
        Assert.Equal(SupervisorConcurrencyLimits.SingletonId, row.Id);
        Assert.Equal(7, row.MaxConcurrentRuns);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(33)]
    [InlineData(int.MaxValue)]
    public async Task Set_InvalidValue_ReturnsAMessageAndWritesNothing(int value)
    {
        var store = CreateStore();

        var result = await store.SetMaxConcurrentRunsAsync(value, ProjectLoopActors.Human);

        Assert.False(result.Succeeded);
        Assert.Null(result.Settings);
        Assert.Contains("between 1 and 32", result.Message);

        await using var db = Database.CreateDbContext();
        Assert.Empty(await db.SupervisorSettings.AsNoTracking().ToListAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(32)]
    public async Task Set_AcceptsBothBounds(int value)
    {
        var store = CreateStore();

        var result = await store.SetMaxConcurrentRunsAsync(value, ProjectLoopActors.Human);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(value, (await store.GetAsync()).MaxConcurrentRuns);
    }

    [Fact]
    public async Task Set_UpdatesAnExistingRowInsteadOfCreatingASecondOne()
    {
        var store = CreateStore();

        Assert.True((await store.SetMaxConcurrentRunsAsync(3, "first")).Succeeded);
        Assert.True((await store.SetMaxConcurrentRunsAsync(5, "second")).Succeeded);

        await using var db = Database.CreateDbContext();
        var row = Assert.Single(await db.SupervisorSettings.AsNoTracking().ToListAsync());
        Assert.Equal(5, row.MaxConcurrentRuns);
        Assert.Equal("second", row.UpdatedBy);
    }

    private SupervisorSettingsStore CreateStore(int maxConcurrentRuns = SupervisorConcurrencyLimits.Default)
    {
        var time = new ManualTimeProvider(Now);
        return new SupervisorSettingsStore(
            Database.CreateFactory(),
            time,
            Options.Create(new SupervisorOptions
            {
                WorkerId = "settings-test",
                MaxConcurrentRuns = maxConcurrentRuns
            }),
            NullLogger<SupervisorSettingsStore>.Instance);
    }
}
