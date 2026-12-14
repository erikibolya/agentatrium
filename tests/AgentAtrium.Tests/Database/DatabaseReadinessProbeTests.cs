using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class DatabaseReadinessProbeTests(PostgresFixture fixture)
{
    [Fact]
    public async Task PendingMigrations_ReportNotReady_UntilTheSchemaIsMigrated()
    {
        await using var temporary = await TemporaryDatabase.CreateAsync(fixture.ConnectionString);
        var probe = new DatabaseReadinessProbe(temporary.CreateFactory());

        var before = await probe.CheckAsync();

        Assert.False(before.Ready);
        Assert.Equal(DatabaseReadinessProbe.MigrationsPending, before.Status);
        Assert.True(before.PendingMigrations > 0);

        await using (var db = temporary.CreateDbContext())
        {
            await db.Database.MigrateAsync();
        }

        var after = await probe.CheckAsync();

        Assert.True(after.Ready);
        Assert.Equal(DatabaseReadinessProbe.Ok, after.Status);
        Assert.True(after.AppliedMigrations > 0);
        Assert.Equal(0, after.PendingMigrations);
    }
}
