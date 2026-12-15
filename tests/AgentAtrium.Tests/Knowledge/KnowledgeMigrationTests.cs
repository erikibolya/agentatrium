using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Knowledge;

/// <summary>
/// Applies every migration to a brand-new database, then writes and reads a knowledge document and
/// a citation. This proves the AddKnowledge migration is complete on a fresh install, not only on
/// the collection database the other tests share.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class KnowledgeMigrationTests(PostgresFixture fixture)
{
    [Fact]
    public async Task FreshDatabase_AppliesTheKnowledgeMigrationAndPersistsBothTables()
    {
        await using var database = await TemporaryDatabase.CreateAsync(fixture.ConnectionString);

        Guid projectId;
        Guid roleId;
        Guid documentId;
        Guid runId;
        Guid taskId;

        await using (var db = database.CreateDbContext())
        {
            await db.Database.MigrateAsync();

            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.Contains("20261209002400_AddKnowledge", await db.Database.GetAppliedMigrationsAsync());

            var suffix = Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;
            var role = new Role
            {
                Name = $"migration-role-{suffix}",
                AgentName = "builder",
                Model = "fake/fake-model",
                SystemPrompt = "test",
                PermissionsJson = "{}"
            };
            var project = new Project
            {
                Name = $"migration-project-{suffix}",
                RepoPath = Path.Combine(Path.GetTempPath(), "atrium-migration", suffix),
                DefaultBranch = "dev",
                CreatedAt = now
            };
            var agent = new AgentInstance
            {
                Project = project,
                Role = role,
                DisplayName = "Migrated agent",
                Initials = "MA",
                Color = "#000000",
                DeskIndex = 0
            };
            var task = new TaskItem
            {
                Project = project,
                RoleId = role.Id,
                Title = "Migration task",
                Description = "migration",
                AcceptanceCriteria = "migration",
                Status = WorkItemStatus.Review,
                Attempts = 1,
                AgentAttempts = 1,
                MaxAttempts = 3,
                CreatedAt = now,
                AvailableAt = now
            };
            var run = new Run
            {
                Task = task,
                Agent = agent,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = now,
                EndedAt = now
            };
            var document = new KnowledgeDocument
            {
                Project = project,
                Scope = KnowledgeScope.Role,
                Role = role,
                Key = "migration-rule",
                Title = "Migration rule",
                Body = "The migration created every column.",
                Pinned = true,
                Tags = ["migration", "deploy"],
                Status = KnowledgeStatus.Active,
                CreatedBy = KnowledgeActors.Human,
                ApprovedBy = KnowledgeActors.Human,
                CreatedAt = now,
                UpdatedAt = now,
                ActivatedAt = now,
                ReviewAfter = now.AddDays(30),
                EmbeddingStatus = "Ready",
                EmbeddingContentHash = "abc123",
                EmbeddingJson = "[1,2,3]",
                EmbeddedAt = now
            };

            db.AddRange(project, role, agent, task, run, document);
            await db.SaveChangesAsync();

            db.KnowledgeCitations.Add(new KnowledgeCitation
            {
                Run = run,
                Document = document,
                ProjectId = project.Id,
                Scope = KnowledgeScope.Role,
                Title = "Migration rule",
                Excerpt = "The migration created every column.",
                Marker = "K1",
                EntryVersion = 2,
                SourceTaskId = task.Id,
                CreatedAt = now
            });
            await db.SaveChangesAsync();

            projectId = project.Id;
            roleId = role.Id;
            documentId = document.Id;
            runId = run.Id;
            taskId = task.Id;
        }

        await using (var db = database.CreateDbContext())
        {
            var document = await db.KnowledgeDocuments
                .AsNoTracking()
                .SingleAsync(row => row.Id == documentId);
            Assert.Equal(projectId, document.ProjectId);
            Assert.Equal(roleId, document.RoleId);
            Assert.Equal(KnowledgeScope.Role, document.Scope);
            Assert.Equal(KnowledgeStatus.Active, document.Status);
            Assert.NotNull(document.ReviewAfter);
            Assert.True(document.Pinned);
            Assert.Equal(["migration", "deploy"], document.Tags);
            Assert.Equal("[1,2,3]", document.EmbeddingJson);
            Assert.Equal("abc123", document.EmbeddingContentHash);

            var citation = await db.KnowledgeCitations
                .AsNoTracking()
                .SingleAsync(row => row.RunId == runId && row.DocumentId == documentId);
            Assert.Equal(projectId, citation.ProjectId);
            Assert.Equal("The migration created every column.", citation.Excerpt);
            Assert.Equal("K1", citation.Marker);
            Assert.Equal(2, citation.EntryVersion);
            Assert.Equal(taskId, citation.SourceTaskId);
        }
    }
}
