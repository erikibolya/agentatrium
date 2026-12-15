using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Security;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The real HTTP host around Administration / Atrium settings and the legacy Settings/Workers
/// URLs. A regular user gets a safe redirect/403 with no instance data; an administrator can open
/// the moved workers and hiring controls from the admin section.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class AdminSettingsAuthorizationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Password = "Atrium-Admin-Settings-1!";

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
    public async Task User_DirectSettingsWorkersAndAdminUrls_AreDeniedServerSide_WithoutInstanceData()
    {
        var admin = await CreateAccountAsync("Ada Admin", "ada@example.test", AccountRole.Admin);
        var user = await CreateAccountAsync("Una User", "una@example.test");
        var project = await SeedProjectAsync("Secret project");
        await AddMembershipAsync(project.Id, user.Id, canReview: true);
        await SeedWorkerAsync("secret-worker");

        using var userClient = await SignInAsync(user.Email);

        var routes = new[]
        {
            "/admin/settings",
            "/administration",
            "/workers",
            "/settings",
            $"/settings/{project.Id}"
        };
        foreach (var route in routes)
        {
            var response = await userClient.GetAsync(route);
            Assert.True(
                response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Forbidden,
                $"{route} returned {(int)response.StatusCode} for a regular user.");
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("Secret project", body);
            Assert.DoesNotContain("secret-worker", body);
            Assert.DoesNotContain("Atrium settings", body);
            Assert.DoesNotContain("Worker registry", body);
            Assert.DoesNotContain("settings-metrics", body);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await userClient.GetAsync("/api/workers")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await userClient.PostAsJsonAsync("/api/workers", new { name = "forged" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await userClient.GetAsync("/api/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await userClient.GetAsync("/api/accounts")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await userClient.GetAsync($"/api/projects/{project.Id}/members")).StatusCode);

        using var adminClient = await SignInAsync(admin.Email);
        Assert.Equal(HttpStatusCode.OK, (await adminClient.GetAsync("/api/workers")).StatusCode);
    }

    [Fact]
    public async Task Admin_OpensMovedWorkersAndHiringSettings_FromTheAdminSection()
    {
        var admin = await CreateAccountAsync("Ada Admin", "ada@example.test", AccountRole.Admin);
        var project = await SeedProjectAsync("Settings project");
        await SeedWorkerAsync("admin-worker");

        using var adminClient = await SignInAsync(admin.Email);
        var response = await adminClient.GetAsync("/admin/settings");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Contains("data-testid=\"admin-settings-page\"", html);
        Assert.Contains("Atrium settings", html);
        Assert.Contains("data-testid=\"admin-workers-section\"", html);
        Assert.Contains("data-testid=\"workers-panel\"", html);
        Assert.Contains("admin-worker", html);
        Assert.Contains("data-testid=\"worker-create\"", html);
        Assert.Contains("data-testid=\"admin-hiring-section\"", html);
        Assert.Contains("Hiring mechanism", html);
        Assert.Contains("data-testid=\"settings-metrics-form\"", html);
        Assert.Contains("data-testid=\"settings-metrics-save\"", html);
        Assert.Contains("data-testid=\"admin-users-link\"", html);
        Assert.Contains("href=\"/admin/users\"", html);
        Assert.Contains("data-testid=\"app-account\"", html);
        Assert.DoesNotContain("data-testid=\"nav-settings\"", html);
        Assert.DoesNotContain("data-testid=\"nav-workers\"", html);

        // The old Workers URL stays admin-only and lands on the same moved admin surface.
        var legacy = await adminClient.GetAsync("/workers");
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        var legacyHtml = await legacy.Content.ReadAsStringAsync();
        Assert.Contains("data-testid=\"admin-settings-page\"", legacyHtml);
        Assert.Contains("data-testid=\"workers-panel\"", legacyHtml);

        var projectSettings = await adminClient.GetAsync($"/settings/{project.Id}");
        Assert.Equal(HttpStatusCode.OK, projectSettings.StatusCode);
        var projectHtml = await projectSettings.Content.ReadAsStringAsync();
        Assert.Contains("data-testid=\"project-settings-page\"", projectHtml);
        Assert.DoesNotContain("data-testid=\"settings-metrics-save\"", projectHtml);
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

    private async Task<Account> CreateAccountAsync(
        string displayName,
        string email,
        AccountRole role = AccountRole.User)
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
            Name = name,
            RepoPath = Path.Combine(Path.GetTempPath(), "atrium-admin-settings", Guid.NewGuid().ToString("N")),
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
        db.ProjectMemberships.Add(new ProjectMembership
        {
            ProjectId = projectId,
            AccountId = accountId,
            CanReview = canReview,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private async Task SeedWorkerAsync(string name)
    {
        await using var db = _fixture.CreateDbContext();
        db.Workers.Add(new WorkerNode
        {
            Name = name,
            TokenHash = WorkerTokens.Hash("seed-token-" + name),
            RepositoriesJson = "[]",
            CapabilitiesJson = """["worker"]""",
            PathMappingsJson = "[]",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }
}
