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
/// Exercises the project-scoped curation API over the real HTTP host and the real EF curation
/// service. A member proposes; an administrator approves, rejects, pins, archives and supersedes.
/// Every action is read back from history, and a member of project A can never see or mutate
/// project B's entries through any endpoint.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class KnowledgeCurationApiTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Password = "Atrium-Curation-Password-1!";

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
    public async Task ProposeApproveRejectEditPinArchiveSupersedeAndHistory_AreAuditedAndScoped()
    {
        var admin = await CreateAccountAsync("Curation Admin", "curation-admin@example.test", AccountRole.Admin);
        var member = await CreateAccountAsync("Curation Member", "curation-member@example.test", AccountRole.User);
        var project = await SeedProjectAsync("Curation project");
        await AddMembershipAsync(project.ProjectId, member.Id, canReview: false);

        using var memberClient = await SignInAsync("curation-member@example.test");
        using var adminClient = await SignInAsync("curation-admin@example.test");

        // The member proposes; only a Proposed row exists and no active/injection read returns it.
        var proposed = await CreateEntryAsync(memberClient, project.ProjectId, "Approve this lesson", "A lesson from a successful run.");
        Assert.Equal("Proposed", proposed.Status);
        Assert.Equal(member.DisplayName, proposed.Author);
        Assert.Null(proposed.ApprovedBy);

        var activeList = await memberClient.GetFromJsonAsync<KnowledgeEntryResponse[]>(
            $"/api/knowledge/{project.ProjectId}/entries");
        Assert.Empty(activeList!);

        var search = await memberClient.GetFromJsonAsync<KnowledgeEntryResponse[]>(
            $"/api/knowledge/{project.ProjectId}/entries/search?q=lesson");
        Assert.Empty(search!);

        var inbox = await memberClient.GetFromJsonAsync<KnowledgeEntryResponse[]>(
            $"/api/knowledge/{project.ProjectId}/inbox");
        Assert.Single(inbox!);
        Assert.Equal(proposed.Id, inbox![0].Id);

        // The administrator approves; the approval identity comes from the authenticated account.
        var approvedResponse = await adminClient.PostAsync(
            $"/api/knowledge/{project.ProjectId}/entries/{proposed.Id}/approve",
            content: null);
        Assert.Equal(HttpStatusCode.OK, approvedResponse.StatusCode);
        var approved = await approvedResponse.Content.ReadFromJsonAsync<KnowledgeEntryResponse>();
        Assert.Equal("Active", approved!.Status);
        Assert.Equal(admin.DisplayName, approved.ApprovedBy);
        Assert.NotNull(approved.ApprovedAt);

        var activated = await memberClient.GetFromJsonAsync<KnowledgeEntryResponse[]>(
            $"/api/knowledge/{project.ProjectId}/entries");
        Assert.Single(activated!);
        Assert.Equal(proposed.Id, activated![0].Id);

        var approvedHistory = await memberClient.GetFromJsonAsync<KnowledgeEntryHistoryResponse>(
            $"/api/knowledge/{project.ProjectId}/entries/{proposed.Id}/history");
        Assert.NotNull(approvedHistory);
        Assert.Equal(2, approvedHistory!.Versions.Length);
        Assert.Equal(["Created", "Approved"], approvedHistory.Versions.Select(version => version.Kind));
        Assert.Equal(["Proposed", "Approved"], approvedHistory.Audits.Select(audit => audit.Action));
        Assert.Contains(approvedHistory.Audits, audit => audit.Actor == admin.DisplayName);

        // Reject keeps the row as history with the reason in the audit detail.
        var toReject = await CreateEntryAsync(memberClient, project.ProjectId, "Reject this lesson", "Outdated guidance.");
        var rejectedResponse = await adminClient.PostAsJsonAsync(
            $"/api/knowledge/{project.ProjectId}/entries/{toReject.Id}/reject",
            new { reason = "The runbook replaced it." });
        Assert.Equal(HttpStatusCode.OK, rejectedResponse.StatusCode);
        var rejected = await rejectedResponse.Content.ReadFromJsonAsync<KnowledgeEntryResponse>();
        Assert.Equal("Archived", rejected!.Status);

        var rejectedHistory = await memberClient.GetFromJsonAsync<KnowledgeEntryHistoryResponse>(
            $"/api/knowledge/{project.ProjectId}/entries/{toReject.Id}/history");
        var rejectionAudit = Assert.Single(rejectedHistory!.Audits, audit => audit.Action == "Rejected");
        Assert.Equal("The runbook replaced it.", rejectionAudit.Detail);
        Assert.Equal(admin.DisplayName, rejectionAudit.Actor);

        // Edit appends an immutable version and an audit row.
        var toEdit = await CreateEntryAsync(memberClient, project.ProjectId, "Edit this lesson", "First body.");
        var editedResponse = await memberClient.PutAsJsonAsync(
            $"/api/knowledge/{project.ProjectId}/entries/{toEdit.Id}",
            new
            {
                title = "Edit this lesson",
                body = "Second body with more detail.",
                tags = new[] { "edited" }
            });
        Assert.Equal(HttpStatusCode.OK, editedResponse.StatusCode);
        var edited = await editedResponse.Content.ReadFromJsonAsync<KnowledgeEntryResponse>();
        Assert.Equal(2, edited!.Version);
        Assert.Equal("Second body with more detail.", edited.Body);

        var editedHistory = await memberClient.GetFromJsonAsync<KnowledgeEntryHistoryResponse>(
            $"/api/knowledge/{project.ProjectId}/entries/{toEdit.Id}/history");
        Assert.Equal(["Created", "Edited"], editedHistory!.Versions.Select(version => version.Kind));
        Assert.Contains(editedHistory.Audits, audit => audit.Action == "Edited" && audit.Actor == member.DisplayName);

        // Pin then archive are audited and visible in history.
        var toPin = await CreateEntryAsync(memberClient, project.ProjectId, "Pin this lesson", "Pinned knowledge body.");
        var pinnedResponse = await memberClient.PostAsJsonAsync(
            $"/api/knowledge/{project.ProjectId}/entries/{toPin.Id}/pin",
            new { pinned = true });
        Assert.Equal(HttpStatusCode.OK, pinnedResponse.StatusCode);
        var pinned = await pinnedResponse.Content.ReadFromJsonAsync<KnowledgeEntryResponse>();
        Assert.True(pinned!.Pinned);

        var archivedResponse = await memberClient.PostAsync(
            $"/api/knowledge/{project.ProjectId}/entries/{toPin.Id}/archive",
            content: null);
        Assert.Equal(HttpStatusCode.OK, archivedResponse.StatusCode);
        var archived = await archivedResponse.Content.ReadFromJsonAsync<KnowledgeEntryResponse>();
        Assert.Equal("Archived", archived!.Status);
        Assert.False(archived.Pinned);

        var pinHistory = await memberClient.GetFromJsonAsync<KnowledgeEntryHistoryResponse>(
            $"/api/knowledge/{project.ProjectId}/entries/{toPin.Id}/history");
        Assert.Contains(pinHistory!.Audits, audit => audit.Action == "Pinned");
        Assert.Contains(pinHistory.Audits, audit => audit.Action == "Archived");

        // Supersede links both rows and removes the old one from active reads.
        var original = await CreateEntryAsync(memberClient, project.ProjectId, "Original release note", "Old release process.");
        Assert.Equal(HttpStatusCode.OK,
            (await adminClient.PostAsync(
                $"/api/knowledge/{project.ProjectId}/entries/{original.Id}/approve",
                content: null)).StatusCode);

        var replacement = await CreateEntryAsync(memberClient, project.ProjectId, "Replacement release note", "New release process.");
        Assert.Equal(HttpStatusCode.OK,
            (await adminClient.PostAsync(
                $"/api/knowledge/{project.ProjectId}/entries/{replacement.Id}/approve",
                content: null)).StatusCode);

        var supersededResponse = await memberClient.PostAsJsonAsync(
            $"/api/knowledge/{project.ProjectId}/entries/{original.Id}/supersede",
            new { replacementEntryId = replacement.Id });
        Assert.Equal(HttpStatusCode.OK, supersededResponse.StatusCode);
        var superseded = await supersededResponse.Content.ReadFromJsonAsync<KnowledgeEntryResponse>();
        Assert.Equal("Superseded", superseded!.Status);
        Assert.Equal(replacement.Id, superseded.SupersededById);

        var supersedeHistory = await memberClient.GetFromJsonAsync<KnowledgeEntryHistoryResponse>(
            $"/api/knowledge/{project.ProjectId}/entries/{original.Id}/history");
        var supersedeAudit = Assert.Single(supersedeHistory!.Audits, audit => audit.Action == "Superseded");
        Assert.Equal(replacement.Id, supersedeAudit.RelatedEntryId);

        var activeAfterSupersede = await memberClient.GetFromJsonAsync<KnowledgeEntryResponse[]>(
            $"/api/knowledge/{project.ProjectId}/entries");
        Assert.DoesNotContain(activeAfterSupersede!, entry => entry.Id == original.Id);
        Assert.Contains(activeAfterSupersede!, entry => entry.Id == replacement.Id);

        await using var db = _fixture.CreateDbContext();
        Assert.Equal(KnowledgeStatus.Superseded,
            (await db.KnowledgeEntries.SingleAsync(entry => entry.Id == original.Id)).Status);
        Assert.True(await db.KnowledgeEntryAudits.AnyAsync(audit =>
            audit.KnowledgeEntryId == original.Id && audit.Action == KnowledgeAuditAction.Superseded));
    }

    [Fact]
    public async Task MemberOfProjectA_GetsNoRowOrAuthorizationErrorForProjectBOnEveryEndpoint()
    {
        var admin = await CreateAccountAsync("Cross Admin", "cross-admin@example.test", AccountRole.Admin);
        _ = admin;
        var member = await CreateAccountAsync("Cross Member", "cross-member@example.test", AccountRole.User);
        var plainMember = await CreateAccountAsync("Plain Member", "plain-member@example.test", AccountRole.User);
        var projectA = await SeedProjectAsync("Cross project A");
        var projectB = await SeedProjectAsync("Cross project B");
        await AddMembershipAsync(projectA.ProjectId, member.Id, canReview: true);
        await AddMembershipAsync(projectA.ProjectId, plainMember.Id, canReview: false);

        using var adminClient = await SignInAsync("cross-admin@example.test");
        using var memberClient = await SignInAsync("cross-member@example.test");
        using var plainMemberClient = await SignInAsync("plain-member@example.test");

        // The admin creates a proposed entry in B.
        var foreign = await CreateEntryAsync(adminClient, projectB.ProjectId, "Foreign project secret", "Never leak this body.", "Project");

        // No list/inbox/search endpoint confirms project B or returns its rows.
        Assert.Equal(HttpStatusCode.NotFound,
            (await memberClient.GetAsync($"/api/knowledge/{projectB.ProjectId}/entries")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await memberClient.GetAsync($"/api/knowledge/{projectB.ProjectId}/inbox")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await memberClient.GetAsync($"/api/knowledge/{projectB.ProjectId}/entries/search?q=secret")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await memberClient.PostAsJsonAsync(
                $"/api/knowledge/{projectB.ProjectId}/entries",
                new { title = "Injected", body = "body", scope = "Project" })).StatusCode);

        // Project A's inbox never contains the foreign row.
        var inboxA = await memberClient.GetFromJsonAsync<KnowledgeEntryResponse[]>(
            $"/api/knowledge/{projectA.ProjectId}/inbox");
        Assert.DoesNotContain(inboxA!, entry => entry.Id == foreign.Id);

        // A foreign entry id under project A is a 404 on every entry-scoped endpoint.
        Assert.Equal(HttpStatusCode.NotFound,
            (await memberClient.GetAsync(
                $"/api/knowledge/{projectA.ProjectId}/entries/{foreign.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await memberClient.GetAsync(
                $"/api/knowledge/{projectA.ProjectId}/entries/{foreign.Id}/history")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await memberClient.PutAsJsonAsync(
                $"/api/knowledge/{projectA.ProjectId}/entries/{foreign.Id}",
                new { title = "Hijacked", body = "Hijacked body" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await memberClient.PostAsync(
                $"/api/knowledge/{projectA.ProjectId}/entries/{foreign.Id}/approve",
                content: null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await memberClient.PostAsJsonAsync(
                $"/api/knowledge/{projectA.ProjectId}/entries/{foreign.Id}/reject",
                new { reason = "cross-project" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await memberClient.PostAsJsonAsync(
                $"/api/knowledge/{projectA.ProjectId}/entries/{foreign.Id}/pin",
                new { pinned = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await memberClient.PostAsync(
                $"/api/knowledge/{projectA.ProjectId}/entries/{foreign.Id}/archive",
                content: null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await memberClient.PostAsJsonAsync(
                $"/api/knowledge/{projectA.ProjectId}/entries/{foreign.Id}/supersede",
                new { replacementEntryId = foreign.Id })).StatusCode);

        // The foreign row is unchanged and still proposed.
        await using (var db = _fixture.CreateDbContext())
        {
            var row = await db.KnowledgeEntries.SingleAsync(entry => entry.Id == foreign.Id);
            Assert.Equal(KnowledgeStatus.Proposed, row.Status);
            Assert.Equal("Never leak this body.", row.Body);
        }

        // Anonymous callers are refused before any row is read.
        using var anonymous = _factory.CreateNoRedirectClient();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync($"/api/knowledge/{projectA.ProjectId}/inbox")).StatusCode);

        // A member without review rights cannot approve or reject even their own project's proposal.
        var proposal = await CreateEntryAsync(plainMemberClient, projectA.ProjectId, "Member cannot approve", "Pending decision.");
        Assert.Equal(HttpStatusCode.Forbidden,
            (await plainMemberClient.PostAsync(
                $"/api/knowledge/{projectA.ProjectId}/entries/{proposal.Id}/approve",
                content: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await plainMemberClient.PostAsJsonAsync(
                $"/api/knowledge/{projectA.ProjectId}/entries/{proposal.Id}/reject",
                new { reason = "self" })).StatusCode);
    }

    private async Task<KnowledgeEntryResponse> CreateEntryAsync(
        HttpClient client,
        Guid projectId,
        string title,
        string body,
        string scope = "Project")
    {
        var response = await client.PostAsJsonAsync(
            $"/api/knowledge/{projectId}/entries",
            new
            {
                title,
                body,
                scope,
                tags = new[] { "curation" },
                sourceKind = "Manual"
            });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var entry = await response.Content.ReadFromJsonAsync<KnowledgeEntryResponse>();
        Assert.NotNull(entry);
        return entry!;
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
            Name = $"curation-role-{suffix}",
            AgentName = "builder",
            Model = "fake/fake-model",
            SystemPrompt = "Test role.",
            PermissionsJson = "{}"
        };
        var project = new Project
        {
            Name = $"{name} {suffix}",
            RepoPath = Path.Combine(Path.GetTempPath(), "atrium-curation-api", suffix),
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
        return new SeededProject(project.Id, role.Id);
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

    private sealed record SeededProject(Guid ProjectId, Guid RoleId);
}
