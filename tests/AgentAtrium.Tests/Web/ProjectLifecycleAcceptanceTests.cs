using AgentAtrium.Core.Domain;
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
        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-card-archive\"", html);
        Assert.Contains("acceptance-archive-target", html);
        Assert.Contains("acceptance-archive-other", html);

        var switcher = await renderer.RenderAsync<ProjectSwitcher>(ParameterView.Empty);
        var switcherBefore = renderer.GetHtml(switcher.ComponentId);
        Assert.Contains("acceptance-archive-target", switcherBefore);
        Assert.Contains("acceptance-archive-other", switcherBefore);

        await renderer.Dispatcher.InvokeAsync(() => page.Component.OpenArchiveAsync(target.Project.Id));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-archive-dialog\"", html);
        Assert.Contains("Archive acceptance-archive-target?", html);

        await renderer.Dispatcher.InvokeAsync(() => page.Component.ConfirmArchiveAsync());
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"projects-message\"", html);
        Assert.Contains("archived", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"data-project-id=\"{target.Project.Id}\"", html);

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

        await renderer.Dispatcher.InvokeAsync(() => page.Component.ShowArchivedAsync());
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-card-archived-badge\"", html);
        Assert.Contains("acceptance-archive-target", html);
        Assert.Contains("data-testid=\"project-card-restore\"", html);
        Assert.DoesNotContain("acceptance-archive-other", html);

        await renderer.Dispatcher.InvokeAsync(() => page.Component.OpenRestoreAsync(target.Project.Id));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-restore-dialog\"", html);

        await renderer.Dispatcher.InvokeAsync(() => page.Component.ConfirmRestoreAsync());
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"projects-message\"", html);

        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Projects.AsNoTracking().SingleAsync(project => project.Id == target.Project.Id);
            Assert.Null(stored.ArchivedAt);
            var loop = await db.ProjectLoops.AsNoTracking().SingleAsync(loop => loop.ProjectId == target.Project.Id);
            Assert.Equal(LoopStatus.Stopped, loop.Status);
        }

        await renderer.Dispatcher.InvokeAsync(() => page.Component.ShowActiveAsync());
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

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-danger-zone\"", html);
        Assert.Contains("data-testid=\"danger-delete-project\"", html);
        Assert.Contains("data-testid=\"danger-human-only\"", html);

        await renderer.Dispatcher.InvokeAsync(() => page.Component.OpenDeleteDialog());
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-delete-dialog\"", html);
        Assert.Contains("data-testid=\"project-delete-name\"", html);
        Assert.Contains("data-testid=\"project-delete-replacement\"", html);
        Assert.Contains("disabled", html);

        // A typed confirmation mismatch changes nothing and is visible.
        page.Component.DeleteName = "acceptance-delete-TARGET";
        await renderer.Dispatcher.InvokeAsync(() => page.Component.ConfirmDeleteAsync());
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"settings-error\"", html);
        Assert.Contains("does not match", html);
        await using (var db = Database.CreateDbContext())
        {
            Assert.True(await db.Projects.AnyAsync(project => project.Id == target.Project.Id));
            Assert.True(await db.TaskItems.AnyAsync(task => task.Id == target.ParentTask.Id));
        }

        // The exact name is not enough while the last active project has no replacement.
        page.Component.DeleteName = target.Project.Name;
        await renderer.Dispatcher.InvokeAsync(() => page.Component.ConfirmDeleteAsync());
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("Choose a replacement", html);
        await using (var db = Database.CreateDbContext())
        {
            Assert.True(await db.Projects.AnyAsync(project => project.Id == target.Project.Id));
        }

        page.Component.ReplacementProjectId = archivedReplacement.Project.Id.ToString();
        Assert.True(page.Component.CanConfirmDelete);
        await renderer.Dispatcher.InvokeAsync(() => page.Component.ConfirmDeleteAsync());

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

        await renderer.Dispatcher.InvokeAsync(() => page.Component.OpenDeleteDialog());
        page.Component.DeleteName = target.Project.Name;
        Assert.True(page.Component.CanConfirmDelete);
        await renderer.Dispatcher.InvokeAsync(() => page.Component.ConfirmDeleteAsync());

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"settings-error\"", html);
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

        await renderer.Dispatcher.InvokeAsync(() => page.Component.OpenDeleteDialog());
        Assert.False(page.Component.ReplacementRequired);
        page.Component.DeleteName = target.Project.Name.ToUpperInvariant();
        Assert.False(page.Component.CanConfirmDelete);
        await renderer.Dispatcher.InvokeAsync(() => page.Component.ConfirmDeleteAsync());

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
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(factory);
        services.AddSingleton(clock);
        services.AddSingleton<IProjectDirectory, ProjectDirectory>();
        services.AddSingleton<IProjectService, ProjectService>();
        services.AddSingleton<WorkerRegistryService>();
        services.AddSingleton(ProjectLifecycleTestSupport.CreateService(factory, clock));
        services.AddSingleton(new ProjectSettingsService(
            factory,
            new SupervisorSignal(clock),
            new SupervisorEvents(Microsoft.Extensions.Logging.Abstractions.NullLogger<SupervisorEvents>.Instance),
            Options.Create(new SupervisorOptions()),
            clock));
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        return services.BuildServiceProvider();
    }
}
