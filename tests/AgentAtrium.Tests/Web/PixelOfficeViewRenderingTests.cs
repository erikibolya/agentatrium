#pragma warning disable BL0006 // Test-only renderer walks the render tree directly.
using System.Reflection;
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Components.Office;
using AgentAtrium.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Drives the real <see cref="PixelOfficeView"/> lifecycle against a fake <see cref="IJSRuntime"/>.
/// The assertions are about the payload, the call order and the disposal contract, which is all
/// the component owns; the drawing itself lives in the browser module.
/// </summary>
public sealed class PixelOfficeViewRenderingTests
{
    [Fact]
    public async Task FirstRender_InitializesOnceWithTheRealPayload()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var selected = snapshot.Agents[1].Id;
        var at = new DateTimeOffset(2026, 12, 1, 9, 31, 2, TimeSpan.Zero);

        await using var host = await PixelOfficeHost.StartAsync(snapshot, at, selected);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        Assert.Single(host.Js.Imports);
        Assert.Equal("./js/office-pixel.js", host.Js.Imports[0]);

        var init = Assert.Single(host.Js.Module.Calls, call => call.Identifier == "init");
        Assert.Equal("pixel-office-canvas", init.Args[0]);
        Assert.IsType<DotNetObjectReference<PixelOfficeView>>(init.Args[2]);

        var payload = OfficeTestSupport.Parse(init.Args[1]);
        Assert.Equal("AgentAtrium", payload.GetProperty("projectName").GetString());
        Assert.Equal(selected.ToString(), payload.GetProperty("selectedAgentId").GetString());
        Assert.Equal(at.ToUniversalTime().ToString("O"), payload.GetProperty("snapshotAt").GetString());

        var agents = payload.GetProperty("agents");
        Assert.Equal(snapshot.Agents.Count, agents.GetArrayLength());

        var first = agents[0];
        Assert.Equal(snapshot.Agents[0].Id.ToString(), first.GetProperty("id").GetString());
        Assert.Equal("Aria", first.GetProperty("name").GetString());
        Assert.Equal("Orchestrator", first.GetProperty("role").GetString());
        Assert.Equal("Working", first.GetProperty("state").GetString());
        Assert.Equal("Plan the supervisor loop", first.GetProperty("task").GetString());
        Assert.Equal(0, first.GetProperty("deskIndex").GetInt32());
        Assert.Equal("#b8f36b", first.GetProperty("color").GetString());
        Assert.Equal("AR", first.GetProperty("initials").GetString());

        var html = host.Html;
        Assert.Contains("data-testid=\"pixel-office\"", html);
        Assert.Contains("id=\"pixel-office-canvas\"", html);
        Assert.Contains("data-office-action=\"back-to-board\"", html);
        Assert.Contains("href=\"/\"", html);
        Assert.Contains("href=\"/runs\"", html);
        Assert.Contains("data-office-action=\"fit\"", html);
        Assert.Contains("data-office-action=\"zoom-out\"", html);
        Assert.Contains("data-office-action=\"zoom-in\"", html);
        Assert.Contains("data-testid=\"office-live\"", html);
        Assert.Contains("Pixel office · preview", html);
        Assert.DoesNotContain("Chat", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Leaderboard", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SameParameters_DoNotInitializeOrUpdateTwice()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var at = OfficeTestSupport.Now;
        var selected = snapshot.Agents[0].Id;

        await using var host = await PixelOfficeHost.StartAsync(snapshot, at, selected);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        await host.SetParametersAsync(snapshot, at, selected);
        await Task.Delay(100);

        Assert.Single(host.Js.Module.Calls, call => call.Identifier == "init");
        Assert.DoesNotContain(host.Js.Module.Calls, call => call.Identifier == "update");
        Assert.DoesNotContain(host.Js.Module.Calls, call => call.Identifier == "setSelection");
    }

    [Fact]
    public async Task SnapshotChange_SendsOneUpdateWithTheNewState()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var at = OfficeTestSupport.Now;
        var selected = snapshot.Agents[0].Id;

        await using var host = await PixelOfficeHost.StartAsync(snapshot, at, selected);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        var changedAgents = snapshot.Agents
            .Select(agent => agent.Id == selected
                ? agent with { State = AgentState.Done, CurrentTask = "Ship the pixel office" }
                : agent)
            .ToArray();
        var changed = snapshot with { ProjectName = "AgentAtrium Two", Agents = changedAgents };

