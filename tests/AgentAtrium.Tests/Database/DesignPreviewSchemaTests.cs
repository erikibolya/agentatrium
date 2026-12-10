using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// The D5 migration adds the preview session table and its one-active-session fence, applies on a
/// fresh database without pending model changes and rolls back to the D4 schema.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class DesignPreviewSchemaTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string PreviousMigration = "20261209184004_AddSupervisorLease";

    [Fact]
    public async Task FreshDatabase_AppliesPreviewMigrationWithoutPendingMigrations()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();

            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.False(db.Database.HasPendingModelChanges());
            Assert.Contains(
                db.Database.GetMigrations(),
                migration => migration.EndsWith("_AddDesignPreviewSessions", StringComparison.Ordinal));
        }

        Assert.True(
            await SchemaCatalog.TableExistsAsync(temp.ConnectionString, "DesignPreviewSessions"));

        foreach (var column in new[]
                 {
                     "StudyId", "VariantId", "Status", "TokenHash", "ContainerId",
                     "InstanceUrl", "StartedAt", "ExpiresAt", "StoppedAt", "LastError",
                     "StartedByAccountId"
                 })
        {
            Assert.True(
                await SchemaCatalog.ColumnExistsAsync(
                    temp.ConnectionString,
                    "DesignPreviewSessions",
                    column),
                $"DesignPreviewSessions.{column} was not created.");
        }

        // Neither the signed URL nor the raw token has a column; the token hash is the only
        // durable copy and a database snapshot cannot replay a live preview.
        Assert.False(await SchemaCatalog.ColumnExistsAsync(
            temp.ConnectionString,
            "DesignPreviewSessions",
            "Url"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(
            temp.ConnectionString,
            "DesignPreviewSessions",
            "TokenHash"));

        var indexes = await SchemaCatalog.IndexesAsync(temp.ConnectionString, "DesignPreviewSessions");
        Assert.Contains("ux_design_preview_sessions_study_active", indexes.Keys);
        Assert.Contains(
            "UNIQUE",
            indexes["ux_design_preview_sessions_study_active"],
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "Ready",
            indexes["ux_design_preview_sessions_study_active"],
            StringComparison.Ordinal);
        Assert.Contains(
            "StopFailed",
            indexes["ux_design_preview_sessions_study_active"],
            StringComparison.Ordinal);
        Assert.Contains("ix_design_preview_sessions_study_started", indexes.Keys);
    }

    [Fact]
    public async Task PreviewMigration_RollsBackToTheD4SchemaAndReapplies()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);
        await using var db = temp.CreateDbContext();
        await db.Database.MigrateAsync();

        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration);

        Assert.False(await SchemaCatalog.TableExistsAsync(
            temp.ConnectionString,
            "DesignPreviewSessions"));
        Assert.True(await SchemaCatalog.TableExistsAsync(temp.ConnectionString, "DesignStudies"));

        await migrator.MigrateAsync();

        Assert.True(await SchemaCatalog.TableExistsAsync(
            temp.ConnectionString,
            "DesignPreviewSessions"));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
    }
}
