#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The narrow-screen doorway to the supervisor loop. Below lg the board's project sidebar is
/// hidden, so <see cref="LoopPanelDrawer"/> renders the same <see cref="LoopPanel"/> in a drawer.
/// These tests assert the responsive wrapper, the live values and that a concurrency change made
/// through the narrow surface reaches the same durable row the desktop panel reads.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class ResponsiveLoopSurfaceRenderingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task NarrowDrawer_OpensWithTheSameLiveControlsAndPersistsAConcurrencyChange()
    {
        var graph = await SeedLoopAsync(LoopStatus.Running);
        await SetLimitAsync(3);

        await using var desktop = await LoopPanelHost.StartAsync(Database, graph.Project.Id);
        await using var narrow = await LoopPanelDrawerHost.StartAsync(Database, graph.Project.Id);

        // The narrow doorway is rendered in the lg:hidden wrapper; the desktop panel is a separate,
        // unchanged surface in the sidebar.
        Assert.Contains("data-testid=\"loop-drawer\"", narrow.Html);
        Assert.Contains("data-responsive=\"narrow\"", narrow.Html);
        Assert.Contains("lg:hidden", narrow.Html);
        Assert.Contains("data-testid=\"loop-drawer-toggle\"", narrow.Html);
        Assert.Contains("aria-expanded=\"false\"", narrow.Html);
        Assert.DoesNotContain("data-testid=\"loop-panel-narrow\"", narrow.Html);

        // The visible toggle is a real @onclick binding: dispatch the rendered event rather than
        // calling the component method, so a broken binding fails the test.
        await narrow.ClickTestIdAsync("loop-drawer-toggle");
        await narrow.WaitForAsync("data-loop-action=\"narrow-pause\"");

        Assert.Contains("aria-expanded=\"true\"", narrow.Html);
        Assert.Contains("data-testid=\"loop-panel-narrow\"", narrow.Html);
        Assert.Contains("role=\"dialog\"", narrow.Html);
        Assert.Contains("data-loop-action=\"narrow-pause\"", narrow.Html);
        Assert.Contains("data-loop-action=\"narrow-stop\"", narrow.Html);
        Assert.Contains("data-loop-action=\"narrow-toggle-review-mode\"", narrow.Html);

        // Every inner value and action has a narrow-only id while the desktop panel keeps the
        // unprefixed one, so a page rendering both surfaces never has an ambiguous selector.
        Assert.Contains("data-testid=\"narrow-loop-concurrency\"", narrow.Html);
        Assert.Contains("data-testid=\"narrow-loop-review-mode\"", narrow.Html);
        Assert.Contains("data-testid=\"narrow-loop-recovery\"", narrow.Html);
        Assert.Contains("data-testid=\"loop-limit-input-narrow\"", narrow.Html);
        Assert.Contains("data-loop-action=\"narrow-save-limit\"", narrow.Html);
        Assert.DoesNotContain("data-loop-action=\"save-limit\"", narrow.Html);
        Assert.DoesNotContain("data-loop-action=\"toggle-review-mode\"", narrow.Html);

        // Both surfaces read the same durable settings and local status values.
        Assert.Contains("0 / 3 active", narrow.Html);
        Assert.Contains("value=\"3\"", narrow.Html);
        Assert.Contains("0 / 3 active", desktop.Html);
        Assert.Contains("value=\"3\"", desktop.Html);
        Assert.Contains("data-testid=\"loop-concurrency\"", desktop.Html);
        Assert.Contains("data-loop-action=\"save-limit\"", desktop.Html);

        // A user edits the narrow input and clicks Save through the rendered bindings.
        await narrow.ChangeAsync("loop-limit-input-narrow", "5");
        await narrow.ClickActionAsync("narrow-save-limit");
        await narrow.WaitForAsync("0 / 5 active");

        Assert.Contains("value=\"5\"", narrow.Html);
        Assert.DoesNotContain("role=\"alert\"", narrow.Html);

        await using (var db = Database.CreateDbContext())
        {
            var row = await db.SupervisorSettings.AsNoTracking().SingleAsync();
            Assert.Equal(5, row.MaxConcurrentRuns);
            Assert.Equal(ProjectLoopActors.Human, row.UpdatedBy);
        }

        // A fresh desktop panel reads the same row through LoopControlService, so the two surfaces
        // never held separate copies of the durable state.
        await using var desktopAfter = await LoopPanelHost.StartAsync(Database, graph.Project.Id);
        Assert.Contains("0 / 5 active", desktopAfter.Html);
        Assert.Contains("value=\"5\"", desktopAfter.Html);
    }

    [Fact]
    public async Task NarrowDrawer_StartsAStoppedLoopAndExposesPauseAndStopOnceRunning()
    {
        var graph = await SeedLoopAsync(LoopStatus.Stopped, LoopStopReason.StoppedByHuman, "Stopped by human.");
        await using var narrow = await LoopPanelDrawerHost.StartAsync(Database, graph.Project.Id);

        await narrow.ClickTestIdAsync("loop-drawer-toggle");
        await narrow.WaitForAsync(">Stopped<");

        Assert.Contains(">Stopped<", narrow.Html);
        Assert.Contains("data-loop-action=\"narrow-start\"", narrow.Html);
        Assert.Contains("Start loop", narrow.Html);
        Assert.DoesNotContain("data-loop-action=\"narrow-pause\"", narrow.Html);

        await narrow.ClickActionAsync("narrow-start");
        await narrow.WaitForAsync(">Running<");

        Assert.Contains(">Running<", narrow.Html);
        Assert.Contains("data-loop-action=\"narrow-pause\"", narrow.Html);
        Assert.Contains("data-loop-action=\"narrow-stop\"", narrow.Html);
        Assert.DoesNotContain("data-loop-action=\"narrow-start\"", narrow.Html);

        // Pause and resume are reachable from the same narrow surface.
        await narrow.ClickActionAsync("narrow-pause");
        await narrow.WaitForAsync(">Paused<");
        Assert.Contains("data-loop-action=\"narrow-resume\"", narrow.Html);
        Assert.Contains("data-loop-action=\"narrow-stop\"", narrow.Html);

        await narrow.ClickActionAsync("narrow-resume");
        await narrow.WaitForAsync(">Running<");

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectLoops.AsNoTracking().SingleAsync();
        Assert.Equal(LoopStatus.Running, row.Status);
        Assert.Null(row.StopReason);
    }

    [Fact]
    public async Task NarrowDrawer_TogglesTheReviewGateAndClosesBackToTheTrigger()
    {
        var graph = await SeedLoopAsync(LoopStatus.Running);
        await using var narrow = await LoopPanelDrawerHost.StartAsync(Database, graph.Project.Id);

        await narrow.ClickTestIdAsync("loop-drawer-toggle");
        await narrow.WaitForAsync("data-review-mode=\"Human\"");

        Assert.Contains("data-review-mode=\"Human\"", narrow.Html);
        Assert.Contains("Human approval", narrow.Html);
        Assert.Contains("data-testid=\"narrow-loop-review-mode\"", narrow.Html);

        await narrow.ClickActionAsync("narrow-toggle-review-mode");
        await narrow.WaitForAsync("data-review-mode=\"Autonomous\"");

        Assert.Contains("data-review-mode=\"Autonomous\"", narrow.Html);
        Assert.Contains("Full autonomy", narrow.Html);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                ReviewMode.Autonomous,
                (await db.Projects.AsNoTracking().SingleAsync(row => row.Id == graph.Project.Id)).ReviewMode);
        }

        // The desktop panel reads the same project row after the narrow toggle, so the two
        // surfaces cannot drift into separate review-gate state.
        await using (var desktop = await LoopPanelHost.StartAsync(Database, graph.Project.Id))
        {
            Assert.Contains("data-review-mode=\"Autonomous\"", desktop.Html);
            Assert.Contains("Full autonomy", desktop.Html);
        }

        await narrow.ClickTestIdAsync("loop-drawer-close");

        Assert.Contains("aria-expanded=\"false\"", narrow.Html);
        Assert.DoesNotContain("data-testid=\"loop-panel-narrow\"", narrow.Html);
        Assert.DoesNotContain("role=\"dialog\"", narrow.Html);
    }

    /// <summary>
    /// The real Board and Office page (both render <see cref="Home"/>) at a narrow viewport:
    /// the desktop sidebar is present but CSS-hidden below lg, and the mounted drawer is the
    /// reachable control surface. The drawer and the desktop panel read the same row, and a
    /// concurrency save made through the narrow surface is visible to a fresh desktop render.
    /// </summary>
    [Theory]
    [InlineData("board")]
    [InlineData("office")]
    public async Task HomePage_NarrowViewport_ExposesTheLoopControlsAndPersistsAConcurrencyChange(string view)
    {
        var graph = await SeedLoopAsync(LoopStatus.Running);
        await SetLimitAsync(3);

        await using var home = await HomeHost.StartAsync(Database, graph.Project.Id, view);

        // Below lg the unified project sidebar and its LoopPanel are display:none (Board) and the
        // office sidebar stacks below the canvas (Office), so the drawer is the reachable surface
        // in both views.
        if (view == "board")
        {
            Assert.Contains("data-testid=\"board-project-sidebar\"", home.Html);
            Assert.Contains(
                "hidden w-[320px] shrink-0 flex-col border-r border-[#334155] bg-[#0f172a]/70 lg:flex",
                home.Html);
        }
        else
        {
            Assert.Contains("data-testid=\"office\"", home.Html);
            Assert.Contains("data-testid=\"office-loop-panel\"", home.Html);
        }
        Assert.Contains("data-testid=\"loop-drawer\"", home.Html);
        Assert.Contains("data-responsive=\"narrow\"", home.Html);
        Assert.Contains("data-testid=\"loop-drawer-toggle\"", home.Html);
        Assert.Contains("aria-expanded=\"false\"", home.Html);
        Assert.DoesNotContain("data-testid=\"loop-panel-narrow\"", home.Html);

        // The same drawer is the one mounted once in Home, so Board and Office behave identically.
        await home.ClickTestIdAsync("loop-drawer-toggle");
        await home.WaitForAsync("data-loop-action=\"narrow-pause\"");

        Assert.Contains("data-testid=\"loop-panel-narrow\"", home.Html);
        Assert.Contains("role=\"dialog\"", home.Html);
        Assert.Contains("data-loop-action=\"narrow-pause\"", home.Html);
        Assert.Contains("data-loop-action=\"narrow-stop\"", home.Html);
        Assert.Contains("data-loop-action=\"narrow-toggle-review-mode\"", home.Html);
        Assert.Contains("data-testid=\"narrow-loop-review-mode\"", home.Html);
        Assert.Contains("data-testid=\"loop-limit-input-narrow\"", home.Html);

        // Both surfaces show the same live values from the same durable row.
        Assert.Contains("0 / 3 active", home.Html);
        Assert.Contains("data-testid=\"loop-concurrency\"", home.Html);
        Assert.Contains("value=\"3\"", home.Html);
        Assert.Contains("data-loop-action=\"save-limit\"", home.Html);

        // Save a new limit through the rendered narrow input and button.
        await home.ChangeAsync("loop-limit-input-narrow", "6");
        await home.ClickActionAsync("narrow-save-limit");
        await home.WaitForAsync("0 / 6 active");

        Assert.Contains("value=\"6\"", home.Html);
        Assert.DoesNotContain("role=\"alert\"", home.Html);

        await using (var db = Database.CreateDbContext())
        {
            var row = await db.SupervisorSettings.AsNoTracking().SingleAsync();
            Assert.Equal(6, row.MaxConcurrentRuns);
            Assert.Equal(ProjectLoopActors.Human, row.UpdatedBy);
        }

        // A fresh page's desktop panel reads the same persisted value, proving there is no second
        // state store behind the narrow surface.
        await using var refreshed = await HomeHost.StartAsync(Database, graph.Project.Id, view);
        Assert.Contains("data-testid=\"loop-panel\"", refreshed.Html);
        Assert.Contains("0 / 6 active", refreshed.Html);
        Assert.Contains("value=\"6\"", refreshed.Html);

        // A key that is not Escape leaves the dialog open for further interaction.
        await home.KeyDownAsync("loop-drawer-panel", "Tab");
        Assert.Contains("data-testid=\"loop-panel-narrow\"", home.Html);
        Assert.Contains("aria-expanded=\"true\"", home.Html);

        // Escape closes the dialog and returns to the trigger.
        await home.KeyDownAsync("loop-drawer-panel", "Escape");
        await home.WaitForGoneAsync("data-testid=\"loop-panel-narrow\"");
        Assert.Contains("aria-expanded=\"false\"", home.Html);
    }

    private async Task SetLimitAsync(int maxConcurrentRuns)
    {
        var store = new SupervisorSettingsStore(
            Database.CreateFactory(),
            TimeProvider.System,
            Microsoft.Extensions.Options.Options.Create(new SupervisorOptions { WorkerId = "narrow-test" }),
            NullLogger<SupervisorSettingsStore>.Instance);
        Assert.True((await store.SetMaxConcurrentRunsAsync(maxConcurrentRuns, ProjectLoopActors.Human)).Succeeded);
    }

    private async Task<TaskGraph> SeedLoopAsync(
        LoopStatus status,
        LoopStopReason? reason = null,
        string? detail = null)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);

        var seedTask = await db.TaskItems.SingleAsync(task => task.Id == graph.Task.Id);
        seedTask.Status = WorkItemStatus.Done;

        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = graph.Project.Id,
            Status = status,
            StopReason = reason,
            StopDetail = detail,
            StartedAt = status is LoopStatus.Running or LoopStatus.Paused ? Now.AddHours(-1) : null,
            DeadlineAt = status is LoopStatus.Running or LoopStatus.Paused ? Now.AddHours(7) : null,
            UpdatedAt = Now.AddMinutes(-1),
            UpdatedBy = ProjectLoopActors.Human
        });

        await db.SaveChangesAsync();
        return graph;
    }

    private static ServiceProvider BuildProvider(DatabaseHarness database)
    {
        var services = new ServiceCollection();
        AddLoopServices(services, database);
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// The loop services behind both surfaces, plus the web stubs <see cref="Home"/> resolves.
    /// The page-level test uses the same registration so it exercises the real composition.
    /// </summary>
    private static void AddLoopServices(IServiceCollection services, DatabaseHarness database)
    {
        var factory = database.CreateFactory();
        var time = TimeProvider.System;

        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new FakeJSRuntime());
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
        services.AddSingleton(time);
        services.AddSingleton(new ProjectLoopStore(factory, time));
        services.AddSingleton<ITaskQueue>(new DapperTaskQueue(factory));
        services.AddSingleton(new SupervisorState(time));
        services.AddSingleton(new SupervisorSignal(time));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton(new SupervisorSettingsStore(
            factory,
            time,
            Microsoft.Extensions.Options.Options.Create(new SupervisorOptions { WorkerId = "narrow-test" }),
            NullLogger<SupervisorSettingsStore>.Instance));
        services.AddSingleton<LoopControlService>();
        services.AddSingleton<AgentAtrium.Web.Services.IAutonomySessionService, StubAutonomySessionService>();
        services.AddSingleton<AgentAtrium.Web.Services.IReviewService, StubReviewService>();
        services.AddSingleton<AgentAtrium.Web.Services.IProjectDirectory>(new EmptyProjectDirectory());
        services.AddSingleton<AgentAtrium.Web.Services.ITaskService>(new StubTaskService());
        services.AddSingleton<ITaskIntakeService>(new StubTaskIntakeService());
    }

    /// <summary>The real Board/Office page over the test database, with a snapshot that has a project id.</summary>
    private sealed class HomeHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly RenderedComponent<Home> _home;

        private HomeHost(ServiceProvider provider, ComponentTestRenderer renderer, RenderedComponent<Home> home)
        {
            _provider = provider;
            _renderer = renderer;
            _home = home;
        }

        public string Html => _renderer.GetHtml(_home.ComponentId);

        public static async Task<HomeHost> StartAsync(DatabaseHarness database, Guid projectId, string view)
        {
            var services = new ServiceCollection();
            AddLoopServices(services, database);
            services.AddSingleton<IDashboardService>(new StaticDashboardService(BuildSnapshot(projectId)));
            services.AddSingleton<IRunQueryService>(new EmptyRunQueryService());

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["RefreshInterval"] = TimeSpan.Zero,
                ["InitialView"] = view,
                ["ProjectId"] = projectId
            });

            var home = await renderer.RenderAsync<Home>(parameters);
            return new HomeHost(provider, renderer, home);
        }

        public Task ClickTestIdAsync(string testId) =>
            _renderer.DispatchEventAsync(
                _home.ComponentId,
                "data-testid",
                testId,
                "onclick",
                new MouseEventArgs());

        public Task ClickActionAsync(string action) =>
            _renderer.DispatchEventAsync(
                _home.ComponentId,
                "data-loop-action",
                action,
                "onclick",
                new MouseEventArgs());

        public Task ChangeAsync(string inputId, string value) =>
            _renderer.DispatchEventAsync(
                _home.ComponentId,
                "id",
                inputId,
                "onchange",
                new ChangeEventArgs { Value = value });

        public Task KeyDownAsync(string testId, string key) =>
            _renderer.DispatchEventAsync(
                _home.ComponentId,
                "data-testid",
                testId,
                "onkeydown",
                new KeyboardEventArgs { Key = key });

        public Task WaitForAsync(string value) =>
            BoundedWait.UntilAsync(
                () => _renderer.Dispatcher.InvokeAsync(() => Html.Contains(value, StringComparison.Ordinal)),
                value);

        public Task WaitForGoneAsync(string value) =>
            BoundedWait.UntilAsync(
                () => _renderer.Dispatcher.InvokeAsync(() => !Html.Contains(value, StringComparison.Ordinal)),
                $"removal of {value}");

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private sealed class StaticDashboardService(DashboardSnapshot snapshot) : IDashboardService
    {
        public Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<DashboardSnapshot?>(snapshot);
    }

    private sealed class EmptyRunQueryService : IRunQueryService
    {
        public Task<RunDetail?> GetAsync(Guid runId, CancellationToken cancellationToken = default) =>
            Task.FromResult<RunDetail?>(null);
    }

    private static DashboardSnapshot BuildSnapshot(Guid projectId) => new(
        projectId,
        "Narrow project",
        "/tmp/narrow-project",
        "dev",
        [
            new AgentCard(
                Guid.Parse("11111111-1111-4111-8111-111111111111"),
                "Aria",
                "Orchestrator",
                "AR",
                "#38bdf8",
                AgentState.Idle,
                null,
                0,
                null,
                0m)
        ],
        [
            new TaskCard(
                Guid.Parse("33333333-3333-4333-8333-333333333333"),
                "Narrow loop task",
                "Orchestrator",
                WorkItemStatus.Running,
                1,
                "Aria",
                "AR",
                "#38bdf8",
                Now.AddMinutes(-5),
                "A persisted task for the narrow doorway test.",
                Now.AddHours(-1))
        ],
        new OpenCodeHealth(false, null, "offline"),
        0,
        new SupervisorSnapshot(false, string.Empty, "idle", null, null),
        [new ProjectSummary(projectId, "Narrow project")]);

    private sealed class LoopPanelHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly ParameterView _parameters;

        private LoopPanelHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            ParameterView parameters,
            RenderedComponent<LoopPanel> panel)
        {
            _provider = provider;
            _renderer = renderer;
            _parameters = parameters;
            Panel = panel;
        }

        public RenderedComponent<LoopPanel> Panel { get; }

        public string Html => _renderer.GetHtml(Panel.ComponentId);

        public static async Task<LoopPanelHost> StartAsync(DatabaseHarness database, Guid? projectId)
        {
            var provider = BuildProvider(database);
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ProjectId"] = projectId
            });

            var panel = await renderer.RenderAsync<LoopPanel>(parameters);
            return new LoopPanelHost(provider, renderer, parameters, panel);
        }

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private sealed class LoopPanelDrawerHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;

        private LoopPanelDrawerHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            RenderedComponent<LoopPanelDrawer> drawer)
        {
            _provider = provider;
            _renderer = renderer;
            Drawer = drawer;
        }

        public RenderedComponent<LoopPanelDrawer> Drawer { get; }

        public string Html => _renderer.GetHtml(Drawer.ComponentId);

        public static async Task<LoopPanelDrawerHost> StartAsync(DatabaseHarness database, Guid? projectId)
        {
            var provider = BuildProvider(database);
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ProjectId"] = projectId
            });

            var drawer = await renderer.RenderAsync<LoopPanelDrawer>(parameters);
            return new LoopPanelDrawerHost(provider, renderer, drawer);
        }

        /// <summary>Dispatches the rendered <c>@onclick</c> of the element with this test id.</summary>
        public Task ClickTestIdAsync(string testId) =>
            _renderer.DispatchEventAsync(
                Drawer.ComponentId,
                "data-testid",
                testId,
                "onclick",
                new MouseEventArgs());

        /// <summary>Dispatches the rendered <c>@onclick</c> of the element with this loop action.</summary>
        public Task ClickActionAsync(string action) =>
            _renderer.DispatchEventAsync(
                Drawer.ComponentId,
                "data-loop-action",
                action,
                "onclick",
                new MouseEventArgs());

        /// <summary>Dispatches the rendered <c>@onchange</c> of the concurrency input.</summary>
        public Task ChangeAsync(string inputId, string value) =>
            _renderer.DispatchEventAsync(
                Drawer.ComponentId,
                "id",
                inputId,
                "onchange",
                new ChangeEventArgs { Value = value });

        /// <summary>Waits for the embedded panel's asynchronous status read to land in the markup.</summary>
        public Task WaitForAsync(string value) =>
            BoundedWait.UntilAsync(
                () => _renderer.Dispatcher.InvokeAsync(() => Html.Contains(value, StringComparison.Ordinal)),
                value);

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }
}
