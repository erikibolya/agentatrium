using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The temporary-boost dialog is a modal human surface: both modes and the live preview must be
/// reachable, Escape and a backdrop click must close it, and the shell must expose accessible names.
/// </summary>
public sealed class TemporaryBoostDialogAccessibilityTests
{
    [Fact]
    public async Task Dialog_RendersBothModesThePreviewAndAccessibleNames()
    {
        await using var provider = CreateProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var view = await renderer.RenderAsync<TemporaryBoostDialog>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                ["ProjectName"] = "AgentAtrium",
                ["Roles"] = new[] { Role() },
                ["Preview"] = Preview()
            }));

        var html = renderer.GetHtml(view.ComponentId);
        Assert.Contains("role=\"dialog\"", html);
        Assert.Contains("aria-modal=\"true\"", html);
        Assert.Contains("aria-labelledby=\"temporary-boost-title\"", html);
        Assert.Contains("aria-describedby=\"temporary-boost-description\"", html);
        Assert.Contains("tabindex=\"-1\"", html);
        Assert.Contains("data-testid=\"temporary-boost-dialog\"", html);
        Assert.Contains("data-testid=\"temporary-boost-mode-duration\"", html);
        Assert.Contains("data-testid=\"temporary-boost-mode-task-set\"", html);
        Assert.Contains("data-testid=\"temporary-boost-mode-auto\"", html);
        Assert.Contains("data-testid=\"temporary-boost-preview\"", html);
        Assert.Contains("data-testid=\"temporary-boost-extra-slots\"", html);
        Assert.Contains("data-testid=\"temporary-boost-worker-cap\"", html);
        Assert.Contains("data-testid=\"temporary-boost-estimate\"", html);
        Assert.Contains("aria-label=\"Close the temporary boost dialog\"", html);
        Assert.Contains("data-testid=\"temporary-boost-start\"", html);
        // Narrow layout: the dialog is a full-width sheet inside page padding with a bounded max
        // width, and its own scrollbar keeps the Start action reachable on a short viewport.
        Assert.Contains("w-full max-w-xl", html);
        Assert.Contains("max-h-[92vh]", html);
        Assert.Contains("overflow-y-auto", html);
        Assert.Contains("p-4", html);
    }

    [Fact]
    public async Task Dialog_EscapeClosesAndBackdropClickCloses()
    {
        await using var provider = CreateProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var closed = 0;
        var view = await renderer.RenderAsync<TemporaryBoostDialog>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                ["ProjectName"] = "AgentAtrium",
                ["Roles"] = new[] { Role() },
                ["OnClose"] = EventCallback.Factory.Create(this, () => closed++)
            }));

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            view.ComponentId,
            "data-testid",
            "temporary-boost-dialog",
            "onkeydown",
            new KeyboardEventArgs { Key = "Escape" }));

        Assert.Equal(1, closed);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            view.ComponentId,
            "data-testid",
            "temporary-boost-dialog",
            "onclick",
            new MouseEventArgs()));

        Assert.Equal(2, closed);
    }

    [Fact]
    public async Task Dialog_StopNeedsConfirmationAndEscapeCancelsTheConfirmationFirst()
    {
        await using var provider = CreateProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var stopped = 0;
        var closed = 0;
        var view = await renderer.RenderAsync<TemporaryBoostDialog>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                ["ProjectName"] = "AgentAtrium",
                ["Roles"] = new[] { Role() },
                ["ActiveBoost"] = new TemporaryBoostActiveStatus(
                    2,
                    DateTimeOffset.UtcNow.AddMinutes(30),
                    [],
                    Guid.NewGuid(),
                    AgentAtrium.Core.Domain.TemporaryBoostMode.Duration,
                    null,
                    [
                        new TemporaryBoostView(
                            Guid.NewGuid(),
                            Guid.NewGuid(),
                            AgentAtrium.Core.Domain.TemporaryBoostMode.Duration,
                            AgentAtrium.Core.Domain.TemporaryBoostStatus.Active,
                            2,
                            2,
                            null,
                            [],
                            0,
                            null,
                            DateTimeOffset.UtcNow.AddMinutes(30),
                            DateTimeOffset.UtcNow,
                            null,
                            null,
                            null,
                            true,
                            "human")
                    ]),
                ["OnStop"] = EventCallback.Factory.Create(this, () => stopped++),
                ["OnClose"] = EventCallback.Factory.Create(this, () => closed++)
            }));

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            view.ComponentId,
            "data-testid",
            "temporary-boost-stop",
            "onclick",
            new MouseEventArgs()));
        Assert.Contains("data-testid=\"temporary-boost-stop-confirm\"", renderer.GetHtml(view.ComponentId));
        Assert.Equal(0, stopped);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            view.ComponentId,
            "data-testid",
            "temporary-boost-dialog",
            "onkeydown",
            new KeyboardEventArgs { Key = "Escape" }));

        // Escape backs out of the confirmation instead of closing or stopping.
        Assert.Equal(0, stopped);
        Assert.Equal(0, closed);
        Assert.DoesNotContain("data-testid=\"temporary-boost-stop-confirm\"", renderer.GetHtml(view.ComponentId));

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            view.ComponentId,
            "data-testid",
            "temporary-boost-stop",
            "onclick",
            new MouseEventArgs()));
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            view.ComponentId,
            "data-testid",
            "temporary-boost-stop-confirm-button",
            "onclick",
            new MouseEventArgs()));

        Assert.Equal(1, stopped);
    }

    [Fact]
    public async Task Dialog_TrapsTabAndRestoresFocusToTheOpenerWhenItCloses()
    {
        var js = new FakeJSRuntime();
        var services = new ServiceCollection();
        services.AddSingleton<IJSRuntime>(js);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var closed = 0;
        var view = await renderer.RenderAsync<TemporaryBoostDialog>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                ["ProjectName"] = "AgentAtrium",
                ["Roles"] = new[] { Role() },
                ["OnClose"] = EventCallback.Factory.Create(this, () => closed++)
            }));

        // The modal arms its focus trap with the rendered dialog element, so Tab is handled in the
        // browser rather than leaking into the page behind the overlay.
        await BoundedWait.UntilAsync(
            () => js.Module.CallsFor("open").Count == 1,
            "the dialog to arm its focus trap");
        var open = js.Module.CallsFor("open")[0];
        Assert.NotNull(open.Args);
        Assert.Single(open.Args!);
        Assert.NotNull(open.Args![0]);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            view.ComponentId,
            "data-testid",
            "temporary-boost-dialog",
            "onkeydown",
            new KeyboardEventArgs { Key = "Escape" }));

        // Closing must release the trap and hand focus back to the Boost control that opened it
        // before the parent removes the dialog from the render tree.
        await BoundedWait.UntilAsync(
            () => js.Module.CallsFor("close").Count == 1,
            "the dialog to release its focus trap");
        Assert.Equal(1, closed);
    }

    private static ServiceProvider CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
        return services.BuildServiceProvider();
    }

    private static RoleSettingsView Role() =>
        new(Guid.NewGuid(), "Programmer", "build", "fake/fake-model", "prompt", "{}", 2);

    private static TemporaryBoostPreviewResult Preview() =>
        new(
            Error: null,
            Mode: AgentAtrium.Core.Domain.TemporaryBoostMode.Duration,
            RequestedAgents: 2,
            GrantedAgents: 2,
            ExtraSlots: 2,
            RoleMix: [new TemporaryBoostRole("Programmer", 2, Guid.NewGuid())],
            WorkerLaneCapacity: 8,
            WorkerSource: "worker worker-1",
            ReviewerReservedLanes: 1,
            WorkerAvailableSlots: 6,
            FairShareLimit: null,
            OtherReadyProjects: 0,
            PermanentAgents: 2,
            ActiveTemporaryAgents: 0,
            TaskIds: [],
            TaskSetSize: 0,
            RemainingTaskSetTasks: 0,
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(30),
            EstimatedMinutes: 30,
            EstimatedCostUsd: 1.25m,
            Warning: null);
}
