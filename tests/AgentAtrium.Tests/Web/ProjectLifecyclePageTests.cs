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
/// The Projects cards and the settings Danger zone are rendered against PostgreSQL. The lifecycle
/// actions are driven through the real dialog and the real service, so every assertion can also
/// read the persisted ArchivedAt, restored replacement or deleted row instead of trusting
/// component state.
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
        var js = new FakeJSRuntime();
        await using var provider = CreateProvider(navigation, js);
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
        Assert.Contains("aria-haspopup=\"menu\"", html);
        Assert.Matches("data-testid=\"project-card-active-badge\"[^>]*>\\s*Active\\s*</span>", html);
        Assert.DoesNotContain("data-testid=\"project-card-archived-badge\"", html);
        Assert.Contains(">Alpha</option>", html);
        Assert.Contains(">Beta</option>", html);
        Assert.Contains(">Gamma</option>", html);

        page.Component.OpenArchive(page.Component.ActiveProjects.Single(project => project.Id == alpha.Id));
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-archive-dialog\"", html);
        Assert.Contains("Archive \"Alpha\"?", html);
        Assert.Contains("The loop is stopped and no new work starts while the project is archived. A run already in flight finishes and stays in the history.", html);

        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.RefreshAsync();
        await page.Component.RefreshUiAsync();

        await BoundedWait.UntilAsync(
            () => page.Component.ActiveProjects.All(project => project.Id != alpha.Id),
            "the archived card to leave the active list");
        await BoundedWait.UntilAsync(
            () => !renderer.GetHtml(page.ComponentId).Contains($">Alpha</option>", StringComparison.Ordinal),
            "the archived project to leave the switcher");
        await page.Component.RefreshUiAsync();

        html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotContain($"data-project-id=\"{alpha.Id}\"", html);
        Assert.Contains($"data-project-id=\"{beta.Id}\"", html);
        Assert.Contains($"data-project-id=\"{gamma.Id}\"", html);
        Assert.DoesNotContain(">Alpha</option>", html);
        Assert.Contains("data-testid=\"project-lifecycle-status-message\"", html);
        Assert.Contains("Project \"Alpha\" archived.", html);

        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Projects.AsNoTracking().SingleAsync(project => project.Id == alpha.Id);
            Assert.NotNull(stored.ArchivedAt);
        }

        page.Component.Filter = "archived";
        await page.Component.LoadAsync();
        await page.Component.RefreshUiAsync();
        var archivedCard = page.Component.ArchivedProjects.Single(project => project.Id == alpha.Id);
        await page.Component.OpenMenuAsync(archivedCard, 0);
        await page.Component.RefreshUiAsync();

        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains($"data-project-id=\"{alpha.Id}\"", html);
        Assert.Contains("data-testid=\"project-card-archived-badge\"", html);
        Assert.Matches("data-testid=\"project-card-archived-badge\"[^>]*>\\s*Archived\\s*</span>", html);
        Assert.DoesNotContain("data-testid=\"project-card-active-badge\"", html);
        Assert.Contains("data-archived-at=", html);
        Assert.Contains("data-testid=\"project-card-restore\"", html);
        Assert.Contains("Restore project", html);
        Assert.Contains("data-testid=\"project-card-delete\"", html);
        Assert.Contains("Delete project permanently", html);
        Assert.DoesNotContain("data-testid=\"project-card-archive\"", html);
        Assert.Contains("data-testid=\"project-card-runs\"", html);
        Assert.Contains("View run history", html);
        Assert.Contains("Archived", html);
    }

    [Fact]
    public async Task ProjectsPage_ArchivedCardCanBeDeletedWithoutRestoringItFirst()
    {
        var archived = await SeedProjectAsync(
            "Archived target",
            DateTimeOffset.UtcNow.AddDays(-2),
            DateTimeOffset.UtcNow.AddDays(-1));
        await SeedProjectAsync("Active project", DateTimeOffset.UtcNow.AddDays(-3));
        var navigation = new StubNavigationManager();
        await using var provider = CreateProvider(navigation);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<Projects>(ParameterView.Empty);
        await WaitForActiveAsync(page.Component, 1);
        page.Component.Filter = "archived";
        await page.Component.LoadAsync();
        await page.Component.RefreshUiAsync();

        var card = page.Component.ArchivedProjects.Single(project => project.Id == archived.Id);
        await page.Component.OpenMenuAsync(card, 1);
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-card-restore\"", html);
        Assert.Contains("data-testid=\"project-card-delete\"", html);
        Assert.Contains($"id=\"project-card-menu-item-{archived.Id}-1\" role=\"menuitem\" tabindex=\"0\" data-testid=\"project-card-delete\"", html);

        page.Component.OpenDelete(card);
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-delete-dialog\"", html);
        Assert.DoesNotContain("data-testid=\"project-delete-replacement\"", html);

        await page.Component.Dialog!.SetNameAsync("Archived target");
        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.RefreshUiAsync();

        await BoundedWait.UntilAsync(
            () => navigation.Navigations.Contains("/projects"),
            "the archived delete to navigate back to Projects");
        await BoundedWait.UntilAsync(
            () => page.Component.ArchivedProjects.All(project => project.Id != archived.Id),
            "the archived card to disappear");

        await using var db = Database.CreateDbContext();
        Assert.False(await db.Projects.AnyAsync(project => project.Id == archived.Id));
    }

    [Fact]
    public async Task ProjectsPage_DeleteDrivesTheDialogCallsTheServiceNavigatesAndLeavesNoStaleCard()
    {
        var alpha = await SeedProjectAsync("Alpha", DateTimeOffset.UtcNow.AddDays(-2));
        var beta = await SeedProjectAsync("Beta", DateTimeOffset.UtcNow.AddDays(-1));
        var navigation = new StubNavigationManager();
        await using var provider = CreateProvider(navigation);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<Projects>(ParameterView.Empty);
        await WaitForActiveAsync(page.Component, 2);
        await page.Component.RefreshUiAsync();

        page.Component.OpenDelete(page.Component.ActiveProjects.Single(project => project.Id == alpha.Id));
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-delete-dialog\"", html);
        Assert.DoesNotContain("data-testid=\"project-delete-replacement\"", html);

        await page.Component.Dialog!.SetNameAsync("alpha");
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-delete-name-error\"", html);
        Assert.Contains("data-testid=\"project-delete-confirm\" disabled", html);

        await page.Component.Dialog!.SetNameAsync("Alpha");
        html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotContain("data-testid=\"project-delete-confirm\" disabled", html);

        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.RefreshUiAsync();

        await BoundedWait.UntilAsync(
            () => navigation.Navigations.Contains("/projects"),
            "the delete to navigate back to Projects");
        await BoundedWait.UntilAsync(
            () => page.Component.ActiveProjects.All(project => project.Id != alpha.Id),
            "the deleted card to disappear");
        await page.Component.RefreshUiAsync();
        Assert.Contains("/projects", navigation.Navigations);

        html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotContain($"data-project-id=\"{alpha.Id}\"", html);
        Assert.Contains($"data-project-id=\"{beta.Id}\"", html);
        Assert.Contains("data-testid=\"project-lifecycle-status-message\"", html);
        Assert.Contains("Project \"Alpha\" deleted.", html);

        await using var db = Database.CreateDbContext();
        Assert.False(await db.Projects.AnyAsync(project => project.Id == alpha.Id));
        Assert.True(await db.Projects.AnyAsync(project => project.Id == beta.Id));
    }

    [Fact]
    public async Task ProjectsPage_LastActiveDeleteRequiresTheRadioReplacementAndRestoresIt()
    {
        var only = await SeedProjectAsync("Only project", DateTimeOffset.UtcNow.AddDays(-2));
        var archived = await SeedProjectAsync(
            "Archived replacement",
            DateTimeOffset.UtcNow.AddDays(-3),
            DateTimeOffset.UtcNow.AddDays(-1));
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
        Assert.Contains("role=\"radiogroup\"", html);
        Assert.Contains("data-testid=\"project-delete-replacement-option\"", html);
        Assert.Contains("type=\"radio\"", html);
        Assert.Contains($"data-project-id=\"{archived.Id}\"", html);
        Assert.Contains("data-archived=\"true\"", html);
        Assert.Contains("Archived replacement (archived — will be restored)", html);
        Assert.Contains("data-testid=\"project-delete-replacement-required\"", html);
        Assert.Contains("Choose a replacement project before deleting.", html);
        Assert.DoesNotContain("data-testid=\"project-delete-replacement-empty\"", html);
        Assert.DoesNotContain("Leave the atrium empty", html);
        Assert.Contains("data-testid=\"project-delete-name\"", html);
        Assert.Contains("data-testid=\"project-delete-confirm\" disabled", html);
        Assert.Empty(navigation.Navigations);

        await page.Component.Dialog!.SetNameAsync("Only project");
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-delete-confirm\" disabled", html);

        await page.Component.Dialog!.SelectReplacementAsync(archived.Id);
        html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotContain("data-testid=\"project-delete-confirm\" disabled", html);
        Assert.Contains("The board will open Archived replacement after the delete.", html);

        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.RefreshUiAsync();

        await BoundedWait.UntilAsync(
            () => navigation.Navigations.Contains($"/?project={archived.Id}"),
            "the delete to navigate to the replacement board");

        await BoundedWait.UntilAsync(
            () => page.Component.ActiveProjects.Count == 1 && page.Component.ActiveProjects[0].Id == archived.Id,
            "the replacement to become the only active project");

        Assert.Contains($"/?project={archived.Id}", navigation.Navigations);

        await using var db = Database.CreateDbContext();
        Assert.False(await db.Projects.AnyAsync(project => project.Id == only.Id));
        var restored = await db.Projects.AsNoTracking().SingleAsync(project => project.Id == archived.Id);
        Assert.Null(restored.ArchivedAt);
    }

    [Fact]
    public async Task ProjectsPage_LastActiveDeleteWithoutAnArchivedReplacementCannotConfirm()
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
        await page.Component.Dialog!.SetNameAsync("Only project");

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-delete-replacement-none\"", html);
        Assert.Contains("data-testid=\"project-delete-confirm\" disabled", html);

        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.RefreshUiAsync();
        Assert.Empty(navigation.Navigations);

        await using var db = Database.CreateDbContext();
        Assert.True(await db.Projects.AnyAsync(project => project.Id == only.Id));
    }

    [Fact]
    public async Task ProjectsPage_CleanupFailureWarnsReloadsAndNavigatesOnClose()
    {
        var alpha = await SeedProjectAsync("Alpha", DateTimeOffset.UtcNow.AddDays(-2));
        var beta = await SeedProjectAsync("Beta", DateTimeOffset.UtcNow.AddDays(-1));
        var navigation = new StubNavigationManager();
        await using var provider = CreateProvider(navigation, cleanupFailure: true);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<Projects>(ParameterView.Empty);
        await WaitForActiveAsync(page.Component, 2);
        await page.Component.RefreshUiAsync();

        page.Component.OpenDelete(page.Component.ActiveProjects.Single(project => project.Id == alpha.Id));
        await page.Component.RefreshUiAsync();
        await page.Component.Dialog!.SetNameAsync("Alpha");
        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.RefreshUiAsync();

        // The row transaction committed before the workspace cleanup failed. The dialog warns,
        // offers no retry against the vanished project, and keeps the page behind it refreshed
        // only after the human closes the terminal warning.
        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-reason=\"cleanup_failed\"", html);
        Assert.Contains("some workspace artifacts could not be removed", html);
        Assert.Contains("The repository checkout was kept.", html);
        Assert.DoesNotContain("data-testid=\"project-delete-confirm\"", html);
        Assert.Contains(">Close<", html);
        Assert.Empty(navigation.Navigations);

        await page.Component.Dialog!.CloseAsync();
        await page.Component.RefreshUiAsync();

        await BoundedWait.UntilAsync(
            () => navigation.Navigations.Contains("/projects"),
            "the completed delete to navigate back to Projects");
        await BoundedWait.UntilAsync(
            () => page.Component.ActiveProjects.All(project => project.Id != alpha.Id),
            "the deleted card to leave the active list");
        await page.Component.RefreshUiAsync();

        Assert.Contains("/projects", navigation.Navigations);
        html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotContain($"data-project-id=\"{alpha.Id}\"", html);
        Assert.Contains($"data-project-id=\"{beta.Id}\"", html);

        await using var db = Database.CreateDbContext();
        Assert.False(await db.Projects.AnyAsync(project => project.Id == alpha.Id));
    }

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
        Assert.Contains("/projects", navigation.Navigations);

        await using var db = Database.CreateDbContext();
        Assert.False(await db.Projects.AnyAsync(project => project.Id == alpha.Id));
    }

    [Fact]
    public async Task ProjectsPage_RefusedDeleteReReadsTheDirectoryWhileTheDialogStaysOpen()
    {
        var alpha = await SeedProjectAsync("Alpha", DateTimeOffset.UtcNow.AddDays(-2));
        await SeedProjectAsync("Beta", DateTimeOffset.UtcNow.AddDays(-1));
        var navigation = new StubNavigationManager();
        var lifecycle = new RefusingLifecycleService(
            ProjectLifecycleError.ActiveRun,
            "Run 019a1b2c is Running for \"Fix login\". Stop the run and wait until it ends, or explicitly select cleanup.");
        await using var provider = CreateProvider(navigation, lifecycleOverride: lifecycle);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<Projects>(ParameterView.Empty);
        await WaitForActiveAsync(page.Component, 2);
        await page.Component.RefreshUiAsync();

        page.Component.OpenDelete(page.Component.ActiveProjects.Single(project => project.Id == alpha.Id));
        await page.Component.RefreshUiAsync();
        await page.Component.Dialog!.SetNameAsync("Alpha");

        // The supervisor stopped the loop and the row changed while the confirmation was open.
        // The refusal must trigger a directory re-read even before the human closes the dialog.
        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Projects.SingleAsync(project => project.Id == alpha.Id);
            stored.Name = "Alpha renamed";
            await db.SaveChangesAsync();
        }

        await page.Component.Dialog!.ConfirmAsync();
        await page.Component.RefreshUiAsync();

        Assert.Single(lifecycle.DeleteCalls);
        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-delete-dialog\"", html);
        Assert.Contains("data-reason=\"active_run\"", html);
        Assert.Contains("data-testid=\"project-lifecycle-blocker\"", html);
        Assert.Contains("Alpha renamed", html);
        Assert.Equal("Alpha renamed", page.Component.ActiveProjects.Single(project => project.Id == alpha.Id).Name);

        // Closing the refused dialog re-reads once more, so an external change after the refusal
        // is also reflected and no stale card survives.
        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Projects.SingleAsync(project => project.Id == alpha.Id);
            stored.Name = "Alpha closed";
            await db.SaveChangesAsync();
        }

        await page.Component.Dialog!.CloseAsync();
        await page.Component.RefreshUiAsync();

        html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotContain("data-testid=\"project-delete-dialog\"", html);
        Assert.Contains("Alpha closed", html);
        Assert.Equal("Alpha closed", page.Component.ActiveProjects.Single(project => project.Id == alpha.Id).Name);
        Assert.Equal(2, page.Component.ActiveProjects.Count);
    }

    [Fact]
    public async Task ProjectsPage_LastActiveArchiveMenuIsDisabledWithTheReason()
    {
        var only = await SeedProjectAsync("Only project", DateTimeOffset.UtcNow.AddDays(-2));
        var navigation = new StubNavigationManager();
        await using var provider = CreateProvider(navigation);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<Projects>(ParameterView.Empty);
        await WaitForActiveAsync(page.Component, 1);
        await page.Component.RefreshUiAsync();

        var project = page.Component.ActiveProjects.Single();
        await page.Component.OpenMenuAsync(project, 0);
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"project-card-archive\"", html);
        Assert.Contains("aria-disabled=\"true\"", html);
        Assert.Contains("data-testid=\"project-archive-last-active\"", html);
        Assert.Contains("This is the only active project.", html);

        page.Component.OpenArchive(project);
        await page.Component.RefreshUiAsync();
        Assert.DoesNotContain("data-testid=\"project-archive-dialog\"", renderer.GetHtml(page.ComponentId));

        await using var db = Database.CreateDbContext();
        Assert.Null((await db.Projects.AsNoTracking().SingleAsync(candidate => candidate.Id == only.Id)).ArchivedAt);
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
    public async Task ProjectsPage_CardMenuFollowsTheKeyboardContract()
    {
        var alpha = await SeedProjectAsync("Alpha", DateTimeOffset.UtcNow.AddDays(-2));
        await SeedProjectAsync("Beta", DateTimeOffset.UtcNow.AddDays(-1));
        var navigation = new StubNavigationManager();
        var js = new FakeJSRuntime();
        await using var provider = CreateProvider(navigation, js);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<Projects>(ParameterView.Empty);
        await WaitForActiveAsync(page.Component, 2);
        await page.Component.RefreshUiAsync();

        var project = page.Component.ActiveProjects.Single(candidate => candidate.Id == alpha.Id);

        await page.Component.HandleMenuTriggerKeyDownAsync(project, new KeyboardEventArgs { Key = "ArrowDown" });
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Equal(alpha.Id, page.Component.OpenMenuId);
        Assert.Equal(0, page.Component.MenuFocusIndex);
        Assert.Contains("role=\"menu\"", html);
        Assert.Contains("aria-expanded=\"true\"", html);
        Assert.Contains($"id=\"project-card-menu-item-{alpha.Id}-0\" role=\"menuitem\" tabindex=\"0\" data-testid=\"project-card-archive\"", html);
        Assert.Contains($"id=\"project-card-menu-item-{alpha.Id}-1\" role=\"menuitem\" tabindex=\"-1\" data-testid=\"project-card-delete\"", html);
        Assert.Contains(js.Module.CallsFor("focusById"), call =>
            (string?)call.Args![0] == $"project-card-menu-item-{alpha.Id}-0");

        await page.Component.HandleMenuKeyDownAsync(project, new KeyboardEventArgs { Key = "ArrowDown" });
        await page.Component.RefreshUiAsync();
        Assert.Equal(1, page.Component.MenuFocusIndex);
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains($"id=\"project-card-menu-item-{alpha.Id}-1\" role=\"menuitem\" tabindex=\"0\" data-testid=\"project-card-delete\"", html);
        Assert.Contains($"id=\"project-card-menu-item-{alpha.Id}-0\" role=\"menuitem\" tabindex=\"-1\" data-testid=\"project-card-archive\"", html);

        await page.Component.HandleMenuKeyDownAsync(project, new KeyboardEventArgs { Key = "Home" });
        await page.Component.RefreshUiAsync();
        Assert.Equal(0, page.Component.MenuFocusIndex);

        await page.Component.HandleMenuKeyDownAsync(project, new KeyboardEventArgs { Key = "End" });
        await page.Component.RefreshUiAsync();
        Assert.Equal(1, page.Component.MenuFocusIndex);

        await page.Component.HandleMenuKeyDownAsync(project, new KeyboardEventArgs { Key = "Escape" });
        await page.Component.RefreshUiAsync();
        Assert.Null(page.Component.OpenMenuId);
        Assert.DoesNotContain("role=\"menu\"", renderer.GetHtml(page.ComponentId));
        Assert.Contains(js.Module.CallsFor("focusById"), call =>
            (string?)call.Args![0] == $"project-card-menu-{alpha.Id}");

        await page.Component.HandleMenuTriggerKeyDownAsync(project, new KeyboardEventArgs { Key = "ArrowUp" });
        await page.Component.RefreshUiAsync();
        Assert.Equal(1, page.Component.MenuFocusIndex);

        await page.Component.HandleMenuKeyDownAsync(project, new KeyboardEventArgs { Key = "Tab" });
        await page.Component.RefreshUiAsync();
        Assert.Null(page.Component.OpenMenuId);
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

    private static Task WaitForActiveAsync(Projects page, int count) =>
        BoundedWait.UntilAsync(
            () => page.ActiveProjects.Count == count,
            $"the page to load {count} active project(s)");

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
