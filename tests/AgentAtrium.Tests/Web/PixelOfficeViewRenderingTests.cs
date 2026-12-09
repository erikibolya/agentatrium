#pragma warning disable BL0006 // Test-only renderer walks the render tree directly.
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Components.Office;
using AgentAtrium.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Drives the real <see cref="PixelOfficeView"/> lifecycle against the shared fake JS runtime.
/// The assertions cover the payload, the call order, the live/paused state and disposal; the
/// drawing itself lives in the browser module.
/// </summary>
public sealed class PixelOfficeViewRenderingTests
{
    [Fact]
    public async Task FirstRender_InitializesOnceWithTheRealPayloadAndLiveState()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var selected = snapshot.Agents[1].Id;
        var at = new DateTimeOffset(2026, 12, 1, 9, 31, 2, TimeSpan.Zero);

        await using var host = await PixelOfficeHost.StartAsync(snapshot, at, "live", selected);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        Assert.Contains(host.Js.RuntimeCalls, call =>
            call.Identifier == "import" &&
            call.Args is ["./js/office-pixel.js", ..]);

        var init = Assert.Single(host.Js.Module.CallsFor("init"));
        Assert.Equal("pixel-office-canvas", init.Args?[0]);
        Assert.IsType<DotNetObjectReference<PixelOfficeView>>(init.Args?[2]);

