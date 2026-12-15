#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Text.RegularExpressions;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Components.Layout;
using AgentAtrium.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Regression fence for the simplified information architecture: only five primary navigation
/// destinations, Runs/Knowledge in the account menu, language and theme in /account Preferences,
/// and Supervisor/OpenCode in the fixed bottom-left modal instead of the left panel.
/// </summary>
public sealed class SimplifiedUiRegressionTests
{
    private static readonly Guid ProjectId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");

    [Fact]
    public async Task PrimaryNavigation_ContainsOnlyBoardOfficeDesignsAuditsMetrics_AndNoRemovedHeaderControls()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);

        var nav = await renderer.RenderAsync<AppNavigation>(ParameterView.FromDictionary(
            new Dictionary<string, object?> { [nameof(AppNavigation.ProjectId)] = ProjectId }));
        var html = renderer.GetHtml(nav.ComponentId);

        var ids = Regex.Matches(html, "data-testid=\"([^\"]+)\"")
            .Select(match => match.Groups[1].Value)
            .Where(id => !string.Equals(id, "app-nav", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(["nav-board", "nav-office", "nav-designs", "nav-audits", "nav-metrics"], ids);
        Assert.Contains($"href=\"/?project={ProjectId}\"", html);
        Assert.Contains($"href=\"/office?project={ProjectId}\"", html);
        Assert.Contains($"href=\"/designs?project={ProjectId}\"", html);
        Assert.Contains($"href=\"/audits?project={ProjectId}\"", html);
        Assert.Contains("href=\"/metrics\"", html);

        Assert.DoesNotContain("nav-runs", html);
        Assert.DoesNotContain("nav-knowledge", html);
        Assert.DoesNotContain("theme-toggle", html);
        Assert.DoesNotContain("language-switcher", html);
        Assert.DoesNotContain("app-github", html);
        Assert.DoesNotContain("boost-button-header", html);
        Assert.DoesNotContain("run-audit-button", html);
        Assert.DoesNotContain("autonomy-open", html);

        var header = await File.ReadAllTextAsync(RepoFile(
            "src/AgentAtrium.Web/Components/Layout/AppHeader.razor"));
        Assert.DoesNotContain("data-testid=\"app-github\"", header);
        Assert.DoesNotContain("app-header-actions", header);
        Assert.DoesNotContain("AutonomyDevelopmentDialog", header);
        Assert.DoesNotContain("RunAuditDialog", header);
        Assert.DoesNotContain("boost-button-header", header);
        Assert.DoesNotContain("ThemeToggle", header);
        Assert.DoesNotContain("language-switcher", header);
    }

    [Fact]
    public async Task NarrowHeader_GivesThePrimaryNavigationItsOwnFullWidthRow_WithoutClippingTheFiveDestinations()
    {
        var header = await File.ReadAllTextAsync(RepoFile(
            "src/AgentAtrium.Web/Components/Layout/AppHeader.razor"));
        var navigation = await File.ReadAllTextAsync(RepoFile(
            "src/AgentAtrium.Web/Components/Layout/AppNavigation.razor"));
        var css = await File.ReadAllTextAsync(RepoFile(
            "src/AgentAtrium.Web/wwwroot/app.css"));

        // Below md the shared header wraps the navigation onto a full second row and the desktop
        // minimum height keeps the wide header at 64 px. The compact horizontal padding leaves
        // enough room for all five links at 360 px without clipping or page overflow.
        Assert.Contains("min-h-16", header);
        Assert.Contains("flex-wrap", header);
        Assert.Contains("order-3 min-w-0 w-full", header);
        Assert.Contains("md:order-none md:w-auto md:flex-1", header);
        Assert.Contains("px-2 py-2 text-xs font-semibold", navigation);
        Assert.Contains("px-2 py-2 text-xs font-medium", navigation);
        Assert.DoesNotContain("px-3 py-2 text-xs", navigation);
        Assert.Contains(".md\\:flex-1{flex:1}", css);
    }

    [Fact]
    public async Task BoardMain_ClipsHorizontalOverflow_AndTabsWrapInsideNarrowViewports()
    {
        var home = await File.ReadAllTextAsync(RepoFile(
            "src/AgentAtrium.Web/Components/Pages/Home.razor"));
        var css = await File.ReadAllTextAsync(RepoFile(
            "src/AgentAtrium.Web/wwwroot/app.css"));

        // A scrollable flex child defaults to min-width:auto and overflow-y:auto makes the other
        // axis auto too, so an oversized board child turns <main> into a horizontal scroller at
        // 360 px. Keep the board main shrinkable and clip stray horizontal paint.
        var mainStart = home.IndexOf("data-testid=\"board-main\"", StringComparison.Ordinal);
        Assert.True(mainStart >= 0, "The board main must keep its test hook.");
        var mainTag = home[mainStart..home.IndexOf('>', mainStart)];
        Assert.Contains("min-w-0", mainTag);
        Assert.Contains("flex-1", mainTag);
        Assert.Contains("overflow-x-hidden", mainTag);
        Assert.Contains("overflow-y-auto", mainTag);

        // The three tab buttons total slightly more than the 328 px content width at 360 px, so
        // the tablist wraps instead of spilling past the board padding.
        var tabsStart = home.IndexOf("data-testid=\"board-tabs\"", StringComparison.Ordinal);
        Assert.True(tabsStart >= 0, "The board tablist must keep its test hook.");
        var tabsTag = home[tabsStart..home.IndexOf('>', tabsStart)];
        Assert.Contains("max-w-full", tabsTag);
        Assert.Contains("flex-wrap", tabsTag);

        Assert.Contains(".overflow-x-hidden{overflow-x:hidden}", css);
        Assert.Contains(".flex-wrap{flex-wrap:wrap}", css);
        Assert.Contains(".max-w-full{max-width:100%}", css);
    }

    [Fact]
    public async Task AccountPreferences_ChangesLanguageWithForcedLoad_AndThemeThroughPersistentJs()
    {
        var navigation = new StubNavigationManager("http://localhost/account?filter=review");
        var js = new ThemeJsRuntime("dark");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<NavigationManager>(navigation);
        services.AddSingleton<IJSRuntime>(js);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);

        var preferences = await renderer.RenderAsync<AccountPreferences>(ParameterView.Empty);
        var initial = renderer.GetHtml(preferences.ComponentId);
        Assert.Contains("data-testid=\"account-preferences\"", initial);
        Assert.Contains("data-testid=\"preferences-language-en\"", initial);
        Assert.Contains("data-testid=\"preferences-language-cs\"", initial);
        Assert.Contains("aria-pressed=\"true\"", initial);
        Assert.Contains("data-testid=\"preferences-theme-dark\"", initial);

        await renderer.Dispatcher.InvokeAsync(() =>
            renderer.ClickAsync(preferences.ComponentId, "preferences-language-cs"));
        Assert.Equal("/account?filter=review&lang=cs", Assert.Single(navigation.Navigations));
        Assert.True(Assert.Single(navigation.ForceLoads));

        await renderer.Dispatcher.InvokeAsync(() =>
            renderer.ClickAsync(preferences.ComponentId, "preferences-theme-light"));
        var light = renderer.GetHtml(preferences.ComponentId);
        Assert.Contains(js.Calls, call => call.Identifier == "atriumSetTheme" && (string?)call.Args?[0] == "light");
        Assert.Matches("data-testid=\"preferences-theme-light\"[^>]*aria-pressed=\"true\"", light);

        await renderer.Dispatcher.InvokeAsync(() =>
            renderer.ClickAsync(preferences.ComponentId, "preferences-theme-dark"));
        var dark = renderer.GetHtml(preferences.ComponentId);
        Assert.Contains(js.Calls, call => call.Identifier == "atriumSetTheme" && (string?)call.Args?[0] == "dark");
        Assert.Matches("data-testid=\"preferences-theme-dark\"[^>]*aria-pressed=\"true\"", dark);

        // Reload persistence is browser-side localStorage, applied before first paint by App.razor.
        var script = await File.ReadAllTextAsync(RepoFile("src/AgentAtrium.Web/wwwroot/js/theme.js"));
        Assert.Contains("localStorage.setItem('atrium-theme'", script);
        Assert.Contains("localStorage.getItem('atrium-theme'", script);
        Assert.Contains("atriumSetTheme", script);
        var app = await File.ReadAllTextAsync(RepoFile("src/AgentAtrium.Web/Components/App.razor"));
        Assert.Contains("localStorage.getItem(\"atrium-theme\") === \"light\"", app);
        var account = await File.ReadAllTextAsync(RepoFile("src/AgentAtrium.Web/Components/Pages/AccountPage.razor"));
        Assert.Contains("<AccountPreferences />", account);
        Assert.Contains("data-testid=\"account-profile\"", account);
    }

    [Fact]
    public async Task SupervisorModal_OpensFromFixedBottomLeftTrigger_ShowsLiveOpenCode_AndClosesFromEscapeBackdropAndButton()
    {
        var session = new OpenCodeLiveSession(
            "ses_modal_live",
            "Fix the live modal",
            @"D:\dev\AgentAtrium",
            "running",
            "bash",
            "running",
            WaitingForApproval: false,
            IsReasoning: false,
            LastEventAt: OfficeTestSupport.Now,
            Connected: true,
            CostUsd: 0.2m,
            InputTokens: 800,
            OutputTokens: 40,
            Tools: [new OpenCodeLiveTool("bash", "running", "call_bash", OfficeTestSupport.Now)],
            EventCount: 6);
        var snapshot = OfficeTestSupport.CreateSnapshot(
            Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb")) with
        {
            OpenCode = new OpenCodeHealth(true, "1.4.2", "Worker 'erik-pc' OpenCode is connected with 1 active session(s)."),
            SessionCount = 1,
            LiveSessions = [session],
            OpenCodeStreamConnected = true,
            OpenCodeWorkerName = "erik-pc"
        };

        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var modal = await renderer.RenderAsync<SupervisorModal>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["ProjectId"] = snapshot.ProjectId
            }));

        var closed = renderer.GetHtml(modal.ComponentId);
        Assert.Contains("data-testid=\"supervisor-modal-trigger\"", closed);
        Assert.Matches("class=\"fixed bottom-4 left-4[^\"]*\"", closed);
        Assert.Contains("aria-expanded=\"false\"", closed);
        Assert.DoesNotContain("data-testid=\"supervisor-modal\"", closed);
        Assert.DoesNotContain("data-testid=\"opencode-card\"", closed);

        await renderer.Dispatcher.InvokeAsync(() =>
            renderer.ClickAsync(modal.ComponentId, "supervisor-modal-trigger"));
        var open = renderer.GetHtml(modal.ComponentId);
        Assert.Contains("aria-expanded=\"true\"", open);
        Assert.Contains("data-testid=\"supervisor-modal\"", open);
        Assert.Contains("role=\"dialog\"", open);
        Assert.Contains("aria-modal=\"true\"", open);
        Assert.Contains("data-testid=\"supervisor-modal-supervisor\"", open);
        Assert.Contains("data-testid=\"supervisor-modal-opencode\"", open);
        Assert.Contains("data-testid=\"loop-panel\"", open);
        Assert.Contains("data-testid=\"opencode-card\"", open);
        Assert.Contains("data-session-id=\"ses_modal_live\"", open);
        Assert.Contains("Fix the live modal", open);
        Assert.Contains("data-connected=\"true\"", open);
        Assert.Contains("stream live", open);
        Assert.Contains("worker erik-pc", open);
        Assert.Contains("data-testid=\"supervisor-modal-close\"", open);

        // Close button.
        await renderer.Dispatcher.InvokeAsync(() =>
            renderer.ClickAsync(modal.ComponentId, "supervisor-modal-close"));
        Assert.DoesNotContain("data-testid=\"supervisor-modal\"", renderer.GetHtml(modal.ComponentId));

        // Escape.
        await renderer.Dispatcher.InvokeAsync(() =>
            renderer.ClickAsync(modal.ComponentId, "supervisor-modal-trigger"));
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            modal.ComponentId,
            "data-testid",
            "supervisor-modal",
            "onkeydown",
            new KeyboardEventArgs { Key = "Escape" }));
        Assert.DoesNotContain("data-testid=\"supervisor-modal\"", renderer.GetHtml(modal.ComponentId));

        // Backdrop.
        await renderer.Dispatcher.InvokeAsync(() =>
            renderer.ClickAsync(modal.ComponentId, "supervisor-modal-trigger"));
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            modal.ComponentId,
            "data-testid",
            "supervisor-modal-overlay",
            "onclick",
            new MouseEventArgs()));
        var afterBackdrop = renderer.GetHtml(modal.ComponentId);
        Assert.DoesNotContain("data-testid=\"supervisor-modal\"", afterBackdrop);
        Assert.Contains("aria-expanded=\"false\"", afterBackdrop);
    }

    private static string RepoFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "AgentAtrium.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return Path.Combine(directory!.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
    }

    private sealed class ThemeJsRuntime(string initialTheme) : IJSRuntime
    {
        public List<JsCall> Calls { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args)
        {
            Calls.Add(new JsCall(identifier, args));
            if (identifier == "atriumGetTheme" && typeof(TValue) == typeof(string))
            {
                return ValueTask.FromResult((TValue)(object)initialTheme);
            }

            return ValueTask.FromResult(default(TValue)!);
        }
    }
}
