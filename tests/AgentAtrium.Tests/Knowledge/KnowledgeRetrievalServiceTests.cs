using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Knowledge;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Knowledge;

[Collection(DatabaseCollection.Name)]
public sealed class KnowledgeRetrievalServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Hybrid_ReturnsFullTextOnlyAndVectorOnlyEntries_InStableOrder()
    {
        var admin = await NewAccountAsync("hybrid-admin");
        var project = await NewProjectAsync(admin);
        var embeddings = new FakeKnowledgeEmbeddingClient(VectorForHybrid);
        var curation = KnowledgeTestSupport.CreateCurationService(Database.CreateFactory(), embeddings);

        var fullTextOnly = await ApproveAsync(
            curation,
            admin,
            project.Id,
            "Deployment checklist",
            "Use the deploy pipeline and verify the health endpoint.",
            ["ops"]);
        var vectorOnly = await ApproveAsync(
            curation,
            admin,
            project.Id,
            "Release choreography",
            "Coordinate the final sequence.",
            ["ops"]);
        var unrelated = await ApproveAsync(
            curation,
            admin,
            project.Id,
            "Unrelated choreography",
            "Coordinate the final sequence.",
            ["ops"]);

        var retrieval = NewRetrieval(embeddings);

        var first = await retrieval.SearchAsync(new KnowledgeRetrievalRequest
        {
            ProjectId = project.Id,
            Query = "deploy",
            Limit = 10
        });
        var second = await retrieval.SearchAsync(new KnowledgeRetrievalRequest
        {
            ProjectId = project.Id,
            Query = "deploy",
            Limit = 10
        });

        Assert.Equal("hybrid", first.Mode);
        Assert.Equal(2, first.Hits.Count);
        Assert.DoesNotContain(first.Hits, hit => hit.EntryId == unrelated);
        Assert.Equal(
            first.Hits.Select(hit => hit.EntryId).ToArray(),
            second.Hits.Select(hit => hit.EntryId).ToArray());

        var fullTextHit = Assert.Single(first.Hits, hit => hit.EntryId == fullTextOnly);
        Assert.True(fullTextHit.MatchedFullText);
        Assert.False(fullTextHit.MatchedVector);

        var vectorHit = Assert.Single(first.Hits, hit => hit.EntryId == vectorOnly);
        Assert.False(vectorHit.MatchedFullText);
        Assert.True(vectorHit.MatchedVector);
    }

    [Fact]
    public async Task VectorOnlySignal_ReturnsVectorMode_AndExcludesBelowThresholdVectors()
    {
        var admin = await NewAccountAsync("vector-only-admin");
        var project = await NewProjectAsync(admin);
        var embeddings = new FakeKnowledgeEmbeddingClient(VectorForVectorOnly);
        var curation = KnowledgeTestSupport.CreateCurationService(Database.CreateFactory(), embeddings);

        var relevant = await ApproveAsync(
            curation,
            admin,
            project.Id,
            "Release choreography",
            "Coordinate the final sequence.",
            ["ops"]);
        var unrelated = await ApproveAsync(
            curation,
            admin,
            project.Id,
            "Quiet documentation",
            "A note that no reader searches for.",
            ["ops"]);

        var result = await NewRetrieval(embeddings).SearchAsync(new KnowledgeRetrievalRequest
        {
            ProjectId = project.Id,
            Query = "orchestration",
            Limit = 10
        });

        Assert.Equal("vector", result.Mode);
        Assert.Null(result.EmbeddingCondition);
        var hit = Assert.Single(result.Hits);
        Assert.Equal(relevant, hit.EntryId);
        Assert.False(hit.MatchedFullText);
        Assert.True(hit.MatchedVector);
        Assert.DoesNotContain(result.Hits, candidate => candidate.EntryId == unrelated);
    }

    [Fact]
    public async Task TagAndScopeFilters_ApplyToBothSignals()
    {
        var admin = await NewAccountAsync("filter-admin");
        var project = await NewProjectAsync(admin);
        var firstRole = await NewRoleAsync();
        var secondRole = await NewRoleAsync();
        var embeddings = new FakeKnowledgeEmbeddingClient(_ => new[] { 0f, 1f });
        var curation = KnowledgeTestSupport.CreateCurationService(Database.CreateFactory(), embeddings);

        var projectEntry = await ApproveAsync(
            curation,
            admin,
            project.Id,
            "Project deploy runbook",
            "The deploy runbook for this project.",
            ["ops"]);
        var roleEntry = await ApproveAsync(
            curation,
            admin,
            project.Id,
            "Reviewer deploy runbook",
            "The deploy runbook for reviewers.",
            ["review"],
            KnowledgeScope.Role,
            firstRole.Id);

        var retrieval = NewRetrieval(embeddings);

        var tagged = await retrieval.SearchAsync(new KnowledgeRetrievalRequest
        {
            ProjectId = project.Id,
            Query = "deploy",
            Tags = ["ops"]
        });
        Assert.Single(tagged.Hits);
        Assert.Equal(projectEntry, tagged.Hits[0].EntryId);

        var roleScoped = await retrieval.SearchAsync(new KnowledgeRetrievalRequest
        {
            ProjectId = project.Id,
            Query = "deploy",
            Scope = KnowledgeScope.Role,
            RoleId = firstRole.Id
        });
        Assert.Single(roleScoped.Hits);
        Assert.Equal(roleEntry, roleScoped.Hits[0].EntryId);

        var projectScoped = await retrieval.SearchAsync(new KnowledgeRetrievalRequest
        {
            ProjectId = project.Id,
            Query = "deploy",
            Scope = KnowledgeScope.Project
        });
        Assert.Single(projectScoped.Hits);
        Assert.Equal(projectEntry, projectScoped.Hits[0].EntryId);

        var otherRole = await retrieval.SearchAsync(new KnowledgeRetrievalRequest
        {
            ProjectId = project.Id,
            Query = "deploy",
            Scope = KnowledgeScope.Role,
            RoleId = secondRole.Id
        });
        Assert.Empty(otherRole.Hits);
    }

    [Fact]
    public async Task Query_CannotReturnAnotherProjectsEntries()
    {
        var admin = await NewAccountAsync("cross-project-admin");
        var projectA = await NewProjectAsync(admin);
        var projectB = await NewProjectAsync(admin);
        var embeddings = new FakeKnowledgeEmbeddingClient(_ => new[] { 1f, 0f });
        var curation = KnowledgeTestSupport.CreateCurationService(Database.CreateFactory(), embeddings);

        var foreign = await ApproveAsync(
            curation,
            admin,
            projectB.Id,
            "Project B deploy secret",
            "A deploy runbook that project A must never see.",
            ["ops"]);

        var retrieval = NewRetrieval(embeddings);

        var resultA = await retrieval.SearchAsync(new KnowledgeRetrievalRequest
        {
            ProjectId = projectA.Id,
            Query = "deploy"
        });
        Assert.Empty(resultA.Hits);

        var resultB = await retrieval.SearchAsync(new KnowledgeRetrievalRequest
        {
            ProjectId = projectB.Id,
            Query = "deploy"
        });
        Assert.Single(resultB.Hits);
        Assert.Equal(foreign, resultB.Hits[0].EntryId);
    }

    [Fact]
    public async Task DimensionMismatch_IsATypedConditionAndFullTextStillReturns()
    {
        var admin = await NewAccountAsync("dimension-retrieval-admin");
        var project = await NewProjectAsync(admin);
        var embeddings = new FakeKnowledgeEmbeddingClient(_ => new[] { 1f, 0f });
        var curation = KnowledgeTestSupport.CreateCurationService(Database.CreateFactory(), embeddings);

        var entryId = await ApproveAsync(
            curation,
            admin,
            project.Id,
            "Deployment runbook",
            "Use the deploy pipeline and verify the health endpoint.",
            ["ops"]);
        await SetVectorAsync(entryId, [1f, 0f, 0f], "fake-embedding");

        var result = await NewRetrieval(embeddings).SearchAsync(new KnowledgeRetrievalRequest
        {
            ProjectId = project.Id,
            Query = "deploy"
        });

        Assert.Single(result.Hits);
        Assert.Equal(entryId, result.Hits[0].EntryId);
        Assert.Equal("full-text", result.Mode);
        Assert.Equal(EmbeddingFailureKind.DimensionMismatch, result.EmbeddingCondition!.Kind);
    }

    [Fact]
    public async Task ModelMismatch_IsATypedConditionAndFullTextStillReturns()
    {
        var admin = await NewAccountAsync("model-retrieval-admin");
        var project = await NewProjectAsync(admin);
        var embeddings = new FakeKnowledgeEmbeddingClient(_ => new[] { 1f, 0f });
        var curation = KnowledgeTestSupport.CreateCurationService(Database.CreateFactory(), embeddings);

        var entryId = await ApproveAsync(
            curation,
            admin,
            project.Id,
            "Deployment runbook",
            "Use the deploy pipeline and verify the health endpoint.",
            ["ops"]);
        await SetVectorAsync(entryId, [1f, 0f], "another-model");

        var result = await NewRetrieval(embeddings).SearchAsync(new KnowledgeRetrievalRequest
        {
            ProjectId = project.Id,
            Query = "deploy"
        });

        Assert.Single(result.Hits);
        Assert.Equal(entryId, result.Hits[0].EntryId);
        Assert.Equal("full-text", result.Mode);
        Assert.Equal(EmbeddingFailureKind.ModelMismatch, result.EmbeddingCondition!.Kind);
    }

    [Fact]
    public async Task DisabledProvider_ReturnsFullTextWithATypedCondition()
    {
        var admin = await NewAccountAsync("disabled-retrieval-admin");
        var project = await NewProjectAsync(admin);
        var embeddings = new FakeKnowledgeEmbeddingClient(_ => new[] { 1f, 0f });
        var curation = KnowledgeTestSupport.CreateCurationService(Database.CreateFactory(), embeddings);

        var entryId = await ApproveAsync(
            curation,
            admin,
            project.Id,
            "Deployment runbook",
            "Use the deploy pipeline and verify the health endpoint.",
            ["ops"]);
        embeddings.Enabled = false;

        var result = await NewRetrieval(embeddings).SearchAsync(new KnowledgeRetrievalRequest
        {
            ProjectId = project.Id,
            Query = "deploy"
        });

        Assert.Single(result.Hits);
        Assert.Equal(entryId, result.Hits[0].EntryId);
        Assert.Equal("full-text", result.Mode);
        Assert.Equal(EmbeddingFailureKind.Disabled, result.EmbeddingCondition!.Kind);
    }

    [Fact]
    public async Task UnreachableProvider_ReturnsFullTextWithATypedCondition()
    {
        var admin = await NewAccountAsync("unreachable-retrieval-admin");
        var project = await NewProjectAsync(admin);
        var embeddings = new FakeKnowledgeEmbeddingClient(_ => new[] { 1f, 0f });
        var curation = KnowledgeTestSupport.CreateCurationService(Database.CreateFactory(), embeddings);

        var entryId = await ApproveAsync(
            curation,
            admin,
            project.Id,
            "Deployment runbook",
            "Use the deploy pipeline and verify the health endpoint.",
            ["ops"]);
        embeddings.Failure = EmbeddingFailureKind.Unreachable;

        var result = await NewRetrieval(embeddings).SearchAsync(new KnowledgeRetrievalRequest
        {
            ProjectId = project.Id,
            Query = "deploy"
        });

        Assert.Single(result.Hits);
        Assert.Equal(entryId, result.Hits[0].EntryId);
        Assert.Equal("full-text", result.Mode);
        Assert.Equal(EmbeddingFailureKind.Unreachable, result.EmbeddingCondition!.Kind);
    }

    [Fact]
    public async Task ThrowingProvider_ReturnsFullTextWithATypedCondition()
    {
        var admin = await NewAccountAsync("throwing-retrieval-admin");
        var project = await NewProjectAsync(admin);
        var embeddings = new FakeKnowledgeEmbeddingClient(_ => new[] { 1f, 0f });
        var curation = KnowledgeTestSupport.CreateCurationService(Database.CreateFactory(), embeddings);

        var entryId = await ApproveAsync(
            curation,
            admin,
            project.Id,
            "Deployment runbook",
            "Use the deploy pipeline and verify the health endpoint.",
            ["ops"]);
        embeddings.ThrowOnEmbed = new HttpRequestException("host down");

        var result = await NewRetrieval(embeddings).SearchAsync(new KnowledgeRetrievalRequest
        {
            ProjectId = project.Id,
            Query = "deploy"
        });

        Assert.Single(result.Hits);
        Assert.Equal(entryId, result.Hits[0].EntryId);
        Assert.Equal("full-text", result.Mode);
        Assert.Equal(EmbeddingFailureKind.Unreachable, result.EmbeddingCondition!.Kind);
    }

    private KnowledgeRetrievalService NewRetrieval(IEmbeddingClient embeddings) =>
        new(
            Database.CreateFactory(),
            embeddings,
            NullLogger<KnowledgeRetrievalService>.Instance,
            Options.Create(new KnowledgeRetrievalOptions
            {
                SimilarityThreshold = 0.35,
                CandidateLimit = 50,
                MaxResults = 50
            }));

    private static IReadOnlyList<float> VectorForHybrid(string text)
    {
        if (string.Equals(text, "deploy", StringComparison.Ordinal))
        {
            return [1f, 0f];
        }

        if (text.Contains("deploy pipeline", StringComparison.OrdinalIgnoreCase))
        {
            return [0f, 1f];
        }

        if (text.Contains("release choreography", StringComparison.OrdinalIgnoreCase))
        {
            return [1f, 0f];
        }

        return [0f, 1f];
    }

    private static IReadOnlyList<float> VectorForVectorOnly(string text)
    {
        if (string.Equals(text, "orchestration", StringComparison.Ordinal))
        {
            return [1f, 0f];
        }

        if (text.Contains("Release choreography", StringComparison.OrdinalIgnoreCase))
        {
            return [1f, 0f];
        }

        return [0f, 1f];
    }

    private async Task<Guid> ApproveAsync(
        KnowledgeCurationService service,
        Account admin,
        Guid projectId,
        string title,
        string body,
        IReadOnlyList<string> tags,
        KnowledgeScope scope = KnowledgeScope.Project,
        Guid? roleId = null)
    {
        var proposed = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = projectId,
            Scope = scope,
            RoleId = roleId,
            Title = title,
            Body = body,
            Tags = tags,
            Actor = KnowledgeActor.System("agent-writer")
        });
        var approved = await service.ApproveAsync(projectId, proposed.Entry.Id, ActorFor(admin));
        return approved.Id;
    }

    private async Task SetVectorAsync(Guid entryId, float[] vector, string model)
    {
        await using var db = Database.CreateDbContext();
        var entry = await db.KnowledgeEntries.SingleAsync(row => row.Id == entryId);
        entry.EmbeddingVector = vector;
        entry.EmbeddingModel = model;
        entry.EmbeddedAt = DateTimeOffset.UtcNow;
        entry.EmbeddingStatus = "Ready";
        entry.EmbeddingFailure = null;
        await db.SaveChangesAsync();
    }

    private async Task<Project> NewProjectAsync(Account? owner = null)
    {
        var project = TestData.NewProject($"knowledge-retrieval-{Guid.NewGuid():N}");
        project.OwnerAccountId = owner?.Id;

        await using var db = Database.CreateDbContext();
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project;
    }

    private async Task<Account> NewAccountAsync(string displayName)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var account = new Account
        {
            DisplayName = displayName,
            Email = $"{displayName}-{suffix}@example.com",
            NormalizedEmail = $"{displayName}-{suffix}@example.com".ToLowerInvariant(),
            PasswordHash = "test-hash",
            SecurityStamp = suffix,
            Role = AccountRole.Admin
        };

        await using var db = Database.CreateDbContext();
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        return account;
    }

    private async Task<Role> NewRoleAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var role = new Role
        {
            Name = $"knowledge-retrieval-role-{suffix}",
            AgentName = $"knowledge-retrieval-agent-{suffix}",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };

        await using var db = Database.CreateDbContext();
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        return role;
    }

    private static KnowledgeActor ActorFor(Account account) =>
        new(account.DisplayName, account.Id);
}
