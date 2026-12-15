#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Net;
using AgentAtrium.Web.Components.Office;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The status-ring legend is an explanation, not navigation: the shared left panel no longer opens
/// with it, and the office chrome offers one accessible info button that opens the same legend in a
/// dialog. The dialog is a fixed overlay, so opening it cannot resize or reflow the office canvas.
/// </summary>
public sealed class OfficeRingLegendDialogTests
{
    private const string TriggerId = "office-ring-legend-trigger";

    [Fact]
    public async Task OfficePage_LeftPanel_HasNoStatusRingLegend()
    {
        await using var host = await HomeOfficeHost.StartAsync();

        Assert.Contains("data-testid=\"office\"", host.Html);
        Assert.Contains("data-testid=\"pixel-office\"", host.Html);

        var panel = PanelMarkup(host.Html);
        Assert.Contains("data-testid=\"project-panel-team\"", panel);
        Assert.Contains("data-testid=\"boost-button-sidebar\"", panel);
        Assert.Contains("data-testid=\"autonomy-open\"", panel);
        Assert.DoesNotContain("data-testid=\"project-panel-supervisor\"", panel);
        Assert.DoesNotContain("data-testid=\"project-panel-opencode\"", panel);
        Assert.DoesNotContain("data-testid=\"project-panel-rings\"", panel);
        Assert.DoesNotContain("data-ring-state", panel);
        Assert.DoesNotContain("The chip label is the state; the ring is a glance aid", panel);
        Assert.DoesNotContain("ring-legend-trigger", panel);
    }

    [Fact]
    public async Task OfficeChrome_InfoButton_IsOutsideThePanelAndOpensTheCompleteLegend()
    {
        await using var host = await HomeOfficeHost.StartAsync();

        var html = host.Html;
        var triggerAt = html.IndexOf($"id=\"{TriggerId}\"", StringComparison.Ordinal);
        Assert.True(triggerAt >= 0, "The office chrome must render the status-ring info button.");
        Assert.Contains("data-testid=\"ring-legend-trigger\"", html);
        Assert.Contains("aria-label=\"Status rings\"", html);
        Assert.Contains("aria-haspopup=\"dialog\"", html);
        Assert.Contains("aria-expanded=\"false\"", html[triggerAt..]);
        Assert.True(
            html.IndexOf("data-testid=\"office\"", StringComparison.Ordinal) < triggerAt,
            "The info button belongs to the office view chrome, not the shared left panel.");
        Assert.DoesNotContain("data-testid=\"ring-legend-dialog\"", html);

        await host.ClickTestIdAsync("ring-legend-trigger");
        await host.WaitForAsync("data-testid=\"ring-legend-dialog\"");

        html = host.Html;
        Assert.Contains("aria-expanded=\"true\"", html[triggerAt..]);
        Assert.Contains("data-testid=\"ring-legend-backdrop\"", html);

        var dialogStart = html.IndexOf("data-testid=\"ring-legend-dialog\"", StringComparison.Ordinal);
        var dialog = html[dialogStart..];
        var text = WebUtility.HtmlDecode(dialog);

        Assert.Contains("role=\"dialog\"", html);
        Assert.Contains("aria-modal=\"true\"", html);
        Assert.Contains("Status rings", text);
        Assert.Contains("The chip label is the state; the ring is a glance aid. The lime ring means selected.", text);
        Assert.Contains("data-testid=\"ring-legend-close\"", dialog);
        Assert.Contains("aria-label=\"Close status ring legend\"", dialog);
        Assert.Contains("autofocus", dialog);

        foreach (var ring in OfficeDisplay.RingLegends)
        {
            Assert.Contains($"data-ring-state=\"{ring.State}\"", dialog);
            Assert.Contains($"data-ring-glyph=\"{ring.Glyph}\"", dialog);
            Assert.Contains(ring.Label, text);
            Assert.Contains(ring.Description, text);
            Assert.Contains(ring.Color, dialog);
        }

        Assert.Contains("data-ring-state=\"selection\"", dialog);
        Assert.Contains("data-ring-glyph=\"*\"", dialog);
        Assert.Contains("Selected", text);
        Assert.Contains(OfficeDisplay.SelectionRingDescription, text);
    }

