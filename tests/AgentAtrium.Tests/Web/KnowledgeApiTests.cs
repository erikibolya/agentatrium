using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Security;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Exercises the real HTTP host for the knowledge proposal inbox: a human lists proposals, approves
/// one and rejects another; anonymous callers get 401; a forged project id and a cross-project
/// document id get 404 without leaking the foreign row; a member without review rights gets 403.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class KnowledgeApiTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Password = "Atrium-Knowledge-Password-1!";

    private readonly PostgresFixture _fixture = fixture;
    private AtriumWebFactory _factory = null!;

    public async Task InitializeAsync()
    {
        _factory = new AtriumWebFactory(_fixture.ConnectionString);
        await _fixture.ResetAsync();
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ProposalInbox_ListsApprovesAndRejectsThroughTheRealApi()
    {
        var admin = await CreateAccountAsync("Admin", "knowledge-admin@example.test", AccountRole.Admin);
        _ = admin;
        var project = await SeedProjectAsync("Knowledge inbox project");

        using var client = await SignInAsync("knowledge-admin@example.test");

        var first = await client.PostAsJsonAsync(
            $"/api/knowledge/{project.ProjectId}/proposals",
            new
            {
                title = "Approve this guideline",
                body = "Run the full suite before reporting done.",
                scope = "Project"
            });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstDocument = await first.Content.ReadFromJsonAsync<KnowledgeDocumentResponse>();
        Assert.NotNull(firstDocument);
        Assert.Equal("Proposed", firstDocument!.Status);

        var second = await client.PostAsJsonAsync(
            $"/api/knowledge/{project.ProjectId}/proposals",
            new
            {
                title = "Reject this guideline",
                body = "This guidance is outdated.",
                scope = "Project"
            });
        var secondDocument = await second.Content.ReadFromJsonAsync<KnowledgeDocumentResponse>();
        Assert.Equal("Proposed", secondDocument!.Status);

        var inbox = await client.GetFromJsonAsync<KnowledgeDocumentResponse[]>(
            $"/api/knowledge/{project.ProjectId}/proposals");
        Assert.NotNull(inbox);
        Assert.Equal(2, inbox!.Length);
        Assert.All(inbox, document => Assert.Equal("Proposed", document.Status));
        Assert.Contains(inbox, document => document.Title == "Approve this guideline");

        var approved = await client.PostAsync(
            $"/api/knowledge/{project.ProjectId}/proposals/{firstDocument.Id}/approve",
            content: null);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var approvedDocument = await approved.Content.ReadFromJsonAsync<KnowledgeDocumentResponse>();
        Assert.Equal("Active", approvedDocument!.Status);
        Assert.Equal(KnowledgeActors.Human, approvedDocument.ApprovedBy);
        Assert.NotNull(approvedDocument.ReviewAfter);

        var rejected = await client.PostAsJsonAsync(
            $"/api/knowledge/{project.ProjectId}/proposals/{secondDocument.Id}/reject",
            new { reason = "The new runbook replaces it." });
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        var rejectedDocument = await rejected.Content.ReadFromJsonAsync<KnowledgeDocumentResponse>();
        Assert.Equal("Rejected", rejectedDocument!.Status);
        Assert.Equal("The new runbook replaces it.", rejectedDocument.RejectionReason);

        var emptied = await client.GetFromJsonAsync<KnowledgeDocumentResponse[]>(
            $"/api/knowledge/{project.ProjectId}/proposals");
        Assert.Empty(emptied!);

        var read = await client.GetFromJsonAsync<KnowledgeDocumentResponse>(
            $"/api/knowledge/{project.ProjectId}/documents/{firstDocument.Id}");
        Assert.Equal("Run the full suite before reporting done.", read!.Body);

        var history = await client.GetFromJsonAsync<KnowledgeHistoryResponse[]>(
            $"/api/knowledge/{project.ProjectId}/history?key={Uri.EscapeDataString(firstDocument.Key)}");
        Assert.NotNull(history);
        Assert.Single(history!);
        Assert.Equal("Active", history![0].Status);
        Assert.False(history[0].IsStale);

        var search = await client.GetFromJsonAsync<KnowledgeSearchResponse>(
            $"/api/knowledge/{project.ProjectId}/search?q=runbook");
        Assert.NotNull(search);
        Assert.Equal("full-text", search!.Mode);

        await using var db = _fixture.CreateDbContext();
        Assert.Equal(KnowledgeStatus.Active,
            (await db.KnowledgeDocuments.SingleAsync(document => document.Id == firstDocument.Id)).Status);
        Assert.Equal(KnowledgeStatus.Rejected,
            (await db.KnowledgeDocuments.SingleAsync(document => document.Id == secondDocument.Id)).Status);
    }

    [Fact]
    public async Task EntryRetrievalEndpoint_UsesHybridServiceAndDegradesToFullTextWhenEmbeddingsAreDisabled()
    {
        var admin = await CreateAccountAsync(
            "Retrieval Admin",
            "knowledge-retrieval-admin@example.test",
            AccountRole.Admin);
        var project = await SeedProjectAsync("Knowledge retrieval project");

        using (var scope = _factory.Services.CreateScope())
        {
            var curation = scope.ServiceProvider.GetRequiredService<IKnowledgeCurationService>();
            var proposal = await curation.ProposeAsync(new KnowledgeProposeRequest
            {
                ProjectId = project.ProjectId,
                Scope = KnowledgeScope.Project,
                Title = "Deployment runbook",
                Body = "Use the deploy pipeline and verify the health endpoint.",
                Tags = ["ops"],
                Actor = KnowledgeActor.System("agent-writer")
            });
            await curation.ApproveAsync(
                project.ProjectId,
                proposal.Entry.Id,
                new KnowledgeActor(admin.DisplayName, admin.Id));
        }

        using var client = await SignInAsync("knowledge-retrieval-admin@example.test");
        var result = await client.GetFromJsonAsync<KnowledgeRetrievalResponse>(
            $"/api/knowledge/{project.ProjectId}/entries/hybrid-search?q=deployment&tags=ops");

        Assert.NotNull(result);
        Assert.Equal("full-text", result!.Mode);
        Assert.Equal("Disabled", result.EmbeddingCondition);
        var hit = Assert.Single(result.Hits);
        Assert.Equal("Deployment runbook", hit.Title);
        Assert.True(hit.MatchedFullText);
        Assert.False(hit.MatchedVector);
    }

    [Fact]
    public async Task HumanCanDisableAnActiveGuideline_AndAnonymousCallsAreRefused()
    {
        var admin = await CreateAccountAsync("Admin", "knowledge-disable@example.test", AccountRole.Admin);
        _ = admin;
        var project = await SeedProjectAsync("Knowledge disable project");

        using var client = await SignInAsync("knowledge-disable@example.test");
        var proposed = await client.PostAsJsonAsync(
            $"/api/knowledge/{project.ProjectId}/proposals",
            new
            {
                title = "Disable this guideline",
                body = "It should stop reaching the next prompt.",
                scope = "Project"
            });
        var document = await proposed.Content.ReadFromJsonAsync<KnowledgeDocumentResponse>();
        Assert.NotNull(document);

        var approved = await client.PostAsync(
            $"/api/knowledge/{project.ProjectId}/proposals/{document!.Id}/approve",
            content: null);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);

        var disabled = await client.PostAsync(
            $"/api/knowledge/{project.ProjectId}/documents/{document.Id}/disable",
            content: null);
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        var disabledDocument = await disabled.Content.ReadFromJsonAsync<KnowledgeDocumentResponse>();
        Assert.Equal("Archived", disabledDocument!.Status);

        await using (var db = _fixture.CreateDbContext())
        {
            Assert.Equal(KnowledgeStatus.Archived,
                (await db.KnowledgeDocuments.SingleAsync(row => row.Id == document.Id)).Status);
        }

        using var anonymous = _factory.CreateNoRedirectClient();
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.PostAsync(
                $"/api/knowledge/{project.ProjectId}/documents/{document.Id}/disable",
                content: null)).StatusCode);
    }

    [Fact]
    public async Task CrossProjectDocumentIdsAndAnonymousCalls_AreRefused()
    {
        var admin = await CreateAccountAsync("Admin", "knowledge-admin2@example.test", AccountRole.Admin);
        var reader = await CreateAccountAsync("Reader", "knowledge-reader@example.test", AccountRole.User);
        var first = await SeedProjectAsync("Knowledge first project");
        var second = await SeedProjectAsync("Knowledge second project");
        await AddMembershipAsync(first.ProjectId, reader.Id, canReview: false);

        Guid foreignDocumentId;
        await using (var db = _fixture.CreateDbContext())
        {
            var now = DateTimeOffset.UtcNow;
            var document = new KnowledgeDocument
            {
                ProjectId = second.ProjectId,
                Scope = KnowledgeScope.Project,
                Key = "foreign-plan",
                Title = "Foreign project plan",
                Body = "Never leak this body.",
                Status = KnowledgeStatus.Proposed,
                CreatedBy = "agent:builder",
                CreatedAt = now,
                UpdatedAt = now
            };
            db.KnowledgeDocuments.Add(document);
            await db.SaveChangesAsync();
            foreignDocumentId = document.Id;
        }

        using var adminClient = await SignInAsync("knowledge-admin2@example.test");

        // The foreign proposal is not in the first project's inbox.
        var inbox = await adminClient.GetFromJsonAsync<KnowledgeDocumentResponse[]>(
            $"/api/knowledge/{first.ProjectId}/proposals");
        Assert.DoesNotContain(inbox!, document => document.Id == foreignDocumentId);

        // A direct read and an approval with the wrong project are 404.
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await adminClient.GetAsync(
                $"/api/knowledge/{first.ProjectId}/documents/{foreignDocumentId}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await adminClient.PostAsync(
                $"/api/knowledge/{first.ProjectId}/proposals/{foreignDocumentId}/approve",
                content: null)).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await adminClient.PostAsJsonAsync(
                $"/api/knowledge/{first.ProjectId}/proposals/{foreignDocumentId}/reject",
                new { reason = "cross-project" })).StatusCode);

        // The document is still proposed and unchanged.
        await using (var db = _fixture.CreateDbContext())
        {
            var row = await db.KnowledgeDocuments.SingleAsync(document => document.Id == foreignDocumentId);
            Assert.Equal(KnowledgeStatus.Proposed, row.Status);
            Assert.Equal("Never leak this body.", row.Body);
        }

        // The same admin can read it through its own project.
        var own = await adminClient.GetFromJsonAsync<KnowledgeDocumentResponse>(
            $"/api/knowledge/{second.ProjectId}/documents/{foreignDocumentId}");
        Assert.Equal("Foreign project plan", own!.Title);

        // A member without review rights cannot decide a proposal.
        var proposal = await adminClient.PostAsJsonAsync(
            $"/api/knowledge/{first.ProjectId}/proposals",
            new { title = "Reader cannot approve", body = "Pending.", scope = "Project" });
        var proposalDocument = await proposal.Content.ReadFromJsonAsync<KnowledgeDocumentResponse>();
        using var readerClient = await SignInAsync("knowledge-reader@example.test");
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await readerClient.PostAsync(
                $"/api/knowledge/{first.ProjectId}/proposals/{proposalDocument!.Id}/approve",
                content: null)).StatusCode);

        // An anonymous caller is refused before any project data is read.
        using var anonymous = _factory.CreateNoRedirectClient();
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync($"/api/knowledge/{first.ProjectId}/proposals")).StatusCode);
    }

    private async Task<HttpClient> SignInAsync(string email)
    {
        var client = _factory.CreateNoRedirectClient();
        var token = await AuthFormHelpers.GetTokenAsync(client, "/login");
        var response = await client.PostAsync(
            "/auth/login",
            AuthFormHelpers.Form(
                token,
                ("email", email),
                ("password", Password),
                ("rememberMe", "true")));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return client;
    }

    private async Task<Account> CreateAccountAsync(string displayName, string email, AccountRole role)
    {
        using var scope = _factory.Services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<AccountManager>();
        var result = await accounts.RegisterAsync(displayName, email, Password, Password);
        Assert.Equal(RegistrationStatus.Success, result.Status);
        Assert.NotNull(result.Account);

        if (role != AccountRole.User)
        {
            await using var db = _fixture.CreateDbContext();
            var account = await db.Accounts.SingleAsync(row => row.Id == result.Account!.Id);
            account.Role = role;
            await db.SaveChangesAsync();
        }

        return result.Account!;
    }

    private async Task<SeededProject> SeedProjectAsync(string name)
    {
        await using var db = _fixture.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var role = new Role
        {
            Name = $"knowledge-role-{suffix}",
            AgentName = "builder",
            Model = "fake/fake-model",
            SystemPrompt = "Test role.",
            PermissionsJson = "{}"
        };
        var project = new Project
        {
            Name = $"{name} {suffix}",
            RepoPath = Path.Combine(Path.GetTempPath(), "atrium-knowledge-api", suffix),
            DefaultBranch = "dev",
            CreatedAt = DateTimeOffset.UtcNow
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Agent",
            Initials = "AG",
            Color = "#ffffff",
            DeskIndex = 0
        };
        db.AddRange(project, role, agent);
        await db.SaveChangesAsync();
        return new SeededProject(project.Id);
    }

    private async Task AddMembershipAsync(Guid projectId, Guid accountId, bool canReview)
    {
        await using var db = _fixture.CreateDbContext();
        var now = DateTimeOffset.UtcNow;
        db.ProjectMemberships.Add(new ProjectMembership
        {
            ProjectId = projectId,
            AccountId = accountId,
            CanReview = canReview,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();
    }

    private sealed record SeededProject(Guid ProjectId);
}
