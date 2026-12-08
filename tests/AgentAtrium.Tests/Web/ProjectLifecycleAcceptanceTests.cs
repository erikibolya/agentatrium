using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Components.Layout;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The acceptance path through the two real lifecycle entry points. Each test renders the page,
/// opens the same dialog a human clicks, confirms, and then asserts both the rendered result and
/// the persisted rows.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class ProjectLifecycleAcceptanceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task ProjectsPage_ArchiveHidesAndKeepsHistory_RestoreBringsItBack()
    {
        var now = new DateTimeOffset(2026, 12, 4, 13, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededLifecycleProject target;
        SeededLifecycleProject other;

        await using (var db = Database.CreateDbContext())
        {
            target = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "acceptance-archive-target",
                now.AddDays(-2),
                loopStatus: LoopStatus.Running);
            other = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "acceptance-archive-other",
                now.AddDays(-1),
                loopStatus: LoopStatus.Stopped);
        }

        await using var provider = CreateProvider(clock);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<Projects>(ParameterView.Empty);
        await BoundedWait.UntilAsync(
            () => page.Component.ActiveProjects.Count == 2,
            "the two active cards to load");
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains($"data-project-id=\"{target.Project.Id}\"", html);
        Assert.Contains($"data-project-id=\"{other.Project.Id}\"", html);

        var targetCard = page.Component.ActiveProjects.Single(project => project.Id == target.Project.Id);
        await page.Component.OpenMenuAsync(targetCard, 0);
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-card-archive\"", html);
        Assert.Contains("data-testid=\"project-card-delete\"", html);

        var switcher = await renderer.RenderAsync<ProjectSwitcher>(ParameterView.Empty);
        var switcherBefore = renderer.GetHtml(switcher.ComponentId);
        Assert.Contains("acceptance-archive-target", switcherBefore);
        Assert.Contains("acceptance-archive-other", switcherBefore);

        page.Component.OpenArchive(targetCard);
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-archive-dialog\"", html);
        Assert.Contains("Archive \"acceptance-archive-target\"?", html);

        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.RefreshAsync();
        await page.Component.RefreshUiAsync();

        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-lifecycle-status-message\"", html);
        Assert.Contains("archived", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"data-project-id=\"{target.Project.Id}\"", html);

        // Only one active project is left, so the switcher has no choice to offer.
        var switcherAfter = await renderer.RenderAsync<ProjectSwitcher>(ParameterView.Empty);
        var switcherHtml = renderer.GetHtml(switcherAfter.ComponentId);
        Assert.DoesNotContain("acceptance-archive-target", switcherHtml);
        Assert.DoesNotContain("data-testid=\"project-switcher\"", switcherHtml);

        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Projects.AsNoTracking().SingleAsync(project => project.Id == target.Project.Id);
            Assert.Equal(now, stored.ArchivedAt);
            Assert.True(await db.TaskItems.AnyAsync(task => task.Id == target.ParentTask.Id));
            Assert.True(await db.Runs.AnyAsync(run => run.Id == target.ParentRun.Id));
            Assert.True(await db.Approvals.AnyAsync(approval => approval.Id == target.ParentApproval.Id));
            Assert.True(await db.RunEvents.AnyAsync(runEvent => runEvent.Id == target.ParentEvent.Id));
            Assert.True(await db.Agents.AnyAsync(agent => agent.Id == target.Agent.Id));
            Assert.True(await db.ProjectLoops.AnyAsync(loop => loop.ProjectId == target.Project.Id && loop.Status == LoopStatus.Stopped));
        }

        page.Component.Filter = "archived";
        await page.Component.LoadAsync();
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-card-archived-badge\"", html);
        Assert.Contains("acceptance-archive-target", html);
        Assert.DoesNotContain($"data-project-id=\"{other.Project.Id}\"", html);

        var archivedCard = page.Component.ArchivedProjects.Single(project => project.Id == target.Project.Id);
        await page.Component.OpenMenuAsync(archivedCard, 0);
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-card-restore\"", html);

        page.Component.OpenRestore(archivedCard);
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-restore-dialog\"", html);

        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.RefreshAsync();
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-lifecycle-status-message\"", html);

        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Projects.AsNoTracking().SingleAsync(project => project.Id == target.Project.Id);
            Assert.Null(stored.ArchivedAt);
            var loop = await db.ProjectLoops.AsNoTracking().SingleAsync(loop => loop.ProjectId == target.Project.Id);
            Assert.Equal(LoopStatus.Stopped, loop.Status);
        }

        page.Component.Filter = null;
        await page.Component.LoadAsync();
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("acceptance-archive-target", html);
        Assert.Contains("acceptance-archive-other", html);
    }

    [Fact]
    public async Task ProjectSettings_DeleteRequiresTheExactNameAndAReplacementForTheLastActiveProject()
    {
        var now = new DateTimeOffset(2026, 12, 4, 14, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededLifecycleProject target;
        SeededLifecycleProject archivedReplacement;

        await using (var db = Database.CreateDbContext())
        {
            target = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "acceptance-delete-target",
                now.AddDays(-2),
                loopStatus: LoopStatus.Running);
            archivedReplacement = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "acceptance-delete-replacement",
                now.AddDays(-3),
                archivedAt: now.AddHours(-2),
                loopStatus: LoopStatus.Stopped);
        }

        await using var provider = CreateProvider(clock);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<ProjectSettings>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ProjectId"] = target.Project.Id
            }));
        await BoundedWait.UntilAsync(() => page.Component.CurrentSettings is not null, "settings to load");
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-danger-zone\"", html);
        Assert.Contains("data-testid=\"danger-delete-project\"", html);
        Assert.Contains("data-testid=\"danger-human-only\"", html);

        await page.Component.OpenDeleteAsync();
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-delete-dialog\"", html);
        Assert.Contains("data-testid=\"project-delete-name\"", html);
        Assert.Contains("data-testid=\"project-delete-replacement\"", html);
        Assert.Contains("data-testid=\"project-delete-confirm\" disabled", html);

        // A typed confirmation mismatch changes nothing and is visible.
        await page.Component.Dialog!.SetNameAsync("acceptance-delete-TARGET");
        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-delete-name-error\"", html);
        Assert.Contains("does not match", html);
        await using (var db = Database.CreateDbContext())
        {
            Assert.True(await db.Projects.AnyAsync(project => project.Id == target.Project.Id));
            Assert.True(await db.TaskItems.AnyAsync(task => task.Id == target.ParentTask.Id));
        }

        // The exact name is not enough while the last active project has no replacement.
        await page.Component.Dialog!.SetNameAsync(target.Project.Name);
        Assert.False(page.Component.Dialog!.CanConfirm);
        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-lifecycle-error\"", html);
        Assert.Contains("data-reason=\"replacement_required\"", html);
        Assert.Contains("Choose a replacement project before deleting.", html);
        await using (var db = Database.CreateDbContext())
        {
            Assert.True(await db.Projects.AnyAsync(project => project.Id == target.Project.Id));
        }

        await page.Component.Dialog!.SelectReplacementAsync(archivedReplacement.Project.Id);
        Assert.True(page.Component.Dialog!.CanConfirm);
        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.RefreshUiAsync();

        await using (var db = Database.CreateDbContext())
        {
            Assert.False(await db.Projects.AnyAsync(project => project.Id == target.Project.Id));
            var replacement = await db.Projects.AsNoTracking()
                .SingleAsync(project => project.Id == archivedReplacement.Project.Id);
            Assert.Null(replacement.ArchivedAt);
            Assert.True(await db.Projects.CountAsync() >= 1);
        }
    }

    [Fact]
    public async Task ProjectSettings_DeleteWithAnActiveRunIsRefusedInTheRenderedDialog()
    {
        var now = new DateTimeOffset(2026, 12, 4, 15, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededLifecycleProject target;
        SeededLifecycleProject other;

        await using (var db = Database.CreateDbContext())
        {
            target = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "acceptance-blocked-target",
                now.AddDays(-2),
                loopStatus: LoopStatus.Running,
                activeRun: true);
            other = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "acceptance-blocked-other",
                now.AddDays(-1),
                loopStatus: LoopStatus.Stopped);
        }

        await using var provider = CreateProvider(clock);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<ProjectSettings>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ProjectId"] = target.Project.Id
            }));
        await BoundedWait.UntilAsync(() => page.Component.CurrentSettings is not null, "settings to load");
        await page.Component.RefreshUiAsync();

        await page.Component.OpenDeleteAsync();
        await page.Component.RefreshUiAsync();
        await page.Component.Dialog!.SetNameAsync(target.Project.Name);
        Assert.True(page.Component.Dialog!.CanConfirm);
        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-lifecycle-blocker\"", html);
        Assert.Contains("data-reason=\"active_run\"", html);
        Assert.Contains(target.ParentRun.Id.ToString("N")[..8], html);
        Assert.Contains(target.ParentTask.Title, html);

        await using var verify = Database.CreateDbContext();
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
        Assert.True(await verify.TaskItems.AnyAsync(task => task.Id == target.ParentTask.Id));
        Assert.True(await verify.Runs.AnyAsync(run => run.Id == target.ParentRun.Id));
        Assert.True(await verify.Agents.AnyAsync(agent => agent.Id == target.Agent.Id));
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == other.Project.Id));
    }

    [Fact]
    public async Task ProjectSettings_DeleteNameMismatchChangesNothing()
    {
        var now = new DateTimeOffset(2026, 12, 4, 16, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        SeededLifecycleProject target;
        SeededLifecycleProject other;

        await using (var db = Database.CreateDbContext())
        {
            target = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "acceptance-mismatch-target",
                now.AddDays(-2),
                loopStatus: LoopStatus.Running);
            other = await ProjectLifecycleTestSupport.SeedAsync(
                db,
                "acceptance-mismatch-other",
                now.AddDays(-1),
                loopStatus: LoopStatus.Stopped);
        }

        await using var provider = CreateProvider(clock);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<ProjectSettings>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ProjectId"] = target.Project.Id
            }));
        await BoundedWait.UntilAsync(() => page.Component.CurrentSettings is not null, "settings to load");
        await page.Component.RefreshUiAsync();

        await page.Component.OpenDeleteAsync();
        await page.Component.RefreshUiAsync();
        Assert.False(page.Component.Dialog!.RequiresReplacement);
        await page.Component.Dialog!.SetNameAsync(target.Project.Name.ToUpperInvariant());
        Assert.False(page.Component.Dialog!.CanConfirm);
        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-delete-name-error\"", html);
        Assert.Contains("does not match", html);

        await using var verify = Database.CreateDbContext();
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == target.Project.Id));
        Assert.True(await verify.TaskItems.AnyAsync(task => task.Id == target.ParentTask.Id));
        Assert.True(await verify.Runs.AnyAsync(run => run.Id == target.ParentRun.Id));
        Assert.True(await verify.Agents.AnyAsync(agent => agent.Id == target.Agent.Id));
        Assert.True(await verify.ProjectLoops.AnyAsync(loop => loop.ProjectId == target.Project.Id));
        Assert.True(await verify.Projects.AnyAsync(project => project.Id == other.Project.Id));
    }

    private ServiceProvider CreateProvider(TimeProvider clock)
    {
        var factory = Database.CreateFactory();
        var lifecycle = ProjectLifecycleTestSupport.CreateService(factory, clock);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
        services.AddSingleton(clock);
        services.AddSingleton<IProjectDirectory, ProjectDirectory>();
        services.AddSingleton<IProjectService, ProjectService>();
        services.AddSingleton<WorkerRegistryService>();
        services.AddSingleton(lifecycle);
        services.AddSingleton<IProjectLifecycleService>(lifecycle);
        services.AddSingleton(new ProjectSettingsService(
            factory,
            new SupervisorSignal(clock),
            new SupervisorEvents(Microsoft.Extensions.Logging.Abstractions.NullLogger<SupervisorEvents>.Instance),
            Options.Create(new SupervisorOptions()),
            clock));
        services.AddSingleton(new MetricsSettingsStore(factory, clock));
        services.AddSingleton<IMetricsService>(provider =>
            new MetricsService(
                factory,
                provider.GetRequiredService<MetricsSettingsStore>(),
                clock));
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new FakeJSRuntime());
        return services.BuildServiceProvider();
    }
}
