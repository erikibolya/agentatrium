using System.Globalization;
using AgentAtrium.Web.Components.Layout;
using AgentAtrium.Web.Components.Projects;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The header project switcher lists only the permitted projects, switches in place without losing
/// the current page or query string, and keeps New project behind the administrator role.
/// </summary>
public sealed class ProjectSwitcherTests
{
    private static readonly Guid First = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid Second = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private static readonly Guid Third = Guid.Parse("cccccccc-cccc-4ccc-8ccc-cccccccccccc");

    [Fact]
    public async Task ProjectSwitcher_ListsOnlyPermittedProjectsAndHighlightsTheCurrentOne()
    {
        var services = CreateServices(
            new FixedDirectory(
                new ProjectOption(First, "First"),
                new ProjectOption(Second, "Second")),
            new StubNavigationManager());
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await RenderAsync(renderer, First);

        var html = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-testid=\"project-switcher\"", html);
        Assert.Contains($"data-current-project-id=\"{First}\"", html);
        Assert.Contains(">First</span>", html);
        Assert.DoesNotContain("data-testid=\"project-switcher-new\"", html);

        await component.Component.OpenAsync();
        await component.Component.RefreshUiAsync();
        html = renderer.GetHtml(component.ComponentId);

        Assert.Contains("role=\"dialog\"", html);
        Assert.Contains("data-testid=\"project-switcher-option\"", html);
        Assert.Contains($">First</span>", html);
        Assert.Contains($">Second</span>", html);
        Assert.Contains($"{First}\" data-current=\"true\"", html);
        Assert.DoesNotContain(">Third</span>", html);
        // A normal User has no project-settings or new-project entry in the switcher; project
        // settings and instance administration are admin-only and reached from the account menu.
        Assert.DoesNotContain("data-testid=\"project-switcher-settings\"", html);
        Assert.DoesNotContain($"href=\"/settings/{First}\"", html);
        Assert.DoesNotContain("data-testid=\"project-switcher-new\"", html);

        // A User cannot open the admin dialog through a direct component call either.
        await component.Component.OpenNewProjectAsync();
        Assert.False(component.Component.NewProjectOpen);

