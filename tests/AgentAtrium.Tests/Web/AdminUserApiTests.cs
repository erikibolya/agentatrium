using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Security;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The real HTTP host for administrator account and project-sharing mutations. A regular user is
/// refused on every call; an administrator can list users, promote/demote, deactivate, grant by
/// email, toggle CanReview and revoke. The rendered page is checked through the same host so the
/// navigation and the management rows are real markup, not a service shortcut.
/// </summary>
[Collection(DatabaseCollectionC.Name)]
public sealed class AdminUserApiTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Password = "Atrium-Admin-Password-1!";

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
    public async Task UserIsForbiddenAndAdminListsPromotesAndDeactivates()
    {
        var admin = await CreateAccountAsync("Ada Admin", "ada@example.test", AccountRole.Admin);
        var user = await CreateAccountAsync("Una User", "una@example.test");
        var project = await SeedProjectAsync("Access project");
        await AddMembershipAsync(project.Id, user.Id, canReview: false);

        using var userClient = await SignInAsync(user.Email);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await userClient.GetAsync("/api/admin/users")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await userClient.PostAsJsonAsync(
                $"/api/admin/users/{user.Id}/role",
                new AdminUserRoleRequest("Admin"))).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await userClient.PostAsJsonAsync(
                $"/api/admin/users/{admin.Id}/active",
                new AdminUserActiveRequest(false))).StatusCode);

        using var adminClient = await SignInAsync(admin.Email);
        var listResponse = await adminClient.GetAsync("/api/admin/users");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var json = await listResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("securitystamp", json, StringComparison.OrdinalIgnoreCase);

        var list = await listResponse.Content.ReadFromJsonAsync<AdminUserListResponse>();
        Assert.NotNull(list);
        Assert.Equal(2, list!.TotalCount);
        Assert.Equal(1, list.ActiveAdminCount);
        var listedUser = Assert.Single(list.Items, item => item.Id == user.Id);
        var listedProject = Assert.Single(listedUser.Projects);
        Assert.Equal(project.Id, listedProject.ProjectId);
        Assert.False(listedProject.CanReview);
        Assert.True(listedUser.IsActive);

        var promoted = await adminClient.PostAsJsonAsync(
            $"/api/admin/users/{user.Id}/role",
            new AdminUserRoleRequest("Admin"));
        Assert.Equal(HttpStatusCode.OK, promoted.StatusCode);

        await using (var db = _fixture.CreateDbContext())
        {
            Assert.Equal(AccountRole.Admin, (await db.Accounts.AsNoTracking().SingleAsync(row => row.Id == user.Id)).Role);
        }

        // A role change rotates the target's stamp, so the administrator signs in again and uses
        // the new role. Demoting the old administrator is allowed while two admins exist.
        using var userAdminClient = await SignInAsync(user.Email);
        var demoted = await userAdminClient.PostAsJsonAsync(
            $"/api/admin/users/{admin.Id}/role",
            new AdminUserRoleRequest("User"));
        Assert.Equal(HttpStatusCode.OK, demoted.StatusCode);

        // The only remaining active administrator cannot be demoted or deactivated.
        var refusedRole = await userAdminClient.PostAsJsonAsync(
            $"/api/admin/users/{user.Id}/role",
            new AdminUserRoleRequest("User"));
        Assert.Equal(HttpStatusCode.Conflict, refusedRole.StatusCode);
        var refusedBody = await refusedRole.Content.ReadFromJsonAsync<ProjectAccessErrorResponse>();
        Assert.Equal("last_admin", refusedBody!.Error);

        var refusedDeactivate = await userAdminClient.PostAsJsonAsync(
            $"/api/admin/users/{user.Id}/active",
            new AdminUserActiveRequest(false));
        Assert.Equal(HttpStatusCode.Conflict, refusedDeactivate.StatusCode);

        var deactivated = await userAdminClient.PostAsJsonAsync(
            $"/api/admin/users/{admin.Id}/active",
            new AdminUserActiveRequest(false));
        Assert.Equal(HttpStatusCode.OK, deactivated.StatusCode);

        await using (var db = _fixture.CreateDbContext())
        {
            var stored = await db.Accounts.AsNoTracking().SingleAsync(row => row.Id == admin.Id);
            Assert.NotNull(stored.DeactivatedAt);
            Assert.True(await db.ProjectMemberships.AnyAsync(row => row.ProjectId == project.Id));
        }

        // A deactivated account cannot sign in again, even with the correct password.
        using var deactivatedClient = _factory.CreateNoRedirectClient();
        var token = await AuthFormHelpers.GetTokenAsync(deactivatedClient, "/login");
        var login = await deactivatedClient.PostAsync(
            "/auth/login",
            AuthFormHelpers.Form(
                token,
                ("email", admin.Email),
                ("password", Password),
                ("rememberMe", "true")));
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.StartsWith("/login?error=invalid", login.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectMembershipApi_UserCannotShare_AdminGrantsByEmailTogglesAndRevokes()
    {
        var admin = await CreateAccountAsync("Ada Admin", "ada@example.test", AccountRole.Admin);
        var member = await CreateAccountAsync("Mia Member", "mia@example.test");
        var target = await CreateAccountAsync("Tom Target", "tom@example.test");
        var project = await SeedProjectAsync("Shared project");
        await AddMembershipAsync(project.Id, member.Id, canReview: false);

        using var memberClient = await SignInAsync(member.Email);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await memberClient.GetAsync($"/api/projects/{project.Id}/members")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await memberClient.PostAsJsonAsync(
                $"/api/projects/{project.Id}/members/by-email",
                new ProjectMemberEmailRequest(target.Email, CanReview: true))).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await memberClient.DeleteAsync($"/api/projects/{project.Id}/members/{member.Id}")).StatusCode);

        using var adminClient = await SignInAsync(admin.Email);
        var unknown = await adminClient.PostAsJsonAsync(
            $"/api/projects/{project.Id}/members/by-email",
            new ProjectMemberEmailRequest("missing@example.test", CanReview: false));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var granted = await adminClient.PostAsJsonAsync(
            $"/api/projects/{project.Id}/members/by-email",
            new ProjectMemberEmailRequest(target.Email, CanReview: false));
        Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        var grantedMember = await granted.Content.ReadFromJsonAsync<ProjectMemberResponse>();
        Assert.NotNull(grantedMember);
        Assert.Equal(target.Id, grantedMember!.AccountId);
        Assert.False(grantedMember.CanReview);
        Assert.Equal(admin.DisplayName, grantedMember.UpdatedBy);

        // A duplicate grant updates the same row and turns the review permission on.
        var toggled = await adminClient.PostAsJsonAsync(
            $"/api/projects/{project.Id}/members/by-email",
            new ProjectMemberEmailRequest(target.Email, CanReview: true));
        Assert.Equal(HttpStatusCode.OK, toggled.StatusCode);
        var toggledMember = await toggled.Content.ReadFromJsonAsync<ProjectMemberResponse>();
        Assert.True(toggledMember!.CanReview);

        await using (var db = _fixture.CreateDbContext())
        {
            Assert.Equal(1, await db.ProjectMemberships.CountAsync(row =>
                row.ProjectId == project.Id && row.AccountId == target.Id));
        }

        var listedResponse = await adminClient.GetAsync($"/api/projects/{project.Id}/members");
        var listed = await listedResponse.Content.ReadFromJsonAsync<ProjectMemberResponse[]>();
        Assert.NotNull(listed);
        Assert.Equal(2, listed!.Length);
        Assert.Contains(listed, row => row.AccountId == target.Id && row.CanReview && row.UpdatedBy == admin.DisplayName);

        var revoked = await adminClient.DeleteAsync(
            $"/api/projects/{project.Id}/members/{target.Id}");
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);

        await using (var db = _fixture.CreateDbContext())
        {
            Assert.False(await db.ProjectMemberships.AnyAsync(row =>
                row.ProjectId == project.Id && row.AccountId == target.Id));
            // Revocation removes only the membership; the account and its projects stay.
            Assert.True(await db.Accounts.AnyAsync(row => row.Id == target.Id));
            Assert.True(await db.Projects.AnyAsync(row => row.Id == project.Id));
        }
    }

    [Fact]
    public async Task AdminUsersPage_IsHiddenFromAUser_AndRendersTheRealManagementPathForAnAdmin()
    {
        var admin = await CreateAccountAsync("Ada Admin", "ada@example.test", AccountRole.Admin);
        var user = await CreateAccountAsync("Una User", "una@example.test");
        var project = await SeedProjectAsync("Rendered project");
        await AddMembershipAsync(project.Id, user.Id, canReview: true);

        using var userClient = await SignInAsync(user.Email);
        var userResponse = await userClient.GetAsync("/admin/users");
        Assert.Equal(HttpStatusCode.OK, userResponse.StatusCode);
        var userHtml = await userResponse.Content.ReadAsStringAsync();
        Assert.Contains("data-testid=\"admin-users-forbidden\"", userHtml);
        Assert.DoesNotContain("data-testid=\"admin-user-row\"", userHtml);
        Assert.DoesNotContain("data-testid=\"admin-user-name\"", userHtml);
        Assert.DoesNotContain("data-testid=\"nav-admin\"", userHtml);
        Assert.DoesNotContain("ada@example.test", userHtml);
        Assert.DoesNotContain("data-testid=\"admin-user-email\"", userHtml);

        using var adminClient = await SignInAsync(admin.Email);
        var adminResponse = await adminClient.GetAsync("/admin/users");
        Assert.Equal(HttpStatusCode.OK, adminResponse.StatusCode);
        var adminHtml = await adminResponse.Content.ReadAsStringAsync();
        Assert.Contains("data-testid=\"admin-users-page\"", adminHtml);
        Assert.DoesNotContain("data-testid=\"nav-admin\"", adminHtml);
        Assert.Contains("data-testid=\"admin-users-back-settings\"", adminHtml);
        Assert.Contains("data-testid=\"app-account\"", adminHtml);
        Assert.Contains("data-testid=\"admin-user-row\"", adminHtml);
        Assert.Contains("Una User", adminHtml);
        Assert.Contains("una@example.test", adminHtml);
        Assert.Contains(project.Name, adminHtml);
        Assert.Contains("data-testid=\"admin-user-promote\"", adminHtml);
        Assert.Contains("data-testid=\"admin-user-deactivate\"", adminHtml);
        Assert.Contains("data-testid=\"admin-users-pagination\"", adminHtml);
        Assert.DoesNotContain("password hash", adminHtml, StringComparison.OrdinalIgnoreCase);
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
        Assert.StartsWith("/", response.Headers.Location!.ToString(), StringComparison.Ordinal);
        return client;
    }

    private async Task<Account> CreateAccountAsync(string displayName, string email, AccountRole role = AccountRole.User)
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

    private async Task<Project> SeedProjectAsync(string name)
    {
        await using var db = _fixture.CreateDbContext();
        var project = new Project
        {
            Name = $"{name} {Guid.NewGuid():N}",
            RepoPath = Path.Combine(Path.GetTempPath(), "atrium-admin-http", Guid.NewGuid().ToString("N")),
            DefaultBranch = "dev",
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project;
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
}
