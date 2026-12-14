using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Knowledge;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Knowledge;

[Collection(DatabaseCollection.Name)]
public sealed class KnowledgeEmbeddingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task EmbeddingsDisabled_ProposalsStillWork_AndApprovalStoresTheTypedCondition()
    {
        var admin = await NewAccountAsync("disabled-embedding-admin");
        var project = await NewProjectAsync(admin);
        var embeddings = new FakeKnowledgeEmbeddingClient { Enabled = false };
        var service = NewService(embeddings);

        var proposed = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Deployment runbook",
            Body = "Use the deploy pipeline and verify the health endpoint.",
            Actor = KnowledgeActor.System("agent-writer")
        });

        Assert.Equal(KnowledgeStatus.Proposed, proposed.Entry.Status);

        var approved = await service.ApproveAsync(project.Id, proposed.Entry.Id, ActorFor(admin));

        Assert.Equal(KnowledgeStatus.Active, approved.Status);
        Assert.Null(approved.EmbeddingVector);
        Assert.Equal(EmbeddingFailureKind.Disabled, approved.EmbeddingFailure);
        Assert.Equal("Disabled", approved.EmbeddingStatus);
        Assert.False(embeddings.Calls > 0);

        var hits = await service.SearchAsync(new KnowledgeSearchRequest
        {
            ProjectId = project.Id,
            Query = "deployment"
        });
        Assert.Single(hits);
        Assert.Equal(proposed.Entry.Id, hits[0].Id);
    }

    [Fact]
    public async Task Approval_EmbedsTheEntryAndPersistsAPortableVectorModelAndTimestamp()
    {
        var admin = await NewAccountAsync("embedding-admin");
        var project = await NewProjectAsync(admin);
        var embeddings = new FakeKnowledgeEmbeddingClient(_ => new[] { 0.25f, 0.5f, 0.75f }, dimensions: 3);
        var service = NewService(embeddings);

        var proposed = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Release checklist",
            Body = "Tag the release and publish the image.",
            Tags = ["release", "ops"],
            Actor = KnowledgeActor.System("agent-writer")
        });

        Assert.Equal(0, embeddings.Calls);

        var approved = await service.ApproveAsync(project.Id, proposed.Entry.Id, ActorFor(admin));

        Assert.Equal(1, embeddings.Calls);
        Assert.NotNull(approved.EmbeddingVector);
        Assert.Equal([0.25f, 0.5f, 0.75f], approved.EmbeddingVector);
        Assert.Equal("fake-embedding", approved.EmbeddingModel);
        Assert.NotNull(approved.EmbeddedAt);
        Assert.Null(approved.EmbeddingFailure);
        Assert.Equal("Ready", approved.EmbeddingStatus);

        await using var db = Database.CreateDbContext();
        var stored = await db.KnowledgeEntries.AsNoTracking().SingleAsync(entry => entry.Id == proposed.Entry.Id);
        Assert.NotNull(stored.EmbeddingVector);
        Assert.Equal([0.25f, 0.5f, 0.75f], stored.EmbeddingVector);
        Assert.Equal("fake-embedding", stored.EmbeddingModel);
        Assert.NotNull(stored.EmbeddedAt);
    }

    [Fact]
    public async Task ActiveEdit_ReembedsOnlyWhenTheContentHashChanges()
    {
        var admin = await NewAccountAsync("edit-embedding-admin");
        var project = await NewProjectAsync(admin);
        var embeddings = new FakeKnowledgeEmbeddingClient(_ => new[] { 1f, 0f });
        var service = NewService(embeddings);

        var proposed = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Release checklist",
            Body = "Tag the release and publish the image.",
            Tags = ["release"],
            Actor = KnowledgeActor.System("agent-writer")
        });
        var approved = await service.ApproveAsync(project.Id, proposed.Entry.Id, ActorFor(admin));
        var firstVector = approved.EmbeddingVector;
        var firstEmbeddedAt = approved.EmbeddedAt;
        Assert.Equal(1, embeddings.Calls);

        var unchanged = await service.EditAsync(new KnowledgeEditRequest
        {
            ProjectId = project.Id,
            EntryId = approved.Id,
            Title = "Release checklist",
            Body = "Tag the release and publish the image.",
            Tags = ["release"],
            Actor = ActorFor(admin)
        });

        Assert.Equal(1, embeddings.Calls);
        Assert.Equal(firstVector, unchanged.EmbeddingVector);
        Assert.Equal(firstEmbeddedAt, unchanged.EmbeddedAt);

        var changed = await service.EditAsync(new KnowledgeEditRequest
        {
            ProjectId = project.Id,
            EntryId = approved.Id,
            Title = "Release checklist and rollback",
            Body = "Tag the release, publish the image and record the rollback command.",
            Tags = ["release", "rollback"],
            Actor = ActorFor(admin)
        });

        Assert.Equal(2, embeddings.Calls);
        Assert.NotEqual(approved.ContentHash, changed.ContentHash);
        Assert.NotNull(changed.EmbeddingVector);
        Assert.NotNull(changed.EmbeddedAt);
        Assert.True(changed.EmbeddedAt >= firstEmbeddedAt);
    }

    [Fact]
    public async Task RepeatedApproval_DoesNotReembedOrStripTheStoredVector()
    {
        var admin = await NewAccountAsync("repeat-approval-admin");
        var project = await NewProjectAsync(admin);
        var embeddings = new FakeKnowledgeEmbeddingClient(_ => new[] { 0.2f, 0.8f });
        var service = NewService(embeddings);

        var proposed = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Release checklist",
            Body = "Tag the release and publish the image.",
            Tags = ["release"],
            Actor = KnowledgeActor.System("agent-writer")
        });
        var first = await service.ApproveAsync(project.Id, proposed.Entry.Id, ActorFor(admin));
        Assert.Equal(1, embeddings.Calls);
        Assert.NotNull(first.EmbeddingVector);
        Assert.Equal([0.2f, 0.8f], first.EmbeddingVector);
        var firstEmbeddedAt = first.EmbeddedAt;
        var firstHash = first.ContentHash;

        // A second approval of the already-active entry is a no-op even when the provider is now
        // disabled: it must neither call the provider nor replace the stored vector with a failure.
        embeddings.Enabled = false;
        var repeated = await service.ApproveAsync(project.Id, proposed.Entry.Id, ActorFor(admin));

        Assert.Equal(KnowledgeStatus.Active, repeated.Status);
        Assert.Equal(1, embeddings.Calls);
        Assert.NotNull(repeated.EmbeddingVector);
        Assert.Equal([0.2f, 0.8f], repeated.EmbeddingVector);
        Assert.Equal("fake-embedding", repeated.EmbeddingModel);
        Assert.Equal(firstEmbeddedAt, repeated.EmbeddedAt);
        Assert.Equal(firstHash, repeated.ContentHash);
        Assert.Null(repeated.EmbeddingFailure);
        Assert.Equal("Ready", repeated.EmbeddingStatus);
    }

    [Fact]
    public async Task ActiveEdit_WhenReembedFails_ClearsTheStaleVectorAndFallsBackToFullText()
    {
        var admin = await NewAccountAsync("stale-edit-admin");
        var project = await NewProjectAsync(admin);
        var embeddings = new FakeKnowledgeEmbeddingClient(_ => new[] { 1f, 0f });
        var service = NewService(embeddings);

        var proposed = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Release checklist",
            Body = "Tag the release and publish the image.",
            Tags = ["release"],
            Actor = KnowledgeActor.System("agent-writer")
        });
        var approved = await service.ApproveAsync(project.Id, proposed.Entry.Id, ActorFor(admin));
        Assert.NotNull(approved.EmbeddingVector);

        embeddings.Failure = EmbeddingFailureKind.Unreachable;
        var edited = await service.EditAsync(new KnowledgeEditRequest
        {
            ProjectId = project.Id,
            EntryId = approved.Id,
            Title = "Release checklist and rollback",
            Body = "Tag the release, publish the image and record the rollback command.",
            Tags = ["release", "rollback"],
            Actor = ActorFor(admin)
        });

        Assert.Equal(KnowledgeStatus.Active, edited.Status);
        Assert.Null(edited.EmbeddingVector);
        Assert.Null(edited.EmbeddingModel);
        Assert.Null(edited.EmbeddedAt);
        Assert.Equal(EmbeddingFailureKind.Unreachable, edited.EmbeddingFailure);
        var hits = await service.SearchAsync(new KnowledgeSearchRequest
        {
            ProjectId = project.Id,
            Query = "rollback"
        });
        Assert.Single(hits);
        Assert.Equal(approved.Id, hits[0].Id);
    }

    [Fact]
    public async Task EmbeddingClientAbsent_ApprovalStillWorksAndStoresTheDisabledCondition()
    {
        var admin = await NewAccountAsync("absent-embedding-admin");
        var project = await NewProjectAsync(admin);
        var service = NewService(embeddings: null);

        var proposed = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Deployment runbook",
            Body = "Use the deploy pipeline and verify the health endpoint.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        var approved = await service.ApproveAsync(project.Id, proposed.Entry.Id, ActorFor(admin));

        Assert.Equal(KnowledgeStatus.Active, approved.Status);
        Assert.Null(approved.EmbeddingVector);
        Assert.Equal(EmbeddingFailureKind.Disabled, approved.EmbeddingFailure);
        Assert.Single(await service.SearchAsync(new KnowledgeSearchRequest
        {
            ProjectId = project.Id,
            Query = "deployment"
        }));
    }

    [Fact]
    public async Task UnreachableProvider_LeavesTheEntryActiveWithATypedConditionAndFullTextSearch()
    {
        var admin = await NewAccountAsync("failure-embedding-admin");
        var project = await NewProjectAsync(admin);
        var embeddings = new FakeKnowledgeEmbeddingClient
        {
            Failure = EmbeddingFailureKind.Unreachable
        };
        var service = NewService(embeddings);

        var proposed = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Deployment runbook",
            Body = "Use the deploy pipeline and verify the health endpoint.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        var approved = await service.ApproveAsync(project.Id, proposed.Entry.Id, ActorFor(admin));

        Assert.Equal(KnowledgeStatus.Active, approved.Status);
        Assert.Null(approved.EmbeddingVector);
        Assert.Null(approved.EmbeddedAt);
        Assert.Equal(EmbeddingFailureKind.Unreachable, approved.EmbeddingFailure);
        Assert.Equal("Unreachable", approved.EmbeddingStatus);
        Assert.False(string.IsNullOrWhiteSpace(approved.EmbeddingError));

        var hits = await service.SearchAsync(new KnowledgeSearchRequest
        {
            ProjectId = project.Id,
            Query = "deployment"
        });
        Assert.Single(hits);
    }

    [Fact]
    public async Task ThrowingProvider_DoesNotRollBackApprovalAndFullTextStillWorks()
    {
        var admin = await NewAccountAsync("throwing-embedding-admin");
        var project = await NewProjectAsync(admin);
        var embeddings = new FakeKnowledgeEmbeddingClient
        {
            ThrowOnEmbed = new HttpRequestException("embedding host down")
        };
        var service = NewService(embeddings);

        var proposed = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Deployment runbook",
            Body = "Use the deploy pipeline and verify the health endpoint.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        var approved = await service.ApproveAsync(project.Id, proposed.Entry.Id, ActorFor(admin));

        Assert.Equal(KnowledgeStatus.Active, approved.Status);
        Assert.Null(approved.EmbeddingVector);
        Assert.Equal(EmbeddingFailureKind.Unreachable, approved.EmbeddingFailure);

        // The active entry still feeds listing surfaces and full-text search despite the failure.
        Assert.Contains(
            approved.Id,
            (await service.ListActiveAsync(project.Id)).Select(entry => entry.Id));
        Assert.Single(await service.SearchAsync(new KnowledgeSearchRequest
        {
            ProjectId = project.Id,
            Query = "deployment"
        }));
    }

    [Fact]
    public async Task DimensionMismatch_IsStoredAsATypedCondition_AndTheEntryStaysActive()
    {
        var admin = await NewAccountAsync("dimension-embedding-admin");
        var project = await NewProjectAsync(admin);
        var embeddings = new FakeKnowledgeEmbeddingClient(_ => new[] { 1f, 0f, 0f }, dimensions: 2);
        var service = NewService(embeddings);

        var proposed = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Dimension policy",
            Body = "A body that still has to be stored.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        var approved = await service.ApproveAsync(project.Id, proposed.Entry.Id, ActorFor(admin));

        Assert.Equal(KnowledgeStatus.Active, approved.Status);
        Assert.Null(approved.EmbeddingVector);
        Assert.Equal(EmbeddingFailureKind.DimensionMismatch, approved.EmbeddingFailure);
        Assert.Equal("DimensionMismatch", approved.EmbeddingStatus);
    }

    private KnowledgeCurationService NewService(IEmbeddingClient? embeddings) =>
        KnowledgeTestSupport.CreateCurationService(Database.CreateFactory(), embeddings);

    private async Task<Project> NewProjectAsync(Account? owner = null)
    {
        var project = TestData.NewProject($"knowledge-embedding-{Guid.NewGuid():N}");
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

    private static KnowledgeActor ActorFor(Account account) =>
        new(account.DisplayName, account.Id);
}
