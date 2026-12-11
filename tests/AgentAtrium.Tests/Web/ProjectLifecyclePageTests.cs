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
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The settings Danger zone is rendered against PostgreSQL. The lifecycle actions are driven
/// through the real dialog and the real service, so every assertion can also read the persisted
/// ArchivedAt, restored replacement or deleted row instead of trusting component state.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class ProjectLifecyclePageTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task SettingsPage_CleanupFailureWarnsAndNavigatesAwayFromTheDeletedProject()
    {
        var alpha = await SeedProjectAsync("Alpha", DateTimeOffset.UtcNow.AddDays(-2));
        await SeedProjectAsync("Beta", DateTimeOffset.UtcNow.AddDays(-1));
        var navigation = new StubNavigationManager();
        await using var provider = CreateProvider(navigation, cleanupFailure: true);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<ProjectSettings>(Parameters(alpha.Id));
        await BoundedWait.UntilAsync(() => page.Component.CurrentSettings is not null, "settings to load");
        await page.Component.RefreshUiAsync();

        await page.Component.OpenDeleteAsync();
        await page.Component.RefreshUiAsync();
        await page.Component.Dialog!.SetNameAsync("Alpha");
        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-reason=\"cleanup_failed\"", html);
        Assert.DoesNotContain("data-testid=\"project-delete-confirm\"", html);

        await page.Component.Dialog!.CloseAsync();
        await page.Component.RefreshUiAsync();

        await BoundedWait.UntilAsync(
            () => page.Component.CurrentSettings is null,
            "settings to re-read the deleted project");
        Assert.Contains("/", navigation.Navigations);

        await using var db = Database.CreateDbContext();
        Assert.False(await db.Projects.AnyAsync(project => project.Id == alpha.Id));
    }
    [Fact]
    public async Task SettingsPage_LastActiveArchiveIsDisabledWithTheDocumentedReason()
    {
        var only = await SeedProjectAsync("Only project", DateTimeOffset.UtcNow.AddDays(-2));
        var navigation = new StubNavigationManager();
        await using var provider = CreateProvider(navigation);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<ProjectSettings>(Parameters(only.Id));
        await BoundedWait.UntilAsync(() => page.Component.CurrentSettings is not null, "settings to load");
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"danger-archive-project\" aria-label=\"Archive project Only project\" aria-disabled=\"true\" aria-describedby=\"project-archive-last-active\" disabled", html);
        Assert.Contains("data-testid=\"project-archive-last-active\"", html);
        Assert.Contains("This is the only active project. At least one project must stay active, so archive is unavailable. Delete it with a replacement instead.", html);

        await page.Component.OpenArchiveAsync();
        await page.Component.RefreshUiAsync();
        Assert.DoesNotContain("data-testid=\"project-archive-dialog\"", renderer.GetHtml(page.ComponentId));
    }

    [Fact]
    public async Task SettingsPage_ArchivedProjectShowsRestoreOnly()
    {
        var archived = await SeedProjectAsync(
            "Archived project",
            DateTimeOffset.UtcNow.AddDays(-2),
            DateTimeOffset.UtcNow.AddDays(-1));
        await SeedProjectAsync("Active project", DateTimeOffset.UtcNow.AddDays(-3));
        var navigation = new StubNavigationManager();
        await using var provider = CreateProvider(navigation);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<ProjectSettings>(Parameters(archived.Id));
        await BoundedWait.UntilAsync(() => page.Component.CurrentSettings is not null, "settings to load");
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-archived-banner\"", html);
        Assert.Contains("data-testid=\"danger-restore-project\"", html);
        Assert.DoesNotContain("data-testid=\"danger-archive-project\"", html);
        Assert.DoesNotContain("data-testid=\"danger-delete-project\"", html);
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

        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.LoadAsync();
        await page.Component.RefreshUiAsync();
        await BoundedWait.UntilAsync(
            () => page.Component.CurrentSettings?.IsArchived == true &&
                  renderer.GetHtml(page.ComponentId).Contains("data-testid=\"project-archived-banner\""),
            "settings to re-read and render the archived state");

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

        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.LoadAsync();
        await page.Component.RefreshUiAsync();
        await BoundedWait.UntilAsync(
            () => page.Component.CurrentSettings?.IsArchived == false &&
                  !renderer.GetHtml(page.ComponentId).Contains("data-testid=\"project-archived-banner\""),
            "settings to re-read and render the restored state");

        html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotContain("data-testid=\"project-archived-banner\"", html);
        Assert.Contains("data-state=\"active\"", html);
        Assert.Contains("data-testid=\"danger-archive-project\"", html);
        Assert.DoesNotContain("data-testid=\"danger-restore-project\"", html);
    }

    [Fact]
    public async Task SettingsPage_RendersActiveTemporaryExternalistsReadOnlyBesideThePermanentRoster()
    {
        var project = await SeedProjectAsync("Boosted", DateTimeOffset.UtcNow.AddDays(-1));
        await using (var db = Database.CreateDbContext())
        {
            var suffix = Guid.NewGuid().ToString("N");
            var role = new Role
            {
                Name = "boost-role-" + suffix,
                AgentName = "build",
                Model = "fake/fake-model",
                SystemPrompt = "test",
                PermissionsJson = "{}"
            };
            db.Roles.Add(role);
            await db.SaveChangesAsync();

            db.Agents.Add(new AgentInstance
            {
                ProjectId = project.Id,
                RoleId = role.Id,
                DisplayName = "Permanent One",
                Initials = "PO",
                Color = "#b8f36b",
                Avatar = AgentAvatars.Default.Id,
                DeskIndex = 0,
                State = AgentState.Idle,
                StateChangedAt = DateTimeOffset.UtcNow
            });

            var boost = new TemporaryBoost
            {
                ProjectId = project.Id,
                Mode = TemporaryBoostMode.Duration,
                Status = TemporaryBoostStatus.Active,
                RequestedAgents = 2,
                GrantedAgents = 2,
                Roles = [new TemporaryBoostRoleAllocation(role.Id, role.Name, 2)],
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30),
                CreatedAt = DateTimeOffset.UtcNow,
                StatusChangedAt = DateTimeOffset.UtcNow
            };
            db.TemporaryBoosts.Add(boost);

            db.Agents.Add(new AgentInstance
            {
                ProjectId = project.Id,
                RoleId = role.Id,
                DisplayName = "Externist 2",
                Initials = "EX2",
                Color = "#fbbf24",
                Avatar = AgentAvatars.Default.Id,
                DeskIndex = 1,
                State = AgentState.Idle,
                StateChangedAt = DateTimeOffset.UtcNow,
                TemporaryBoostId = boost.Id,
                TemporaryUntil = boost.ExpiresAt
            });
            db.Agents.Add(new AgentInstance
            {
                ProjectId = project.Id,
                RoleId = role.Id,
                DisplayName = "Externist 3",
                Initials = "EX3",
                Color = "#fbbf24",
                Avatar = AgentAvatars.Default.Id,
                DeskIndex = 2,
                State = AgentState.Idle,
                StateChangedAt = DateTimeOffset.UtcNow,
                TemporaryBoostId = boost.Id,
                TemporaryUntil = boost.ExpiresAt
            });
            await db.SaveChangesAsync();
        }

        var navigation = new StubNavigationManager();
        await using var provider = CreateProvider(navigation);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<ProjectSettings>(Parameters(project.Id));
        await BoundedWait.UntilAsync(() => page.Component.CurrentSettings is not null, "settings to load");
        await page.Component.RefreshUiAsync();
        var html = renderer.GetHtml(page.ComponentId);

        // The temporary externalists are visible but only in the read-only block.
        Assert.Contains("data-testid=\"settings-temporary-agents\"", html);
        Assert.Equal(2, CountOccurrences(html, "data-testid=\"settings-temporary-agent\""));
        Assert.Contains("Externist 2", html);
        Assert.Contains("Managed by the boost", html);
        Assert.Equal(1, CountOccurrences(html, "data-testid=\"settings-agent\""));
        Assert.Contains("Permanent One", html);

        var settings = page.Component.CurrentSettings!;
        Assert.Single(settings.Agents);
        Assert.False(settings.Agents[0].IsTemporary);
        Assert.Equal(2, settings.TemporaryAgents!.Count);
    }

    [Fact]
    public async Task SettingsPage_AddAgentPrefillSkipsActiveTemporaryDesks()
    {
        var project = await SeedProjectAsync("Boosted add", DateTimeOffset.UtcNow.AddDays(-1));
        Guid roleId;
        await using (var db = Database.CreateDbContext())
        {
            var suffix = Guid.NewGuid().ToString("N");
            var role = new Role
            {
                Name = "boost-add-role-" + suffix,
                AgentName = "build",
                Model = "fake/fake-model",
                SystemPrompt = "test",
                PermissionsJson = "{}"
            };
            roleId = role.Id;
            db.Roles.Add(role);
            db.Agents.Add(new AgentInstance
            {
                ProjectId = project.Id,
                RoleId = role.Id,
                DisplayName = "Permanent One",
                Initials = "PO",
                Color = "#b8f36b",
                Avatar = AgentAvatars.Default.Id,
                DeskIndex = 0,
                State = AgentState.Idle,
                StateChangedAt = DateTimeOffset.UtcNow
            });

            var boost = new TemporaryBoost
            {
                ProjectId = project.Id,
                Mode = TemporaryBoostMode.Duration,
                Status = TemporaryBoostStatus.Active,
                RequestedAgents = 2,
                GrantedAgents = 2,
                Roles = [new TemporaryBoostRoleAllocation(role.Id, role.Name, 2)],
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30),
                CreatedAt = DateTimeOffset.UtcNow,
                StatusChangedAt = DateTimeOffset.UtcNow
            };
            db.TemporaryBoosts.Add(boost);

            for (var index = 1; index <= 2; index++)
            {
                db.Agents.Add(new AgentInstance
                {
                    ProjectId = project.Id,
                    RoleId = role.Id,
                    DisplayName = $"Externist {index + 1}",
                    Initials = $"EX{index + 1}",
                    Color = "#fbbf24",
                    Avatar = AgentAvatars.Default.Id,
                    DeskIndex = index,
                    State = AgentState.Idle,
                    StateChangedAt = DateTimeOffset.UtcNow,
                    TemporaryBoostId = boost.Id,
                    TemporaryUntil = boost.ExpiresAt
                });
            }

            await db.SaveChangesAsync();
        }

        var navigation = new StubNavigationManager();
        await using var provider = CreateProvider(navigation);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<ProjectSettings>(Parameters(project.Id));
        await BoundedWait.UntilAsync(() => page.Component.CurrentSettings is not null, "settings to load");
        await page.Component.RefreshUiAsync();

        // Desks 0 (permanent) and 1-2 (active externalists) are occupied, so the prefill must
        // offer desk 3 instead of colliding with an externalist and refusing the submit.
        Assert.Equal(3, page.Component.NewAgentDraft.DeskIndex);
        Assert.Contains("data-testid=\"settings-new-agent-desk\"", renderer.GetHtml(page.ComponentId));
        Assert.Contains("value=\"3\"", renderer.GetHtml(page.ComponentId));

        page.Component.NewAgentDraft.DisplayName = "New Permanent";
        page.Component.NewAgentDraft.Initials = "NP";
        page.Component.NewAgentDraft.RoleId = roleId;
        await page.Component.AddAgentAsync();
        await page.Component.RefreshUiAsync();

        var settings = page.Component.CurrentSettings!;
        var added = Assert.Single(settings.Agents, agent => agent.DisplayName == "New Permanent");
        Assert.Equal(3, added.DeskIndex);

        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Agents.AsNoTracking()
                .SingleAsync(agent => agent.DisplayName == "New Permanent" && agent.ProjectId == project.Id);
            Assert.Equal(3, stored.DeskIndex);
            Assert.Null(stored.TemporaryBoostId);
        }
    }

    [Fact]
    public async Task SettingsPage_DeleteDrivesTheSameDialogAndNavigatesToTheReplacement()
    {
        var only = await SeedProjectAsync("Only project", DateTimeOffset.UtcNow.AddDays(-2));
        var archived = await SeedProjectAsync(
            "Archived replacement",
            DateTimeOffset.UtcNow.AddDays(-3),
            DateTimeOffset.UtcNow.AddDays(-1));
        var navigation = new StubNavigationManager();
        await using var provider = CreateProvider(navigation);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<ProjectSettings>(Parameters(only.Id));
        await BoundedWait.UntilAsync(() => page.Component.CurrentSettings is not null, "settings to load");
        await page.Component.RefreshUiAsync();

        await page.Component.OpenDeleteAsync();
        await page.Component.RefreshUiAsync();
        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-delete-dialog\"", html);
        Assert.Contains("data-testid=\"project-delete-replacement\"", html);
        Assert.Contains("data-testid=\"project-delete-confirm\" disabled", html);

        await page.Component.Dialog!.SetNameAsync("Only project");
        await page.Component.Dialog!.SelectReplacementAsync(archived.Id);
        html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotContain("data-testid=\"project-delete-confirm\" disabled", html);

        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.RefreshUiAsync();
        await BoundedWait.UntilAsync(
            () => navigation.Navigations.Count > 0,
            "the delete to navigate to the replacement board");

        Assert.Contains($"/?project={archived.Id}", navigation.Navigations);

        await using var db = Database.CreateDbContext();
        Assert.False(await db.Projects.AnyAsync(project => project.Id == only.Id));
        Assert.Null((await db.Projects.AsNoTracking().SingleAsync(project => project.Id == archived.Id)).ArchivedAt);
    }
    private ServiceProvider CreateProvider(
        StubNavigationManager navigation,
        FakeJSRuntime? js = null,
        bool cleanupFailure = false,
        IProjectLifecycleService? lifecycleOverride = null)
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
        if (lifecycleOverride is not null)
        {
            services.AddSingleton(lifecycleOverride);
        }
        else
        {
            services.AddSingleton<IProjectLifecycleService>(provider =>
                cleanupFailure
                    ? new CleanupFailedLifecycleService(provider.GetRequiredService<ProjectLifecycleService>())
                    : provider.GetRequiredService<ProjectLifecycleService>());
        }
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
        services.AddSingleton<NavigationManager>(navigation);
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(js ?? new FakeJSRuntime());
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

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private sealed class CleanupFailedLifecycleService(IProjectLifecycleService inner) : IProjectLifecycleService
    {
        public Task<ProjectArchiveResult> ArchiveAsync(
            Guid projectId,
            string actor,
            CancellationToken cancellationToken = default) =>
            inner.ArchiveAsync(projectId, actor, cancellationToken);

        public Task<ProjectRestoreResult> RestoreAsync(
            Guid projectId,
            string actor,
            CancellationToken cancellationToken = default) =>
            inner.RestoreAsync(projectId, actor, cancellationToken);

        public async Task<ProjectDeleteResult> DeleteAsync(
            Guid projectId,
            string actor,
            string confirmation,
            Guid? replacementProjectId = null,
            ProjectCleanupOptions? cleanupOptions = null,
            CancellationToken cancellationToken = default)
        {
            var result = await inner.DeleteAsync(
                projectId,
                actor,
                confirmation,
                replacementProjectId,
                cleanupOptions,
                cancellationToken);

            if (!result.Succeeded)
            {
                return result;
            }

            // The real delete has committed. Model one leftover worktree so the UI sees the
            // documented post-commit warning instead of a pre-commit refusal.
            return new ProjectDeleteResult(
                ProjectLifecycleError.CleanupFailed,
                "The project row and its dependent rows were deleted, but some workspace artifacts could not be removed: "
                    + "worktree 'D:/worktrees/leftover': access denied. The repository checkout was kept.",
                result.Removed,
                result.ReplacementProjectId);
        }
    }

    private sealed class RefusingLifecycleService(ProjectLifecycleError error, string message) : IProjectLifecycleService
    {
        public List<DeleteAttempt> DeleteCalls { get; } = [];

        public Task<ProjectArchiveResult> ArchiveAsync(
            Guid projectId,
            string actor,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectArchiveResult.Failure(error, message));

        public Task<ProjectRestoreResult> RestoreAsync(
            Guid projectId,
            string actor,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectRestoreResult.Failure(error, message));

        public Task<ProjectDeleteResult> DeleteAsync(
            Guid projectId,
            string actor,
            string confirmation,
            Guid? replacementProjectId = null,
            ProjectCleanupOptions? cleanupOptions = null,
            CancellationToken cancellationToken = default)
        {
            DeleteCalls.Add(new DeleteAttempt(projectId, confirmation));
            return Task.FromResult(ProjectDeleteResult.Failure(error, message));
        }
    }

    private sealed record DeleteAttempt(Guid ProjectId, string Confirmation);

    private sealed class NoOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(false, null, null));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("UI tests do not read transcripts.");
    }

    private sealed class NoOpenCodeRunApi : IOpenCodeRunApi
    {
        public Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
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