    [Fact]
    public async Task LegendDialog_CloseButtonAndEscape_CloseItAndReturnFocusToTheInfoButton()
    {
        await using var host = await HomeOfficeHost.StartAsync();

        await host.ClickTestIdAsync("ring-legend-trigger");
        await host.WaitForAsync("data-testid=\"ring-legend-dialog\"");

        await host.ClickTestIdAsync("ring-legend-close");
        await host.WaitForGoneAsync("data-testid=\"ring-legend-dialog\"");

        Assert.Contains("aria-expanded=\"false\"", host.Html);
        Assert.Contains(
            host.Js.Module.CallsFor("focus"),
            call => call.Args?[0]?.ToString() == TriggerId);

        await host.ClickTestIdAsync("ring-legend-trigger");
        await host.WaitForAsync("data-testid=\"ring-legend-dialog\"");
        var focusCallsBeforeEscape = host.Js.Module.CallsFor("focus").Count;

        await host.KeyDownAsync("ring-legend-dialog", "Escape");
        await host.WaitForGoneAsync("data-testid=\"ring-legend-dialog\"");

        Assert.Contains("aria-expanded=\"false\"", host.Html);
        Assert.True(
            host.Js.Module.CallsFor("focus").Count > focusCallsBeforeEscape,
            "Escape must return focus to the info button.");
        Assert.Contains(
            host.Js.Module.CallsFor("focus"),
            call => call.Args?[0]?.ToString() == TriggerId);
    }

    [Fact]
    public async Task LegendDialog_BackdropClickClosesItWithoutMovingTheOfficeCanvas()
    {
        await using var host = await HomeOfficeHost.StartAsync();

        var canvasBefore = CanvasMarkup(host.Html);
        await host.ClickTestIdAsync("ring-legend-trigger");
        await host.WaitForAsync("data-testid=\"ring-legend-dialog\"");

        // The legend is a fixed viewport overlay. It adds no column and no toolbar row, so the
        // canvas keeps its exact markup and geometry while the dialog is open.
        var dialogStart = host.Html.IndexOf("data-testid=\"ring-legend-backdrop\"", StringComparison.Ordinal);
        Assert.Contains("fixed inset-0 z-50", host.Html[dialogStart..]);
        Assert.Contains("max-h-[calc(100vh-2rem)] w-full max-w-lg", host.Html[dialogStart..]);
        Assert.Equal(canvasBefore, CanvasMarkup(host.Html));

        await host.ClickTestIdAsync("ring-legend-backdrop");
        await host.WaitForGoneAsync("data-testid=\"ring-legend-dialog\"");

        Assert.Equal(canvasBefore, CanvasMarkup(host.Html));
        Assert.DoesNotContain("data-testid=\"ring-legend-backdrop\"", host.Html);
    }

    private static string PanelMarkup(string html)
    {
        var start = html.IndexOf("data-testid=\"project-panel\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The shared left project panel must render on the office page.");
        var end = html.IndexOf("</aside>", start, StringComparison.Ordinal);
        Assert.True(end > start, "The project panel markup must be closed by an aside element.");
        return html[start..end];
    }

    private static string CanvasMarkup(string html)
    {
        var start = html.IndexOf("data-testid=\"office-canvas-panel\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The office canvas panel must render.");
        var end = html.IndexOf("id=\"pixel-office-canvas\"", start, StringComparison.Ordinal);
        Assert.True(end > start, "The canvas mount must stay inside the canvas panel.");
        return html[start..end];
    }

    /// <summary>
    /// Renders the real Office page (Home with <c>InitialView=office</c>) over a fixed snapshot, so
    /// the assertions cover the same left panel and office chrome the shared route renders.
    /// </summary>
    private sealed class HomeOfficeHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly RenderedComponent<Home> _home;
        private readonly ParameterView _parameters;

        private HomeOfficeHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            FakeJSRuntime js,
            RenderedComponent<Home> home,
            ParameterView parameters)
        {
            _provider = provider;
            _renderer = renderer;
            Js = js;
            _home = home;
            _parameters = parameters;
        }

        public FakeJSRuntime Js { get; }

        public string Html => _renderer.GetHtml(_home.ComponentId);

        public static async Task<HomeOfficeHost> StartAsync()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());

            var js = new FakeJSRuntime();
            services.AddSingleton<IJSRuntime>(js);
            services.AddSingleton<NavigationManager>(new OfficeNavigationManager());
            services.AddSingleton<IDashboardService>(new FixedDashboardService(OfficeTestSupport.CreateSnapshot()));
            services.AddSingleton<IRunQueryService>(new EmptyRunQueryService());
            services.AddSingleton<ITaskIntakeService>(new FixedIntakeService());

            HomeLiveRenderingTests.AddBoardServices(services);
            services.AddRazorComponents();

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["RefreshInterval"] = TimeSpan.Zero,
                ["InitialView"] = "office"
            });

            var home = await renderer.RenderAsync<Home>(parameters);
            return new HomeOfficeHost(provider, renderer, js, home, parameters);
        }

        public Task ClickTestIdAsync(string testId) =>
            _renderer.DispatchEventAsync(
                _home.ComponentId,
                "data-testid",
                testId,
                "onclick",
                new MouseEventArgs());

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

    private sealed class FixedIntakeService : ITaskIntakeService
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

    private sealed class OfficeNavigationManager : NavigationManager
    {
        public OfficeNavigationManager() => Initialize("http://localhost/office", "http://localhost/office");
    }
}