        // The popover is viewport-bounded and the trigger keeps a fixed header footprint, so a
        // long project name or the open panel never reflows the header or the main content.
        Assert.Contains("fixed left-2 right-2 top-[4.25rem]", html);
        Assert.Contains("sm:absolute sm:left-auto sm:right-0 sm:top-auto sm:mt-2 sm:w-[min(92vw,22rem)]", html);
        Assert.Contains("max-h-[min(55vh,18rem)] overflow-y-auto", html);
        html = renderer.GetHtml(component.ComponentId);
        Assert.Contains("w-[9.5rem]", html);
        Assert.Contains("sm:w-[12.5rem]", html);
        Assert.Contains("max-w-[13rem]", html);
        Assert.Contains("truncate", html);
    }

    [Fact]
    public async Task ProjectSwitcher_CreatedProjectIsSelectedOnTheCurrentPage()
    {
        var navigation = new StubNavigationManager("http://localhost/runs?project=" + First + "&tab=queued");
        var services = CreateServices(
            new FixedDirectory(
                new ProjectOption(First, "First"),
                new ProjectOption(Second, "Second"),
                new ProjectOption(Third, "Third")),
            navigation,
            isAdmin: true);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await RenderAsync(renderer, First);

        await component.Component.CreatedProjectAsync(Third);

        Assert.Equal($"/runs?tab=queued&project={Third}", Assert.Single(navigation.Navigations));
    }

    [Fact]
    public async Task PrimaryNavigation_HasNoProjectsTab()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var nav = await renderer.RenderAsync<AppNavigation>(ParameterView.Empty);
        var html = renderer.GetHtml(nav.ComponentId);

        Assert.DoesNotContain("data-testid=\"nav-projects\"", html);
        Assert.DoesNotContain("href=\"/projects\"", html);
        Assert.Contains("data-testid=\"nav-board\"", html);
        Assert.Contains("data-testid=\"nav-office\"", html);
        Assert.Contains("data-testid=\"nav-designs\"", html);
        Assert.Contains("data-testid=\"nav-audits\"", html);
        Assert.Contains("data-testid=\"nav-metrics\"", html);
        // Runs, Knowledge, Settings, Workers and user administration are not primary navigation
        // entries; Runs and Knowledge live in the account menu.
        Assert.DoesNotContain("data-testid=\"nav-runs\"", html);
        Assert.DoesNotContain("data-testid=\"nav-knowledge\"", html);
        Assert.DoesNotContain("data-testid=\"theme-toggle\"", html);
        Assert.DoesNotContain("data-testid=\"language-switcher\"", html);
        Assert.DoesNotContain("data-testid=\"nav-settings\"", html);
        Assert.DoesNotContain("data-testid=\"nav-workers\"", html);
        Assert.DoesNotContain("data-testid=\"nav-admin\"", html);
        Assert.DoesNotContain("href=\"/settings\"", html);
        Assert.DoesNotContain("href=\"/workers\"", html);
    }

    [Fact]
    public async Task ProjectSwitcher_SelectingAProjectKeepsTheCurrentRouteParametersAndQuery()
    {
        var navigation = new StubNavigationManager("http://localhost/runs?project=" + First + "&tab=queued#timeline");
        var services = CreateServices(
            new FixedDirectory(
                new ProjectOption(First, "First"),
                new ProjectOption(Second, "Second")),
            navigation);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await RenderAsync(renderer, First);

        await component.Component.ChooseAsync(new ProjectOption(Second, "Second"));
        await component.Component.RefreshUiAsync();

        var target = Assert.Single(navigation.Navigations);
        Assert.Equal($"/runs?tab=queued&project={Second}#timeline", target);
        Assert.DoesNotContain("/?project=", target);
        Assert.Contains("tab=queued", target);
        Assert.Contains("#timeline", target);
    }

    [Fact]
    public async Task ProjectSwitcher_SettingsRouteKeepsTheRouteAndOtherQueryKeys()
    {
        var navigation = new StubNavigationManager("http://localhost/settings/" + First + "?tab=teams");
        var services = CreateServices(
            new FixedDirectory(
                new ProjectOption(First, "First"),
                new ProjectOption(Second, "Second")),
            navigation);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await RenderAsync(renderer, First);

        await component.Component.ChooseAsync(new ProjectOption(Second, "Second"));

        Assert.Equal($"/settings/{Second}?tab=teams", Assert.Single(navigation.Navigations));
    }

    [Fact]
    public async Task ProjectSwitcher_HostOwnedSwitchStaysInPlaceWithoutNavigation()
    {
        var navigation = new StubNavigationManager("http://localhost/runs?project=" + First);
        Guid? selected = null;
        var onSelect = EventCallback.Factory.Create<Guid>(
            new CallbackReceiver(),
            projectId =>
            {
                selected = projectId;
                return Task.CompletedTask;
            });
        var services = CreateServices(
            new FixedDirectory(
                new ProjectOption(First, "First"),
                new ProjectOption(Second, "Second")),
            navigation);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<ProjectSwitcher>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ProjectId"] = First,
                ["OnSelect"] = onSelect
            }));

        await component.Component.ChooseAsync(new ProjectOption(Second, "Second"));

        Assert.Equal(Second, selected);
        Assert.Empty(navigation.Navigations);
    }

    [Fact]
    public async Task ProjectSwitcher_LongListSupportsSearchAndKeyboardFocus()
    {
        var projects = Enumerable.Range(1, 8)
            .Select(index => new ProjectOption(Guid.NewGuid(), $"Project {index}"))
            .ToArray();
        var js = new FakeJSRuntime();
        var navigation = new StubNavigationManager();
        var services = CreateServices(new FixedDirectory(projects), navigation, js: js);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<ProjectSwitcher>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ProjectId"] = projects[0].Id
            }));

        await component.Component.OpenAsync();
        await component.Component.RefreshUiAsync();
        var html = renderer.GetHtml(component.ComponentId);

        Assert.Contains("data-testid=\"project-switcher-search\"", html);
        Assert.Contains("aria-label=\"Search projects\"", html);
        Assert.Contains(js.Module.CallsFor("focusById"), call =>
            (string?)call.Args![0] == "project-switcher-search");

        component.Component.SearchText = "Project 7";
        await component.Component.RefreshUiAsync();
        html = renderer.GetHtml(component.ComponentId);
        Assert.Contains(">Project 7</span>", html);
        Assert.DoesNotContain(">Project 6</span>", html);

        component.Component.SearchText = "missing";
        await component.Component.RefreshUiAsync();
        Assert.Contains("data-testid=\"project-switcher-empty\"", renderer.GetHtml(component.ComponentId));

        component.Component.SearchText = string.Empty;
        await component.Component.RefreshUiAsync();
        await component.Component.HandleListKeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.Equal(1, component.Component.FocusIndex);
        Assert.Contains(js.Module.CallsFor("focusById"), call =>
            (string?)call.Args![0] == $"project-switcher-option-{projects[1].Id}");

        await component.Component.HandleListKeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        Assert.False(component.Component.IsOpen);
        Assert.Contains(js.Module.CallsFor("focusById"), call =>
            (string?)call.Args![0] == "project-switcher-trigger");
    }

    [Fact]
    public async Task ProjectSwitcher_BackdropClosesAndExposesAccessibleState()
    {
        var js = new FakeJSRuntime();
        var services = CreateServices(
            new FixedDirectory(
                new ProjectOption(First, "First"),
                new ProjectOption(Second, "Second")),
            new StubNavigationManager(),
            js: js);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await RenderAsync(renderer, First);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "project-switcher",
            "onclick",
            new MouseEventArgs()));

        var html = renderer.GetHtml(component.ComponentId);
        Assert.True(component.Component.IsOpen);
        Assert.Contains("aria-haspopup=\"dialog\"", html);
        Assert.Contains("aria-expanded=\"true\"", html);
        Assert.Contains("aria-controls=\"project-switcher-popover\"", html);
        Assert.Contains("aria-label=\"Current project: First. Switch project\"", html);
        Assert.Contains("aria-label=\"Switch to Second\"", html);
        Assert.Contains("data-testid=\"project-switcher-backdrop\"", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "project-switcher-backdrop",
            "onclick",
            new MouseEventArgs()));

        Assert.False(component.Component.IsOpen);
        Assert.Contains(js.Module.CallsFor("focusById"), call =>
            (string?)call.Args![0] == "project-switcher-trigger");
    }

    [Fact]
    public async Task ProjectSwitcher_ListKeysLeaveEnterAndTabToTheFocusedControl()
    {
        var navigation = new StubNavigationManager("http://localhost/runs?project=" + First);
        var services = CreateServices(
            new FixedDirectory(
                new ProjectOption(First, "First"),
                new ProjectOption(Second, "Second")),
            navigation,
            isAdmin: true);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await RenderAsync(renderer, First);
        await component.Component.OpenAsync();
        await component.Component.RefreshUiAsync();

        // The option button owns Enter, so the list handler must not select a second time; Tab
        // must move on instead of closing before the footer actions are reachable.
        await component.Component.HandleListKeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        await component.Component.HandleListKeyDownAsync(new KeyboardEventArgs { Key = "Tab" });

        Assert.True(component.Component.IsOpen);
        Assert.Empty(navigation.Navigations);
        var html = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-testid=\"project-switcher-settings\"", html);
    }

    [Fact]
    public async Task ProjectSwitcher_AdminCanOpenTheNewProjectDialog()
    {
        var services = CreateServices(
            new FixedDirectory(new ProjectOption(First, "First")),
            new StubNavigationManager(),
            isAdmin: true);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await RenderAsync(renderer, First);

        await component.Component.OpenAsync();
        await component.Component.RefreshUiAsync();
        var html = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-testid=\"project-switcher-new\"", html);
        Assert.Contains("data-testid=\"project-switcher-settings\"", html);
        Assert.Contains($"href=\"/settings/{First}\"", html);

        await component.Component.OpenNewProjectAsync();
        await component.Component.RefreshUiAsync();
        html = renderer.GetHtml(component.ComponentId);
        Assert.True(component.Component.NewProjectOpen);
        Assert.Contains("data-testid=\"new-project-dialog\"", html);
        Assert.Contains("data-testid=\"new-project-name\"", html);
        Assert.Contains("data-testid=\"new-project-submit\"", html);
    }

    [Fact]
    public async Task NewProjectDialog_ExposesModalFocusTrapAndClosesFromEscapeAndBackdrop()
    {
        var js = new FakeJSRuntime();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IJSRuntime>(js);
        var closed = 0;
        var onClose = EventCallback.Factory.Create(
            new CallbackReceiver(),
            () =>
            {
                closed++;
                return Task.CompletedTask;
            });

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var dialog = await renderer.RenderAsync<NewProjectDialog>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Open"] = true,
                ["OnClose"] = onClose
            }));

        await BoundedWait.UntilAsync(
            () => js.Module.CallsFor("activateDialog").Count == 1,
            "the New project dialog to activate its focus trap");
        var activation = Assert.Single(js.Module.CallsFor("activateDialog"));
        Assert.Null(activation.Args![1]);
        Assert.Equal("#new-project-name", activation.Args[2]);

        var html = renderer.GetHtml(dialog.ComponentId);
        Assert.Contains("data-testid=\"new-project-dialog\"", html);
        Assert.Contains("role=\"dialog\"", html);
        Assert.Contains("aria-modal=\"true\"", html);
        Assert.Contains("aria-labelledby=\"new-project-title\"", html);
        Assert.Contains("data-testid=\"new-project-backdrop\"", html);
        Assert.Contains("aria-label=\"Close\"", html);
        Assert.Contains("id=\"new-project-name\"", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            dialog.ComponentId,
            "data-testid",
            "new-project-backdrop",
            "onclick",
            new MouseEventArgs()));
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            dialog.ComponentId,
            "data-testid",
            "new-project-dialog",
            "onkeydown",
            new KeyboardEventArgs { Key = "Escape" }));

        Assert.Equal(2, closed);
    }

    [Fact]
    public async Task ProjectSwitcher_CzechCulture_RendersCzechLabelsAndKeepsTheTestIds()
    {
        var services = CreateServices(
            new FixedDirectory(
                new ProjectOption(First, "First"),
                new ProjectOption(Second, "Second")),
            new StubNavigationManager());

        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        string html;
        try
        {
            var czech = CultureInfo.GetCultureInfo("cs");
            CultureInfo.CurrentCulture = czech;
            CultureInfo.CurrentUICulture = czech;

            await using var provider = services.BuildServiceProvider();
            await using var renderer = new ComponentTestRenderer(provider);
            var component = await RenderAsync(renderer, First);
            await component.Component.OpenAsync();
            await component.Component.RefreshUiAsync();
            html = renderer.GetHtml(component.ComponentId);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }

        Assert.Contains("data-testid=\"project-switcher\"", html);
        Assert.Contains(">Projekt</span>", html);
        Assert.Contains("Aktuální projekt", html);
        Assert.Contains("Přepnout projekt", html);
        Assert.DoesNotContain(">Project</span>", html);
        Assert.DoesNotContain("Switch project", html);
    }

    private static ServiceCollection CreateServices(
        IProjectDirectory directory,
        NavigationManager navigation,
        FakeJSRuntime? js = null,
        bool isAdmin = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(directory);
        services.AddSingleton(navigation);
        services.AddSingleton<IJSRuntime>(js ?? new FakeJSRuntime());
        services.AddSingleton<IProjectAccess>(new FixedAccess(isAdmin));
        return services;
    }

    private static Task<RenderedComponent<ProjectSwitcher>> RenderAsync(
        ComponentTestRenderer renderer,
        Guid projectId) =>
        renderer.RenderAsync<ProjectSwitcher>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ProjectId"] = projectId
            }));

    private sealed class CallbackReceiver;

    private sealed class FixedDirectory(params ProjectOption[] projects) : IProjectDirectory
    {
        public Task<IReadOnlyList<ProjectOption>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProjectOption>>(projects);
    }

    private sealed class FixedAccess(bool isAdmin) : IProjectAccess
    {
        public Task<ProjectAccessDecision> CheckAsync(
            Guid projectId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.Forbidden, projectId));

        public Task<ProjectAccessDecision> CheckRunAsync(
            Guid runId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.ProjectNotFound, Guid.Empty));

        public Task<ProjectAccessDecision> CheckAutonomySessionAsync(
            Guid sessionId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.ProjectNotFound, Guid.Empty));

        public Task<bool> IsAdminAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(isAdmin);

        public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(null);

        public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<Guid>?>(null);
    }
}
