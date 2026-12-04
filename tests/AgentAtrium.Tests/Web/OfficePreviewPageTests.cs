#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Net;
using System.Reflection;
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
/// The standalone preview keeps the same honest read contract as the board: a real persisted
/// snapshot, no demo fallback, a paused last-good snapshot after a failed refresh, and explicit
/// empty/read-failure screens.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class OfficePreviewPageTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public void Page_DeclaresThePreviewRoute()
    {
        var route = typeof(OfficePreview).GetCustomAttributes<RouteAttribute>().Single();
        Assert.Equal("/office-preview", route.Template);
    }

    [Fact]
    public async Task Page_RendersThePixelOfficeWithThePersistedSnapshotAndRunEvidence()
    {
        var graph = await SeedProjectAsync();
        var dashboard = new DashboardService(
            Database.CreateFactory(),
            new OnlineOpenCodeClient(),
            new SupervisorState(TimeProvider.System));

        var html = await RenderPageAsync(dashboard);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"office-preview\"", html);
        Assert.Contains("data-testid=\"pixel-office\"", html);
        Assert.Contains("data-testid=\"pixel-office-canvas\"", html);
        Assert.Contains("Floor 01 · Operations", html);
        Assert.Contains("data-office-action=\"back-to-board\"", html);
        Assert.Contains("data-office-action=\"fit\"", html);
        Assert.Contains("data-live=\"live\"", html);
        Assert.Contains("Live", rendered);

        Assert.Contains("AGENT ATRIUM", rendered);
        Assert.Contains("OPERATIONS FLOOR", rendered);
        Assert.Contains(graph.Project.Name, rendered);
        Assert.Contains("dev", rendered);
        Assert.Contains("/srv/dev/agentatrium", rendered);
        Assert.Contains("Milo", rendered);
        Assert.Contains("MI", rendered);
        Assert.Contains("Working", rendered);
        Assert.Contains("Draw the pixel office preview", rendered);
        Assert.Contains("2 active session(s)", rendered);
        Assert.Contains("OpenCode API reachable", rendered);
        Assert.Contains("data-testid=\"office-loop-panel\"", rendered);
        Assert.Contains("data-loop-action=\"start\"", html);

        Assert.Contains("data-testid=\"office-latest-run\"", html);
        Assert.Contains("data-verify=\"verified\"", html);
        Assert.Contains(">verified<", rendered);
        Assert.Contains("atrium/pixel-office", rendered);
        Assert.Contains("0123456", rendered);
        Assert.Contains($"href=\"/runs/{graph.Run.Id}\"", html);

        Assert.DoesNotContain("Demo", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Leaderboard", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Chat", rendered, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Page_WithoutAProject_ShowsTheEmptyFloorInsteadOfADemo()
    {
        var html = await RenderPageAsync(new NullDashboardService());
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("No project is persisted yet.", rendered);
        Assert.Contains("data-live=\"unknown\"", html);
        Assert.Contains("No snapshot yet", rendered);
        Assert.Contains("The office shows persisted state only.", rendered);
        Assert.DoesNotContain("data-live=\"live\"", html);
        Assert.DoesNotContain("Demo", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-testid=\"pixel-office-canvas\"", html);
    }

    [Fact]
    public async Task Page_InitialReadFailure_ShowsThePausedErrorScreen()
    {
        var html = await RenderPageAsync(new AlwaysFailingDashboardService());
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("The office could not be read.", rendered);
        Assert.Contains("Postgres is unreachable", rendered);
        Assert.Contains("data-live=\"paused\"", html);
        Assert.Contains("Paused · no successful read", rendered);
        Assert.Contains("The office shows persisted state only.", rendered);
        Assert.DoesNotContain("data-live=\"live\"", html);
        Assert.DoesNotContain("data-testid=\"pixel-office-canvas\"", html);
        Assert.DoesNotContain("Demo", rendered, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Page_LaterReadFailure_KeepsTheLastGoodSnapshotAndSendsPausedToTheCanvas()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var dashboard = new FirstThenFailingDashboardService(snapshot);

        await using var host = await OfficePreviewHost.StartAsync(this, dashboard);
        await BoundedWait.UntilAsync(
            () => host.Js.Module.CallsFor("init").Count > 0,
            "the office canvas init");

        await BoundedWait.UntilAsync(
            () => host.Js.Module.CallsFor("update").Any(call =>
            {
                var state = OfficeTestSupport.Parse(call.Args?[0]);
                return state.GetProperty("liveState").GetString() == "paused";
            }),
            "the paused canvas update");

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.True(dashboard.Calls >= 2, $"Expected at least two reads, saw {dashboard.Calls}.");
        Assert.Contains("data-testid=\"office-read-error\"", html);
        Assert.Contains("Postgres is unreachable", rendered);
        Assert.Contains("showing the last good snapshot from", rendered);

        var paused = host.Js.Module.CallsFor("update").Last();
        var pausedState = OfficeTestSupport.Parse(paused.Args?[0]);
        Assert.Equal("paused", pausedState.GetProperty("liveState").GetString());
        Assert.Equal("AgentAtrium", pausedState.GetProperty("projectName").GetString());
        Assert.Equal(6, pausedState.GetProperty("agents").GetArrayLength());
        Assert.NotNull(pausedState.GetProperty("snapshotAt").GetString());
    }

    private async Task<SeededOffice> SeedProjectAsync()
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);

        var project = await db.Projects.SingleAsync(candidate => candidate.Id == graph.Project.Id);
        project.Name = "Atrium Pixel Project";
        project.RepoPath = "/srv/dev/agentatrium";
        project.DefaultBranch = "dev";

        var agent = await db.Agents.SingleAsync(candidate => candidate.Id == graph.Agent.Id);
        agent.DisplayName = "Milo";
        agent.Initials = "MI";
        agent.Color = "#67e8f9";
        agent.State = AgentState.Working;
        agent.CurrentTask = "Draw the pixel office preview";
        agent.DeskIndex = 2;
        agent.StateChangedAt = DateTimeOffset.UtcNow.AddMinutes(-5);

        var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
        task.Title = "Draw the pixel office preview";
        task.Status = WorkItemStatus.Review;
        task.Priority = 1;
        task.StartedAt = DateTimeOffset.UtcNow.AddMinutes(-20);

        var run = new Run
        {
            TaskId = task.Id,
            AgentInstanceId = agent.Id,
            Status = RunStatus.Succeeded,
            Attempt = 2,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-15),
            EndedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            VerifyExitCode = 0,
            CommitSha = "0123456789abcdef0123456789abcdef01234567",
            BranchName = "atrium/pixel-office",
            CostUsd = 0.42m
        };
        db.Runs.Add(run);

        db.TaskItems.Add(new TaskItem
        {
            ProjectId = project.Id,
            RoleId = graph.Role.Id,
            Title = "Review the floor plan",
            Description = "Review the office layout.",
            AcceptanceCriteria = "The floor is legible.",
            Status = WorkItemStatus.Done,
            Priority = 2,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-30)
        });

        await db.SaveChangesAsync();
        return new SeededOffice(graph.Project, run);
    }

    private async Task<string> RenderPageAsync(IDashboardService dashboard)
    {
        var services = CreateServices(dashboard);
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
        services.AddRazorComponents();

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<OfficePreview>(ParameterView.Empty);
            return output.ToHtmlString();
        });
    }

    private ServiceCollection CreateServices(IDashboardService dashboard)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddSingleton(dashboard);
        services.AddSingleton<AgentAtrium.Web.Services.IProjectDirectory>(new EmptyProjectDirectory());
        services.AddSingleton(Database.CreateFactory());
        services.AddSingleton(new OnlineOpenCodeClient());
        var time = TimeProvider.System;
        services.AddSingleton(time);
        services.AddSingleton(new SupervisorState(time));
        services.AddSingleton(new SupervisorSignal(time));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton(new ProjectLoopStore(Database.CreateFactory(), time));
        services.AddSingleton<ITaskQueue>(new DapperTaskQueue(Database.CreateFactory()));
        services.AddSingleton<LoopControlService>();
        services.AddSingleton<NavigationManager>(new TestNavigationManager());
        return services;
    }

    private sealed class OfficePreviewHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly ParameterView _parameters;

        private OfficePreviewHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            FakeJSRuntime js,
            ParameterView parameters,
            RenderedComponent<OfficePreview> page)
        {
            _provider = provider;
            _renderer = renderer;
            Js = js;
            _parameters = parameters;
            Page = page;
        }

        public FakeJSRuntime Js { get; }

        public RenderedComponent<OfficePreview> Page { get; }

        public string Html => _renderer.GetHtml(Page.ComponentId);

        public static async Task<OfficePreviewHost> StartAsync(
            OfficePreviewPageTests owner,
            IDashboardService dashboard)
        {
            var services = owner.CreateServices(dashboard);
            var js = new FakeJSRuntime();
            services.AddSingleton<IJSRuntime>(js);
            services.AddRazorComponents();

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["RefreshInterval"] = TimeSpan.FromMilliseconds(50)
            });

            var page = await renderer.RenderAsync<OfficePreview>(parameters);
            return new OfficePreviewHost(provider, renderer, js, parameters, page);
        }

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private sealed record SeededOffice(Project Project, Run Run);

    private sealed class OnlineOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(true, "1.4.2", "OpenCode API reachable"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>(
            [
                new("ses_one", "one", "/srv/dev/agentatrium", "running"),
                new("ses_two", "two", "/srv/dev/agentatrium", "running")
            ]);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeSessionTranscript>(new OpenCodeSessionNotFoundException(sessionId));
    }

    private sealed class NullDashboardService : IDashboardService
    {
        public Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<DashboardSnapshot?>(null);
    }

    private sealed class AlwaysFailingDashboardService : IDashboardService
    {
        public Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<DashboardSnapshot?>(new InvalidOperationException("Postgres is unreachable"));
    }

    private sealed class FirstThenFailingDashboardService(DashboardSnapshot first) : IDashboardService
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _calls) == 1
                ? Task.FromResult<DashboardSnapshot?>(first)
                : Task.FromException<DashboardSnapshot?>(new InvalidOperationException("Postgres is unreachable"));
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("http://localhost/", "http://localhost/");

        protected override void NavigateToCore(string uri, bool forceLoad)
        {
        }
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
}
