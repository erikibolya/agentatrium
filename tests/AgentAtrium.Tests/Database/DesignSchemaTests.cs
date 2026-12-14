using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// The AddDesignStudio migration must apply on a fresh database, match the EF model and roll back
/// cleanly, because the design tables and the task kind/link columns are the D1 foundation.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class DesignSchemaTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string PreviousMigration = "20261209055855_AddKnowledgeCuration";

    [Fact]
    public async Task FreshDatabase_AppliesDesignMigrationWithoutPendingMigrations()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();

            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.False(db.Database.HasPendingModelChanges());

            var migrations = db.Database.GetMigrations().ToList();
            Assert.Contains(migrations, migration => migration.EndsWith("_AddDesignStudio", StringComparison.Ordinal));
        }

        foreach (var table in new[]
                 {
                     "DesignStudies",
                     "DesignVariants",
                     "DesignComments",
                     "DesignDecisions"
                 })
        {
            Assert.True(
                await SchemaCatalog.TableExistsAsync(temp.ConnectionString, table),
                $"{table} was not created.");
        }

        foreach (var column in new[]
                 {
                     "Kind", "SourceDesignStudyId", "BaseBranch", "BaseCommit"
                 })
        {
            Assert.True(
                await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "TaskItems", column),
                $"TaskItems.{column} was not created.");
        }

        foreach (var column in new[]
                 {
                     "ProjectId", "TaskId", "Title", "Brief", "BriefApprovedAt", "BriefApprovedBy",
                     "Status", "Round", "MaxRounds", "VariantCount", "SelectedVariantId",
                     "SelectedVariantHash", "ApprovedAt", "ApprovedBy", "ImplementationTaskId",
                     "BranchName", "BaseCommit", "BranchRetained", "AdapterKey", "CreatedAt", "UpdatedAt"
                 })
        {
            Assert.True(
                await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "DesignStudies", column),
                $"DesignStudies.{column} was not created.");
        }

        var studyIndexes = await SchemaCatalog.IndexesAsync(temp.ConnectionString, "DesignStudies");
        Assert.Contains("ux_design_studies_task", studyIndexes.Keys);
        Assert.Contains("ux_design_studies_implementation_task", studyIndexes.Keys);

        var variantIndexes = await SchemaCatalog.IndexesAsync(temp.ConnectionString, "DesignVariants");
        Assert.Contains("ux_design_variants_study_round_index", variantIndexes.Keys);
        Assert.Contains(
            "UNIQUE",
            variantIndexes["ux_design_variants_study_round_index"],
            StringComparison.OrdinalIgnoreCase);

        var decisionIndexes = await SchemaCatalog.IndexesAsync(temp.ConnectionString, "DesignDecisions");
        Assert.Contains("ux_design_decisions_study_approve", decisionIndexes.Keys);
        Assert.Contains(
            "Approve",
            decisionIndexes["ux_design_decisions_study_approve"],
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task DesignMigration_RollsBackToThePreviousSchemaAndReapplies()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);
        await using var db = temp.CreateDbContext();
        await db.Database.MigrateAsync();

        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration);

        Assert.False(await SchemaCatalog.TableExistsAsync(temp.ConnectionString, "DesignStudies"));
        Assert.False(await SchemaCatalog.TableExistsAsync(temp.ConnectionString, "DesignVariants"));
        Assert.False(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "TaskItems", "Kind"));
        Assert.False(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "TaskItems", "SourceDesignStudyId"));

        await migrator.MigrateAsync();

        Assert.True(await SchemaCatalog.TableExistsAsync(temp.ConnectionString, "DesignStudies"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "TaskItems", "Kind"));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
    }
}
