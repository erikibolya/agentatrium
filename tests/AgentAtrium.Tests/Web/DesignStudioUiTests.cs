#pragma warning disable BL0006 // Test-only renderer walks the render tree directly.
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Preview-first Design Studio: one variant owns the stage through a tab strip, the preview width
/// is a concrete px value driven by presets, keyboard and pointer drag, fullscreen and open-window
/// use the sandboxed static preview, and the brief/comments/decision/live-preview panels live in
/// the overlaying inspector drawer. Missing artifacts show a fallback and a manager-only rebuild.
/// </summary>
public sealed class DesignStudioUiTests
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid TaskId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid StudyId = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid Actor = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task DS13_StudioRendersOneVariantThroughTabsWithPreviewFirstToolbarAndSandboxedFrame()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        await using var renderer = CreateStudioRenderer(service, canManage: true);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-studio-page\"", html);
        Assert.Contains("lg:h-dvh", html);
        Assert.DoesNotContain("max-w-[1650px]", html);
        Assert.Contains("data-fullscreen=\"none\"", html);
        Assert.Contains("data-inspector-open=\"false\"", html);
        Assert.Contains("data-preview-width=\"1280\"", html);
        Assert.Contains("data-viewport=\"desktop\"", html);
        Assert.Contains($"data-active-variant-id=\"{VariantId(0)}\"", html);

        // Exactly three tabs carry 1-based ordinals, names, status chips and ARIA tab wiring.
        Assert.Equal(3, CountOccurrences(html, "role=\"tab\""));
        Assert.DoesNotContain("data-testid=\"design-variant\"", html);
        Assert.Contains("data-testid=\"design-variant-tabs\"", html);
        Assert.Contains("role=\"tablist\"", html);
        Assert.Contains("aria-label=\"Design variants\"", html);
        Assert.Contains("overflow-x-auto", html);
        Assert.Contains("data-testid=\"design-variant-tab-0\"", html);
        Assert.Contains("data-testid=\"design-variant-tab-1\"", html);
        Assert.Contains("data-testid=\"design-variant-tab-2\"", html);
        Assert.Contains("data-testid=\"design-variant-tab-index-0\"", html);
        Assert.Contains(">Variant 1<", html);
        Assert.Contains(">Variant 2<", html);
        Assert.Contains(">Variant 3<", html);
        Assert.Contains("data-testid=\"design-variant-tab-name-0\"", html);
        Assert.Contains("Compact rail", html);
        Assert.Contains("Editorial grid", html);
        Assert.Contains("Soft cards", html);
        Assert.Contains("data-testid=\"design-variant-tab-status-0\"", html);
        Assert.Contains("data-variant-round=\"1\"", html);
        Assert.Contains("data-testid=\"design-variant-tab-0\"", html);
        Assert.Contains("id=\"design-variant-tab-0\"", html);
        Assert.Contains("aria-selected=\"true\"", html);
        Assert.Contains("aria-controls=\"design-variant-panel-0\"", html);
        Assert.Contains("data-selected-for-approval=\"false\"", html);

        // Only the active variant panel and its iframe are in the DOM.
        Assert.Equal(1, CountOccurrences(html, "data-testid=\"design-variant-panel\""));
        Assert.Equal(1, CountOccurrences(html, "data-testid=\"design-variant-preview\""));
        Assert.Equal(1, CountOccurrences(html, "<iframe"));
        Assert.Contains("id=\"design-variant-panel-0\"", html);
        Assert.Contains("role=\"tabpanel\"", html);
        Assert.Contains("aria-labelledby=\"design-variant-tab-0\"", html);
        Assert.Contains("data-testid=\"design-variant-rationale\"", html);
        Assert.Contains("Keeps the queue visible", html);
        Assert.Contains($"src=\"/api/designs/{StudyId}/variants/{VariantId(0)}/preview\"", html);
        Assert.Contains("title=\"Preview of Compact rail, round 1\"", html);
        Assert.Contains(" sandbox", html);
        Assert.DoesNotContain("allow-scripts", html);
        Assert.DoesNotContain("allow-same-origin", html);
        Assert.DoesNotContain("loading=\"lazy\"", html);

        // Toolbar: presets, invariant readout, resizer slider, fullscreen and open-window controls.
        Assert.Contains("data-testid=\"design-preview-toolbar\"", html);
        Assert.Contains("data-testid=\"design-viewport-controls\"", html);
        Assert.Contains("role=\"group\"", html);
        Assert.Contains("aria-label=\"Preview width\"", html);
        Assert.Contains("data-testid=\"design-viewport-phone\"", html);
        Assert.Contains("data-testid=\"design-viewport-tablet\"", html);
        Assert.Contains("data-testid=\"design-viewport-desktop\"", html);
        Assert.Contains("data-preset=\"desktop\"", html);
        Assert.Contains("aria-pressed=\"true\"", html);
        Assert.Contains("title=\"390 px\"", html);
        Assert.Contains("id=\"design-preview-width\"", html);
        Assert.Contains("data-testid=\"design-preview-width\"", html);
        Assert.Contains("data-width=\"1280\"", html);
        Assert.Contains(">1280 px<", html);
        Assert.Contains("data-testid=\"design-resizer-hint\"", html);
        Assert.Contains("id=\"design-resizer-hint\"", html);
        Assert.Contains("data-testid=\"design-preview-resizer\"", html);
        Assert.Matches("data-testid=\"design-preview-resizer\"[^>]*data-preview-width=\"1280\"", html);
        Assert.Contains("role=\"slider\"", html);
        Assert.Contains("aria-orientation=\"horizontal\"", html);
        Assert.Contains("aria-valuemin=\"320\"", html);
        Assert.Contains("aria-valuemax=\"1920\"", html);
        Assert.Contains("aria-valuenow=\"1280\"", html);
        Assert.Contains("aria-valuetext=\"1280 px\"", html);
        Assert.Contains("aria-label=\"Preview width in pixels\"", html);
        Assert.Contains("aria-controls=\"design-preview-frame\"", html);
        Assert.Contains("aria-describedby=\"design-resizer-hint\"", html);
        Assert.Contains("width:1280px;height:100%", html);
        Assert.Contains("data-testid=\"design-preview-fullscreen\"", html);
        Assert.Contains("data-fullscreen-mode=\"none\"", html);
        Assert.Contains("aria-label=\"Enter full screen for Compact rail\"", html);
        Assert.Contains("data-testid=\"design-preview-open-window\"", html);
        Assert.Contains($"href=\"/api/designs/{StudyId}/variants/{VariantId(0)}/preview\"", html);
        Assert.Contains("target=\"_blank\"", html);
        Assert.Contains("rel=\"noopener noreferrer\"", html);
        Assert.Contains("aria-label=\"Open Compact rail in a new window\"", html);
        Assert.Contains(">Open in new window<", html);

        // The inspector is closed by default and no secondary panel is in the main column.
        Assert.Contains("data-testid=\"design-inspector-toggle\"", html);
        Assert.Contains("aria-expanded=\"false\"", html);
        Assert.Contains("aria-controls=\"design-inspector\"", html);
        Assert.DoesNotContain("data-testid=\"design-inspector\"", html);
        Assert.DoesNotContain("data-testid=\"design-panel-brief\"", html);
        Assert.DoesNotContain("data-testid=\"design-decision-section\"", html);
        Assert.DoesNotContain("data-testid=\"design-brief-section\"", html);
        Assert.DoesNotContain("data-testid=\"design-comment-input\"", html);
        Assert.Contains("data-testid=\"design-studio-header\"", html);
        Assert.Contains("data-testid=\"design-studio-round\"", html);
        Assert.Contains("Round 1 of 3", html);
        Assert.Contains("data-testid=\"design-studio-variant-count\"", html);

        // Switching tabs changes the single panel/iframe without touching selection or the server.
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-variant-tab-1"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Equal(1, CountOccurrences(html, "data-testid=\"design-variant-panel\""));
        Assert.Equal(1, CountOccurrences(html, "<iframe"));
        Assert.Contains("id=\"design-variant-panel-1\"", html);
        Assert.Contains($"data-variant-id=\"{VariantId(1)}\"", html);
        Assert.Contains($"src=\"/api/designs/{StudyId}/variants/{VariantId(1)}/preview\"", html);
        Assert.Contains("Editorial grid", html);
        Assert.Equal(1, service.StudioCalls);
        Assert.Null(page.Component.Studio!.Study.SelectedVariantId);

        // Keyboard navigation follows the WAI-ARIA tabs pattern with wrap-around and Home/End.
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId, "data-testid", "design-variant-tabs", "onkeydown",
            new KeyboardEventArgs { Key = "ArrowRight" }));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("id=\"design-variant-panel-2\"", html);
        Assert.Contains("data-testid=\"design-variant-tab-2\"", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId, "data-testid", "design-variant-tabs", "onkeydown",
            new KeyboardEventArgs { Key = "ArrowRight" }));
        Assert.Contains("id=\"design-variant-panel-0\"", renderer.GetHtml(page.ComponentId));

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId, "data-testid", "design-variant-tabs", "onkeydown",
            new KeyboardEventArgs { Key = "ArrowLeft" }));
        Assert.Contains("id=\"design-variant-panel-2\"", renderer.GetHtml(page.ComponentId));

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId, "data-testid", "design-variant-tabs", "onkeydown",
            new KeyboardEventArgs { Key = "Home" }));
        Assert.Contains("id=\"design-variant-panel-0\"", renderer.GetHtml(page.ComponentId));

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId, "data-testid", "design-variant-tabs", "onkeydown",
            new KeyboardEventArgs { Key = "End" }));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("id=\"design-variant-panel-2\"", html);
        Assert.Matches("data-testid=\"design-variant-tab-2\"[^>]*aria-selected=\"true\"", html);
    }

    [Fact]
    public async Task DS13_DesignListShowsStatusRoundVariantCountOwnerAndNextAction()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        service.ListItems =
        [
            new DesignListItem(
                StudyId,
                TaskId,
                ProjectId,
                "Compact board study",
                DesignStudyStatus.Review,
                1,
                3,
                3,
                3,
                "Ada Admin",
                null,
                Now)
        ];
        var services = Services(service, canManage: true);
        await using var renderer = new ComponentTestRenderer(services);
        var page = await renderer.RenderAsync<DesignListPage>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                [nameof(DesignListPage.Project)] = ProjectId
            }));

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-list-page\"", html);
        Assert.Contains("data-testid=\"design-list-item\"", html);
        Assert.Contains($"href=\"/designs/{StudyId}\"", html);
        Assert.Contains("data-design-status=\"Review\"", html);
        Assert.Contains("Round 1 of 3", html);
        Assert.Contains("3/3 variants", html);
        Assert.Contains("Ada Admin", html);
        Assert.Contains("Review the variants", html);

        Assert.Contains("data-testid=\"design-metrics\"", html);
        Assert.Contains("data-testid=\"design-metric-approved\"", html);
        Assert.Contains("data-testid=\"design-metric-cycle\"", html);
        Assert.Contains("12.5 h", html);
        Assert.Contains("data-testid=\"design-metric-rounds\"", html);
        Assert.Contains("data-testid=\"design-metric-cost\"", html);
        Assert.Contains("1.25", html);
        Assert.Contains("data-testid=\"design-metric-previews\"", html);
    }

    [Fact]
    public async Task DS13_SelectionStaysOnItsVariantWhileTabsSwitchAndApprovedStudyDefaultsToSelectedVariant()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        await using var renderer = CreateStudioRenderer(service, canManage: true);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());
        await OpenInspectorPanelAsync(renderer, page.ComponentId, "decision");

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-select\"", html);
        Assert.Contains("data-variant-id=\"" + VariantId(0) + "\"", html);
        Assert.Matches("data-testid=\"design-approve\"[^>]*\\sdisabled[\\s>]", html);
        Assert.Contains("data-testid=\"design-selected-variant-summary\"", html);
        Assert.Contains("No variant is selected for approval.", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-select"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Matches("data-testid=\"design-select\"[^>]*aria-pressed=\"true\"", html);
        Assert.DoesNotMatch("data-testid=\"design-approve\"[^>]*\\sdisabled[\\s>]", html);
        Assert.Contains("Selected for approval: Compact rail", html);

        // Viewing another tab keeps selection on variant 0; the marker and summary follow it.
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-variant-tab-1"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("id=\"design-variant-panel-1\"", html);
        Assert.Matches("data-testid=\"design-variant-tab-0\"[^>]*data-selected-for-approval=\"true\"", html);
        Assert.Matches("data-testid=\"design-variant-tab-1\"[^>]*data-selected-for-approval=\"false\"", html);
        Assert.Matches("data-testid=\"design-select\"[^>]*aria-pressed=\"false\"", html);
        Assert.Contains("Selected for approval: Compact rail", html);
        Assert.Contains("sr-only\">Selected for approval<", html);

        // Approving acts on the selected variant, not the merely viewed tab.
        await OpenOrCloseDecisionAsync(renderer, page.ComponentId);
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-approve"));
        Assert.Equal(1, service.ApproveCalls);
        Assert.Equal(VariantId(0), service.LastApprovedVariantId);
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-design-status=\"Approved\"", html);
        Assert.DoesNotContain("data-testid=\"design-select\"", html);
        Assert.Matches("data-testid=\"design-variant-tab-0\"[^>]*data-approved=\"true\"", html);
        Assert.Contains("data-testid=\"design-approved-variant-badge\"", html);
        Assert.Contains("A variant was approved", html);
    }

    [Fact]
    public async Task DS13_ApprovedStudyOpensOnPersistedSelectedVariantWithBadgeAndNoSelect()
    {
        var studio = Studio(DesignStudyStatus.Approved) with
        {
            Study = Studio(DesignStudyStatus.Approved).Study with
            {
                SelectedVariantId = VariantId(1),
                SelectedVariantHash = "hash-1"
            }
        };
        var service = new FakeDesignService(studio);
        await using var renderer = CreateStudioRenderer(service, canManage: true);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("id=\"design-variant-panel-1\"", html);
        Assert.Contains("id=\"design-variant-tab-1\"", html);
        Assert.Matches("data-testid=\"design-variant-tab-1\"[^>]*aria-selected=\"true\"", html);
        Assert.Matches("data-testid=\"design-variant-tab-1\"[^>]*data-approved=\"true\"", html);
        Assert.Contains("data-testid=\"design-approved-variant-badge\"", html);
        Assert.DoesNotContain("data-testid=\"design-select\"", html);
        Assert.Contains("data-testid=\"design-preview-open-window\"", html);
    }

    [Fact]
    public async Task DS13_ViewportPresetsAndResizerKeyboardChangeFrameWidthReadoutAndPresetState()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        await using var renderer = CreateStudioRenderer(service, canManage: true);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("width:1280px;height:100%", html);
        Assert.Contains("data-viewport=\"desktop\"", html);

        // Preset buttons set concrete widths and pressed state.
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-viewport-phone"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("width:390px;height:100%", html);
        Assert.Contains("data-preview-width=\"390\"", html);
        Assert.Contains("data-viewport=\"phone\"", html);
        Assert.Contains("data-preset=\"phone\"", html);
        Assert.Contains(">390 px<", html);
        Assert.Matches("data-testid=\"design-viewport-phone\"[^>]*aria-pressed=\"true\"", html);
        Assert.Matches("data-testid=\"design-viewport-desktop\"[^>]*aria-pressed=\"false\"", html);
        Assert.Matches("data-testid=\"design-preview-resizer\"[^>]*aria-valuenow=\"390\"", html);
        Assert.Matches("data-testid=\"design-preview-resizer\"[^>]*data-preview-width=\"390\"", html);
        Assert.Contains("aria-valuetext=\"390 px\"", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-viewport-tablet"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("width:820px;height:100%", html);
        Assert.Contains("data-viewport=\"tablet\"", html);
        Assert.Contains(">820 px<", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-viewport-desktop"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("width:1280px;height:100%", html);
        Assert.Contains(">1280 px<", html);

        // Arrow keys: ±10, Shift+Arrow ±1, PageUp/Down ±100, Home/End bounds, clamped.
        await PressResizerAsync(renderer, page.ComponentId, "ArrowRight");
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains(">1290 px<", html);
        Assert.Contains("width:1290px;height:100%", html);
        Assert.Contains("data-viewport=\"custom\"", html);
        Assert.Matches("data-testid=\"design-preview-resizer\"[^>]*aria-valuenow=\"1290\"", html);
        Assert.Matches("data-testid=\"design-preview-resizer\"[^>]*data-preview-width=\"1290\"", html);
        Assert.DoesNotContain("aria-pressed=\"true\"", html);

        await PressResizerAsync(renderer, page.ComponentId, "ArrowRight", shift: true);
        Assert.Contains(">1291 px<", renderer.GetHtml(page.ComponentId));
        await PressResizerAsync(renderer, page.ComponentId, "ArrowLeft", shift: true);
        Assert.Contains(">1290 px<", renderer.GetHtml(page.ComponentId));
        await PressResizerAsync(renderer, page.ComponentId, "ArrowLeft");
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains(">1280 px<", html);
        Assert.Matches("data-testid=\"design-viewport-desktop\"[^>]*aria-pressed=\"true\"", html);

        await PressResizerAsync(renderer, page.ComponentId, "PageUp");
        Assert.Contains(">1380 px<", renderer.GetHtml(page.ComponentId));
        await PressResizerAsync(renderer, page.ComponentId, "PageDown");
        Assert.Contains(">1280 px<", renderer.GetHtml(page.ComponentId));
        await PressResizerAsync(renderer, page.ComponentId, "Home");
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains(">320 px<", html);
        Assert.Contains("aria-valuenow=\"320\"", html);
        Assert.Contains("aria-valuetext=\"320 px\"", html);

        await PressResizerAsync(renderer, page.ComponentId, "ArrowLeft");
        Assert.Contains(">320 px<", renderer.GetHtml(page.ComponentId));
        await PressResizerAsync(renderer, page.ComponentId, "PageDown");
        Assert.Contains(">320 px<", renderer.GetHtml(page.ComponentId));

        await PressResizerAsync(renderer, page.ComponentId, "End");
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains(">1920 px<", html);
        Assert.Contains("aria-valuenow=\"1920\"", html);
        Assert.Contains("width:1920px;height:100%", html);

        await PressResizerAsync(renderer, page.ComponentId, "ArrowRight");
        Assert.Contains(">1920 px<", renderer.GetHtml(page.ComponentId));
        await PressResizerAsync(renderer, page.ComponentId, "ArrowLeft", shift: true);
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains(">1919 px<", html);

        // Pointer drag commits the clamped width through the JS invokable.
        await renderer.Dispatcher.InvokeAsync(() => page.Component.OnPreviewResizerCommittedAsync(820));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains(">820 px<", html);
        Assert.Contains("width:820px;height:100%", html);
        Assert.Matches("data-testid=\"design-viewport-tablet\"[^>]*aria-pressed=\"true\"", html);
        Assert.Matches("data-testid=\"design-preview-resizer\"[^>]*data-preview-width=\"820\"", html);
    }

    [Fact]
    public async Task DS13_FullscreenFallsBackToOverlayPreservesWidthAndClosesWithEscapeOrButton()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        var js = new FakeJSRuntime();
        await using var renderer = CreateStudioRenderer(service, canManage: true, js: js);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-viewport-tablet"));

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-preview-fullscreen"));
        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-fullscreen=\"overlay\"", html);
        Assert.Contains("data-testid=\"design-fullscreen-preview\"", html);
        Assert.Contains("role=\"dialog\"", html);
        Assert.Contains("aria-modal=\"true\"", html);
        Assert.Contains("aria-labelledby=\"design-fullscreen-title\"", html);
        Assert.Contains("data-testid=\"design-fullscreen-bar\"", html);
        Assert.Contains("data-testid=\"design-fullscreen-title\"", html);
        Assert.Contains("id=\"design-fullscreen-title\"", html);
        Assert.Contains("Full-screen preview of Compact rail", html);
        Assert.Contains("data-testid=\"design-fullscreen-width\"", html);
        Assert.Contains(">820 px<", html);
        Assert.Contains("data-testid=\"design-fullscreen-close\"", html);
        Assert.Contains("autofocus", html);
        Assert.Contains(">Exit full screen<", html);
        Assert.Equal(1, CountOccurrences(html, "<iframe"));
        Assert.Contains(" sandbox", html);
        Assert.Contains($"src=\"/api/designs/{StudyId}/variants/{VariantId(0)}/preview\"", html);
        Assert.Contains("width:820px;height:100%", html);
        Assert.DoesNotContain("data-testid=\"design-variant-tabs\"", html);
        Assert.DoesNotContain("data-testid=\"design-preview-toolbar\"", html);
        Assert.DoesNotContain("data-testid=\"design-inspector-toggle\"", html);
        Assert.DoesNotContain("data-testid=\"design-preview-resizer\"", html);

        // Escape exits and keeps the selected width.
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId, "data-testid", "design-fullscreen-preview", "onkeydown",
            new KeyboardEventArgs { Key = "Escape" }));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-fullscreen=\"none\"", html);
        Assert.DoesNotContain("data-testid=\"design-fullscreen-preview\"", html);
        Assert.Contains("data-testid=\"design-variant-tabs\"", html);
        Assert.Contains("data-testid=\"design-preview-toolbar\"", html);
        Assert.Contains("width:820px;height:100%", html);
        await WaitForFocusAsync(js, "design-preview-fullscreen");
        var focusCallsAfterEscape = js.Module.CallsFor("focusElement")
            .Count(call => (string?)call.Args![0] == "design-preview-fullscreen");

        // Re-enter and close with the explicit button.
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-preview-fullscreen"));
        Assert.Contains("data-testid=\"design-fullscreen-preview\"", renderer.GetHtml(page.ComponentId));
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-fullscreen-close"));
        Assert.DoesNotContain("data-testid=\"design-fullscreen-preview\"", renderer.GetHtml(page.ComponentId));
        Assert.Contains("data-fullscreen=\"none\"", renderer.GetHtml(page.ComponentId));
        await BoundedWait.UntilAsync(
            () => js.Module.CallsFor("focusElement")
                .Count(call => (string?)call.Args![0] == "design-preview-fullscreen") > focusCallsAfterEscape,
            "fullscreen close to return focus to the toggle");
    }

    [Fact]
    public async Task DS13_FullscreenNativeModeUsesStageDialogAndNativeExitInvokableReturnsToStudio()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        var js = new FakeJSRuntime();
        js.Module.Results["enterFullscreen"] = "native";
        await using var renderer = CreateStudioRenderer(service, canManage: true, js: js);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-preview-fullscreen"));
        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-fullscreen=\"native\"", html);
        Assert.Contains("data-testid=\"design-preview-stage\"", html);
        Assert.Contains("role=\"dialog\"", html);
        Assert.Contains("aria-labelledby=\"design-fullscreen-title\"", html);
        Assert.Contains("data-testid=\"design-fullscreen-bar\"", html);
        Assert.Contains("Full-screen preview of Compact rail", html);
        Assert.Contains("data-testid=\"design-fullscreen-close\"", html);
        Assert.Equal(1, CountOccurrences(html, "<iframe"));
        Assert.Contains(" sandbox", html);
        Assert.DoesNotContain("data-testid=\"design-variant-tabs\"", html);
        Assert.DoesNotContain("data-testid=\"design-preview-toolbar\"", html);
        Assert.Contains(js.Module.CallsFor("enterFullscreen"), call =>
            (string?)call.Args![0] == "design-preview-stage");

        await renderer.Dispatcher.InvokeAsync(() => page.Component.OnNativeFullscreenChangedAsync(false));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-fullscreen=\"none\"", html);
        Assert.Contains("data-testid=\"design-variant-tabs\"", html);
        Assert.Contains("data-testid=\"design-preview-toolbar\"", html);
        await WaitForFocusAsync(js, "design-preview-fullscreen");
    }

    [Fact]
    public async Task DS13_InspectorDrawerHasBriefCommentsDecisionAndLivePreviewTabsWithRovingState()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        var previews = new FakeDesignPreviewService { Enabled = true };
        var js = new FakeJSRuntime();
        await using var renderer = CreateStudioRenderer(service, canManage: true, previews, js: js);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());

        var html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotContain("data-testid=\"design-inspector\"", html);
        AriaExpanded(html, "design-inspector-toggle", "false");

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-inspector-toggle"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-inspector\"", html);
        Assert.Contains("id=\"design-inspector\"", html);
        Assert.Contains("role=\"dialog\"", html);
        Assert.Contains("aria-modal=\"true\"", html);
        Assert.Contains("aria-labelledby=\"design-inspector-title\"", html);
        Assert.Contains("data-testid=\"design-inspector-title\"", html);
        Assert.Contains(">Studio panels<", html);
        Assert.Contains("data-testid=\"design-inspector-close\"", html);
        Assert.Contains(">Close panels<", html);
        Assert.Contains("data-testid=\"design-inspector-scrim\"", html);
        AriaExpanded(html, "design-inspector-toggle", "true");
        Assert.Contains("lg:w-[380px]", html);
        Assert.Contains("rounded-t-2xl", html);
        Assert.Contains("data-testid=\"design-panel-tabs\"", html);
        Assert.Contains("role=\"tablist\"", html);
        Assert.Contains("data-testid=\"design-panel-tab-brief\"", html);
        Assert.Contains("data-testid=\"design-panel-tab-comments\"", html);
        Assert.Contains("data-testid=\"design-panel-tab-decision\"", html);
        Assert.Contains("data-testid=\"design-panel-tab-live-preview\"", html);
        Assert.Contains("data-testid=\"design-panel-brief\"", html);
        Assert.Contains("data-testid=\"design-panel-comments\"", html);
        Assert.Contains("data-testid=\"design-panel-decision\"", html);
        Assert.Contains("data-testid=\"design-panel-live-preview\"", html);
        Assert.Contains("data-testid=\"design-brief-panel\"", html);
        Assert.Contains("data-testid=\"design-brief-readonly\"", html);
        Assert.Contains("id=\"design-panel-brief\"", html);
        Assert.Contains("aria-labelledby=\"design-panel-tab-brief\"", html);
        Assert.Matches("data-testid=\"design-panel-brief\"[^>]*aria-labelledby", html);
        Assert.Contains("data-testid=\"design-panel-live-preview\"", html);
        // Inactive panels stay in the DOM with hidden.
        Assert.Matches("data-testid=\"design-panel-comments\"[^>]*hidden", html);
        Assert.Matches("data-testid=\"design-panel-decision\"[^>]*hidden", html);
        Assert.Matches("data-testid=\"design-panel-live-preview\"[^>]*hidden", html);
        Assert.DoesNotMatch("data-testid=\"design-panel-brief\"[^>]*hidden", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-panel-tab-comments"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Matches("data-testid=\"design-panel-brief\"[^>]*hidden", html);
        Assert.DoesNotMatch("data-testid=\"design-panel-comments\"[^>]*hidden", html);
        Assert.Contains("data-testid=\"design-variant-comments\"", html);
        Assert.Contains("data-testid=\"design-comment-scope\"", html);
        Assert.Contains("role=\"group\"", html);
        Assert.Contains("aria-label=\"Comment scope\"", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-panel-tab-decision"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotMatch("data-testid=\"design-panel-decision\"[^>]*hidden", html);
        Assert.Contains("data-testid=\"design-decision-section\"", html);
        Assert.Contains("data-testid=\"design-selected-variant-summary\"", html);
        Assert.Contains("data-testid=\"design-revision-note\"", html);
        Assert.Contains("data-testid=\"design-approve\"", html);
        Assert.Contains("data-testid=\"design-reject\"", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-panel-tab-live-preview"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotMatch("data-testid=\"design-panel-live-preview\"[^>]*hidden", html);
        Assert.Contains("data-testid=\"design-live-preview\"", html);

        // Panel tabs wrap with arrow keys across permitted tabs.
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId, "data-testid", "design-panel-tabs", "onkeydown",
            new KeyboardEventArgs { Key = "ArrowRight" }));
        html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotMatch("data-testid=\"design-panel-brief\"[^>]*hidden", html);
        Assert.Matches("data-testid=\"design-panel-tab-brief\"[^>]*aria-selected=\"true\"", html);

        // Escape closes the drawer and returns focus to the toggle after the exit render.
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId, "data-testid", "design-inspector", "onkeydown",
            new KeyboardEventArgs { Key = "Escape" }));
        html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotContain("data-testid=\"design-inspector\"", html);
        AriaExpanded(html, "design-inspector-toggle", "false");
        await WaitForFocusAsync(js, "design-inspector-toggle");
    }

    [Fact]
    public async Task DS13_MemberHasNoDecisionPanelAndNoSelectOrDecisionControls()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        var previews = new FakeDesignPreviewService { Enabled = true };
        await using var renderer = CreateStudioRenderer(service, canManage: false, previews);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-member-notice\"", html);
        Assert.Contains("Only a project administrator can approve, reject or request a revision", html);
        Assert.DoesNotContain("data-testid=\"design-select\"", html);
        Assert.DoesNotContain("data-testid=\"design-approve\"", html);
        Assert.DoesNotContain("data-testid=\"design-reject\"", html);
        Assert.DoesNotContain("data-testid=\"design-revision-submit\"", html);
        Assert.DoesNotContain("data-testid=\"design-decision-section\"", html);

        await OpenInspectorPanelAsync(renderer, page.ComponentId, "comments");
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-panel-tab-brief\"", html);
        Assert.Contains("data-testid=\"design-panel-tab-comments\"", html);
        Assert.Contains("data-testid=\"design-panel-tab-live-preview\"", html);
        Assert.DoesNotContain("data-testid=\"design-panel-tab-decision\"", html);
        Assert.DoesNotContain("data-testid=\"design-panel-decision\"", html);
        Assert.DoesNotContain("data-testid=\"design-decision-section\"", html);
        Assert.Contains("data-testid=\"design-variant-comment-input\"", html);
        Assert.Contains("data-testid=\"design-variant-comment-submit\"", html);
    }

    [Fact]
    public async Task DS14_CommentsPersistPerVariantAndStudyScopeWithDraftsAndValidation()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        await using var renderer = CreateStudioRenderer(service, canManage: true);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());
        await OpenInspectorPanelAsync(renderer, page.ComponentId, "comments");

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-comments-scope-variant\"", html);
        Assert.Contains("data-testid=\"design-comments-scope-study\"", html);
        Assert.Matches("data-testid=\"design-comments-scope-variant\"[^>]*aria-pressed=\"true\"", html);
        Assert.Contains("data-testid=\"design-variant-comments\"", html);
        Assert.Contains($"data-variant-id=\"{VariantId(0)}\"", html);
        Assert.Contains("data-testid=\"design-variant-comments-empty\"", html);
        Assert.DoesNotContain("data-testid=\"design-comments-section\"", html);
        Assert.DoesNotContain("data-testid=\"design-comment-input\"", html);

        // Drafts are keyed by variant id, and switching tabs shows the other variant's draft.
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId, "data-testid", "design-variant-comment-input", "onchange",
            new ChangeEventArgs { Value = "Keep the rail visible at 390 px." }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-variant-tab-1"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains($"data-variant-id=\"{VariantId(1)}\"", html);
        Assert.Contains("value=\"\"", html);
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId, "data-testid", "design-variant-comment-input", "onchange",
            new ChangeEventArgs { Value = "Editorial draft" }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-variant-tab-0"));
        Assert.Contains("value=\"Keep the rail visible at 390 px.\"", renderer.GetHtml(page.ComponentId));

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-variant-comment-submit"));
        Assert.Equal(1, service.CommentCalls);
        Assert.Equal(VariantId(0), service.LastCommentVariantId);
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-variant-comments-list\"", html);
        Assert.Contains("Keep the rail visible at 390 px.", html);
        Assert.Contains("data-testid=\"design-comment\"", html);
        Assert.Contains("data-comment-round=\"1\"", html);
        Assert.Contains("data-author-kind=\"Human\"", html);
        Assert.Contains("Comment saved.", html);

        // Study scope posts null variant id; blank input never calls the service.
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-comments-scope-study"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-comments-section\"", html);
        Assert.DoesNotContain("data-testid=\"design-variant-comments\"", html);
        Assert.DoesNotContain("data-testid=\"design-variant-comment-input\"", html);
        Assert.Contains("data-testid=\"design-comments-empty\"", html);
        Assert.Contains("data-testid=\"design-comment-input\"", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-comment-submit"));
        Assert.Equal(1, service.CommentCalls);
        Assert.Contains("Write a comment before saving it.", renderer.GetHtml(page.ComponentId));

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId, "data-testid", "design-comment-input", "onchange",
            new ChangeEventArgs { Value = "Align the queue rail with the stats." }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-comment-submit"));
        Assert.Equal(2, service.CommentCalls);
        Assert.Null(service.LastCommentVariantId);
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-comments-list\"", html);
        Assert.Contains("Align the queue rail with the stats.", html);

        // A fresh renderer over the same persisted service sees both stored comments.
        await using var reload = CreateStudioRenderer(service, canManage: true);
        var reloaded = await reload.RenderAsync<DesignStudioPage>(StudioParameters());
        await OpenInspectorPanelAsync(reload, reloaded.ComponentId, "comments");
        html = reload.GetHtml(reloaded.ComponentId);
        Assert.Contains("Keep the rail visible at 390 px.", html);
        Assert.Contains("Ada Admin · round 1", html);
        await reload.Dispatcher.InvokeAsync(() => reload.ClickAsync(reloaded.ComponentId, "design-comments-scope-study"));
        Assert.Contains("Align the queue rail with the stats.", reload.GetHtml(reloaded.ComponentId));
    }

    [Fact]
    public async Task DS14_RevisionRequiresANoteAndTheNoteStartsTheNextRound()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        await using var renderer = CreateStudioRenderer(service, canManage: true);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());
        await OpenInspectorPanelAsync(renderer, page.ComponentId, "decision");

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-revision-submit"));
        Assert.Equal(0, service.RevisionCalls);
        Assert.Contains("data-testid=\"design-studio-error\"", renderer.GetHtml(page.ComponentId));
        Assert.Contains("Write a revision note", renderer.GetHtml(page.ComponentId));
        Assert.Contains("data-round=\"1\"", renderer.GetHtml(page.ComponentId));

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId, "data-testid", "design-revision-note", "onchange",
            new ChangeEventArgs { Value = "Make the rail denser and keep the queue visible." }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-revision-submit"));

        Assert.Equal(1, service.RevisionCalls);
        Assert.Equal("Make the rail denser and keep the queue visible.", service.LastRevisionNote);
        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-round=\"2\"", html);
        Assert.Contains("data-design-status=\"RevisionRequested\"", html);
        Assert.Contains("Revision requested", html);
        // The next round has no variants yet: the empty state replaces tabs/toolbar/stage.
        Assert.Contains("data-testid=\"design-variants-empty\"", html);
        Assert.DoesNotContain("data-testid=\"design-variant-tabs\"", html);
        Assert.DoesNotContain("data-testid=\"design-preview-toolbar\"", html);
    }

    [Fact]
    public async Task DS14_RoundLimitDisablesRevisionAndExplainsWhy()
    {
        var limited = Studio(DesignStudyStatus.Review) with
        {
            Study = Studio(DesignStudyStatus.Review).Study with { Round = 3 }
        };
        var service = new FakeDesignService(limited);
        await using var renderer = CreateStudioRenderer(service, canManage: true);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());
        await OpenInspectorPanelAsync(renderer, page.ComponentId, "decision");

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-round-limit\"", html);
        Assert.Contains("Round limit reached", html);
        Assert.Matches("data-testid=\"design-revision-submit\"[^>]*\\sdisabled[\\s>]", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-revision-submit"));
        Assert.Equal(0, service.RevisionCalls);
        Assert.Contains("data-round=\"3\"", renderer.GetHtml(page.ComponentId));
    }

    [Fact]
    public async Task DS14_RejectConfirmAndCancel()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        await using var renderer = CreateStudioRenderer(service, canManage: true);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());
        await OpenInspectorPanelAsync(renderer, page.ComponentId, "decision");

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-reject"));
        Assert.Contains("data-testid=\"design-reject-panel\"", renderer.GetHtml(page.ComponentId));
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-reject-cancel"));
        Assert.DoesNotContain("data-testid=\"design-reject-panel\"", renderer.GetHtml(page.ComponentId));
        Assert.Equal(0, service.RejectCalls);

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-reject"));
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId, "data-testid", "design-reject-note", "onchange",
            new ChangeEventArgs { Value = "Not the right direction." }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-reject-confirm"));
        Assert.Equal(1, service.RejectCalls);
        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-design-status=\"Rejected\"", html);
        Assert.Contains("The study was rejected", html);
        Assert.DoesNotContain("data-testid=\"design-reject-panel\"", html);
    }

    [Fact]
    public async Task DS15_MemberSeesTheStudioAndCommentsButNoDecisionControls()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        await using var renderer = CreateStudioRenderer(service, canManage: false);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-studio-page\"", html);
        Assert.Contains("data-testid=\"design-variant-tab-0\"", html);
        Assert.Contains("data-testid=\"design-member-notice\"", html);
        Assert.DoesNotContain("data-testid=\"design-decision-section\"", html);
        Assert.DoesNotContain("data-testid=\"design-approve\"", html);
        Assert.DoesNotContain("data-testid=\"design-reject\"", html);
        Assert.DoesNotContain("data-testid=\"design-revision-submit\"", html);
        Assert.DoesNotContain("data-testid=\"design-select\"", html);

        await OpenInspectorPanelAsync(renderer, page.ComponentId, "comments");
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-variant-comment-input\"", html);
        Assert.Contains("data-testid=\"design-variant-comment-submit\"", html);
    }

    [Fact]
    public async Task DS16_BoardRowsLinkDesignTasksToTheStudioAndImplementationTasksBack()
    {
        var design = BuildTask(
            "Design the compact board",
            TaskKind.DesignStudy,
            StudyId,
            DesignStudyStatus.Review);
        var implementation = BuildTask(
            "Implement approved design",
            TaskKind.Implementation,
            StudyId,
            DesignStudyStatus.Approved);

        var designHtml = await RenderRowAsync(design);
        Assert.Contains("data-testid=\"design-studio-link\"", designHtml);
        Assert.Contains($"href=\"/designs/{StudyId}\"", designHtml);
        Assert.Contains(">Open studio<", designHtml);
        Assert.Contains("data-testid=\"design-task-badge\"", designHtml);

        var implementationHtml = await RenderRowAsync(implementation);
        Assert.Contains("data-testid=\"design-studio-link\"", implementationHtml);
        Assert.Contains($"href=\"/designs/{StudyId}\"", implementationHtml);
        Assert.Contains(">View design<", implementationHtml);
        Assert.Contains("data-testid=\"from-design-badge\"", implementationHtml);
    }

    [Fact]
    public async Task DS17_BriefIsEditableInDraftAndReadOnlyAfterApprovalInTheInspector()
    {
        var draft = new FakeDesignService(Studio(DesignStudyStatus.Draft));
        await using (var draftRenderer = CreateStudioRenderer(draft, canManage: true))
        {
            var page = await draftRenderer.RenderAsync<DesignStudioPage>(StudioParameters());
            await draftRenderer.Dispatcher.InvokeAsync(() => draftRenderer.ClickAsync(page.ComponentId, "design-inspector-toggle"));
            var html = draftRenderer.GetHtml(page.ComponentId);
            Assert.Contains("data-testid=\"design-panel-brief\"", html);
            Assert.DoesNotMatch("data-testid=\"design-panel-brief\"[^>]*hidden", html);
            Assert.Contains("data-testid=\"design-brief-input\"", html);
            Assert.Contains("data-testid=\"design-brief-save\"", html);
            Assert.Contains("data-testid=\"design-brief-approve\"", html);
            Assert.DoesNotContain("data-testid=\"design-brief-readonly\"", html);
        }

        var approved = new FakeDesignService(Studio(DesignStudyStatus.BriefApproved));
        await using (var approvedRenderer = CreateStudioRenderer(approved, canManage: true))
        {
            var page = await approvedRenderer.RenderAsync<DesignStudioPage>(StudioParameters());
            await approvedRenderer.Dispatcher.InvokeAsync(() => approvedRenderer.ClickAsync(page.ComponentId, "design-inspector-toggle"));
            var html = approvedRenderer.GetHtml(page.ComponentId);
            Assert.Contains("data-testid=\"design-brief-readonly\"", html);
            Assert.Contains("A denser board built from the real components.", html);
            Assert.Contains("data-testid=\"design-brief-readonly-notice\"", html);
            Assert.DoesNotContain("data-testid=\"design-brief-input\"", html);
            Assert.DoesNotContain("data-testid=\"design-brief-save\"", html);
            Assert.DoesNotContain("data-testid=\"design-brief-approve\"", html);
        }
    }

    [Fact]
    public async Task DS22_MissingPreviewArtifactShowsFallbackBusyRebuildAndMemberNotice()
    {
        var studio = Studio(DesignStudyStatus.Review);
        var missing = studio with
        {
            Variants =
            [
                Variant(0, "Compact rail", "Keeps the queue visible while the office gets more room.", previewAvailable: false),
                Variant(1, "Editorial grid", "A calmer hierarchy with the same persisted data."),
                Variant(2, "Soft cards", "Airy spacing around the board columns.")
            ]
        };
        var service = new FakeDesignService(missing);
        var recovery = new FakeDesignVariantRecoveryService(service);
        await using var renderer = CreateStudioRenderer(service, canManage: true, recovery: recovery);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-variant-preview\"", html);
        // The fallback shell must never stay wider than the stage viewport on narrow screens;
        // otherwise its centered title, body and Rebuild action are clipped off-screen.
        Assert.Contains("width:1280px;max-width:100%;height:100%;min-height:100%", html);
        Assert.Contains("data-testid=\"design-variant-preview-missing\"", html);
        Assert.Contains("data-missing-reason=\"missing_artifact\"", html);
        Assert.Contains("role=\"status\"", html);
        Assert.Contains("data-testid=\"design-preview-missing-title\"", html);
        Assert.Contains("Preview file is missing", html);
        Assert.Contains("data-testid=\"design-preview-missing-message\"", html);
        Assert.Contains("The rendered preview is not in the artifact store. The variant data is still available.", html);
        Assert.DoesNotContain("<iframe", html);
        Assert.DoesNotContain($"src=\"/api/designs/{StudyId}/variants/{VariantId(0)}/preview\"", html);
        Assert.DoesNotContain("data-testid=\"design-preview-fullscreen\"", html);
        Assert.DoesNotContain("data-testid=\"design-preview-open-window\"", html);
        Assert.DoesNotContain("data-testid=\"design-select\"", html);
        Assert.Contains("data-testid=\"design-preview-resizer\"", html);
        Assert.Contains("data-testid=\"design-preview-width\"", html);
        Assert.Contains("data-testid=\"design-viewport-phone\"", html);
        Assert.Contains("data-testid=\"design-variant-rebuild\"", html);
        Assert.Contains("data-rebuild-state=\"idle\"", html);
        Assert.Contains("aria-busy=\"false\"", html);
        Assert.Contains("aria-label=\"Rebuild preview for Compact rail\"", html);
        Assert.Contains(">Rebuild preview<", html);

        // The rebuild shows a busy state while the service is running, then restores the iframe.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recovery.Gate = gate;
        var click = renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-variant-rebuild"));
        await BoundedWait.UntilAsync(() => recovery.GateEntered.Task.IsCompleted, "recovery service entered");
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-rebuild-state=\"busy\"", html);
        Assert.Contains("aria-busy=\"true\"", html);
        Assert.Contains(">Rebuilding preview…<", html);
        Assert.Matches("data-testid=\"design-variant-rebuild\"[^>]*\\sdisabled[\\s>]", html);
        gate.SetResult();
        await click;

        Assert.Equal(1, recovery.Calls);
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("<iframe", html);
        Assert.Contains($"src=\"/api/designs/{StudyId}/variants/{VariantId(0)}/preview\"", html);
        Assert.Contains("Preview rebuilt.", html);
        Assert.DoesNotContain("data-testid=\"design-variant-preview-missing\"", html);
        Assert.Contains("data-testid=\"design-preview-fullscreen\"", html);

        // A failed rebuild re-enables the button and shows the localized failure, never a code.
        var failureService = new FakeDesignService(missing);
        var failureRecovery = new FakeDesignVariantRecoveryService(failureService)
        {
            Succeed = false,
            FailureError = DesignError.VariantRebuildFailed,
            FailureMessage = "variant_rebuild_failed"
        };
        await using var failureRenderer = CreateStudioRenderer(
            failureService, canManage: true, recovery: failureRecovery);
        var failurePage = await failureRenderer.RenderAsync<DesignStudioPage>(StudioParameters());
        await failureRenderer.Dispatcher.InvokeAsync(() => failureRenderer.ClickAsync(
            failurePage.ComponentId, "design-variant-rebuild"));
        html = failureRenderer.GetHtml(failurePage.ComponentId);
        Assert.Contains("data-testid=\"design-studio-error\"", html);
        Assert.Contains("The preview could not be rebuilt. Try again.", html);
        Assert.DoesNotContain("variant_rebuild_failed", html);
        Assert.Contains("data-rebuild-state=\"idle\"", html);
        Assert.DoesNotContain("src=\"/api/designs/", html);

        // A plain member sees a notice instead of the rebuild action.
        await using var memberRenderer = CreateStudioRenderer(
            new FakeDesignService(missing),
            canManage: false,
            recovery: new FakeDesignVariantRecoveryService());
        var memberPage = await memberRenderer.RenderAsync<DesignStudioPage>(StudioParameters());
        var memberHtml = memberRenderer.GetHtml(memberPage.ComponentId);
        Assert.Contains("data-testid=\"design-variant-preview-missing\"", memberHtml);
        Assert.Contains("data-missing-reason=\"missing_artifact\"", memberHtml);
        Assert.Contains("data-testid=\"design-variant-rebuild-member-notice\"", memberHtml);
        Assert.Contains("Only a project administrator can rebuild a missing preview.", memberHtml);
        Assert.DoesNotContain("data-testid=\"design-variant-rebuild\"", memberHtml);
        Assert.DoesNotContain("<iframe", memberHtml);
        Assert.DoesNotContain($"src=\"/api/designs/{StudyId}/variants/{VariantId(0)}/preview\"", memberHtml);
    }

    [Fact]
    public async Task DS22_NotRenderedVariantShowsUnavailableFallbackWithoutIframeOrRebuild()
    {
        var studio = Studio(DesignStudyStatus.Review);
        var notRendered = studio with
        {
            Variants =
            [
                Variant(0, "Compact rail", "Keeps the queue visible while the office gets more room.",
                    previewAvailable: false, status: DesignVariantStatus.Pending),
                Variant(1, "Editorial grid", "A calmer hierarchy with the same persisted data."),
                Variant(2, "Soft cards", "Airy spacing around the board columns.")
            ]
        };
        var service = new FakeDesignService(notRendered);
        await using var renderer = CreateStudioRenderer(service, canManage: true);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("width:1280px;max-width:100%;height:100%;min-height:100%", html);
        Assert.Contains("data-missing-reason=\"not_rendered\"", html);
        Assert.Contains("data-testid=\"design-preview-missing-title\"", html);
        Assert.Contains("This variant has not been rendered yet.", html);
        Assert.DoesNotContain("data-testid=\"design-preview-missing-message\"", html);
        Assert.DoesNotContain("data-testid=\"design-variant-rebuild\"", html);
        Assert.DoesNotContain("data-testid=\"design-variant-rebuild-member-notice\"", html);
        Assert.DoesNotContain("<iframe", html);
        Assert.DoesNotContain("data-testid=\"design-preview-fullscreen\"", html);
        Assert.DoesNotContain("data-testid=\"design-preview-open-window\"", html);
        Assert.Contains("data-testid=\"design-preview-resizer\"", html);
        Assert.Contains("data-testid=\"design-preview-width\"", html);
        Assert.Contains("data-testid=\"design-viewport-tablet\"", html);
    }

    [Fact]
    public async Task DS18_LivePreviewIsHiddenWhenDisabledAndShownOnlyInItsInspectorPanel()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));

        var disabled = new FakeDesignPreviewService { Enabled = false };
        await using (var renderer = CreateStudioRenderer(service, canManage: true, disabled))
        {
            var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());
            await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-inspector-toggle"));
            var html = renderer.GetHtml(page.ComponentId);
            Assert.DoesNotContain("data-testid=\"design-panel-tab-live-preview\"", html);
            Assert.DoesNotContain("data-testid=\"design-panel-live-preview\"", html);
            Assert.DoesNotContain("data-testid=\"design-live-preview\"", html);
            Assert.DoesNotContain("data-testid=\"design-live-preview-start\"", html);
        }

        var enabled = new FakeDesignPreviewService { Enabled = true };
        await using (var renderer = CreateStudioRenderer(service, canManage: true, enabled))
        {
            var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());
            await OpenInspectorPanelAsync(renderer, page.ComponentId, "live-preview");
            var html = renderer.GetHtml(page.ComponentId);
            Assert.Contains("data-testid=\"design-panel-live-preview\"", html);
            Assert.Contains("data-testid=\"design-live-preview\"", html);
            Assert.Contains("data-testid=\"design-live-preview-fallback\"", html);

            Assert.Matches("data-testid=\"design-live-preview-start\"[^>]*\\sdisabled[\\s>]", html);
            await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-select"));
            html = renderer.GetHtml(page.ComponentId);
            Assert.DoesNotMatch("data-testid=\"design-live-preview-start\"[^>]*\\sdisabled[\\s>]", html);

            await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-live-preview-start"));
            Assert.Equal(1, enabled.StartCalls);
            html = renderer.GetHtml(page.ComponentId);
            Assert.Contains("data-preview-status=\"Ready\"", html);
            Assert.Contains("data-testid=\"design-live-preview-open\"", html);
            Assert.Contains("token=signed", html);
            Assert.Contains("data-testid=\"design-live-preview-expiry\"", html);
            Assert.Contains("data-expires-at=", html);
            Assert.Contains("data-testid=\"design-live-preview-stop\"", html);

            await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-live-preview-stop"));
            Assert.Equal(1, enabled.StopCalls);
            html = renderer.GetHtml(page.ComponentId);
            Assert.Contains("data-preview-status=\"Stopped\"", html);
            Assert.Contains("data-testid=\"design-live-preview-fallback\"", html);
            Assert.DoesNotContain("data-testid=\"design-live-preview-stop\"", html);
        }
    }

    [Fact]
    public async Task DS18_MemberSeesTheLivePreviewButCannotStartOrStopIt()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        var previews = new FakeDesignPreviewService { Enabled = true };
        await using var renderer = CreateStudioRenderer(service, canManage: false, previews);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());
        await OpenInspectorPanelAsync(renderer, page.ComponentId, "live-preview");

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-live-preview\"", html);
        Assert.Contains("data-testid=\"design-live-preview-member-notice\"", html);
        Assert.DoesNotContain("data-testid=\"design-live-preview-start\"", html);
        Assert.DoesNotContain("data-testid=\"design-live-preview-stop\"", html);
    }

    [Fact]
    public async Task DS18_KnowledgeNoticeIsShownOnlyWhenTheProposalExistsAndReflectsItsStatus()
    {
        var approved = Studio(DesignStudyStatus.Approved);

        await using (var missing = CreateStudioRenderer(
            new FakeDesignService(approved with { KnowledgeProposalStatus = null }),
            canManage: true))
        {
            var page = await missing.RenderAsync<DesignStudioPage>(StudioParameters());
            Assert.DoesNotContain("data-testid=\"design-knowledge-proposal\"", missing.GetHtml(page.ComponentId));
        }

        await using (var proposed = CreateStudioRenderer(
            new FakeDesignService(approved with { KnowledgeProposalStatus = KnowledgeStatus.Proposed }),
            canManage: true))
        {
            var page = await proposed.RenderAsync<DesignStudioPage>(StudioParameters());
            var html = proposed.GetHtml(page.ComponentId);
            Assert.Contains("data-testid=\"design-knowledge-proposal\"", html);
            Assert.Contains("data-knowledge-status=\"Proposed\"", html);
            Assert.Contains("A human must approve it", html);
        }

        await using (var active = CreateStudioRenderer(
            new FakeDesignService(approved with { KnowledgeProposalStatus = KnowledgeStatus.Active }),
            canManage: true))
        {
            var page = await active.RenderAsync<DesignStudioPage>(StudioParameters());
            var html = active.GetHtml(page.ComponentId);
            Assert.Contains("data-knowledge-status=\"Active\"", html);
            Assert.Contains("active project knowledge", html);
            Assert.DoesNotContain("A human must approve it", html);
        }
    }

    [Fact]
    public async Task DS13_NewRendererResetsTransientTabWidthInspectorAndDraftState()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        await using (var first = CreateStudioRenderer(service, canManage: true))
        {
            var page = await first.RenderAsync<DesignStudioPage>(StudioParameters());
            await first.Dispatcher.InvokeAsync(() => first.ClickAsync(page.ComponentId, "design-variant-tab-1"));
            await first.Dispatcher.InvokeAsync(() => first.ClickAsync(page.ComponentId, "design-viewport-tablet"));
            await OpenInspectorPanelAsync(first, page.ComponentId, "comments");
            await first.Dispatcher.InvokeAsync(() => first.DispatchEventAsync(
                page.ComponentId, "data-testid", "design-variant-comment-input", "onchange",
                new ChangeEventArgs { Value = "Unsaved draft" }));
            var html = first.GetHtml(page.ComponentId);
            Assert.Contains("width:820px;height:100%", html);
            Assert.Contains("id=\"design-variant-panel-1\"", html);
            Assert.Contains("Unsaved draft", html);
        }

        await using var second = CreateStudioRenderer(service, canManage: true);
        var fresh = await second.RenderAsync<DesignStudioPage>(StudioParameters());
        var freshHtml = second.GetHtml(fresh.ComponentId);
        Assert.Contains("width:1280px;height:100%", freshHtml);
        Assert.Contains("id=\"design-variant-panel-0\"", freshHtml);
        Assert.DoesNotContain("data-testid=\"design-inspector\"", freshHtml);
        Assert.DoesNotContain("Unsaved draft", freshHtml);
        Assert.Contains("data-inspector-open=\"false\"", freshHtml);
        Assert.Contains("data-preview-width=\"1280\"", freshHtml);
    }

    [Fact]
    public async Task DS13_StudioUsesResponsivePreviewFirstClassesAndOverlayDrawerMarkup()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        await using var renderer = CreateStudioRenderer(service, canManage: true);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());
        var html = renderer.GetHtml(page.ComponentId);

        Assert.Contains("lg:h-dvh", html);
        Assert.Contains("min-h-dvh", html);
        Assert.Contains("md:h-dvh", html);
        Assert.DoesNotContain("max-w-[1650px]", html);
        Assert.Contains("data-testid=\"design-studio-workspace\"", html);
        Assert.Contains("flex min-h-0 flex-1 flex-col", html);
        Assert.Contains("design-preview-stage", html);
        Assert.Contains("relative", html);
        Assert.Contains("overflow-auto", html);
        Assert.Contains("scrollbar-thin", html);
        Assert.Contains("data-testid=\"design-variant-panel\"", html);
        Assert.Contains("class=\"flex min-h-0 flex-1 flex-col", html);
        Assert.Contains("h-[clamp(420px,68dvh,640px)]", html);
        Assert.Contains("line-clamp-2", html);
        Assert.Contains("shadow-[0_18px_60px_rgba(0,0,0,0.35)]", html);
        Assert.Contains("min-w-[180px]", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(page.ComponentId, "design-inspector-toggle"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"design-inspector-scrim\"", html);
        Assert.Contains("bg-black/50", html);
        Assert.Contains("lg:bg-transparent", html);
        Assert.Contains("fixed inset-x-0 bottom-0", html);
        Assert.Contains("max-h-[85dvh]", html);
        Assert.Contains("rounded-t-2xl", html);
        Assert.Contains("lg:inset-x-auto", html);
        Assert.Contains("lg:right-0", html);
        Assert.Contains("lg:top-16", html);
        Assert.Contains("lg:w-[380px]", html);
        Assert.Contains("lg:border-l", html);
    }

    [Fact]
    public async Task DS23_TabletAndPhoneLayoutKeepDefiniteStageAndFrameHeight()
    {
        var service = new FakeDesignService(Studio(DesignStudyStatus.Review));
        await using var renderer = CreateStudioRenderer(service, canManage: true);
        var page = await renderer.RenderAsync<DesignStudioPage>(StudioParameters());
        var html = renderer.GetHtml(page.ComponentId);

        // From md up the root is a fixed viewport column, so the flex-1 stage has a definite
        // height and the frame shell's height:100% resolves to the stage instead of collapsing
        // the iframe to its intrinsic 150 px at tablet widths (768-1023 px). Below md the stage
        // keeps the fixed clamp height and must not shrink (flex-none), so phone widths also get
        // a full-height preview instead of a flex-squashed 150 px iframe.
        Assert.Contains("md:h-dvh md:overflow-hidden", html);
        Assert.Contains("h-[clamp(420px,68dvh,640px)]", html);
        Assert.Contains("flex-none", html);
        Assert.Contains("md:h-auto md:min-h-[320px] md:flex-1 lg:min-h-0", html);
        Assert.Contains("width:1280px;height:100%;min-height:100%", html);
        // Available previews keep the requested preset width (the stage scrolls horizontally)
        // and never get the fallback's viewport clamp.
        Assert.DoesNotContain("max-width:100%", html);

        // The JS resizer, live readout, preset buttons and pending-focus targets are found by id.
        Assert.Contains("id=\"design-preview-width\"", html);
        Assert.Contains("id=\"design-viewport-phone\"", html);
        Assert.Contains("id=\"design-viewport-tablet\"", html);
        Assert.Contains("id=\"design-viewport-desktop\"", html);
        Assert.Contains("id=\"design-preview-fullscreen\"", html);
        Assert.Contains("id=\"design-inspector-toggle\"", html);
    }

    [Fact]
    public async Task DS13_LocalizationCatalogHasEnglishAndCzechStudioLayoutKeys()
    {
        var en = EnglishText.Instance.Design;
        var cs = CzechText.Instance.Design;

        Assert.Equal("Design variants", en.VariantTabsAria);
        Assert.Equal("Varianty designu", cs.VariantTabsAria);
        Assert.Equal("Variant {0}", en.VariantIndexLabel);
        Assert.Equal("Varianta {0}", cs.VariantIndexLabel);
        Assert.Equal("Phone", en.ViewportPhone);
        Assert.Equal("Telefon", cs.ViewportPhone);
        Assert.Equal("Preview width in pixels", en.ResizerAria);
        Assert.Equal("Šířka náhledu v pixelech", cs.ResizerAria);
        Assert.Contains("Shift+Arrow by 1 px", en.ResizerHint);
        Assert.Contains("Shift+šipka o 1 px", cs.ResizerHint);
        Assert.Equal("{0} px", en.PreviewWidthValue);
        Assert.Equal("{0} px", cs.PreviewWidthValue);
        Assert.Equal("Open in new window", en.OpenInNewWindow);
        Assert.Equal("Otevřít v novém okně", cs.OpenInNewWindow);
        Assert.Equal("Open {0} in a new window", en.OpenInNewWindowAria);
        Assert.Equal("Otevřít {0} v novém okně", cs.OpenInNewWindowAria);
        Assert.Equal("Enter full screen for {0}", en.EnterFullScreenAria);
        Assert.Equal("Zobrazit {0} na celou obrazovku", cs.EnterFullScreenAria);
        Assert.Equal("Exit full screen", en.ExitFullScreen);
        Assert.Equal("Ukončit celou obrazovku", cs.ExitFullScreen);
        Assert.Equal("Studio panels", en.StudioPanels);
        Assert.Equal("Panely studia", cs.StudioPanels);
        Assert.Equal("Close panels", en.ClosePanels);
        Assert.Equal("Zavřít panely", cs.ClosePanels);
        Assert.Equal("Comment scope", en.CommentScopeAria);
        Assert.Equal("Rozsah komentářů", cs.CommentScopeAria);
        Assert.Equal("This variant", en.CommentScopeVariant);
        Assert.Equal("Tato varianta", cs.CommentScopeVariant);
        Assert.Equal("Study", en.CommentScopeStudy);
        Assert.Equal("Studie", cs.CommentScopeStudy);
        Assert.Equal("Selected for approval: {0}", en.SelectedVariantLabel);
        Assert.Equal("Vybráno ke schválení: {0}", cs.SelectedVariantLabel);
        Assert.Equal("No variant is selected for approval.", en.NoVariantSelected);
        Assert.Equal("Žádná varianta není vybrána ke schválení.", cs.NoVariantSelected);
        Assert.Equal("Preview file is missing", en.PreviewMissingTitle);
        Assert.Equal("Soubor náhledu chybí", cs.PreviewMissingTitle);
        Assert.Equal("The rendered preview is not in the artifact store. The variant data is still available.", en.PreviewMissingBody);
        Assert.Equal("Vykreslený náhled není v úložišti artefaktů. Data varianty zůstávají dostupná.", cs.PreviewMissingBody);
        Assert.Equal("Rebuild preview", en.RebuildPreview);
        Assert.Equal("Znovu vykreslit náhled", cs.RebuildPreview);
        Assert.Equal("Rebuilding preview…", en.RebuildingPreview);
        Assert.Equal("Vykresluji náhled…", cs.RebuildingPreview);
        Assert.Equal("Rebuild preview for {0}", en.RebuildPreviewAria);
        Assert.Equal("Znovu vykreslit náhled varianty {0}", cs.RebuildPreviewAria);
        Assert.Equal("Preview rebuilt.", en.RebuildPreviewSucceeded);
        Assert.Equal("Náhled byl znovu vykreslen.", cs.RebuildPreviewSucceeded);
        Assert.Equal("The preview could not be rebuilt. Try again.", en.RebuildPreviewFailed);
        Assert.Equal("Náhled se nepodařilo znovu vykreslit. Zkuste to znovu.", cs.RebuildPreviewFailed);
        Assert.Equal("Only a project administrator can rebuild a missing preview.", en.RebuildMemberNotice);
        Assert.Equal("Chybějící náhled může znovu vykreslit jen správce projektu.", cs.RebuildMemberNotice);

        var czechDesignType = typeof(CzechDesignText);
        foreach (var key in new[]
                 {
                     "VariantTabsAria", "VariantIndexLabel", "ViewportPhone", "ResizerAria",
                     "ResizerHint", "PreviewWidthValue", "OpenInNewWindow", "OpenInNewWindowAria",
                     "EnterFullScreenAria", "ExitFullScreen", "StudioPanels", "ClosePanels",
                     "CommentScopeAria", "CommentScopeVariant", "CommentScopeStudy",
                     "SelectedVariantLabel", "NoVariantSelected", "PreviewMissingTitle",
                     "PreviewMissingBody", "RebuildPreviewAria", "RebuildMemberNotice"
                 })
        {
            var property = czechDesignType.GetProperty(key);
            Assert.NotNull(property);
            Assert.Equal(czechDesignType, property!.DeclaringType);
        }
    }

    private static async Task OpenInspectorPanelAsync(ComponentTestRenderer renderer, int componentId, string panel)
    {
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(componentId, "design-inspector-toggle"));
        if (panel != "brief")
        {
            await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(componentId, $"design-panel-tab-{panel}"));
        }
    }

    private static async Task OpenOrCloseDecisionAsync(ComponentTestRenderer renderer, int componentId)
    {
        var html = renderer.GetHtml(componentId);
        if (!html.Contains("data-testid=\"design-panel-decision\"", StringComparison.Ordinal))
        {
            await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(componentId, "design-inspector-toggle"));
            await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(componentId, "design-panel-tab-decision"));
        }
    }

    private static async Task PressResizerAsync(
        ComponentTestRenderer renderer,
        int componentId,
        string key,
        bool shift = false)
    {
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            componentId,
            "data-testid",
            "design-preview-resizer",
            "onkeydown",
            new KeyboardEventArgs { Key = key, ShiftKey = shift }));
    }

    private static async Task WaitForFocusAsync(FakeJSRuntime js, string elementId)
    {
        await BoundedWait.UntilAsync(
            () => js.Module.CallsFor("focusElement")
                .Any(call => (string?)call.Args![0] == elementId),
            $"focus to return to {elementId}");
    }

    private static void AriaExpanded(string html, string testId, string value)
    {
        Assert.Matches($"data-testid=\"{testId}\"[^>]*aria-expanded=\"{value}\"", html);
    }

    private static DesignStudioView Studio(DesignStudyStatus status) => new(
        new DesignStudyView(
            StudyId,
            ProjectId,
            TaskId,
            "Compact board study",
            "A denser board built from the real components.",
            status,
            1,
            3,
            3,
            null,
            null,
            status == DesignStudyStatus.Draft ? null : Now,
            status == DesignStudyStatus.Draft ? null : Actor,
            null,
            "blazor-static",
            Now,
            Now),
        [
            Variant(0, "Compact rail", "Keeps the queue visible while the office gets more room."),
            Variant(1, "Editorial grid", "A calmer hierarchy with the same persisted data."),
            Variant(2, "Soft cards", "Airy spacing around the board columns.")
        ],
        []);

    private static DesignVariantView Variant(
        int index,
        string name,
        string rationale,
        bool previewAvailable = true,
        DesignVariantStatus status = DesignVariantStatus.Rendered) => new(
        VariantId(index),
        1,
        index,
        name,
        rationale,
        status,
        $"render/{index}",
        $"hash-{index}",
        PreviewAvailable: previewAvailable);

    private static Guid VariantId(int index) =>
        Guid.Parse($"aaaaaaaa-aaaa-4aaa-8aaa-{index:D12}");

    private static ParameterView StudioParameters() =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(DesignStudioPage.StudyId)] = StudyId
        });

    private static ComponentTestRenderer CreateStudioRenderer(
        FakeDesignService service,
        bool canManage,
        FakeDesignPreviewService? previews = null,
        FakeDesignVariantRecoveryService? recovery = null,
        FakeJSRuntime? js = null) =>
        new(Services(service, canManage, previews, recovery, js));

    private static ServiceProvider Services(
        FakeDesignService service,
        bool canManage,
        FakeDesignPreviewService? previews = null,
        FakeDesignVariantRecoveryService? recovery = null,
        FakeJSRuntime? js = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDesignService>(service);
        services.AddSingleton<IDesignPreviewService>(previews ?? new FakeDesignPreviewService());
        services.AddSingleton<IDesignVariantRecoveryService>(recovery ?? new FakeDesignVariantRecoveryService());
        services.AddSingleton<IDesignMetricsService>(new FakeDesignMetricsService());
        services.AddSingleton<IProjectAccess>(new FakeProjectAccess(canManage));
        services.AddSingleton<IProjectDirectory>(new FakeProjectDirectory());
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        services.AddSingleton<IJSRuntime>(js ?? new FakeJSRuntime());
        return services.BuildServiceProvider();
    }

    private static async Task<string> RenderRowAsync(TaskCard task)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        services.AddSingleton<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>(
            new TestWebHostEnvironment());
        services.AddRazorComponents();

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new Microsoft.AspNetCore.Components.Web.HtmlRenderer(
            provider,
            NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(TaskRowView.Task)] = task,
                [nameof(TaskRowView.PriorityEditable)] = false,
                [nameof(TaskRowView.LiveTickInterval)] = TimeSpan.Zero
            });
            var output = await renderer.RenderComponentAsync<TaskRowView>(parameters);
            return output.ToHtmlString();
        });
    }

    private static TaskCard BuildTask(
        string title,
        TaskKind kind,
        Guid studyId,
        DesignStudyStatus status) => new(
        Guid.NewGuid(),
        title,
        kind == TaskKind.DesignStudy ? "Designer" : "Programmer",
        kind == TaskKind.DesignStudy ? WorkItemStatus.Review : WorkItemStatus.Ready,
        2,
        "Milo",
        "MI",
        "#67e8f9",
        Now.AddMinutes(-30),
        "Persisted task description",
        Now.AddHours(-2),
        Kind: kind,
        DesignStudyId: studyId,
        DesignStudyTitle: "Compact board study",
        DesignStudyStatus: status);

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    private sealed class FakeDesignVariantRecoveryService(FakeDesignService? service = null)
        : IDesignVariantRecoveryService
    {
        public int Calls { get; private set; }
        public bool Succeed { get; set; } = true;
        public DesignError FailureError { get; set; } = DesignError.VariantRebuildFailed;
        public string? FailureMessage { get; set; }
        public TaskCompletionSource? Gate { get; set; }
        public TaskCompletionSource GateEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<DesignVariantRecoveryResult> RebuildVariantAsync(
            Guid projectId,
            Guid studyId,
            Guid variantId,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            GateEntered.TrySetResult();
            if (Gate is not null)
            {
                await Gate.Task;
            }

            if (!Succeed)
            {
                return DesignVariantRecoveryResult.Failed(
                    FailureError,
                    FailureMessage ?? "The preview could not be rebuilt.");
            }

            var studio = service?.StudioView;
            var variant = studio?.Variants.FirstOrDefault(row => row.Id == variantId)
                ?? new DesignVariantView(
                    variantId,
                    1,
                    0,
                    "Compact rail",
                    "Keeps the queue visible.",
                    DesignVariantStatus.Rendered,
                    "render/0",
                    "hash-0",
                    PreviewAvailable: true);
            var repaired = variant with { PreviewAvailable = true, RenderPath = variant.RenderPath ?? "render/0" };
            if (service is not null && studio is not null)
            {
                service.SetStudio(studio with
                {
                    Variants = studio.Variants
                        .Select(row => row.Id == variantId ? repaired : row)
                        .ToArray()
                });
            }

            return DesignVariantRecoveryResult.Ok(repaired);
        }
    }

    private sealed class FakeDesignService : IDesignService
    {
        private DesignStudioView _studio;

        public FakeDesignService(DesignStudioView studio) => _studio = studio;

        public DesignStudioView StudioView => _studio;
        public void SetStudio(DesignStudioView studio) => _studio = studio;

        public IReadOnlyList<DesignListItem> ListItems { get; set; } = [];

        public int StudioCalls { get; private set; }
        public int CommentCalls { get; private set; }
        public Guid? LastCommentVariantId { get; private set; }
        public int RevisionCalls { get; private set; }
        public string? LastRevisionNote { get; private set; }
        public int ApproveCalls { get; private set; }
        public Guid? LastApprovedVariantId { get; private set; }
        public int RejectCalls { get; private set; }
        public List<DesignCommentView> StudioComments => _studio.Comments.ToList();

        public Task<DesignStudioView?> GetStudioAsync(
            Guid studyId,
            CancellationToken cancellationToken = default)
        {
            StudioCalls++;
            return Task.FromResult<DesignStudioView?>(_studio);
        }

        public Task<IReadOnlyList<DesignListItem>> ListAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ListItems);

        public Task<DesignOperationResult> AddCommentAsync(
            Guid projectId,
            Guid studyId,
            string body,
            Guid? variantId = null,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            CommentCalls++;
            LastCommentVariantId = variantId;
            var comment = new DesignCommentView(
                Guid.NewGuid(),
                variantId,
                _studio.Study.Round,
                "Ada Admin",
                DesignCommentAuthorKind.Human,
                body.Trim(),
                Now);
            _studio = _studio with { Comments = [.. _studio.Comments, comment] };
            return Task.FromResult(DesignOperationResult.Ok(_studio.Study));
        }

        public Task<DesignOperationResult> RequestRevisionAsync(
            Guid projectId,
            Guid studyId,
            string? note,
            Guid? variantId = null,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(note))
            {
                return Task.FromResult(DesignOperationResult.Failed(
                    DesignError.RevisionNoteRequired,
                    "Write a revision note"));
            }

            RevisionCalls++;
            LastRevisionNote = note;
            _studio = _studio with
            {
                Study = _studio.Study with
                {
                    Status = DesignStudyStatus.RevisionRequested,
                    Round = _studio.Study.Round + 1
                }
            };
            return Task.FromResult(DesignOperationResult.Ok(_studio.Study));
        }

        public Task<DesignOperationResult> ApproveVariantAsync(
            Guid projectId,
            Guid studyId,
            Guid variantId,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            ApproveCalls++;
            LastApprovedVariantId = variantId;
            _studio = _studio with
            {
                Study = _studio.Study with
                {
                    Status = DesignStudyStatus.Approved,
                    SelectedVariantId = variantId,
                    SelectedVariantHash = "hash"
                }
            };
            return Task.FromResult(DesignOperationResult.Ok(_studio.Study));
        }

        public Task<DesignOperationResult> RejectAsync(
            Guid projectId,
            Guid studyId,
            string? note = null,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            RejectCalls++;
            _studio = _studio with
            {
                Study = _studio.Study with { Status = DesignStudyStatus.Rejected }
            };
            return Task.FromResult(DesignOperationResult.Ok(_studio.Study));
        }

        public Task<DesignStudyView?> GetAsync(
            Guid projectId,
            Guid studyId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<DesignStudyView?>(_studio.Study);

        public Task<DesignStudyView?> GetByTaskAsync(
            Guid projectId,
            Guid taskId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<DesignStudyView?>(_studio.Study);

        public Task<DesignOperationResult> UpdateBriefAsync(
            Guid projectId,
            Guid studyId,
            string brief,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            _studio = _studio with
            {
                Study = _studio.Study with { Brief = brief }
            };
            return Task.FromResult(DesignOperationResult.Ok(_studio.Study));
        }

        public Task<DesignOperationResult> ApproveBriefAsync(
            Guid projectId,
            Guid studyId,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            _studio = _studio with
            {
                Study = _studio.Study with { Status = DesignStudyStatus.BriefApproved }
            };
            return Task.FromResult(DesignOperationResult.Ok(_studio.Study));
        }

        public Task<DesignOperationResult> CreateAsync(
            Guid projectId,
            DesignCreateInput input,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DesignOperationResult> CancelAsync(
            Guid projectId,
            Guid studyId,
            string? note = null,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DesignOperationResult> AddVariantAsync(
            Guid projectId,
            Guid studyId,
            DesignVariantInput input,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeDesignPreviewService : IDesignPreviewService
    {
        private DesignPreviewSessionView? _session;

        public bool Enabled { get; set; }

        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }

        public DesignPreviewSessionView? Session => _session;

        public Task<DesignPreviewSessionView?> GetLatestAsync(
            Guid projectId,
            Guid studyId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_session);

        public Task<DesignPreviewOperationResult> StartAsync(
            Guid projectId,
            Guid studyId,
            Guid variantId,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            StartCalls++;
            _session = new DesignPreviewSessionView(
                Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"),
                studyId,
                variantId,
                DesignPreviewStatus.Ready,
                $"/api/designs/{studyId}/live-preview/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb?token=signed",
                Now,
                DateTimeOffset.UtcNow.AddHours(4),
                null,
                null);
            return Task.FromResult(DesignPreviewOperationResult.Ok(_session));
        }

        public Task<DesignPreviewOperationResult> StopAsync(
            Guid projectId,
            Guid studyId,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default)
        {
            StopCalls++;
            _session = _session is null
                ? null
                : _session with
                {
                    Status = DesignPreviewStatus.Stopped,
                    Url = null,
                    StoppedAt = Now
                };
            return Task.FromResult(
                _session is null
                    ? DesignPreviewOperationResult.Failed(DesignError.DesignNotFound, "missing")
                    : DesignPreviewOperationResult.Ok(_session));
        }

        public Task<int> ExpireAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<DesignPreviewAccessResult> AuthorizeOpenAsync(
            Guid studyId,
            Guid sessionId,
            string? token,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(DesignPreviewAccessResult.NotFound());

        public Task<DesignPreviewAccessResult> AuthorizeSessionAsync(
            Guid studyId,
            Guid sessionId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(DesignPreviewAccessResult.NotFound());
    }

    private sealed class FakeDesignMetricsService : IDesignMetricsService
    {
        public Task<DesignMetrics> GetAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new DesignMetrics(1, 1, 1, 12.5, 2, 1.25m, 1));
    }

    private sealed class FakeProjectAccess(bool canManage) : IProjectAccess
    {
        public Task<ProjectAccessDecision> CheckAsync(
            Guid projectId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(capability == ProjectCapability.ManageProject && !canManage
                ? ProjectAccessDecision.Denied(ProjectAccessError.Forbidden, projectId)
                : ProjectAccessDecision.AllowedAccess(projectId, canManage, canManage));

        public Task<ProjectAccessDecision> CheckRunAsync(
            Guid runId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ProjectAccessDecision> CheckAutonomySessionAsync(
            Guid sessionId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> IsAdminAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(canManage);

        public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(Actor);

        public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<Guid>?>(null);
    }

    private sealed class FakeProjectDirectory : IProjectDirectory
    {
        public Task<IReadOnlyList<ProjectOption>> ListAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProjectOption>>(
            [
                new ProjectOption(ProjectId, "Atrium")
            ]);
    }
}
