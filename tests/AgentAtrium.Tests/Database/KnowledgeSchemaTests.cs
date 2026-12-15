using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class KnowledgeSchemaTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task FreshDatabase_AppliesKnowledgeMigrationWithoutPendingMigrations()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();

            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            var migrations = db.Database.GetMigrations().ToList();
            var knowledge = migrations.FindIndex(
                migration => migration.EndsWith("_AddKnowledge", StringComparison.Ordinal));
            Assert.True(knowledge >= 0, "The AddKnowledge migration was not discovered.");
            Assert.True(
                knowledge > migrations.FindIndex(
                    migration => migration.EndsWith("_AddProjectMemberships", StringComparison.Ordinal)),
                "AddKnowledge must append after the previous migrations.");
            Assert.False(db.Database.HasPendingModelChanges());
        }

        foreach (var table in new[]
                 {
                     "KnowledgeEntries",
                     "KnowledgeEntryVersions",
                     "KnowledgeEntryAudits"
                 })
        {
            Assert.True(
                await SchemaCatalog.TableExistsAsync(temp.ConnectionString, table),
                $"{table} was not created.");
        }

        foreach (var column in new[]
                 {
                     "ProjectId", "Scope", "RoleId", "Title", "NormalizedTitle", "Body", "Tags",
                     "Status", "Pinned", "SourceKind", "SourceTaskId", "SourceRunId", "Author",
                     "AuthorAccountId", "CreatedAt", "UpdatedAt", "ApprovedBy", "ApprovedAt",
                     "SupersededById", "RevisionOfEntryId", "ReviewAfter", "ContentHash", "Version",
                     "EmbeddingVector", "EmbeddingModel", "EmbeddingStatus", "EmbeddingFailure",
                     "EmbeddingError", "EmbeddedAt"
                 })
        {
            Assert.True(
                await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "KnowledgeEntries", column),
                $"KnowledgeEntries.{column} was not created.");
        }

        Assert.Equal(
            "jsonb",
            await SchemaCatalog.ColumnDataTypeAsync(temp.ConnectionString, "KnowledgeEntries", "Tags"));
        Assert.Equal(
            "tsvector",
            await SchemaCatalog.ColumnUdtNameAsync(temp.ConnectionString, "KnowledgeEntries", "SearchVector"));
        Assert.Equal(
            "uuid",
            await SchemaCatalog.ColumnDataTypeAsync(temp.ConnectionString, "KnowledgeEntries", "ProjectId"));
        Assert.Equal(
            "_float4",
            await SchemaCatalog.ColumnUdtNameAsync(temp.ConnectionString, "KnowledgeEntries", "EmbeddingVector"));

        Assert.True(await SchemaCatalog.ForeignKeyExistsAsync(
            temp.ConnectionString, "KnowledgeEntries", "Projects"));
        Assert.True(await SchemaCatalog.ForeignKeyExistsAsync(
            temp.ConnectionString, "KnowledgeEntryVersions", "KnowledgeEntries"));
        Assert.True(await SchemaCatalog.ForeignKeyExistsAsync(
            temp.ConnectionString, "KnowledgeEntryAudits", "KnowledgeEntries"));

        foreach (var column in new[]
                 {
                     "KnowledgeEntryId", "Version", "Kind", "Title", "NormalizedTitle", "Body",
                     "Tags", "ContentHash", "Author", "CreatedAt"
                 })
        {
            Assert.True(
                await SchemaCatalog.ColumnExistsAsync(
                    temp.ConnectionString, "KnowledgeEntryVersions", column),
                $"KnowledgeEntryVersions.{column} was not created.");
        }

        foreach (var column in new[] { "KnowledgeEntryId", "Action", "Actor", "Detail", "RelatedEntryId", "CreatedAt" })
        {
            Assert.True(
                await SchemaCatalog.ColumnExistsAsync(
                    temp.ConnectionString, "KnowledgeEntryAudits", column),
                $"KnowledgeEntryAudits.{column} was not created.");
        }

        var entries = await SchemaCatalog.IndexesAsync(temp.ConnectionString, "KnowledgeEntries");
        Assert.Contains("ix_knowledge_entries_project_scope_status", entries.Keys);
        Assert.Contains("ix_knowledge_entries_project_status_updated", entries.Keys);
        Assert.DoesNotContain("ix_knowledge_entries_project_role", entries.Keys);
        Assert.Contains("IX_KnowledgeEntries_RoleId", entries.Keys);
        Assert.Contains("ux_knowledge_entries_project_role_active", entries.Keys);
        Assert.Contains("ux_knowledge_entries_active_title", entries.Keys);
        Assert.Contains(
            "Scope",
            entries["ux_knowledge_entries_project_role_active"],
            StringComparison.Ordinal);
        Assert.Contains(
            "Active",
            entries["ux_knowledge_entries_project_role_active"],
            StringComparison.Ordinal);
        Assert.Contains(
            "NormalizedTitle",
            entries["ux_knowledge_entries_active_title"],
            StringComparison.Ordinal);
        Assert.Contains(
            "'Project'",
            entries["ux_knowledge_entries_active_title"],
            StringComparison.Ordinal);
        Assert.Contains(
            "'Active'",
            entries["ux_knowledge_entries_active_title"],
            StringComparison.Ordinal);
        Assert.Contains("ix_knowledge_entries_search_vector", entries.Keys);
        Assert.Contains("USING gin", entries["ix_knowledge_entries_search_vector"], StringComparison.OrdinalIgnoreCase);

        if (await SchemaCatalog.ExtensionExistsAsync(temp.ConnectionString, "pg_trgm"))
        {
            Assert.Contains("ix_knowledge_entries_title_trgm", entries.Keys);
            Assert.Contains(
                "gin_trgm_ops",
                entries["ix_knowledge_entries_title_trgm"],
                StringComparison.Ordinal);
        }

        var versions = await SchemaCatalog.IndexesAsync(temp.ConnectionString, "KnowledgeEntryVersions");
        Assert.Contains("ux_knowledge_versions_entry_version", versions.Keys);
        Assert.Contains(
            "UNIQUE",
            versions["ux_knowledge_versions_entry_version"],
            StringComparison.OrdinalIgnoreCase);

        var audits = await SchemaCatalog.IndexesAsync(temp.ConnectionString, "KnowledgeEntryAudits");
        Assert.Contains("ix_knowledge_audits_entry_created", audits.Keys);
    }

    [Fact]
    public async Task Model_MatchesTheLatestKnowledgeMigrationSnapshot()
    {
        await using var db = Database.CreateDbContext();
        Assert.False(db.Database.HasPendingModelChanges());
    }
}
