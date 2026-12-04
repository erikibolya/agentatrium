using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Components.Projects;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The Projects cards and the settings Danger zone are rendered against PostgreSQL. The lifecycle
/// service is the real one, so every assertion can also read the persisted ArchivedAt or deleted
/// row instead of trusting component state.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class ProjectLifecyclePageTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task ProjectsPage_ArchiveMovesTheCardToArchivedAndRemovesItFromTheSwitcher()
    {
        var alpha = await SeedProjectAsync("Alpha", DateTimeOffset.UtcNow.AddDays(-3));
        var beta = await SeedProjectAsync("Beta", DateTimeOffset.UtcNow.AddDays(-2));
        var gamma = await SeedProjectAsync("Gamma", DateTimeOffset.UtcNow.AddDays(-1));
        var navigation = new StubNavigationManager();
        await using var provider = CreateProvider(navigation);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<Projects>(ParameterView.Empty);
        await WaitForActiveAsync(page.Component, 3);
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"projects-page\"", html);
        Assert.Contains($"data-project-id=\"{alpha.Id}\"", html);
        Assert.Contains($"data-project-id=\"{beta.Id}\"", html);
        Assert.Contains($"data-project-id=\"{gamma.Id}\"", html);
        Assert.Contains("data-testid=\"project-card-menu\"", html);
        Assert.Contains("data-testid=\"project-card-archive\"", html);
        Assert.Contains("data-testid=\"project-card-delete\"", html);
        Assert.Contains(">Alpha</option>", html);
        Assert.Contains(">Beta</option>", html);
        Assert.Contains(">Gamma</option>", html);

        var service = provider.GetRequiredService<ProjectLifecycleService>();
        var archived = await service.ArchiveAsync(alpha.Id, ProjectLifecycleActors.Human);
        Assert.True(archived.Succeeded, archived.Message);

        await page.Component.CompleteDialogAsync(new ProjectLifecycleDialogOutcome(
            ProjectLifecycleDialogAction.Archive,
            ProjectLifecycleError.None,
            $"Project \"{alpha.Name}\" archived. Restore it from Projects › Archived.",
            null));
        await page.Component.RefreshUiAsync();

        await BoundedWait.UntilAsync(
            () => page.Component.ActiveProjects.All(project => project.Id != alpha.Id),
            "the archived card to leave the active list");
        await BoundedWait.UntilAsync(
            () => !renderer.GetHtml(page.ComponentId).Contains($">Alpha</option>", StringComparison.Ordinal),
            "the archived project to leave the switcher");

        html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotContain($"data-project-id=\"{alpha.Id}\"", html);
        Assert.Contains($"data-project-id=\"{beta.Id}\"", html);
        Assert.Contains($"data-project-id=\"{gamma.Id}\"", html);
        Assert.DoesNotContain(">Alpha</option>", html);
        Assert.Contains(">Beta</option>", html);
        Assert.Contains(">Gamma</option>", html);

        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Projects.AsNoTracking().SingleAsync(project => project.Id == alpha.Id);
            Assert.NotNull(stored.ArchivedAt);
        }

        page.Component.Filter = "archived";
        await page.Component.LoadAsync();
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains($"data-project-id=\"{alpha.Id}\"", html);
        Assert.Contains("data-testid=\"project-card-archived-badge\"", html);
        Assert.Contains("data-archived-at=", html);
        Assert.Contains("data-testid=\"project-card-restore\"", html);
        Assert.DoesNotContain("data-testid=\"project-card-archive\"", html);
        Assert.Contains("Archived", html);
    }

    [Fact]
    public async Task ProjectsPage_DeleteCallsTheServiceNavigatesAndLeavesNoStaleCard()
    {
        var alpha = await SeedProjectAsync("Alpha", DateTimeOffset.UtcNow.AddDays(-2));
        var beta = await SeedProjectAsync("Beta", DateTimeOffset.UtcNow.AddDays(-1));
        var navigation = new StubNavigationManager();
        await using var provider = CreateProvider(navigation);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<Projects>(ParameterView.Empty);
        await WaitForActiveAsync(page.Component, 2);
        await page.Component.RefreshUiAsync();

        var service = provider.GetRequiredService<ProjectLifecycleService>();
        var deleted = await service.DeleteAsync(
            alpha.Id,
            ProjectLifecycleActors.Human,
            alpha.Name,
            replacementProjectId: null,
            ProjectCleanupOptions.Default);
        Assert.True(deleted.Succeeded, deleted.Message);

        await page.Component.CompleteDialogAsync(new ProjectLifecycleDialogOutcome(
            ProjectLifecycleDialogAction.Delete,
            ProjectLifecycleError.None,
            $"Project \"{alpha.Name}\" deleted. The repository checkout at {alpha.RepoPath} was kept.",
            null));
        await page.Component.RefreshUiAsync();

        await BoundedWait.UntilAsync(
            () => page.Component.ActiveProjects.All(project => project.Id != alpha.Id),
            "the deleted card to disappear");
        Assert.Contains("/projects", navigation.Navigations);

        var html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotContain($"data-project-id=\"{alpha.Id}\"", html);
        Assert.Contains($"data-project-id=\"{beta.Id}\"", html);

        await using var db = Database.CreateDbContext();
        Assert.False(await db.Projects.AnyAsync(project => project.Id == alpha.Id));
        Assert.True(await db.Projects.AnyAsync(project => project.Id == beta.Id));
    }

    [Fact]
    public async Task ProjectsPage_LastActiveDeleteRequiresAReplacementPicker()
    {
        var only = await SeedProjectAsync("Only project", DateTimeOffset.UtcNow.AddDays(-2));
        var navigation = new StubNavigationManager();
        await using var provider = CreateProvider(navigation);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<Projects>(ParameterView.Empty);
        await WaitForActiveAsync(page.Component, 1);
        await page.Component.RefreshUiAsync();

        page.Component.OpenDelete(page.Component.ActiveProjects.Single(project => project.Id == only.Id));
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-delete-replacement\"", html);
        Assert.Contains("data-testid=\"project-delete-replacement-select\"", html);
        Assert.Contains("data-testid=\"project-delete-replacement-required\"", html);
        Assert.Contains("Choose a replacement project, or choose Leave the atrium empty, before deleting.", html);
        Assert.Contains("data-testid=\"project-delete-replacement-empty\"", html);
        Assert.Contains("Leave the atrium empty", html);
        Assert.Contains("data-testid=\"project-delete-name\"", html);
        Assert.Contains("data-testid=\"project-delete-confirm\" disabled", html);
        Assert.Empty(navigation.Navigations);

        await using var db = Database.CreateDbContext();
        Assert.True(await db.Projects.AnyAsync(project => project.Id == only.Id));
    }

    [Fact]
    public async Task SettingsPage_ArchiveRendersReadOnlyBannerAndRestoreOnlyThenRestores()
    {
        var alpha = await SeedProjectAsync("Alpha", DateTimeOffset.UtcNow.AddDays(-2));
        await SeedProjectAsync("Beta", DateTimeOffset.UtcNow.AddDays(-1));
        var navigation = new StubNavigationManager();
        await using var provider = CreateProvider(navigation);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<ProjectSettings>(Parameters(alpha.Id));
        await BoundedWait.UntilAsync(() => page.Component.CurrentSettings is not null, "settings to load");
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-settings-page\"", html);
        Assert.Contains("data-testid=\"project-danger-zone\"", html);
        Assert.Contains("Danger zone", html);
        Assert.Contains("Archive is reversible. Delete is permanent. Both actions are recorded with the human actor.", html);
        Assert.Contains("data-testid=\"danger-archive-project\"", html);
        Assert.Contains("data-testid=\"danger-delete-project\"", html);
        Assert.Contains("data-testid=\"danger-human-only\"", html);
        Assert.Contains("data-testid=\"project-lifecycle-status\"", html);
        Assert.Contains("data-state=\"active\"", html);
        Assert.DoesNotContain("data-testid=\"danger-restore-project\"", html);

        await page.Component.OpenArchiveAsync();
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-archive-dialog\"", html);
        Assert.Contains("Archive \"Alpha\"?", html);

        var service = provider.GetRequiredService<ProjectLifecycleService>();
        var archived = await service.ArchiveAsync(alpha.Id, ProjectLifecycleActors.Human);
        Assert.True(archived.Succeeded, archived.Message);

        await page.Component.CompleteDialogAsync(new ProjectLifecycleDialogOutcome(
            ProjectLifecycleDialogAction.Archive,
            ProjectLifecycleError.None,
            "Project archived.",
            null));
        await page.Component.RefreshUiAsync();
        await BoundedWait.UntilAsync(
            () => page.Component.CurrentSettings?.IsArchived == true,
            "settings to re-read the archived state");

        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-archived-banner\"", html);
        Assert.Contains("Archived project. This is read-only history. Restore the project to run work again.", html);
        Assert.Contains("data-testid=\"project-readonly-history\"", html);
        Assert.Contains("data-testid=\"project-readonly\" inert=\"true\"", html);
        Assert.Contains("data-testid=\"project-lifecycle-status\"", html);
        Assert.Contains("data-state=\"archived\"", html);
        Assert.Contains("data-testid=\"danger-restore-project\"", html);
        Assert.DoesNotContain("data-testid=\"danger-archive-project\"", html);
        Assert.DoesNotContain("data-testid=\"danger-delete-project\"", html);

        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Projects.AsNoTracking().SingleAsync(project => project.Id == alpha.Id);
            Assert.NotNull(stored.ArchivedAt);
        }

        await page.Component.OpenRestoreAsync();
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-restore-dialog\"", html);

        var restored = await service.RestoreAsync(alpha.Id, ProjectLifecycleActors.Human);
        Assert.True(restored.Succeeded, restored.Message);
        await page.Component.CompleteDialogAsync(new ProjectLifecycleDialogOutcome(
            ProjectLifecycleDialogAction.Restore,
            ProjectLifecycleError.None,
            "Project restored.",
            null));
        await page.Component.RefreshUiAsync();
        await BoundedWait.UntilAsync(
            () => page.Component.CurrentSettings?.IsArchived == false,
            "settings to re-read the restored state");

        html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotContain("data-testid=\"project-archived-banner\"", html);
        Assert.Contains("data-state=\"active\"", html);
        Assert.Contains("data-testid=\"danger-archive-project\"", html);
        Assert.DoesNotContain("data-testid=\"danger-restore-project\"", html);
    }

    private ServiceProvider CreateProvider(StubNavigationManager navigation)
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
        services.AddSingleton<IOpenCodeClient, NoOpenCodeClient>();
        services.AddSingleton<IOpenCodeRunApi, NoOpenCodeRunApi>();
        services.AddSingleton<ProjectLifecycleService>();
        services.AddSingleton<IProjectLifecycleService>(
            services => services.GetRequiredService<ProjectLifecycleService>());
        services.AddSingleton<IProjectDirectory, ProjectDirectory>();
        services.AddSingleton<WorkerRegistryService>();
        services.AddSingleton<IProjectService, ProjectService>();
        services.AddSingleton<ProjectSettingsService>();
        services.AddSingleton<IOptions<SupervisorOptions>>(
            Options.Create(new SupervisorOptions { ReviewerRoleName = "Reviewer" }));
        services.AddSingleton<NavigationManager>(navigation);
        return services.BuildServiceProvider();
    }

    private async Task<Project> SeedProjectAsync(string name, DateTimeOffset createdAt, DateTimeOffset? archivedAt = null)
    {
        await using var db = Database.CreateDbContext();
        var project = new Project
        {
            Name = name,
            RepoPath = Path.Combine(Path.GetTempPath(), "agentatrium-ui-tests", Guid.NewGuid().ToString("N")),
            DefaultBranch = "dev",
            CreatedAt = createdAt,
            ArchivedAt = archivedAt
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project;
    }

    private static ParameterView Parameters(Guid projectId) =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["ProjectId"] = projectId
        });

    private static Task WaitForActiveAsync(Projects page, int count) =>
        BoundedWait.UntilAsync(
            () => page.ActiveProjects.Count == count,
            $"the page to load {count} active project(s)");

    private sealed class NoOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(false, null, null));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);
    }

    private sealed class NoOpenCodeRunApi : IOpenCodeRunApi
    {
        public Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("UI tests do not create sessions.");

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("UI tests do not create sessions.");

        public Task PromptAsync(string sessionId, string text, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("UI tests do not prompt sessions.");

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("UI tests do not wait for sessions.");

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("UI tests do not read sessions.");

        public Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("UI tests do not read sessions.");

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("UI tests do not read sessions.");

        public Task InterruptAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
