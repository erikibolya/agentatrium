#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Components.Office;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Home's office-to-desk navigation. A canvas click on a working agent opens the close-up for
/// that same persisted agent, an idle agent only changes the selection, and the back path
/// returns to the office with the same snapshot, project shell and selection.
/// </summary>
public sealed class HomeDeskNavigationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid AriaId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid NovaId = Guid.Parse("22222222-2222-4222-8222-222222222222");

    [Fact]
    public async Task ClickingAWorkingAgent_OpensItsDeskAndBackReturnsToTheOfficeWithTheSameShell()
    {
        var snapshot = Snapshot();
        var transcriptService = new FakeDeskTranscriptService();
        await using var host = await HomeHost.StartAsync(snapshot, transcriptService);

        await host.InvokeAsync(host.Page.ShowOfficeAsync);
        await host.WaitForAsync(html => html.Contains("data-testid=\"office\"", StringComparison.Ordinal));

        await ClickCanvasAgentAsync(host, AriaId);

        await host.WaitForAsync(html => html.Contains("data-testid=\"desk\"", StringComparison.Ordinal));

        var deskHtml = host.Html;
        Assert.Contains($"data-agent-id=\"{AriaId}\"", deskHtml);
        Assert.DoesNotContain("data-testid=\"office\"", deskHtml);
        Assert.DoesNotContain("data-testid=\"project-panel\"", deskHtml);
        Assert.DoesNotContain("data-testid=\"board-detail-sidebar\"", deskHtml);
        Assert.Contains("AgentAtrium", deskHtml);
        Assert.Contains("data-testid=\"desk-live\"", deskHtml);
        Assert.Contains("data-live=\"live\"", deskHtml);
        Assert.Equal(AriaId, transcriptService.LastAgentId);
        Assert.True(transcriptService.Calls >= 1);

        // Click the desk's own back action, not a shortcut on the page.
        var desk = Assert.Single(host.FindComponents<DeskView>());
        await host.InvokeAsync(desk.BackAsync);

        var officeHtml = host.Html;
        Assert.Contains("data-testid=\"office\"", officeHtml);
        Assert.DoesNotContain("data-testid=\"desk\"", officeHtml);
        Assert.Contains("AgentAtrium", officeHtml);
        Assert.Contains("data-testid=\"live-indicator\"", officeHtml);

        // The same agent selection survives the round trip.
        await host.InvokeAsync(host.Page.ShowBoardAsync);
        var board = WebUtility.HtmlDecode(host.Html);
        Assert.Contains("data-testid=\"agent-run-panel\"", host.Html);
        Assert.Contains("Aria", board);
        Assert.Contains("Plan the desk transcript", board);
    }

    [Fact]
    public async Task ClickingAnIdleAgent_SelectsItWithoutOpeningTheDesk()
    {
        var snapshot = Snapshot();
        var transcriptService = new FakeDeskTranscriptService();
        await using var host = await HomeHost.StartAsync(snapshot, transcriptService);

        await host.InvokeAsync(host.Page.ShowOfficeAsync);
        await host.WaitForAsync(html => html.Contains("data-testid=\"office\"", StringComparison.Ordinal));

        await ClickCanvasAgentAsync(host, NovaId);

        var officeHtml = host.Html;
        Assert.Contains("data-testid=\"office\"", officeHtml);
        Assert.DoesNotContain("data-testid=\"desk\"", officeHtml);
        Assert.Equal(0, transcriptService.Calls);

        await host.InvokeAsync(host.Page.ShowBoardAsync);
        var board = WebUtility.HtmlDecode(host.Html);
        Assert.Contains("data-testid=\"agent-run-panel\"", host.Html);
        Assert.Contains("Nova", board);
        Assert.Contains("Nova idle task", board);
        Assert.DoesNotContain("Plan the desk transcript", board);
    }

    private static async Task ClickCanvasAgentAsync(HomeHost host, Guid agentId)
    {
        await host.WaitForAsync(html => host.Js.Module.CallsFor("init").Count > 0);
        var init = Assert.Single(host.Js.Module.CallsFor("init"));
        var reference = Assert.IsType<DotNetObjectReference<PixelOfficeView>>(init.Args?[2]);

        await host.InvokeAsync(() => reference.Value.SelectAgentAsync(agentId.ToString()));
    }

    private static DashboardSnapshot Snapshot()
    {
        var agents = new AgentCard[]
        {
            new(AriaId, "Aria", "Orchestrator", "AR", "#b8f36b", AgentState.Working,
                "Plan the desk transcript", 0, Now.AddMinutes(-6), 1.82m),
            new(NovaId, "Nova", "Designer", "NO", "#a78bfa", AgentState.Idle,
                "Nova idle task", 1, Now.AddMinutes(-20), 0.54m)
        };

        var tasks = new TaskCard[]
        {
            new(
                Guid.Parse("33333333-3333-4333-8333-333333333333"),
                "Build the desk transcript",
                "Orchestrator",
                WorkItemStatus.Running,
                1,
                "Aria",
                "AR",
                "#b8f36b",
                Now.AddMinutes(-10),
                "Read the persisted run.",
                Now.AddHours(-1))
        };

        return new DashboardSnapshot(
            Guid.Parse("44444444-4444-4444-8444-444444444444"),
            "AgentAtrium",
            "/srv/dev/agentatrium",
            "dev",
            agents,
            BoardOrdering.Sort(tasks),
            new OpenCodeHealth(true, "1.4.2", "OpenCode API reachable"),
            1,
            new SupervisorSnapshot(true, "worker-1", "running", Now, tasks[0].Id));
    }

    private sealed class FakeDeskTranscriptService : IDeskTranscriptService
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Guid? LastAgentId { get; private set; }

        public Task<DeskTranscript> GetAsync(
            Guid agentId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            LastAgentId = agentId;

            return Task.FromResult(new DeskTranscript(
                agentId,
                DeskTranscriptState.Ready,
                Guid.Parse("55555555-5555-4555-8555-555555555555"),
                1,
                RunStatus.Running,
                "Build the desk transcript",
                "ses_home_desk",
                Now.AddMinutes(-10),
                null,
                [
                    new DeskTranscriptMessage(
                        "msg_home",
                        OpenCodeTranscriptRole.Assistant,
                        "The desk is live.",
                        Now,
                        [new DeskTranscriptPart(OpenCodeTranscriptPartKind.Text, "The desk is live.")])
                ],
                LoadedAt: Now));
        }
    }

    private sealed class FakeRunQueryService : IRunQueryService
    {
        public Task<RunDetail?> GetAsync(Guid runId, CancellationToken cancellationToken = default) =>
            Task.FromResult<RunDetail?>(null);
    }

    private sealed class HomeHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly RenderedComponent<Home> _home;
        private readonly ParameterView _parameters;
        private readonly FakeJSRuntime _js;

        private HomeHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            FakeJSRuntime js,
            RenderedComponent<Home> home,
            ParameterView parameters)
        {
            _provider = provider;
            _renderer = renderer;
            _js = js;
            _home = home;
            _parameters = parameters;
        }

        public Home Page => _home.Component;

        public FakeJSRuntime Js => _js;

        public string Html => _renderer.GetHtml(_home.ComponentId);

        public IReadOnlyList<T> FindComponents<T>()
            where T : IComponent =>
            _renderer.FindComponents<T>(_home.ComponentId);

        public static async Task<HomeHost> StartAsync(
            DashboardSnapshot snapshot,
            IDeskTranscriptService transcriptService)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
            var js = new FakeJSRuntime();
            services.AddSingleton<IJSRuntime>(js);
            services.AddSingleton<NavigationManager>(new AcceptanceNavigationManager());
            services.AddSingleton<IDashboardService>(new FixedDashboardService(snapshot));
            services.AddSingleton<IRunQueryService>(new FakeRunQueryService());
            services.AddSingleton<ITaskIntakeService>(new StubTaskIntakeService());
            services.AddSingleton<ITaskService>(new StubTaskService());
            services.AddSingleton<ITaskRetryService>(new StubTaskRetryService());
            services.AddSingleton<IProjectDirectory>(new EmptyProjectDirectory());
            services.AddSingleton(transcriptService);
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
            return new HomeHost(provider, renderer, js, home, parameters);
        }

        public Task WaitForAsync(Func<string, bool> condition) =>
            BoundedWait.UntilAsync(() => condition(Html), "the expected home markup");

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

        public Task InvokeAsync(Action action) => InvokeAsync(() =>
        {
            action();
            return Task.CompletedTask;
        });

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

    private sealed class StubTaskIntakeService : ITaskIntakeService
    {
        public Task<IntakeResult> CreateAsync(
            Guid projectId,
            string message,
            IReadOnlyList<IntakeAttachment> attachments,
            decimal? budgetUsd = null,
            bool visualChange = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(IntakeResult.Created(Guid.NewGuid()));
    }

    private sealed class AcceptanceNavigationManager : NavigationManager
    {
        public AcceptanceNavigationManager() => Initialize("http://localhost/office", "http://localhost/office");
    }
}