        await host.SetParametersAsync(changed, at.AddSeconds(3), selected);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "update"));

        Assert.Single(host.Js.Module.Calls, call => call.Identifier == "init");
        var update = Assert.Single(host.Js.Module.Calls, call => call.Identifier == "update");
        var payload = OfficeTestSupport.Parse(update.Args[0]);

        Assert.Equal("AgentAtrium Two", payload.GetProperty("projectName").GetString());
        Assert.Equal("Done", payload.GetProperty("agents")[0].GetProperty("state").GetString());
        Assert.Equal("Ship the pixel office", payload.GetProperty("agents")[0].GetProperty("task").GetString());
        Assert.DoesNotContain(host.Js.Module.Calls, call => call.Identifier == "setSelection");
    }

    [Fact]
    public async Task SelectionOnlyChange_SendsSetSelectionInsteadOfARedraw()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var at = OfficeTestSupport.Now;

        await using var host = await PixelOfficeHost.StartAsync(snapshot, at, snapshot.Agents[0].Id);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        var next = snapshot.Agents[4].Id;
        await host.SetParametersAsync(snapshot, at, next);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "setSelection"));

        var call = Assert.Single(host.Js.Module.Calls, candidate => candidate.Identifier == "setSelection");
        Assert.Equal(next.ToString(), call.Args[0]);
        Assert.DoesNotContain(host.Js.Module.Calls, candidate => candidate.Identifier == "update");
        Assert.Single(host.Js.Module.Calls, candidate => candidate.Identifier == "init");
    }

    [Fact]
    public async Task CanvasClick_CallsOnSelectAgentThroughTheJsInvokable()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        Guid? selected = null;

        await using var host = await PixelOfficeHost.StartAsync(
            snapshot,
            OfficeTestSupport.Now,
            snapshot.Agents[0].Id,
            EventCallback.Factory.Create<Guid>(this, id => selected = id));
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        var method = typeof(PixelOfficeView).GetMethod(
            nameof(PixelOfficeView.SelectAgentAsync),
            [typeof(string)]);
        Assert.NotNull(method);
        Assert.NotNull(method!.GetCustomAttribute<JSInvokableAttribute>());

        var init = Assert.Single(host.Js.Module.Calls, call => call.Identifier == "init");
        var reference = Assert.IsType<DotNetObjectReference<PixelOfficeView>>(init.Args[2]);
        var clicked = snapshot.Agents[3].Id;

        await reference.Value.SelectAgentAsync(clicked.ToString());
        Assert.Equal(clicked, selected);

        selected = null;
        await reference.Value.SelectAgentAsync(Guid.NewGuid().ToString());
        Assert.Null(selected);

        await reference.Value.SelectAgentAsync("not-a-guid");
        Assert.Null(selected);
    }

    [Fact]
    public async Task ZoomAndFit_ForwardToTheModule_AndDisposeDestroysOnce()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        await using var host = await PixelOfficeHost.StartAsync(
            snapshot,
            OfficeTestSupport.Now,
            snapshot.Agents[0].Id);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        await host.View.Component.ZoomInAsync();
        await host.View.Component.ZoomOutAsync();
        await host.View.Component.FitAsync();

        await host.WaitForAsync(calls =>
            calls.Count(call => call.Identifier == "zoomIn") == 1 &&
            calls.Count(call => call.Identifier == "zoomOut") == 1 &&
            calls.Count(call => call.Identifier == "fit") == 1);

        await host.View.Component.DisposeAsync();
        await host.View.Component.DisposeAsync();

        Assert.Single(host.Js.Module.Calls, call => call.Identifier == "destroy");
        Assert.True(host.Js.Module.Disposed);
    }

    private sealed class PixelOfficeHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private EventCallback<Guid> _onSelectAgent;
        private ParameterView _parameters;

        private PixelOfficeHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            RecordingJSRuntime js,
            ParameterView parameters,
            EventCallback<Guid> onSelectAgent,
            RenderedComponent<PixelOfficeView> view)
        {
            _provider = provider;
            _renderer = renderer;
            Js = js;
            _parameters = parameters;
            _onSelectAgent = onSelectAgent;
            View = view;
        }

        public RecordingJSRuntime Js { get; }

        public RenderedComponent<PixelOfficeView> View { get; }

        public string Html => _renderer.GetHtml(View.ComponentId);

        public static async Task<PixelOfficeHost> StartAsync(
            DashboardSnapshot snapshot,
            DateTimeOffset snapshotAt,
            Guid? selectedAgentId,
            EventCallback<Guid> onSelectAgent = default)
        {
            var services = new ServiceCollection();
            OfficeTestSupport.AddLoopServices(services);
            var js = new RecordingJSRuntime();
            services.AddSingleton<IJSRuntime>(js);

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = BuildParameters(snapshot, snapshotAt, selectedAgentId, onSelectAgent);

            var view = await renderer.RenderAsync<PixelOfficeView>(parameters);
            return new PixelOfficeHost(provider, renderer, js, parameters, onSelectAgent, view);
        }

        public async Task SetParametersAsync(
            DashboardSnapshot snapshot,
            DateTimeOffset snapshotAt,
            Guid? selectedAgentId)
        {
            Task nextRender = Task.CompletedTask;

            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                _parameters = BuildParameters(
                    snapshot,
                    snapshotAt,
                    selectedAgentId,
                    _onSelectAgent);

                nextRender = _renderer.NextRenderAsync();
                await View.Component.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task WaitForAsync(Func<IReadOnlyList<RecordedJsCall>, bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition(Js.Module.Calls) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.True(condition(Js.Module.Calls), "The expected JS interop call did not arrive.");
        }

        private static ParameterView BuildParameters(
            DashboardSnapshot snapshot,
            DateTimeOffset snapshotAt,
            Guid? selectedAgentId,
            EventCallback<Guid> onSelectAgent) =>
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["SnapshotAt"] = snapshotAt,
                ["SelectedAgentId"] = selectedAgentId,
                ["OnSelectAgent"] = onSelectAgent
            });

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }
}
