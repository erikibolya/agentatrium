using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Knowledge;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// The post-run extractor is deterministic, idempotent and can only propose. These tests use the
/// real EF curation service: a successful run summary, reviewer findings, an incident fix and a
/// documentation change become Proposed rows linked to the source task and run, a second pass
/// creates nothing, and nothing becomes active.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class KnowledgeProposalExtractorTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private KnowledgeProposalExtractor NewExtractor(bool enabled = true, int maxProposals = 16) =>
        new(
            Database.CreateFactory(),
            Options.Create(new KnowledgeExtractionOptions
            {
                Enabled = enabled,
                MaxProposalsPerRun = maxProposals
            }),
            TimeProvider.System,
            NullLogger<KnowledgeProposalExtractor>.Instance);

    [Fact]
    public async Task SuccessfulRunAndReviewFindings_ProduceOneDedupedProposalPerFinding_WithSourceLinks_AndNoActivation()
    {
        var project = await NewProjectAsync();
        var role = await NewRoleAsync();
        var taskId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var extractor = NewExtractor();

        var request = new KnowledgeExtractionRequest
        {
            ProjectId = project.Id,
            TaskId = taskId,
            RunId = runId,
            RoleId = role.Id,
            TaskTitle = "Fix the deployment incident",
            RunSummary = "The deployment outage was resolved by rolling the release back and re-running the migration.",
            DiffStat = "docs/RUNBOOK.md | 24 +++++++++++++++++++\nweb/app.css | 2 +-\n",
            ReviewerFeedback = "Keep the rollback instructions close to the release steps.",
            Findings =
            [
                new KnowledgeExtractionFinding("src/Api/Deploy.cs", 42, "Major", "Handle the failed migration explicitly."),
                new KnowledgeExtractionFinding("src/Api/Deploy.cs", 42, "Major", "Handle the failed migration explicitly."),
                new KnowledgeExtractionFinding("docs/RUNBOOK.md", null, "Minor", "Describe the rollback order.")
            ],
            Phase = KnowledgeExtractionPhase.ReviewVerdict
        };

        var result = await extractor.ExtractAsync(request);

        // Run lesson, incident fix, documentation practice and two distinct reviewer findings.
        Assert.Equal(5, result.ProposedCount);
        Assert.Equal(5, result.EntryIds.Count);
        Assert.Equal(1, result.SkippedCount);

        await using var db = Database.CreateDbContext();
        var rows = await db.KnowledgeEntries.AsNoTracking().ToListAsync();
        Assert.Equal(5, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal(KnowledgeStatus.Proposed, row.Status);
            Assert.Equal(project.Id, row.ProjectId);
            Assert.Equal(taskId, row.SourceTaskId);
            Assert.Equal(runId, row.SourceRunId);
            Assert.Equal(KnowledgeSourceKind.Run, row.SourceKind);
            Assert.Equal(KnowledgeScope.Role, row.Scope);
            Assert.Equal(role.Id, row.RoleId);
            Assert.Null(row.ApprovedBy);
            Assert.Null(row.ApprovedAt);
        });

        Assert.Equal(2, rows.Count(row => row.NormalizedTitle.StartsWith("review finding:", StringComparison.Ordinal)));
        Assert.Single(rows, row => row.NormalizedTitle.StartsWith("incident fix:", StringComparison.Ordinal));
        Assert.Single(rows, row => row.NormalizedTitle.StartsWith("documentation practice:", StringComparison.Ordinal));
        Assert.Single(rows, row => row.NormalizedTitle.StartsWith("run lesson:", StringComparison.Ordinal));
        Assert.Contains(rows, row => row.Tags.Contains("incident"));
        Assert.Contains(rows, row => row.Tags.Contains("docs"));
        Assert.Contains(rows, row => row.Tags.Contains("review"));

        // Injections read active rows only, so nothing derived from the run is exposed yet.
        var service = new KnowledgeCurationService(Database.CreateFactory(), TimeProvider.System);
        Assert.Empty(await service.ListActiveAsync(project.Id));
        Assert.Empty(await service.SearchAsync(new KnowledgeSearchRequest
        {
            ProjectId = project.Id,
            Query = "deployment"
        }));
        foreach (var id in result.EntryIds)
        {
            Assert.Null(await service.GetActiveAsync(project.Id, id));
        }

        // A second pass over the same task and run is a no-op.
        var second = await extractor.ExtractAsync(request);
        Assert.Equal(0, second.ProposedCount);
        Assert.Empty(second.EntryIds);

        await using var verification = Database.CreateDbContext();
        Assert.Equal(5, await verification.KnowledgeEntries.CountAsync());
        Assert.Equal(5, await verification.KnowledgeEntryAudits.CountAsync());
        Assert.Empty(await verification.KnowledgeEntries
            .Where(entry => entry.Status != KnowledgeStatus.Proposed)
            .ToListAsync());
    }

    [Fact]
    public async Task Extraction_ClassifiesProposalsOnlyIntoTheRunsOwnProject()
    {
        var projectA = await NewProjectAsync();
        var projectB = await NewProjectAsync();
        var roleA = await NewRoleAsync();
        var roleB = await NewRoleAsync();
        var taskId = Guid.NewGuid();
        var runId = Guid.NewGuid();

        var extractor = NewExtractor();
        var result = await extractor.ExtractAsync(new KnowledgeExtractionRequest
        {
            ProjectId = projectA.Id,
            TaskId = taskId,
            RunId = runId,
            RoleId = roleA.Id,
            TaskTitle = "Fix the invoice acceptance flow",
            RunSummary = "The invoice acceptance flow now validates every parsed field before it is stored.",
            DiffStat = "docs/PLAN.md | 4 ++--\n",
            Findings =
            [
                new KnowledgeExtractionFinding("src/AgentAtrium.Web/Pages/Invoice.razor", 12, "Minor", "Use the shared validation helper.")
            ],
            Phase = KnowledgeExtractionPhase.ReviewVerdict
        });

        Assert.True(result.ProposedCount >= 3);

        await using var db = Database.CreateDbContext();
        var projectARows = await db.KnowledgeEntries
            .Where(entry => entry.ProjectId == projectA.Id)
            .ToListAsync();
        Assert.Equal(result.ProposedCount, projectARows.Count);
        Assert.All(projectARows, row =>
        {
            Assert.Equal(projectA.Id, row.ProjectId);
            Assert.Equal(roleA.Id, row.RoleId);
            Assert.NotEqual(projectB.Id, row.ProjectId);
            Assert.NotEqual(roleB.Id, row.RoleId);
        });

        Assert.Empty(await db.KnowledgeEntries
            .Where(entry => entry.ProjectId == projectB.Id)
            .ToListAsync());

        var service = new KnowledgeCurationService(Database.CreateFactory(), TimeProvider.System);
        Assert.Empty(await service.ListProposedAsync(projectB.Id));
        Assert.Empty(await service.ListActiveAsync(projectB.Id));
    }

    [Fact]
    public async Task DisabledExtractor_WritesNothing()
    {
        var project = await NewProjectAsync();
        var extractor = NewExtractor(enabled: false);

        var result = await extractor.ExtractAsync(new KnowledgeExtractionRequest
        {
            ProjectId = project.Id,
            TaskId = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            TaskTitle = "A successful run",
            RunSummary = "This summary would be a proposal if extraction were enabled.",
            Phase = KnowledgeExtractionPhase.RunSucceeded
        });

        Assert.Equal(0, result.ProposedCount);

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.KnowledgeEntries.CountAsync());
    }

    private async Task<Project> NewProjectAsync()
    {
        var project = TestData.NewProject($"extraction-{Guid.NewGuid():N}");
        await using var db = Database.CreateDbContext();
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project;
    }

    private async Task<Role> NewRoleAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var role = new Role
        {
            Name = $"extraction-role-{suffix}",
            AgentName = $"extraction-agent-{suffix}",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };

        await using var db = Database.CreateDbContext();
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        return role;
    }
}
