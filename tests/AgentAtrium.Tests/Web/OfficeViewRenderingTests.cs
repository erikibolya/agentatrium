#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The office canvas is a JS island. These tests pin the interop contract: one <c>init</c> on the
/// first render, then <c>update</c> with the new snapshot instead of a remount, and only the
/// persisted agent state and project name in the payload.
/// </summary>
public sealed class OfficeViewRenderingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task FirstRender_ImportsTheModuleAndInitializesTheCanvasWithTheSnapshot()
    {
        var js = new FakeJSRuntime();
        await using var host = await OfficeHost.StartAsync(js, BuildSnapshot("Project A", AgentState.Working), Now);

        await BoundedWait.UntilAsync(
            () => host.Calls("init").Count == 1,
            "the office canvas to initialize");

        Assert.Contains(
            js.RuntimeCalls,
            call => call.Identifier == "import"
                && call.Args is ["./js/office.js", ..]);

        var init = Assert.Single(host.Calls("init"));
        Assert.NotNull(init.Args);
        Assert.Equal(2, init.Args!.Length);
        Assert.Equal("office-canvas", init.Args[0]);

        var payload = JsonSerializer.Serialize(init.Args[1], Json);
        Assert.Contains("\"projectName\":\"Project A\"", payload);
        Assert.Contains("\"state\":\"Working\"", payload);
        Assert.Contains("\"deskIndex\":0", payload);
        Assert.Contains("\"initials\":\"AR\"", payload);
        Assert.DoesNotContain(js.Module.Calls, call => call.Identifier == "update");

        var html = host.Html;
        Assert.Contains("data-testid=\"office-live\"", html);
        Assert.Contains("data-live=\"live\"", html);
        Assert.Contains("Live · ", html);
    }

    [Fact]
    public async Task SnapshotChange_UpdatesTheExistingCanvasInsteadOfReinitializingIt()
    {
        var js = new FakeJSRuntime();
        await using var host = await OfficeHost.StartAsync(js, BuildSnapshot("Project A", AgentState.Working), Now);

        await BoundedWait.UntilAsync(
            () => host.Calls("init").Count == 1,
            "the office canvas to initialize");

        await host.SetSnapshotAsync(BuildSnapshot("Project B", AgentState.Idle));

        await BoundedWait.UntilAsync(
            () => host.Calls("update").Count == 1,
            "the office canvas to update");

        var update = Assert.Single(host.Calls("update"));
        Assert.NotNull(update.Args);
        Assert.Single(update.Args!);

        var payload = JsonSerializer.Serialize(update.Args[0], Json);
        Assert.Contains("\"projectName\":\"Project B\"", payload);
        Assert.Contains("\"state\":\"Idle\"", payload);

        // The canvas is created once; a refresh never mounts a second one.
        Assert.Single(host.Calls("init"));
        Assert.Contains("Project B", host.Html);
        Assert.Contains("data-live=\"live\"", host.Html);
    }

    [Fact]
    public async Task WithoutASnapshotTime_TheBadgeSaysNoSnapshotInsteadOfLive()
    {
        var js = new FakeJSRuntime();
        await using var host = await OfficeHost.StartAsync(js, BuildSnapshot("Project A", AgentState.Idle), snapshotAt: null);

        await BoundedWait.UntilAsync(
            () => host.Calls("init").Count == 1,
            "the office canvas to initialize");

        Assert.Contains("data-live=\"unknown\"", host.Html);
        Assert.Contains("No snapshot yet", host.Html);
        Assert.DoesNotContain("Live · ", host.Html);
    }

    private static DashboardSnapshot BuildSnapshot(string projectName, AgentState state) => new(
        null,
        projectName,
        "/tmp/agentatrium",
        "dev",
        [
            new AgentCard(
                Guid.Parse("11111111-1111-4111-8111-111111111111"),
                "Aria",
                "Orchestrator",
                "AR",
                "#b8f36b",
                state,
                "Plan the loop",
                0,
                Now,
                1.25m)
        ],
        [],
        new OpenCodeHealth(false, null, "offline"),
        0,
        new SupervisorSnapshot(false, string.Empty, "idle", null, null),
        false);

    private sealed class OfficeHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly RenderedComponent<OfficeView> _view;
        private readonly DateTimeOffset? _snapshotAt;

        private OfficeHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            RenderedComponent<OfficeView> view,
            FakeJSRuntime js,
            DateTimeOffset? snapshotAt)
        {
            _provider = provider;
            _renderer = renderer;
            _view = view;
            _snapshotAt = snapshotAt;
            JS = js;
        }

        public FakeJSRuntime JS { get; }

        public string Html => _renderer.GetHtml(_view.ComponentId);

        public IReadOnlyList<JsCall> Calls(string identifier) => JS.Module.CallsFor(identifier);

        public static async Task<OfficeHost> StartAsync(
            FakeJSRuntime js,
            DashboardSnapshot snapshot,
            DateTimeOffset? snapshotAt)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
            services.AddSingleton<IJSRuntime>(js);
            services.AddRazorComponents();

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);

            var view = await renderer.RenderAsync<OfficeView>(Parameters(snapshot, snapshotAt));
            return new OfficeHost(provider, renderer, view, js, snapshotAt);
        }

        public async Task SetSnapshotAsync(DashboardSnapshot snapshot)
        {
            Task nextRender = Task.CompletedTask;

            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                nextRender = _renderer.NextRenderAsync();
                await _view.Component.SetParametersAsync(Parameters(snapshot, _snapshotAt));
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        private static ParameterView Parameters(DashboardSnapshot snapshot, DateTimeOffset? snapshotAt) =>
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["SnapshotAt"] = snapshotAt,
                ["Active"] = true
            });

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }
}
