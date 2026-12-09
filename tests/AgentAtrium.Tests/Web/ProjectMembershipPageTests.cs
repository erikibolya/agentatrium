using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The project People panel through the real page and services. The page now shares by email, so
/// the test types an address, grants access, toggles CanReview and revokes it, then reads the
/// persisted membership row and the rendered audit timestamp.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class ProjectMembershipPageTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task SettingsPage_AdminGrantsByEmail_TogglesCanReviewAndRevokes()
    {
        var admin = await CreateAccountAsync("Ada Admin", "ada@example.test", AccountRole.Admin);
        var member = await CreateAccountAsync("Mia Member", "mia@example.test");
        var project = await SeedProjectAsync("People project");

        await using var provider = CreateProvider(admin.Id);
        await using var renderer = new ComponentTestRenderer(provider);
        var page = await renderer.RenderAsync<ProjectSettings>(Parameters(project.Id));
        await BoundedWait.UntilAsync(() => page.Component.CurrentSettings is not null, "settings to load");
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-people\"", html);
        Assert.Contains("data-testid=\"project-member-email\"", html);
        Assert.Contains("data-testid=\"project-member-can-review\"", html);
        Assert.Contains("data-testid=\"project-member-save\"", html);
        Assert.DoesNotContain("data-testid=\"project-member-account\"", html);
        Assert.Contains("data-testid=\"project-people-empty\"", html);

        page.Component.MemberEmailDraft = member.Email;
        page.Component.MemberCanReviewDraft = true;
        await page.Component.GrantMemberAsync();
        await page.Component.RefreshUiAsync();

        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-member\"", html);
        Assert.Contains("Mia Member", html);
        Assert.Contains("mia@example.test", html);
        Assert.Contains("data-can-review=\"true\"", html);
        Assert.Contains("data-testid=\"project-member-updated\"", html);
        Assert.Contains("Ada Admin", html);
        Assert.Contains("Access changed", html);
        Assert.Contains("data-testid=\"project-people-message\"", html);
        Assert.Single(page.Component.Members);

        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.ProjectMemberships.AsNoTracking().SingleAsync();
            Assert.Equal(member.Id, stored.AccountId);
            Assert.Equal(project.Id, stored.ProjectId);
            Assert.True(stored.CanReview);
            Assert.Equal(admin.Id, stored.CreatedByAccountId);
            Assert.Equal(admin.Id, stored.UpdatedByAccountId);
        }

        // The rendered toggle button is the real handler the browser calls.
        await renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "project-member-review-toggle",
            "onclick",
            new MouseEventArgs());
        await BoundedWait.UntilAsync(
            () => page.Component.Members.Single().CanReview == false,
            "the review permission to turn off");
        await page.Component.RefreshUiAsync();

        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-can-review=\"false\"", html);
        await using (var db = Database.CreateDbContext())
        {
            Assert.False((await db.ProjectMemberships.AsNoTracking().SingleAsync()).CanReview);
        }

        await renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "project-member-remove",
            "onclick",
            new MouseEventArgs());
        await BoundedWait.UntilAsync(
            () => page.Component.Members.Count == 0,
            "the membership to be revoked");
        await page.Component.RefreshUiAsync();

        html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotContain("data-testid=\"project-member\"", html);
        Assert.Contains("data-testid=\"project-people-empty\"", html);
        await using (var db = Database.CreateDbContext())
        {
            Assert.False(await db.ProjectMemberships.AnyAsync());
        }
    }

    [Fact]
    public async Task SettingsPage_RegularUserSeesTheForbiddenPanelWithoutPeopleControls()
    {
        var user = await CreateAccountAsync("Una User", "una@example.test");
        var project = await SeedProjectAsync("People project");

        await using var provider = CreateProvider(user.Id);
        await using var renderer = new ComponentTestRenderer(provider);
        var page = await renderer.RenderAsync<ProjectSettings>(Parameters(project.Id));
        await BoundedWait.UntilAsync(
            () => renderer.GetHtml(page.ComponentId).Contains("data-testid=\"settings-forbidden\""),
            "the forbidden settings panel");

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"settings-forbidden\"", html);
        Assert.DoesNotContain("data-testid=\"project-people\"", html);
        Assert.DoesNotContain("data-testid=\"project-member-email\"", html);
        Assert.Null(page.Component.CurrentSettings);
    }

    private ServiceProvider CreateProvider(Guid accountId)
    {
        var factory = Database.CreateFactory();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new SupervisorSignal(TimeProvider.System));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton(new ProjectLoopStore(factory, TimeProvider.System));
        services.AddSingleton<IWorktreeService>(
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance));
        services.AddSingleton<IOpenCodeClient, EmptyOpenCodeClient>();
        services.AddSingleton<IOpenCodeRunApi, RecordingOpenCodeRunApi>();
        services.AddSingleton<ProjectLifecycleService>();
        services.AddSingleton<IProjectLifecycleService>(provider =>
            provider.GetRequiredService<ProjectLifecycleService>());
        services.AddSingleton<IProjectAccess>(
            new ProjectAccessService(factory, new FixedCurrentAccount(accountId)));
        services.AddSingleton<ProjectMembershipService>();
        services.AddSingleton<IProjectDirectory, ProjectDirectory>();
        services.AddSingleton<WorkerRegistryService>();
        services.AddSingleton<IProjectService, ProjectService>();
        services.AddSingleton<ProjectSettingsService>();
        services.AddSingleton(new MetricsSettingsStore(factory, TimeProvider.System));
        services.AddSingleton<IMetricsService>(provider =>
            new MetricsService(
                factory,
                provider.GetRequiredService<MetricsSettingsStore>(),
                TimeProvider.System));
        services.AddSingleton<IOptions<SupervisorOptions>>(
            Options.Create(new SupervisorOptions { ReviewerRoleName = "Reviewer" }));
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new FakeJSRuntime());
        return services.BuildServiceProvider();
    }

    private async Task<Account> CreateAccountAsync(
        string displayName,
        string email,
        AccountRole role = AccountRole.User)
    {
        await using var db = Database.CreateDbContext();
        var account = new Account
        {
            DisplayName = displayName,
            Email = email,
            NormalizedEmail = email.Trim().ToLowerInvariant(),
            PasswordHash = "not-a-real-hash",
            SecurityStamp = "stamp",
            Role = role,
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        return account;
    }

    private async Task<Project> SeedProjectAsync(string name)
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var role = new Role
        {
            Name = $"people-role-{suffix}",
            AgentName = "agent",
            Model = "fake/fake-model",
            SystemPrompt = "Test role.",
            PermissionsJson = "{}"
        };
        var project = new Project
        {
            Name = $"{name} {suffix}",
            RepoPath = Path.Combine(Path.GetTempPath(), "atrium-people-tests", suffix),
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
        return project;
    }

    private static ParameterView Parameters(Guid projectId) =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["ProjectId"] = projectId
        });

    private sealed class FixedCurrentAccount(Guid accountId) : ICurrentAccount
    {
        public Task<CurrentAccountIdentity?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CurrentAccountIdentity?>(
                new CurrentAccountIdentity(accountId, IsMachine: false));
    }
}
