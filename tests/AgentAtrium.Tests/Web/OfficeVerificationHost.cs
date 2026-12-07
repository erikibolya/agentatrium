#pragma warning disable BL0006 // Test-only renderer walks the render tree directly.
using System.Text.Json;
using AgentAtrium.Web.Components.Office;
using AgentAtrium.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Drives the real <see cref="PixelOfficeView"/> for the independent office-layout verification.
/// It is deliberately additive to the existing office hosts: the same fake JS runtime, the same
/// bounded wait and the same real renderer, so a test reads the markup and the canvas payload the
/// browser would receive instead of calling a private helper.
/// </summary>
internal sealed class OfficeVerificationHost : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly ComponentTestRenderer _renderer;
    private readonly EventCallback<Guid> _onSelectAgent;
    private readonly EventCallback _onOpenBoardReview;
    private readonly EventCallback _onBackToBoard;
    private ParameterView _parameters;

    private OfficeVerificationHost(
        ServiceProvider provider,
        ComponentTestRenderer renderer,
        FakeJSRuntime js,
        ParameterView parameters,
        EventCallback<Guid> onSelectAgent,
        EventCallback onOpenBoardReview,
        EventCallback onBackToBoard,
        RenderedComponent<PixelOfficeView> view)
    {
        _provider = provider;
        _renderer = renderer;
        _parameters = parameters;
        _onSelectAgent = onSelectAgent;
        _onOpenBoardReview = onOpenBoardReview;
        _onBackToBoard = onBackToBoard;
        Js = js;
        View = view;
    }

    public FakeJSRuntime Js { get; }

    public RenderedComponent<PixelOfficeView> View { get; }

    public string Html => _renderer.GetHtml(View.ComponentId);

    public Dispatcher Dispatcher => _renderer.Dispatcher;

    public static async Task<OfficeVerificationHost> StartAsync(
        DashboardSnapshot snapshot,
        string liveState,
        DateTimeOffset? snapshotAt,
        Guid? selectedAgentId = null,
        EventCallback<Guid> onSelectAgent = default,
        EventCallback onOpenBoardReview = default,
        EventCallback onBackToBoard = default)
    {
        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        var js = new FakeJSRuntime();
        services.AddSingleton<IJSRuntime>(js);

        var provider = services.BuildServiceProvider();
        var renderer = new ComponentTestRenderer(provider);
        var parameters = BuildParameters(
            snapshot,
            liveState,
            snapshotAt,
            selectedAgentId,
            onSelectAgent,
            onOpenBoardReview,
            onBackToBoard);

        var view = await renderer.RenderAsync<PixelOfficeView>(parameters);
        return new OfficeVerificationHost(
            provider,
            renderer,
            js,
            parameters,
            onSelectAgent,
            onOpenBoardReview,
            onBackToBoard,
            view);
    }

    public async Task WaitForInitAsync() =>
        await BoundedWait.UntilAsync(
            () => Js.Module.Calls.Any(call => call.Identifier == "init"),
            "the office canvas init");

    public async Task UpdateAsync(
        DashboardSnapshot snapshot,
        string liveState,
        DateTimeOffset? snapshotAt,
        Guid? selectedAgentId = null)
    {
        Task nextRender = Task.CompletedTask;

        await _renderer.Dispatcher.InvokeAsync(async () =>
        {
            _parameters = BuildParameters(
                snapshot,
                liveState,
                snapshotAt,
                selectedAgentId,
                _onSelectAgent,
                _onOpenBoardReview,
                _onBackToBoard);
            nextRender = _renderer.NextRenderAsync();
            await View.Component.SetParametersAsync(_parameters);
        });

        await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
    }

    public async Task WaitForUpdateAsync(int count = 1) =>
        await BoundedWait.UntilAsync(
            () => Js.Module.Calls.Count(call => call.Identifier == "update") >= count,
            $"the office canvas update #{count}");

    public JsonElement InitPayload() =>
        OfficeTestSupport.Parse(Assert.Single(Js.Module.CallsFor("init")).Args?[1]);

    public JsonElement UpdatePayload(int index = 0) =>
        OfficeTestSupport.Parse(Assert.Single(Js.Module.CallsFor("update").Skip(index).Take(1)).Args?[0]);

    public async ValueTask DisposeAsync()
    {
        await _renderer.DisposeAsync();
        await _provider.DisposeAsync();
    }

    private static ParameterView BuildParameters(
        DashboardSnapshot snapshot,
        string liveState,
        DateTimeOffset? snapshotAt,
        Guid? selectedAgentId,
        EventCallback<Guid> onSelectAgent,
        EventCallback onOpenBoardReview,
        EventCallback onBackToBoard)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["Snapshot"] = snapshot,
            ["SnapshotAt"] = snapshotAt,
            ["LiveState"] = liveState,
            ["ProjectId"] = snapshot.ProjectId,
            ["SelectedAgentId"] = selectedAgentId,
            ["OnSelectAgent"] = onSelectAgent,
            ["OnBackToBoard"] = onBackToBoard
        };

        // The approval desk added this callback. Keep the helper usable against the pre-change
        // component so the regression fence can run on both sides of the delivery.
        if (typeof(PixelOfficeView).GetProperty("OnOpenBoardReview") is not null)
        {
            parameters["OnOpenBoardReview"] = onOpenBoardReview;
        }

        return ParameterView.FromDictionary(parameters);
    }
}
