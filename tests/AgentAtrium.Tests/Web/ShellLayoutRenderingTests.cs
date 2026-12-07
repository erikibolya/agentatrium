#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Net;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The unified shell contract: Board and Office render the same 320 px project/team/loop panel on
/// the left, the Office has no right-hand project panel, and the one header keeps the same brand,
/// navigation, project switcher and geometry on Board, Office, Runs and the run detail.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class ShellLayoutRenderingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string HeaderActiveClass =
        "inline-flex items-center justify-center rounded-lg bg-[#38bdf8]/15 px-3 py-2 text-xs font-semibold text-[#7dd3fc] shadow-[inset_0_0_0_1px_rgba(56,189,248,0.35)] transition md:px-3.5";

    private const string HeaderInactiveClass =
        "inline-flex items-center justify-center rounded-lg px-3 py-2 text-xs font-medium text-[#94a3b8] transition hover:bg-[#1e293b] hover:text-white md:px-3.5";

    [Fact]
    public async Task BoardAndOffice_RenderTheSameLeftPanel_AndTheOfficeHasNoRightProjectPanel()
    {
        var graph = await SeedGraphAsync();

        var board = await RenderPageAsync(
            typeof(Home),
            new TwoProjectDirectory(graph.Project.Id, graph.Project.Name, Guid.NewGuid()),
            new Dictionary<string, object?>());
        var office = await RenderPageAsync(
            typeof(Home),
            new TwoProjectDirectory(graph.Project.Id, graph.Project.Name, Guid.NewGuid()),
            new Dictionary<string, object?> { ["InitialView"] = "office" });

        var boardPanel = ExtractElement(board, "data-testid=\"project-panel\"", "aside");
        var officePanel = ExtractElement(office, "data-testid=\"project-panel\"", "aside");

        // Same component, same content and order, same width. Nothing in the panel depends on
        // whether the floor or the board is drawn beside it. The live/tick clock is normalised so
        // two renders that cross a second boundary still compare equal.
        Assert.Equal(NormalizePanel(boardPanel), NormalizePanel(officePanel));
        Assert.StartsWith("<aside data-testid=\"project-panel\"", boardPanel);
        Assert.Contains("w-[320px]", boardPanel);
        Assert.Contains("data-testid=\"project-panel-project\"", boardPanel);
        Assert.Contains("data-testid=\"project-panel-team\"", boardPanel);
        Assert.Contains("data-testid=\"project-panel-supervisor\"", boardPanel);
        Assert.Contains("data-testid=\"project-panel-opencode\"", boardPanel);
        AssertPanelOrder(boardPanel);

        // The shared panel is on the left of the office main column.
        var officePanelStart = office.IndexOf("data-testid=\"project-panel\"", StringComparison.Ordinal);
        var officeMainStart = office.IndexOf("data-testid=\"office\"", StringComparison.Ordinal);
        Assert.True(officePanelStart >= 0 && officeMainStart > officePanelStart,
            "The Office must render the shared project panel before the office main column.");

        // The board keeps its own task detail sidebar on the right when a task is selected; the
        // office has no right-hand project panel at all.
        var boardPanelStart = board.IndexOf("data-testid=\"project-panel\"", StringComparison.Ordinal);
        var boardMainStart = board.IndexOf("data-testid=\"board\"", StringComparison.Ordinal);
        var boardDetailStart = board.IndexOf("data-testid=\"board-detail-sidebar\"", StringComparison.Ordinal);
        Assert.True(boardPanelStart < boardMainStart && boardMainStart < boardDetailStart,
            "Board order must be project panel, board, detail sidebar.");

        Assert.Contains("data-testid=\"office-canvas-panel\"", office);
        Assert.DoesNotContain("data-testid=\"office-sidebar-panel\"", office);
        Assert.DoesNotContain("data-testid=\"office-sidebar\"", office);
        Assert.DoesNotContain("data-testid=\"board-project-sidebar\"", board);
        Assert.DoesNotContain("data-testid=\"project-panel\"", office.Replace(officePanel, string.Empty, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Header_HasTheSameDomAndGeometryOnBoardOfficeRunsAndRunDetail()
    {
        var graph = await SeedGraphAsync();
        var runId = await SeedRunAsync(graph);
        var directory = new TwoProjectDirectory(graph.Project.Id, graph.Project.Name, Guid.NewGuid());

        var board = ExtractElement(
            await RenderPageAsync(typeof(Home), directory, new Dictionary<string, object?>()),
            "data-testid=\"app-header\"",
            "header");
        var office = ExtractElement(
            await RenderPageAsync(typeof(Home), directory, new Dictionary<string, object?> { ["InitialView"] = "office" }),
            "data-testid=\"app-header\"",
            "header");
        var runs = ExtractElement(
            await RenderPageAsync(typeof(RunHistory), directory, new Dictionary<string, object?>()),
            "data-testid=\"app-header\"",
            "header");
        var detail = ExtractElement(
            await RenderPageAsync(
                typeof(RunDetailPage),
                directory,
                new Dictionary<string, object?> { ["Id"] = runId }),
            "data-testid=\"app-header\"",
            "header");

        var expected = NormalizeHeader(board);

        // The one header is byte-for-byte the same once the current-tab state and the selected
        // option marker are normalised away.
        Assert.Equal(expected, NormalizeHeader(office));
        Assert.Equal(expected, NormalizeHeader(runs));
        Assert.Equal(expected, NormalizeHeader(detail));

        // Fixed height and one sticky row, so the header cannot grow or jump between categories.
        Assert.StartsWith("<header data-testid=\"app-header\" class=\"sticky top-0 z-40 flex h-16 shrink-0", board);
        Assert.DoesNotContain("flex-wrap", board);

        // Brand, navigation and project switcher keep the same order inside the header.
        foreach (var header in new[] { board, office, runs, detail })
        {
            var brand = header.IndexOf("data-testid=\"app-brand\"", StringComparison.Ordinal);
            var nav = header.IndexOf("data-testid=\"app-nav\"", StringComparison.Ordinal);
            var switcher = header.IndexOf("data-testid=\"project-switcher\"", StringComparison.Ordinal);
            var github = header.IndexOf("data-testid=\"app-github\"", StringComparison.Ordinal);
            Assert.True(brand >= 0 && nav > brand && switcher > nav && github > switcher,
                "Header order must be brand, navigation, project switcher, GitHub, avatar.");

            var navMarkup = header[nav..header.IndexOf("</nav>", nav, StringComparison.Ordinal)];
            Assert.Single(Regex.Matches(navMarkup, "aria-current=\"page\""));
            Assert.Contains("href=\"/\"", navMarkup);
            Assert.Contains("href=\"/office\"", navMarkup);
            Assert.Contains("href=\"/runs\"", navMarkup);
            Assert.Contains("data-testid=\"nav-board\"", navMarkup);
            Assert.Contains("data-testid=\"nav-office\"", navMarkup);
            Assert.Contains("data-testid=\"nav-runs\"", navMarkup);
        }
    }

    [Fact]
    public async Task SwitchingBoardAndOffice_DoesNotMoveTheHeaderOrTheProjectControls()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        await using var host = await ShellHost.StartAsync(snapshot);

        var boardHeader = ExtractElement(host.Html, "data-testid=\"app-header\"", "header");
        var boardPanel = ExtractElement(host.Html, "data-testid=\"project-panel\"", "aside");
        Assert.Contains("data-testid=\"board\"", host.Html);
        Assert.Contains("data-testid=\"nav-board\" aria-current=\"page\"", boardHeader);

        await host.InvokeAsync(host.Page.ShowOfficeAsync);

        var officeHeader = ExtractElement(host.Html, "data-testid=\"app-header\"", "header");
        Assert.Contains("data-testid=\"office\"", host.Html);
        Assert.Equal(NormalizeHeader(boardHeader), NormalizeHeader(officeHeader));
        Assert.Equal(boardHeader[..boardHeader.IndexOf('>')], officeHeader[..officeHeader.IndexOf('>')]);
        Assert.Equal(NormalizePanel(boardPanel), NormalizePanel(ExtractElement(host.Html, "data-testid=\"project-panel\"", "aside")));
        Assert.Contains("data-testid=\"project-panel\"", host.Html);
        Assert.Contains("data-testid=\"nav-office\" aria-current=\"page\"", officeHeader);
        Assert.DoesNotContain("data-testid=\"office-sidebar-panel\"", host.Html);

        await host.InvokeAsync(host.Page.ShowBoardAsync);

        var returnHeader = ExtractElement(host.Html, "data-testid=\"app-header\"", "header");
        Assert.Contains("data-testid=\"board\"", host.Html);
        Assert.Equal(NormalizeHeader(boardHeader), NormalizeHeader(returnHeader));
        Assert.Equal(NormalizePanel(boardPanel), NormalizePanel(ExtractElement(host.Html, "data-testid=\"project-panel\"", "aside")));
    }

    [Fact]
    public async Task OfficeTeamPanel_SelectingAWorkingAgentOpensItsDesk()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        await using var host = await ShellHost.StartAsync(snapshot);

        await host.InvokeAsync(host.Page.ShowOfficeAsync);
        Assert.Contains("data-testid=\"project-panel\"", host.Html);

        await host.InvokeAsync(() =>
        {
            host.Page.SelectAgentFromPanel(snapshot.Agents[0].Id);
            return Task.CompletedTask;
        });

        Assert.Contains("data-testid=\"desk\"", host.Html);
        Assert.Contains($"data-agent-id=\"{snapshot.Agents[0].Id}\"", host.Html);
        Assert.DoesNotContain("data-testid=\"project-panel\"", host.Html);
    }

    [Fact]
    public async Task RunsAndRunDetail_KeepTheSelectedProjectInTheHeaderAndTheRunLinks()
    {
        var graph = await SeedGraphAsync();
        var runId = await SeedRunAsync(graph);
        var directory = new TwoProjectDirectory(graph.Project.Id, graph.Project.Name, Guid.NewGuid());

        var runs = await RenderPageAsync(
            typeof(RunHistory),
            directory,
            new Dictionary<string, object?> { ["Project"] = graph.Project.Id });
        var detail = await RenderPageAsync(
            typeof(RunDetailPage),
            directory,
            new Dictionary<string, object?> { ["Id"] = runId, ["Project"] = graph.Project.Id });

        // The project chosen in the shared switcher stays selected on both run pages, and the row
        // link carries it into the detail, so the project control never appears to jump between
        // Runs and a run.
        var runsSwitcher = ExtractElement(runs, "data-testid=\"project-switcher\"", "select");
        var detailSwitcher = ExtractElement(detail, "data-testid=\"project-switcher\"", "select");
        Assert.Contains($"<option value=\"{graph.Project.Id}\" selected", runsSwitcher);
        Assert.Contains($"<option value=\"{graph.Project.Id}\" selected", detailSwitcher);
        Assert.Contains($"href=\"/runs/{runId}?project={graph.Project.Id}\"", runs);
        Assert.Contains($"href=\"/runs?project={graph.Project.Id}\"", detail);
    }

    private static void AssertPanelOrder(string panel)
    {
        var project = panel.IndexOf("data-testid=\"project-panel-project\"", StringComparison.Ordinal);
        var team = panel.IndexOf("data-testid=\"project-panel-team\"", StringComparison.Ordinal);
        var supervisor = panel.IndexOf("data-testid=\"project-panel-supervisor\"", StringComparison.Ordinal);
        var openCode = panel.IndexOf("data-testid=\"project-panel-opencode\"", StringComparison.Ordinal);

        Assert.True(project >= 0 && team > project && supervisor > team && openCode > supervisor,
            "Panel order must be project, team, supervisor, OpenCode in both views.");
    }

    /// <summary>Removes the current-tab state so the same header can be compared across views.</summary>
    private static string NormalizeHeader(string header) =>
        Regex.Replace(
                header
                    .Replace(HeaderActiveClass, "class=\"nav-item\"", StringComparison.Ordinal)
                    .Replace(HeaderInactiveClass, "class=\"nav-item\"", StringComparison.Ordinal)
                    .Replace(" selected", string.Empty, StringComparison.Ordinal),
                " (?:blazor:)?on[a-z]+=\"[^\"]*\"",
                string.Empty)
            .Replace(" aria-current=\"page\"", string.Empty, StringComparison.Ordinal)
            .Replace(" value=\"\"", string.Empty, StringComparison.Ordinal)
            .Replace(" __internal_preventDefault_onclick", string.Empty, StringComparison.Ordinal)
            .Replace(" __internal_stopPropagation_onclick", string.Empty, StringComparison.Ordinal);

    /// <summary>
    /// Replaces the live-read, supervisor-tick and deadline clocks so two renders of the same
    /// panel compare equal even when they cross a second boundary.
    /// </summary>
    private static string NormalizePanel(string panel) =>
        Regex.Replace(panel, @"\d{1,2}:\d{2}:\d{2}", "HH:MM:SS");

    /// <summary>Returns the outer markup of the first element with <paramref name="marker"/>.</summary>
    private static string ExtractElement(string html, string marker, string tagName)
    {
        var markerIndex = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(markerIndex >= 0, $"The rendered page has no element with {marker}.");
        var openStart = html.LastIndexOf('<', markerIndex);
        Assert.True(openStart >= 0);

        var depth = 0;
        var index = openStart;
        while (index < html.Length)
        {
            var nextOpen = html.IndexOf($"<{tagName}", index, StringComparison.Ordinal);
            var nextClose = html.IndexOf($"</{tagName}>", index, StringComparison.Ordinal);
            if (nextClose < 0)
            {
                break;
            }

            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                depth++;
                index = nextOpen + 1;
                continue;
            }

            depth--;
            index = nextClose + tagName.Length + 3;
            if (depth == 0)
            {
                return html[openStart..index];
            }
        }

        throw new InvalidOperationException($"The {tagName} element was not closed.");
    }

    private async Task<string> RenderPageAsync(
        Type componentType,
        IProjectDirectory directory,
        Dictionary<string, object?> parameters)
    {
        var services = BuildPageServices(directory);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync(
                componentType,
                ParameterView.FromDictionary(parameters));
            return output.ToHtmlString();
        });
    }

    private ServiceCollection BuildPageServices(IProjectDirectory directory)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddRazorComponents();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(Database.CreateFactory());
        services.AddSingleton<RunQueryService>();
        services.AddSingleton<IRunQueryService>(services => services.GetRequiredService<RunQueryService>());
        services.AddSingleton<IOpenCodeClient>(new OfflineOpenCodeClient());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new SupervisorState(TimeProvider.System));
        services.AddSingleton(new SupervisorSignal(TimeProvider.System));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton(new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System));
        services.AddSingleton<ITaskQueue>(new DapperTaskQueue(Database.CreateFactory()));
        services.AddSingleton<LoopControlService>();
        services.AddSingleton<IReviewService, StubReviewService>();
        services.AddSingleton(directory);
        services.AddSingleton<ITaskIntakeService>(new StubTaskIntakeService());
        services.AddSingleton<ITaskService>(new StubTaskService());
        services.AddSingleton<DashboardService>();
        services.AddSingleton<IDashboardService>(services => services.GetRequiredService<DashboardService>());
        services.AddSingleton<NavigationManager>(new RecordingNavigationManager());
        return services;
    }

    private async Task<TaskGraph> SeedGraphAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
    }

    private async Task<Guid> SeedRunAsync(TaskGraph graph)
    {
        await using var db = Database.CreateDbContext();
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            StartedAt = new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero),
            EndedAt = new DateTimeOffset(2026, 12, 6, 9, 4, 0, TimeSpan.Zero)
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private sealed class TwoProjectDirectory(Guid firstId, string firstName, Guid secondId) : IProjectDirectory
    {
        public Task<IReadOnlyList<ProjectOption>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProjectOption>>(
            [
                new ProjectOption(firstId, firstName),
                new ProjectOption(secondId, "Second project")
            ]);
    }

    private sealed class RecordingNavigationManager : NavigationManager
    {
        public RecordingNavigationManager() => Initialize("http://localhost/", "http://localhost/");

        public List<string> Navigations { get; } = [];

        protected override void NavigateToCore(string uri, bool forceLoad) => Navigations.Add(uri);
    }

    private sealed class OfflineOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(false, null, "offline"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeSessionTranscript>(new OpenCodeSessionNotFoundException(sessionId));
    }

    private sealed class TestWebHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "AgentAtrium.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = string.Empty;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class ShellHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly RenderedComponent<Home> _home;
        private readonly ParameterView _parameters;

        private ShellHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            RenderedComponent<Home> home,
            ParameterView parameters)
        {
            _provider = provider;
            _renderer = renderer;
            _home = home;
            _parameters = parameters;
        }

        public Home Page => _home.Component;

        public string Html => _renderer.GetHtml(_home.ComponentId);

        public static async Task<ShellHost> StartAsync(DashboardSnapshot snapshot)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
            services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
            services.AddSingleton<NavigationManager>(new RecordingNavigationManager());
            services.AddSingleton<IDashboardService>(new FixedDashboardService(snapshot));
            services.AddSingleton<IRunQueryService>(new EmptyRunQueryService());
            services.AddSingleton<ITaskIntakeService>(new StubTaskIntakeService());
            services.AddSingleton<ITaskService>(new StubTaskService());
            services.AddSingleton<IDeskTranscriptService>(new StubDeskTranscriptService());
            services.AddSingleton<IProjectDirectory>(
                new TwoProjectDirectory(
                    snapshot.ProjectId ?? Guid.NewGuid(),
                    snapshot.ProjectName,
                    Guid.NewGuid()));
            OfficeTestSupport.AddLoopServices(services);
            services.AddSingleton<IReviewService, StubReviewService>();
            services.AddRazorComponents();

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["RefreshInterval"] = TimeSpan.Zero
            });

            var home = await renderer.RenderAsync<Home>(parameters);
            return new ShellHost(provider, renderer, home, parameters);
        }

        public async Task InvokeAsync(Func<Task> action)
        {
            Task nextRender = Task.CompletedTask;

            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                await action();
                nextRender = _renderer.NextRenderAsync();
                await Page.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private sealed class FixedDashboardService(DashboardSnapshot snapshot) : IDashboardService
    {
        public Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<DashboardSnapshot?>(snapshot);
    }

    private sealed class EmptyRunQueryService : IRunQueryService
    {
        public Task<RunDetail?> GetAsync(Guid runId, CancellationToken cancellationToken = default) =>
            Task.FromResult<RunDetail?>(null);
    }

    private sealed class StubDeskTranscriptService : IDeskTranscriptService
    {
        public Task<DeskTranscript> GetAsync(
            Guid agentId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(DeskTranscript.NoRun(agentId, "No run linked to this agent."));
    }
}