        var payload = OfficeTestSupport.Parse(init.Args?[1]);
        Assert.Equal("AgentAtrium", payload.GetProperty("projectName").GetString());
        Assert.Equal(selected.ToString(), payload.GetProperty("selectedAgentId").GetString());
        Assert.Equal("live", payload.GetProperty("liveState").GetString());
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
        Assert.Contains("data-layout=\"canvas\"", html);
        Assert.Contains("id=\"pixel-office-canvas\"", html);
        Assert.Contains("data-testid=\"office-canvas-panel\"", html);
        Assert.Contains("data-testid=\"office-floor-label\"", html);
        Assert.Contains("data-office-action=\"fit\"", html);
        Assert.Contains("data-office-action=\"zoom-out\"", html);
        Assert.Contains("data-office-action=\"zoom-in\"", html);
        Assert.Contains("data-testid=\"office-live\"", html);
        Assert.Contains("data-live=\"live\"", html);
        Assert.Contains("Floor 01 · Operations", System.Net.WebUtility.HtmlDecode(html));
        Assert.Contains("data-testid=\"office-selection\"", html);
        Assert.Contains($"data-agent-id=\"{selected}\"", html);
        Assert.Contains("Wire the OpenCode event stream", html);
        // The office no longer owns a right-hand project panel; the shared shell renders the one
        // project/team/loop panel on the left for both Board and Office.
        Assert.DoesNotContain("data-testid=\"office-sidebar-panel\"", html);
        Assert.DoesNotContain("data-testid=\"office-sidebar\"", html);
        // Navigation lives in the one shared header, so the canvas toolbar has no duplicate links.
        Assert.DoesNotContain("data-office-action=\"back-to-board\"", html);
        Assert.DoesNotContain("data-office-action=\"runs\"", html);
        Assert.DoesNotContain("data-office-action=\"settings\"", html);
        Assert.DoesNotContain("data-office-action=\"workers\"", html);
        Assert.DoesNotContain("Demo", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Chat", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Leaderboard", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OfficeChrome_FillsTheMainColumnWithoutARightHandPanel()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<PixelOfficeView>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Snapshot"] = snapshot,
                    ["SnapshotAt"] = OfficeTestSupport.Now,
                    ["LiveState"] = "live",
                    ["SelectedAgentId"] = snapshot.Agents[0].Id
                }));
            return output.ToHtmlString();
        });

        // The canvas takes the whole office main column. There is no 360/380 px office sidebar,
        // no stacked sidebar row and no duplicate navigation footer.
        Assert.Contains("data-layout=\"canvas\"", html);
        Assert.Contains("h-full", html);
        Assert.Contains("data-testid=\"office-canvas-panel\"", html);
        Assert.DoesNotContain("data-testid=\"office-sidebar-panel\"", html);
        Assert.DoesNotContain("data-testid=\"office-sidebar\"", html);
        Assert.DoesNotContain("xl:flex-row", html);
        Assert.DoesNotContain("xl:w-[360px]", html);
        Assert.DoesNotContain("2xl:w-[380px]", html);
        Assert.DoesNotContain("h-[50vh]", html);
        Assert.DoesNotContain("lg:flex-row", html);
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("offline")]
    public async Task StaticRender_PassesTheLiveStateToTheCanvasToolbar(string liveState)
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<PixelOfficeView>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Snapshot"] = snapshot,
                    ["SnapshotAt"] = OfficeTestSupport.Now,
                    ["LiveState"] = liveState,
                    ["SelectedAgentId"] = snapshot.Agents[0].Id
                }));
            return output.ToHtmlString();
        });

        // The only live badge in the office body is the canvas toolbar; the shared left panel owns
        // the page-level read state.
        Assert.Equal(1, CountOccurrences(html, $"data-live=\"{liveState}\""));
        Assert.Contains(OfficeDisplay.LiveLabel(liveState), html);
        Assert.DoesNotContain("No snapshot", html);
    }

    [Fact]
    public async Task SameParameters_DoNotInitializeOrUpdateTwice()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var at = OfficeTestSupport.Now;
        var selected = snapshot.Agents[0].Id;

        await using var host = await PixelOfficeHost.StartAsync(snapshot, at, "live", selected);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        await host.SetParametersAsync(snapshot, at, "live", selected);
        await Task.Delay(100);

        Assert.Single(host.Js.Module.CallsFor("init"));
        Assert.Empty(host.Js.Module.CallsFor("update"));
        Assert.Empty(host.Js.Module.CallsFor("setSelection"));
    }

    [Fact]
    public async Task SnapshotChange_SendsOneUpdateWithTheNewState()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var at = OfficeTestSupport.Now;
        var selected = snapshot.Agents[0].Id;

        await using var host = await PixelOfficeHost.StartAsync(snapshot, at, "live", selected);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        var changedAgents = snapshot.Agents
            .Select(agent => agent.Id == selected
                ? agent with { State = AgentState.Done, CurrentTask = "Ship the pixel office" }
                : agent)
            .ToArray();
        var changed = snapshot with { ProjectName = "AgentAtrium Two", Agents = changedAgents };

        await host.SetParametersAsync(changed, at.AddSeconds(3), "live", selected);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "update"));

        Assert.Single(host.Js.Module.CallsFor("init"));
        var update = Assert.Single(host.Js.Module.CallsFor("update"));
        var payload = OfficeTestSupport.Parse(update.Args?[0]);

        Assert.Equal("AgentAtrium Two", payload.GetProperty("projectName").GetString());
        Assert.Equal("Done", payload.GetProperty("agents")[0].GetProperty("state").GetString());
        Assert.Equal("Ship the pixel office", payload.GetProperty("agents")[0].GetProperty("task").GetString());
        Assert.Empty(host.Js.Module.CallsFor("setSelection"));
    }

    [Fact]
    public async Task LiveStateChange_SendsUpdateEvenWhenTheSnapshotIsUnchanged()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var at = OfficeTestSupport.Now;
        var selected = snapshot.Agents[0].Id;

        await using var host = await PixelOfficeHost.StartAsync(snapshot, at, "live", selected);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        await host.SetParametersAsync(snapshot, at, "paused", selected);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "update"));

        var update = Assert.Single(host.Js.Module.CallsFor("update"));
        var payload = OfficeTestSupport.Parse(update.Args?[0]);
        Assert.Equal("paused", payload.GetProperty("liveState").GetString());

        Assert.Contains("data-live=\"paused\"", host.Html);
        Assert.Contains("Paused", host.Html);
        Assert.DoesNotContain("data-live=\"live\"", host.Html);
    }

    [Fact]
    public async Task SelectionOnlyChange_SendsSetSelectionInsteadOfARedraw()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var at = OfficeTestSupport.Now;

        await using var host = await PixelOfficeHost.StartAsync(snapshot, at, "live", snapshot.Agents[0].Id);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        var next = snapshot.Agents[4].Id;
        await host.SetParametersAsync(snapshot, at, "live", next);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "setSelection"));

        var call = Assert.Single(host.Js.Module.CallsFor("setSelection"));
        Assert.Equal(next.ToString(), call.Args?[0]);
        Assert.Empty(host.Js.Module.CallsFor("update"));
        Assert.Single(host.Js.Module.CallsFor("init"));
    }

    [Fact]
    public async Task CanvasClick_CallsOnSelectAgentThroughTheJsInvokable()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        Guid? selected = null;

        await using var host = await PixelOfficeHost.StartAsync(
            snapshot,
            OfficeTestSupport.Now,
            "live",
            snapshot.Agents[0].Id,
            onSelectAgent: EventCallback.Factory.Create<Guid>(this, id => { selected = id; }));
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        var method = typeof(PixelOfficeView).GetMethod(
            nameof(PixelOfficeView.SelectAgentAsync),
            [typeof(string)]);
        Assert.NotNull(method);
        Assert.NotNull(method!.GetCustomAttribute<JSInvokableAttribute>());

        var init = Assert.Single(host.Js.Module.CallsFor("init"));
        var reference = Assert.IsType<DotNetObjectReference<PixelOfficeView>>(init.Args?[2]);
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
            "live",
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

        Assert.Single(host.Js.Module.CallsFor("destroy"));
        Assert.True(host.Js.Module.Disposed);
    }

    [Fact]
    public async Task BackToBoard_InvokesThePageCallback()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddRazorComponents();

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);

        var called = false;
        var view = await renderer.RenderAsync<PixelOfficeView>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["SnapshotAt"] = OfficeTestSupport.Now,
                ["LiveState"] = "live",
                ["OnBackToBoard"] = EventCallback.Factory.Create(this, () => called = true)
            }));

        // The shared header owns the visible navigation; the office keeps its host callback and
        // renders no duplicate back-to-board control in the canvas toolbar.
        Assert.DoesNotContain("data-office-action=\"back-to-board\"", renderer.GetHtml(view.ComponentId));
        await renderer.Dispatcher.InvokeAsync(() => view.Component.BackToBoardAsync());
        Assert.True(called);
    }

    [Fact]
    public async Task DisconnectedUpdate_MarksTheCanvasOfflineAndStopsFurtherInterop()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var at = OfficeTestSupport.Now;
        var selected = snapshot.Agents[0].Id;

        await using var host = await PixelOfficeHost.StartAsync(snapshot, at, "live", selected);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        host.Js.Module.ThrowOnIdentifier = "update";
        await host.SetParametersAsync(snapshot with { ProjectName = "Changed" }, at.AddSeconds(3), "live", selected);

        await BoundedWait.UntilAsync(
            () => host.Html.Contains("data-live=\"offline\""),
            "the canvas offline badge");

        var html = host.Html;
        Assert.Contains("data-live=\"offline\"", html);
        Assert.Contains("Canvas offline", html);
        Assert.DoesNotContain("data-live=\"live\"", html);

        var updateCalls = host.Js.Module.CallsFor("update").Count;
        await host.SetParametersAsync(snapshot with { ProjectName = "Changed twice" }, at.AddSeconds(6), "live", selected);
        await Task.Delay(100);

        Assert.Equal(updateCalls, host.Js.Module.CallsFor("update").Count);
        Assert.Single(host.Js.Module.CallsFor("init"));
    }

    [Fact]
    public async Task DisposeDuringInit_DestroysTheCanvasAfterInitReturns()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var js = new FakeJSRuntime();
        js.Module.GateIdentifier = "init";

        var startTask = PixelOfficeHost.StartAsync(
            snapshot,
            OfficeTestSupport.Now,
            "live",
            snapshot.Agents[0].Id,
            js: js);

        await BoundedWait.UntilAsync(
            () => js.Module.GateEntered.Task.IsCompleted,
            "the blocked canvas init");

        var init = Assert.Single(js.Module.CallsFor("init"));
        var reference = Assert.IsType<DotNetObjectReference<PixelOfficeView>>(init.Args?[2]);
        var component = reference.Value;

        await component.DisposeAsync();
        js.Module.Gate.TrySetResult();

        await using var host = await startTask;
        await BoundedWait.UntilAsync(
            () => host.Js.Module.CallsFor("destroy").Count == 1,
            "the canvas destroy after the blocked init");
        Assert.Same(component, host.View.Component);

        Assert.Single(host.Js.Module.CallsFor("init"));
        Assert.Single(host.Js.Module.CallsFor("destroy"));
        Assert.True(host.Js.Module.Disposed);
    }

    [Fact]
    public async Task OfficeToolbar_HireActionAndRoster_AreRenderedAndReachTheHost()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);

        var hired = false;
        var view = await renderer.RenderAsync<PixelOfficeView>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["SnapshotAt"] = OfficeTestSupport.Now,
                ["LiveState"] = "live",
                ["SelectedAgentId"] = snapshot.Agents[0].Id,
                ["OnHire"] = EventCallback.Factory.Create(this, () => hired = true)
            }));

        var html = renderer.GetHtml(view.ComponentId);

        // The office is a Hire entry point, not only a place to watch: the toolbar exposes the
        // action and the accessible roster carries the persisted agents that a hire extends.
        Assert.Contains("data-office-action=\"hire\"", html);
        Assert.Contains("Hire agent", html);
        Assert.Contains("data-testid=\"office-floor-roster\"", html);
        Assert.Equal(
            snapshot.Agents.Count,
            CountOccurrences(html, "data-testid=\"office-desk\""));
        foreach (var agent in snapshot.Agents)
        {
            Assert.Contains($"data-agent-id=\"{agent.Id}\"", html);
            Assert.Contains(agent.Name, html);
            Assert.Contains(agent.Role, html);
        }

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            view.ComponentId,
            "data-office-action",
            "hire",
            "onclick",
            new MouseEventArgs()));

        Assert.True(hired);
    }

    [Fact]
    public async Task TemporaryExternalist_CarriesTheTemporaryMarkerInTheCanvasPayloadAndRoster()
    {
        var temporary = new AgentCard(
            Guid.NewGuid(),
            "Externist 7",
            "Programmer",
            "EX7",
            "#fbbf24",
            AgentState.Idle,
            null,
            DeskIndex: 7,
            StateChangedAt: OfficeTestSupport.Now,
            CostToday: 0m,
            IsTemporary: true,
            TemporaryBoostId: Guid.NewGuid());
        var snapshot = OfficeTestSupport.CreateSnapshot(
            agents: [.. OfficeTestSupport.CreateAgents(), temporary]);

        await using var host = await PixelOfficeHost.StartAsync(snapshot, OfficeTestSupport.Now, "live", null);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        var init = Assert.Single(host.Js.Module.CallsFor("init"));
        var payload = OfficeTestSupport.Parse(init.Args?[1]);
        var desk = payload.GetProperty("desks").EnumerateArray()
            .Single(row => row.GetProperty("agentId").GetString() == temporary.Id.ToString());
        Assert.True(desk.GetProperty("temporary").GetBoolean());

        var html = host.Html;
        Assert.Contains("data-temporary=\"true\"", html);
        Assert.Contains("data-desk-temporary", html);
        Assert.Contains("Temporary externalist", html);
    }

    [Fact]
    public async Task OfficeTemporaryExternalist_DisappearsWhenTheBoostEnds()
    {
        var permanent = OfficeTestSupport.CreateAgents();
        var temporary = new AgentCard(
            Guid.NewGuid(),
            "Externist 11",
            "Programmer",
            "EX11",
            "#fbbf24",
            AgentState.Working,
            "Burst task",
            DeskIndex: 9,
            StateChangedAt: OfficeTestSupport.Now,
            CostToday: 0m,
            IsTemporary: true,
            TemporaryBoostId: Guid.NewGuid());
        var active = OfficeTestSupport.CreateSnapshot(agents: [.. permanent, temporary]) with
        {
            TemporaryBoosts =
            [
                new TemporaryBoostSummary(
                    Guid.NewGuid(),
                    TemporaryBoostMode.Duration,
                    GrantedAgents: 1,
                    ExpiresAt: OfficeTestSupport.Now.AddMinutes(20),
                    RemainingTaskSetTasks: null,
                    Warning: null)
            ]
        };

        await using var host = await PixelOfficeHost.StartAsync(active, OfficeTestSupport.Now, "live", null);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));
        Assert.Contains("data-desk-temporary", host.Html);
        Assert.Contains("office-active-boost-badge", host.Html);

        // The reaper removes the temporary agent and the boost from the persisted snapshot. The
        // office must follow that snapshot exactly and show none of the temporary capacity.
        await host.SetParametersAsync(
            OfficeTestSupport.CreateSnapshot(agents: permanent),
            OfficeTestSupport.Now.AddMinutes(21),
            "live",
            null);

        await BoundedWait.UntilAsync(
            () => !host.Html.Contains("data-desk-temporary", StringComparison.Ordinal),
            "the temporary desk to leave the office");
        Assert.DoesNotContain("Temporary externalist", host.Html);
        Assert.DoesNotContain("office-active-boost-badge", host.Html);
        Assert.Equal(
            permanent.Count,
            CountOccurrences(host.Html, "data-testid=\"office-desk\""));
    }

    [Fact]
    public async Task OfficeActiveBoostOverlay_ShowsTheSameActiveStateAndRequiresStopConfirmation()
    {
        var temporary = new AgentCard(
            Guid.NewGuid(),
            "Externist 9",
            "Programmer",
            "EX9",
            "#fbbf24",
            AgentState.Working,
            "Burst task",
            DeskIndex: 8,
            StateChangedAt: OfficeTestSupport.Now,
            CostToday: 0m,
            IsTemporary: true,
            TemporaryBoostId: Guid.NewGuid());
        var boostId = Guid.NewGuid();
        var snapshot = OfficeTestSupport.CreateSnapshot(
            agents: [.. OfficeTestSupport.CreateAgents(), temporary]) with
        {
            TemporaryBoosts =
            [
                new TemporaryBoostSummary(
                    boostId,
                    TemporaryBoostMode.TaskSet,
                    GrantedAgents: 1,
                    ExpiresAt: null,
                    RemainingTaskSetTasks: 2,
                    Warning: null,
                    TaskSetSize: 5)
            ],
            CanManage = true
        };

        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);

        var boostOpened = 0;
        var stopped = 0;
        var view = await renderer.RenderAsync<PixelOfficeView>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["SnapshotAt"] = OfficeTestSupport.Now,
                ["LiveState"] = "live",
                ["CanManage"] = true,
                ["OnBoost"] = EventCallback.Factory.Create(this, () => boostOpened++),
                ["OnStopBoost"] = EventCallback.Factory.Create(this, () => stopped++)
            }));

        var html = renderer.GetHtml(view.ComponentId);
        Assert.Contains("data-testid=\"office-active-boost-badge\"", html);
        Assert.Contains("data-active-boost-agents=\"1\"", html);
        Assert.Contains("Task set", html);
        Assert.Contains("3 of 5 task(s) done · 2 left", html);
        Assert.Contains("aria-valuenow=\"3\"", html);
        Assert.Contains("data-office-action=\"boost\"", html);
        Assert.Contains("Temporary externalist", html);
        Assert.Contains("data-temporary=\"true\"", html);
        // Responsive contract: the office card floats inside the viewport at a fixed 360 px and
        // shrinks on a phone; the toolbar scrolls horizontally instead of pushing the canvas or
        // wrapping into a second row. The arbitrary max-width uses the underscore-to-space rule,
        // so it compiles to a valid `calc()` rule instead of disappearing.
        Assert.Contains("data-testid=\"office-active-boost-overlay\"", html);
        Assert.Contains("w-[360px]", html);
        Assert.Contains("max-w-[calc(100%_-_2rem)]", html);
        Assert.DoesNotContain("calc(100%-2rem)", html);
        Assert.Contains("overflow-x-auto", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            view.ComponentId,
            "data-testid",
            "office-active-boost-stop",
            "onclick",
            new MouseEventArgs()));
        Assert.Contains("data-testid=\"office-active-boost-stop-prompt\"", renderer.GetHtml(view.ComponentId));
        Assert.Equal(0, stopped);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            view.ComponentId,
            "data-testid",
            "office-active-boost-confirm-stop",
            "onclick",
            new MouseEventArgs()));
        Assert.Equal(1, stopped);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            view.ComponentId,
            "data-office-action",
            "boost",
            "onclick",
            new MouseEventArgs()));
        Assert.Equal(1, boostOpened);
    }

    [Fact]
    public async Task OfficeNonManager_SeesNoTemporaryCapacityOrHireControls()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot() with
        {
            TemporaryBoosts =
            [
                new TemporaryBoostSummary(
                    Guid.NewGuid(),
                    TemporaryBoostMode.Duration,
                    GrantedAgents: 2,
                    ExpiresAt: OfficeTestSupport.Now.AddMinutes(20),
                    RemainingTaskSetTasks: null,
                    Warning: null)
            ],
            CanManage = false
        };

        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);

        var view = await renderer.RenderAsync<PixelOfficeView>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["SnapshotAt"] = OfficeTestSupport.Now,
                ["LiveState"] = "live",
                ["CanManage"] = false,
                ["OnHire"] = EventCallback.Empty,
                ["OnBoost"] = EventCallback.Factory.Create(this, () => { }),
                ["OnStopBoost"] = EventCallback.Factory.Create(this, () => { })
            }));

        var html = renderer.GetHtml(view.ComponentId);
        Assert.DoesNotContain("office-active-boost-badge", html);
        Assert.DoesNotContain("data-office-action=\"boost\"", html);
        Assert.DoesNotContain("data-office-action=\"hire\"", html);
    }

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

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(12)]
    public async Task Payload_HasExactlyOneDeskPerAgentWithANameAndRoleAndNoEmptyDesk(int count)
    {
        var agents = OfficeTestSupport.CreateAgents(count, AgentState.Working);
        var snapshot = OfficeTestSupport.CreateSnapshot(agents: agents);

        await using var host = await PixelOfficeHost.StartAsync(
            snapshot,
            OfficeTestSupport.Now,
            "live",
            selectedAgentId: null);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        var payload = OfficeTestSupport.Parse(Assert.Single(host.Js.Module.CallsFor("init")).Args?[1]);
        var desks = payload.GetProperty("desks");

        Assert.Equal(count, desks.GetArrayLength());

        var seen = new HashSet<string>();
        for (var index = 0; index < desks.GetArrayLength(); index++)
        {
            var desk = desks[index];
            var id = desk.GetProperty("agentId").GetString();
            Assert.NotNull(id);
            Assert.True(seen.Add(id!), "A desk was rendered twice.");

            var agent = Assert.Single(agents, candidate => candidate.Id.ToString() == id);
            Assert.Equal(agent.Name, desk.GetProperty("name").GetString());
            Assert.Equal(agent.Role, desk.GetProperty("role").GetString());
            Assert.Equal(agent.Avatar, desk.GetProperty("avatar").GetString());
            Assert.False(string.IsNullOrWhiteSpace(desk.GetProperty("name").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(desk.GetProperty("role").GetString()));
            Assert.Equal("Working", desk.GetProperty("state").GetString());
            Assert.True(desk.GetProperty("atDesk").GetBoolean());
            Assert.Equal("working", desk.GetProperty("pose").GetString());
            Assert.Equal(JsonValueKind.Null, desk.GetProperty("idle").ValueKind);
        }

        Assert.Equal(agents.Count, seen.Count);
        Assert.DoesNotContain("OPEN DESK", host.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(count, CountOccurrences(host.Html, "data-testid=\"office-desk\""));
    }

    [Theory]
    [InlineData(8, 2)]
    [InlineData(12, 3)]
    public async Task Desks_AreOrderedByDeskIndexAndWrapIntoMoreRows(int count, int expectedRows)
    {
        var agents = OfficeTestSupport.CreateAgents(count, AgentState.Working);
        var snapshot = OfficeTestSupport.CreateSnapshot(agents: agents);

        await using var host = await PixelOfficeHost.StartAsync(
            snapshot,
            OfficeTestSupport.Now,
            "live",
            selectedAgentId: null);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        var payload = OfficeTestSupport.Parse(Assert.Single(host.Js.Module.CallsFor("init")).Args?[1]);
        var desks = payload.GetProperty("desks");
        var expected = agents
            .OrderBy(agent => agent.DeskIndex)
            .ThenBy(agent => agent.Id)
            .ToList();

        Assert.Equal(expectedRows, desks.EnumerateArray().Max(desk => desk.GetProperty("row").GetInt32()) + 1);

        for (var index = 0; index < expected.Count; index++)
        {
            var desk = desks[index];
            Assert.Equal(expected[index].Id.ToString(), desk.GetProperty("agentId").GetString());
            Assert.Equal(expected[index].DeskIndex, desk.GetProperty("deskIndex").GetInt32());
            Assert.Equal(index, desk.GetProperty("seat").GetInt32());
            Assert.Equal(index / OfficeFloor.DeskColumns, desk.GetProperty("row").GetInt32());
            Assert.Equal(index % OfficeFloor.DeskColumns, desk.GetProperty("column").GetInt32());
        }
    }

    [Fact]
    public void IdlePlans_AreDeterministicForTheSameStableSeed()
    {
        var agents = OfficeTestSupport.CreateAgents(6, AgentState.Idle);

        var first = OfficeFloor.BuildIdlePlans(agents);
        var second = OfficeFloor.BuildIdlePlans(agents);

        Assert.Equal(agents.Count, first.Count);
        foreach (var agent in agents)
        {
            var left = first[agent.Id];
            var right = second[agent.Id];
            Assert.Equal(left.Seed, right.Seed);
            Assert.Equal(left.EpochMilliseconds, right.EpochMilliseconds);
            Assert.Equal(left.PartnerAgentId, right.PartnerAgentId);
            Assert.Equal(
                left.Slots.Select(slot => slot.Id),
                right.Slots.Select(slot => slot.Id));
        }
    }

    [Fact]
    public void IdlePlans_ResetWhenThePersistedStateEpochChanges_AndDisappearWhenTheAgentWorks()
    {
        var agents = OfficeTestSupport.CreateAgents(4, AgentState.Idle);
        var before = OfficeFloor.BuildIdlePlans(agents);

        var bumped = agents
            .Select(agent => agent with { StateChangedAt = agent.StateChangedAt!.Value.AddSeconds(9) })
            .ToList();
        var after = OfficeFloor.BuildIdlePlans(bumped);

        foreach (var agent in agents)
        {
            Assert.NotEqual(before[agent.Id].Seed, after[agent.Id].Seed);
            Assert.NotEqual(before[agent.Id].EpochMilliseconds, after[agent.Id].EpochMilliseconds);
            Assert.NotEqual(
                string.Join(",", before[agent.Id].Slots.Select(slot => slot.Id)),
                string.Join(",", after[agent.Id].Slots.Select(slot => slot.Id)));
        }

        var working = bumped
            .Select(agent => agent with { State = AgentState.Working, CurrentTask = "Persisted task" })
            .ToList();
        var desks = OfficeFloor.BuildDesks(working);

        Assert.All(desks, desk =>
        {
            Assert.True(desk.AtDesk);
            Assert.Null(desk.Idle);
            Assert.Equal("working", desk.Pose);
        });
    }

    [Fact]
    public void SingleIdleAgent_GetsSoloActivitiesAndNeverTableTennis()
    {
        var plan = Assert.Single(OfficeFloor.BuildIdlePlans(
            OfficeTestSupport.CreateAgents(1, AgentState.Idle))).Value;
        var ids = plan.Slots.Select(slot => slot.Id).ToList();

        Assert.Contains("coffee", ids);
        Assert.Contains("lounge", ids);
        Assert.Contains("fridge", ids);
        Assert.Contains("waterCooler", ids);
        Assert.Contains("windowGaze", ids);
        Assert.DoesNotContain("tableTennis", ids);
        Assert.Null(plan.PartnerAgentId);
    }

    [Fact]
    public void IdleAgents_ArePairedForTableTennisOnlyWhenASecondIdleAgentExists()
    {
        var two = OfficeFloor.BuildIdlePlans(OfficeTestSupport.CreateAgents(2, AgentState.Idle));
        Assert.Equal(2, two.Count);

        var keys = two.Keys.ToList();
        var firstId = keys[0];
        var first = two[firstId];
        var partnerId = Assert.IsType<Guid>(first.PartnerAgentId);
        var second = two[partnerId];

        Assert.NotEqual(firstId, partnerId);
        Assert.Equal(firstId, second.PartnerAgentId);

        var firstTennis = IndexOf(first, "tableTennis");
        var secondTennis = IndexOf(second, "tableTennis");
        Assert.True(firstTennis >= 0);
        Assert.Equal(firstTennis, secondTennis);

        foreach (var plan in new[] { first, second })
        {
            Assert.Contains("coffee", plan.Slots.Select(slot => slot.Id));
            Assert.Contains("lounge", plan.Slots.Select(slot => slot.Id));
            Assert.Contains("fridge", plan.Slots.Select(slot => slot.Id));
            Assert.Contains("waterCooler", plan.Slots.Select(slot => slot.Id));
            Assert.Contains("windowGaze", plan.Slots.Select(slot => slot.Id));
        }

        var five = OfficeFloor.BuildIdlePlans(OfficeTestSupport.CreateAgents(5, AgentState.Idle));
        Assert.Equal(5, five.Count);
        Assert.Equal(4, five.Values.Count(plan => plan.PartnerAgentId is not null));
        Assert.Single(five.Values, plan => plan.PartnerAgentId is null);
        Assert.Single(five.Values, plan => plan.PartnerAgentId is null && IndexOf(plan, "tableTennis") < 0);
    }

    [Fact]
    public void NonIdleAgents_StayAtTheirDeskAndUseOnlyThePersistedState()
    {
        var states = new[]
        {
            AgentState.Working,
            AgentState.Thinking,
            AgentState.WaitingForApproval,
            AgentState.Error,
            AgentState.Done,
            AgentState.Idle
        };
        var agents = OfficeTestSupport.CreateAgents(states.Length, AgentState.Working)
            .Select((agent, index) => agent with
            {
                State = states[index],
                CurrentTask = states[index] == AgentState.Idle ? null : $"Persisted task {index + 1}"
            })
            .ToList();

        var desks = OfficeFloor.BuildDesks(agents);

        Assert.Equal(agents.Count, desks.Count);
        Assert.All(desks, desk =>
        {
            var agent = agents.Single(candidate => candidate.Id == desk.AgentId);
            Assert.Equal(agent.State, desk.State);
            Assert.Equal(agent.CurrentTask, desk.Task);
            Assert.Equal(agent.Name, desk.Name);
            Assert.Equal(agent.Role, desk.Role);

            if (agent.State == AgentState.Idle)
            {
                Assert.False(desk.AtDesk);
                Assert.Equal("idle", desk.Pose);
                Assert.NotNull(desk.Idle);
            }
            else
            {
                Assert.True(desk.AtDesk);
                Assert.NotEqual("idle", desk.Pose);
                Assert.Null(desk.Idle);
            }
        });

        Assert.Equal("working", desks.Single(desk => desk.State == AgentState.Working).Pose);
        Assert.Equal("thinking", desks.Single(desk => desk.State == AgentState.Thinking).Pose);
        Assert.Equal("waiting", desks.Single(desk => desk.State == AgentState.WaitingForApproval).Pose);
        Assert.Equal("error", desks.Single(desk => desk.State == AgentState.Error).Pose);
        Assert.Equal("done", desks.Single(desk => desk.State == AgentState.Done).Pose);
    }

    [Fact]
    public async Task IdleAgents_DoNotAddTaskRunOrMeetingStateToThePayload()
    {
        var agents = OfficeTestSupport.CreateAgents(4, AgentState.Idle);
        var snapshot = OfficeTestSupport.CreateSnapshot(agents: agents);

        await using var host = await PixelOfficeHost.StartAsync(
            snapshot,
            OfficeTestSupport.Now,
            "live",
            selectedAgentId: null);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        var payload = OfficeTestSupport.Parse(Assert.Single(host.Js.Module.CallsFor("init")).Args?[1]);
        Assert.False(payload.TryGetProperty("runs", out _));
        Assert.False(payload.TryGetProperty("meetings", out _));

        foreach (var desk in payload.GetProperty("desks").EnumerateArray())
        {
            Assert.Equal(JsonValueKind.Null, desk.GetProperty("task").ValueKind);
            Assert.Equal(JsonValueKind.Object, desk.GetProperty("idle").ValueKind);
            Assert.False(desk.TryGetProperty("run", out _));
        }
    }

    [Fact]
    public async Task MeetingRoom_IsExplicitlyLabelledAsDecoration()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();

        await using var host = await PixelOfficeHost.StartAsync(
            snapshot,
            OfficeTestSupport.Now,
            "live",
            snapshot.Agents[0].Id);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        var payload = OfficeTestSupport.Parse(Assert.Single(host.Js.Module.CallsFor("init")).Args?[1]);
        var meeting = payload.GetProperty("meeting");
        Assert.Equal("MEETING", meeting.GetProperty("label").GetString());
        Assert.True(meeting.GetProperty("decoration").GetBoolean());
        Assert.Contains("Decoration", meeting.GetProperty("note").GetString());

        Assert.Contains("data-testid=\"office-meeting-decoration\"", host.Html);
        Assert.Contains("data-testid=\"office-room-legend\"", host.Html);
        Assert.Contains("Rooms are decoration. Coordination happens in tasks and review.", host.Html);
    }

    [Fact]
    public async Task Roster_RendersTheFullNameAndRoleForEveryDesk()
    {
        var agents = OfficeTestSupport.CreateAgents(12, AgentState.Idle);
        var snapshot = OfficeTestSupport.CreateSnapshot(agents: agents);

        await using var host = await PixelOfficeHost.StartAsync(
            snapshot,
            OfficeTestSupport.Now,
            "live",
            selectedAgentId: null);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        Assert.Contains("data-testid=\"office-floor-roster\"", host.Html);
        Assert.Equal(agents.Count, CountOccurrences(host.Html, "data-testid=\"office-desk\""));
        foreach (var agent in agents)
        {
            Assert.Contains($"data-agent-id=\"{agent.Id}\"", host.Html);
            Assert.Contains(agent.Name, host.Html);
            Assert.Contains(agent.Role, host.Html);
        }
    }

    [Fact]
    public async Task RosterAndMeetingLegend_FollowTheUiCulture()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();

        var czech = System.Net.WebUtility.HtmlDecode(await RenderOfficeHtmlAsync(snapshot, "cs"));
        Assert.Contains("Káva v kuchyni", czech);
        Assert.Contains("Noviny v odpočívárně", czech);
        Assert.Contains("Návštěva lednice", czech);
        Assert.Contains("Přestávka u vody", czech);
        Assert.Contains("Pohled z okna", czech);
        Assert.Contains("SCHŮZKA — místnost:", czech);
        Assert.DoesNotContain("Coffee in the kitchen", czech);
        Assert.DoesNotContain("Newspaper in the lounge", czech);
        Assert.DoesNotContain(" room:", czech);

        var english = System.Net.WebUtility.HtmlDecode(await RenderOfficeHtmlAsync(snapshot, "en"));
        Assert.Contains("Coffee in the kitchen", english);
        Assert.Contains("Newspaper in the lounge", english);
        Assert.Contains("MEETING room:", english);
        Assert.DoesNotContain("Káva v kuchyni", english);
    }

    private static async Task<string> RenderOfficeHtmlAsync(DashboardSnapshot snapshot, string cultureName)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var culture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;

            var services = new ServiceCollection();
            OfficeTestSupport.AddLoopServices(services);
            services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
            await using var provider = services.BuildServiceProvider();
            await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

            return await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var output = await renderer.RenderComponentAsync<PixelOfficeView>(
                    ParameterView.FromDictionary(new Dictionary<string, object?>
                    {
                        ["Snapshot"] = snapshot,
                        ["SnapshotAt"] = OfficeTestSupport.Now,
                        ["LiveState"] = "live",
                        ["SelectedAgentId"] = snapshot.Agents[0].Id
                    }));
                return output.ToHtmlString();
            });
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    private static int IndexOf(OfficeIdlePlan plan, string id) =>
        plan.Slots
            .Select((slot, index) => (slot, index))
            .Where(pair => pair.slot.Id == id)
            .Select(pair => pair.index)
            .DefaultIfEmpty(-1)
            .First();

    private sealed class PixelOfficeHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private EventCallback<Guid> _onSelectAgent;
        private ParameterView _parameters;

        private PixelOfficeHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            FakeJSRuntime js,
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

        public FakeJSRuntime Js { get; }

        public RenderedComponent<PixelOfficeView> View { get; }

        public string Html => _renderer.GetHtml(View.ComponentId);

        public static async Task<PixelOfficeHost> StartAsync(
            DashboardSnapshot snapshot,
            DateTimeOffset? snapshotAt,
            string liveState,
            Guid? selectedAgentId,
            EventCallback<Guid> onSelectAgent = default,
            FakeJSRuntime? js = null)
        {
            var services = new ServiceCollection();
            OfficeTestSupport.AddLoopServices(services);
            js ??= new FakeJSRuntime();
            services.AddSingleton<IJSRuntime>(js);

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = BuildParameters(
                snapshot,
                snapshotAt,
                liveState,
                selectedAgentId,
                onSelectAgent);

            var view = await renderer.RenderAsync<PixelOfficeView>(parameters);
            return new PixelOfficeHost(
                provider,
                renderer,
                js,
                parameters,
                onSelectAgent,
                view);
        }

        public async Task SetParametersAsync(
            DashboardSnapshot snapshot,
            DateTimeOffset? snapshotAt,
            string liveState,
            Guid? selectedAgentId)
        {
            Task nextRender = Task.CompletedTask;

            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                _parameters = BuildParameters(
                    snapshot,
                    snapshotAt,
                    liveState,
                    selectedAgentId,
                    _onSelectAgent);

                nextRender = _renderer.NextRenderAsync();
                await View.Component.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task WaitForAsync(Func<IReadOnlyList<JsCall>, bool> condition)
        {
            await BoundedWait.UntilAsync(
                () => condition(Js.Module.Calls),
                "the expected JS interop call");
        }

        private static ParameterView BuildParameters(
            DashboardSnapshot snapshot,
            DateTimeOffset? snapshotAt,
            string liveState,
            Guid? selectedAgentId,
            EventCallback<Guid> onSelectAgent) =>
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["SnapshotAt"] = snapshotAt,
                ["LiveState"] = liveState,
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
