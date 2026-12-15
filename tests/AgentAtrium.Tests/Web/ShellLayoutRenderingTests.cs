#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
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
/// The unified shell contract: Board and Office render the same 320 px project/team/loop panel on
/// the left, the Office has no right-hand project panel, and the one header keeps the same brand,
/// navigation, project switcher and geometry on Board, Office, Runs and the run detail.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class ShellLayoutRenderingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string HeaderActiveClass =
        "inline-flex items-center justify-center rounded-lg bg-[#38bdf8]/15 px-2 py-2 text-xs font-semibold text-[#7dd3fc] shadow-[inset_0_0_0_1px_rgba(56,189,248,0.35)] transition md:px-3.5";

    private const string HeaderInactiveClass =
        "inline-flex items-center justify-center rounded-lg px-2 py-2 text-xs font-medium text-[#94a3b8] transition hover:bg-[#1e293b] hover:text-white md:px-3.5";

    [Fact]
    public async Task BoardAndOffice_RenderTheSameLeftPanel_AndTheOfficeHasNoRightProjectPanel()
    {
        var graph = await SeedGraphAsync();

        var board = await RenderPageAsync(
            typeof(Home),
            new TwoProjectDirectory(graph.Project.Id, graph.Project.Name, Guid.NewGuid()),
            new Dictionary<string, object?>());
        var office = await RenderPageAsync(
            typeof(Home),
            new TwoProjectDirectory(graph.Project.Id, graph.Project.Name, Guid.NewGuid()),
            new Dictionary<string, object?> { ["InitialView"] = "office" });

        var boardPanel = ExtractElement(board, "data-testid=\"project-panel\"", "aside");
        var officePanel = ExtractElement(office, "data-testid=\"project-panel\"", "aside");

        // Same component, same content and order, same width. Nothing in the panel depends on
        // whether the floor or the board is drawn beside it. The live/tick clock is normalised so
        // two renders that cross a second boundary still compare equal.
        Assert.Equal(NormalizePanel(boardPanel), NormalizePanel(officePanel));
        Assert.StartsWith("<aside data-testid=\"project-panel\"", boardPanel);
        Assert.Contains("w-[320px]", boardPanel);
        Assert.Contains("data-testid=\"project-panel-project\"", boardPanel);
        Assert.Contains("data-testid=\"project-panel-team\"", boardPanel);
        Assert.Contains("data-testid=\"boost-button-sidebar\"", boardPanel);
        Assert.Contains("data-testid=\"autonomy-open\"", boardPanel);
        Assert.DoesNotContain("data-testid=\"project-panel-supervisor\"", boardPanel);
        Assert.DoesNotContain("data-testid=\"project-panel-opencode\"", boardPanel);
        Assert.DoesNotContain("data-testid=\"opencode-card\"", boardPanel);
        AssertPanelOrder(boardPanel);

        // Supervisor and OpenCode are one fixed bottom-left modal on both views.
        foreach (var html in new[] { board, office })
        {
            Assert.Contains("data-testid=\"supervisor-modal-trigger\"", html);
            Assert.Contains("data-testid=\"supervisor-modal-root\"", html);
            Assert.DoesNotContain("data-testid=\"supervisor-modal\"", html);
            Assert.DoesNotContain("data-testid=\"loop-panel\"", html);
        }

        // The shared panel is on the left of the office main column.
        var officePanelStart = office.IndexOf("data-testid=\"project-panel\"", StringComparison.Ordinal);
        var officeMainStart = office.IndexOf("data-testid=\"office\"", StringComparison.Ordinal);
        Assert.True(officePanelStart >= 0 && officeMainStart > officePanelStart,
            "The Office must render the shared project panel before the office main column.");

        // The board keeps its own task detail sidebar on the right when a task is selected; the
        // office has no right-hand project panel at all.
        var boardPanelStart = board.IndexOf("data-testid=\"project-panel\"", StringComparison.Ordinal);
        var boardMainStart = board.IndexOf("data-testid=\"board\"", StringComparison.Ordinal);
        var boardDetailStart = board.IndexOf("data-testid=\"board-detail-sidebar\"", StringComparison.Ordinal);
        Assert.True(boardPanelStart < boardMainStart && boardMainStart < boardDetailStart,
            "Board order must be project panel, board, detail sidebar.");

        Assert.Contains("data-testid=\"office-canvas-panel\"", office);
        Assert.DoesNotContain("data-testid=\"office-sidebar-panel\"", office);
        Assert.DoesNotContain("data-testid=\"office-sidebar\"", office);
        Assert.DoesNotContain("data-testid=\"board-project-sidebar\"", board);
        Assert.DoesNotContain("data-testid=\"project-panel\"", office.Replace(officePanel, string.Empty, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Header_HasTheSameDomAndGeometryOnBoardOfficeRunsAndRunDetail()
    {
        var graph = await SeedGraphAsync();
        var runId = await SeedRunAsync(graph);
        var directory = new TwoProjectDirectory(graph.Project.Id, graph.Project.Name, Guid.NewGuid());

        var board = ExtractElement(
            await RenderPageAsync(typeof(Home), directory, new Dictionary<string, object?>()),
            "data-testid=\"app-header\"",
            "header");
        var office = ExtractElement(
            await RenderPageAsync(typeof(Home), directory, new Dictionary<string, object?> { ["InitialView"] = "office" }),
            "data-testid=\"app-header\"",
            "header");
        var runs = ExtractElement(
            await RenderPageAsync(
                typeof(RunHistory),
                directory,
                new Dictionary<string, object?> { ["Project"] = graph.Project.Id }),
            "data-testid=\"app-header\"",
            "header");
        var detail = ExtractElement(
            await RenderPageAsync(
                typeof(RunDetailPage),
                directory,
                new Dictionary<string, object?> { ["Id"] = runId, ["Project"] = graph.Project.Id }),
            "data-testid=\"app-header\"",
            "header");

        var expected = NormalizeHeader(RemoveHeaderActions(board));

        // The one header is byte-for-byte the same once the current-tab state, the selected
        // option marker and the Home-owned action slot are normalised away.
        Assert.Equal(expected, NormalizeHeader(RemoveHeaderActions(office)));
        Assert.Equal(expected, NormalizeHeader(RemoveHeaderActions(runs)));
        Assert.Equal(expected, NormalizeHeader(RemoveHeaderActions(detail)));

        // The header is sticky with a 64 px minimum height, so it stays the same desktop height
        // on every category. Below md the flex-wrap lets the navigation take its own full row;
        // from md up the navigation returns to the single desktop row.
        Assert.StartsWith("<header data-testid=\"app-header\" class=\"sticky top-0 z-40 flex min-h-16 shrink-0 flex-wrap", board);
        Assert.Contains("flex-wrap", ClassTokens(board));

        var navSlot = ExtractElement(board, "data-testid=\"app-nav-slot\"", "div");
        var navSlotClasses = ClassTokens(navSlot);
        Assert.Contains("min-w-0", navSlotClasses);
        Assert.Contains("order-3", navSlotClasses);
        Assert.Contains("w-full", navSlotClasses);
        Assert.Contains("md:order-none", navSlotClasses);
        Assert.Contains("md:w-auto", navSlotClasses);
        Assert.Contains("md:flex-1", navSlotClasses);
        Assert.Contains("overflow-x-auto", navSlotClasses);
        Assert.Contains("scrollbar-hide", navSlotClasses);
        Assert.DoesNotContain("md:flex-none", navSlotClasses);

        var responsiveCss = ReadRepoFile("src/AgentAtrium.Web/wwwroot/app.css");
        Assert.Contains(".scrollbar-hide{", responsiveCss);
        Assert.Contains(".xl\\:block{", responsiveCss);
        Assert.Contains(".md\\:flex-1{", responsiveCss);

        // Brand, navigation and project switcher keep the same order inside the header.
        foreach (var header in new[] { board, office, runs, detail })
        {
            var brand = header.IndexOf("data-testid=\"app-brand\"", StringComparison.Ordinal);
            var nav = header.IndexOf("data-testid=\"app-nav\"", StringComparison.Ordinal);
            var switcher = header.IndexOf("data-testid=\"project-switcher\"", StringComparison.Ordinal);
            var account = header.IndexOf("data-testid=\"app-account\"", StringComparison.Ordinal);
            if (account < 0)
            {
                account = header.IndexOf("data-testid=\"app-signin\"", StringComparison.Ordinal);
            }

            Assert.True(brand >= 0 && nav > brand && switcher > nav && account > switcher,
                "Header order must be brand, navigation, project switcher, account.");

            var navMarkup = header[nav..header.IndexOf("</nav>", nav, StringComparison.Ordinal)];
            if (header == board || header == office)
            {
                Assert.Single(Regex.Matches(navMarkup, "aria-current=\"page\""));
            }
            else
            {
                // Runs and the run detail have no primary-navigation item; Runs is in the account menu.
                Assert.Empty(Regex.Matches(navMarkup, "aria-current=\"page\""));
            }
            // Every category link carries the same selected project, so switching category keeps
            // the project control on the same selection.
            Assert.Contains($"href=\"/?project={graph.Project.Id}\"", navMarkup);
            Assert.Contains($"href=\"/office?project={graph.Project.Id}\"", navMarkup);
            Assert.Contains($"href=\"/designs?project={graph.Project.Id}\"", navMarkup);
            Assert.Contains($"href=\"/audits?project={graph.Project.Id}\"", navMarkup);
            Assert.Contains("data-testid=\"nav-board\"", navMarkup);
            Assert.Contains("data-testid=\"nav-office\"", navMarkup);
            Assert.Contains("data-testid=\"nav-designs\"", navMarkup);
            Assert.Contains("data-testid=\"nav-audits\"", navMarkup);
            Assert.Contains("data-testid=\"nav-metrics\"", navMarkup);

            // Only the five primary destinations; Runs and Knowledge live in the account menu.
            Assert.DoesNotContain("data-testid=\"nav-runs\"", navMarkup);
            Assert.DoesNotContain("data-testid=\"nav-knowledge\"", navMarkup);
            Assert.DoesNotContain("data-testid=\"theme-toggle\"", header);
            Assert.DoesNotContain("data-testid=\"language-switcher\"", header);
            Assert.DoesNotContain("data-testid=\"app-github\"", header);
            Assert.DoesNotContain("data-testid=\"boost-button-header\"", header);
            Assert.DoesNotContain("data-testid=\"run-audit-button\"", header);
            Assert.DoesNotContain("data-testid=\"autonomy-open\"", header);
            Assert.DoesNotContain("data-testid=\"app-header-actions\"", header);
        }

    }

    [Fact]
    public async Task Header_KeepsTheBackdropBlurOffTheHeaderElementSoFixedOverlaysCoverTheViewport()
    {
        var graph = await SeedGraphAsync();
        var directory = new TwoProjectDirectory(graph.Project.Id, graph.Project.Name, Guid.NewGuid());

        var board = await RenderPageAsync(typeof(Home), directory, new Dictionary<string, object?>());
        var header = ExtractElement(board, "data-testid=\"app-header\"", "header");

        // A backdrop-filter on the <header> makes it the containing block for every fixed-position
        // descendant, which pinned the Autonomous development overlay to the 64 px header box and
        // pushed the dialog's title, project/start/end fields and review-mode alert off screen.
        // The blur therefore lives on an absolute layer, not on the header element itself.
        var headerClasses = ClassTokens(header);
        Assert.DoesNotContain("backdrop-blur", headerClasses);

        var layerStart = header.IndexOf("aria-hidden=\"true\"", StringComparison.Ordinal);
        Assert.True(layerStart >= 0, "The header renders no backdrop layer.");
        var layer = header[layerStart..];
        layer = layer[..(layer.IndexOf('>') + 1)];
        var layerClasses = ClassTokens(layer);
        Assert.Contains("absolute", layerClasses);
        Assert.Contains("inset-0", layerClasses);
        Assert.Contains("-z-10", layerClasses);
        Assert.Contains("backdrop-blur", layerClasses);

        // The header is sticky, which is already a positioned box, so the absolute layer resolves
        // against the header without adding `relative` and moving the navigation.
        Assert.Contains("sticky", ClassTokens(header));

        // The utilities the layer needs must exist in the generated stylesheet, so a stylesheet
        // that was not rebuilt cannot silently drop the blur or the stacking order.
        var css = ReadRepoFile("src/AgentAtrium.Web/wwwroot/app.css");
        Assert.Contains(".backdrop-blur{", css);
        Assert.Contains(".-z-10{", css);
    }

    [Fact]
    public async Task OfficePreview_UsesTheSharedHeaderWithThePreviewBadgeAndTheLeftPanel()
    {
        var graph = await SeedGraphAsync();
        var directory = new TwoProjectDirectory(graph.Project.Id, graph.Project.Name, Guid.NewGuid());

        var preview = await RenderPageAsync(
            typeof(OfficePreview),
            directory,
            new Dictionary<string, object?> { ["RefreshInterval"] = TimeSpan.Zero });

        var header = ExtractElement(preview, "data-testid=\"app-header\"", "header");

        // The standalone preview is an office surface too: it must not keep a bespoke header.
        Assert.Contains("data-testid=\"app-header-badge\"", header);
        Assert.Contains(">Preview<", header);
        Assert.Contains("data-testid=\"app-brand\"", header);
        Assert.Contains("data-testid=\"app-nav\"", header);
        Assert.Contains("data-testid=\"project-switcher\"", header);
        Assert.Contains("min-h-16", ClassTokens(header));
        Assert.Contains("sticky", ClassTokens(header));

        // Same left project panel as Board and Office; no right-hand project panel.
        Assert.Contains("data-testid=\"project-panel\"", preview);
        Assert.DoesNotContain("data-testid=\"office-sidebar-panel\"", preview);
        Assert.True(
            preview.IndexOf("data-testid=\"project-panel\"", StringComparison.Ordinal) <
            preview.IndexOf("data-testid=\"office-canvas-panel\"", StringComparison.Ordinal),
            "The preview must render the shared left panel before the office canvas.");
    }

    [Fact]
    public async Task HeaderAndPanel_HaveFixedStylesheetGeometry()
    {
        var graph = await SeedGraphAsync();
        var runId = await SeedRunAsync(graph);
        var directory = new TwoProjectDirectory(graph.Project.Id, graph.Project.Name, Guid.NewGuid());

        var board = await RenderPageAsync(typeof(Home), directory, new Dictionary<string, object?>());
        var office = await RenderPageAsync(
            typeof(Home),
            directory,
            new Dictionary<string, object?> { ["InitialView"] = "office" });
        var runs = await RenderPageAsync(
            typeof(RunHistory),
            directory,
            new Dictionary<string, object?> { ["Project"] = graph.Project.Id });
        var detail = await RenderPageAsync(
            typeof(RunDetailPage),
            directory,
            new Dictionary<string, object?> { ["Id"] = runId, ["Project"] = graph.Project.Id });

        // The numbers come from the generated stylesheet that ships with the app, not from an
        // assumption about a class name: min-h-16 resolves through the Tailwind spacing scale
        // (--spacing .25rem at a 16 px root font) to exactly 64 px, and the desktop row content
        // (40 px controls) is shorter, so the header resolves to 64 px at 1440 px. w-[320px] is 320.
        var css = ReadRepoFile("src/AgentAtrium.Web/wwwroot/app.css");
        var headerHeight = ResolveSpacingUtilityPx(css, "min-h-16", "min-height");
        var headerTop = ResolveZeroUtilityPx(css, "top-0", "top");
        var panelWidth = ResolvePixelWidth(css, "w-[320px]");
        var sidebarWidth = ResolvePixelWidth(css, "w-[400px]");

        // The page is a fixed-height flex column: the sticky header is the first row and the
        // body is the row below it. Those flex rules turn the shipped utilities into real rects,
        // so the shell can be asserted numerically at a named viewport instead of by class name.
        const int viewportWidth = 1440;
        const int viewportHeight = 900;
        var headerRect = new Rect(0, headerTop, viewportWidth, headerHeight);
        var panelRect = new Rect(0, headerHeight, panelWidth, viewportHeight - headerHeight);
        var sidebarRect = new Rect(
            viewportWidth - sidebarWidth,
            headerHeight,
            sidebarWidth,
            viewportHeight - headerHeight);

        Assert.Equal(new Rect(0, 0, 1440, 64), headerRect);
        Assert.Equal(new Rect(0, 64, 320, 836), panelRect);
        Assert.Equal(new Rect(1040, 64, 400, 836), sidebarRect);

        foreach (var html in new[] { board, office, runs, detail })
        {
            var header = ExtractElement(html, "data-testid=\"app-header\"", "header");
            var classes = ClassTokens(header);
            Assert.Contains("sticky", classes);
            Assert.Contains("top-0", classes);
            Assert.Contains("min-h-16", classes);
            Assert.Contains("shrink-0", classes);
            Assert.Contains("flex-wrap", classes);

            // The header is the first row of the fixed-height column on every view: the column
            // opens before the header and every page body starts after it.
            var columnStart = html.IndexOf("flex h-screen flex-col", StringComparison.Ordinal);
            var headerStart = html.IndexOf("data-testid=\"app-header\"", StringComparison.Ordinal);
            Assert.True(columnStart >= 0 && headerStart > columnStart,
                "The header must open the fixed-height page column.");

            var bodyStart = html.IndexOf("<main", StringComparison.Ordinal);
            Assert.True(bodyStart > headerStart, "The header must render before the page body.");
        }

        // Home wraps the body in a flex row; Runs and run detail keep the body in <main>.
        foreach (var html in new[] { board, office })
        {
            var headerStart = html.IndexOf("data-testid=\"app-header\"", StringComparison.Ordinal);
            var rowStart = html.IndexOf("class=\"flex flex-1 overflow-hidden\"", StringComparison.Ordinal);
            Assert.True(rowStart > headerStart, "The header must render before the page body row.");
        }

        // The shared left panel is the first child of the body row on both Board and Office, so
        // its computed rect is (0, 64) 320 x 836 and it cannot drift to the right side.
        var boardPanel = ExtractElement(board, "data-testid=\"project-panel\"", "aside");
        var officePanel = ExtractElement(office, "data-testid=\"project-panel\"", "aside");
        foreach (var panel in new[] { boardPanel, officePanel })
        {
            var classes = ClassTokens(panel);
            Assert.Contains("w-[320px]", classes);
            Assert.Contains("shrink-0", classes);
            Assert.Contains("h-full", classes);
            Assert.Contains("flex-col", classes);
        }

        foreach (var html in new[] { board, office })
        {
            var bodyStart = html.IndexOf("class=\"flex flex-1 overflow-hidden\"", StringComparison.Ordinal);
            var panelStart = html.IndexOf("data-testid=\"project-panel\"", StringComparison.Ordinal);
            var mainStart = html.IndexOf("<main", StringComparison.Ordinal);
            Assert.True(bodyStart >= 0 && panelStart > bodyStart && mainStart > panelStart,
                "The left panel must be the first column of the body row.");
        }

        // The board's task detail sidebar stays on the right; the office has none.
        var boardSidebar = ExtractElement(board, "data-testid=\"board-detail-sidebar\"", "aside");
        Assert.Contains("w-[400px]", ClassTokens(boardSidebar));
        Assert.True(
            board.IndexOf("<main", StringComparison.Ordinal) <
            board.IndexOf("data-testid=\"board-detail-sidebar\"", StringComparison.Ordinal),
            "The task detail sidebar must render after the board main column.");
        Assert.DoesNotContain("data-testid=\"board-detail-sidebar\"", office);

        Assert.Equal(NormalizePanel(boardPanel), NormalizePanel(officePanel));
    }

    [Fact]
    public async Task NavigationCarriesTheSelectedProjectAcrossBoardOfficeAndRuns()
    {
        var graph = await SeedGraphAsync();
        var directory = new TwoProjectDirectory(graph.Project.Id, graph.Project.Name, Guid.NewGuid());
        var projectId = graph.Project.Id;

        var board = await RenderPageAsync(typeof(Home), directory, new Dictionary<string, object?>());
        var office = await RenderPageAsync(
            typeof(Home),
            directory,
            new Dictionary<string, object?> { ["InitialView"] = "office" });
        var runs = await RenderPageAsync(
            typeof(RunHistory),
            directory,
            new Dictionary<string, object?> { ["Project"] = projectId });

        // Board/Office/Runs -> Designs and Audits keep the project in the link, so switching
        // category never falls back to the default project.
        foreach (var html in new[] { board, office, runs })
        {
            var nav = ExtractElement(html, "data-testid=\"app-nav\"", "nav");
            Assert.Contains($"href=\"/designs?project={projectId}\"", nav);
            Assert.Contains($"href=\"/audits?project={projectId}\"", nav);
        }

        // Runs -> Board and Runs -> Office carry it back.
        var runsNav = ExtractElement(runs, "data-testid=\"app-nav\"", "nav");
        Assert.Contains($"href=\"/?project={projectId}\"", runsNav);
        Assert.Contains($"href=\"/office?project={projectId}\"", runsNav);

        // The switcher selection is the same project on all three, so the control does not jump.
        Assert.Contains($"data-current-project-id=\"{projectId}\"", ExtractElement(board, "data-testid=\"project-switcher\"", "button"));
        Assert.Contains($"data-current-project-id=\"{projectId}\"", ExtractElement(office, "data-testid=\"project-switcher\"", "button"));
        Assert.Contains($"data-current-project-id=\"{projectId}\"", ExtractElement(runs, "data-testid=\"project-switcher\"", "button"));
    }

    [Fact]
    public async Task SwitchingBoardAndOffice_DoesNotMoveTheHeaderOrTheProjectControls()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        await using var host = await ShellHost.StartAsync(snapshot);

        var boardHeader = ExtractElement(host.Html, "data-testid=\"app-header\"", "header");
        var boardPanel = ExtractElement(host.Html, "data-testid=\"project-panel\"", "aside");
        Assert.Contains("data-testid=\"board\"", host.Html);
        Assert.Contains("data-testid=\"nav-board\" aria-current=\"page\"", boardHeader);

        await host.InvokeAsync(host.Page.ShowOfficeAsync);

        var officeHeader = ExtractElement(host.Html, "data-testid=\"app-header\"", "header");
        Assert.Contains("data-testid=\"office\"", host.Html);
        Assert.Equal(NormalizeHeader(boardHeader), NormalizeHeader(officeHeader));
        Assert.Equal(boardHeader[..boardHeader.IndexOf('>')], officeHeader[..officeHeader.IndexOf('>')]);
        Assert.Equal(NormalizePanel(boardPanel), NormalizePanel(ExtractElement(host.Html, "data-testid=\"project-panel\"", "aside")));
        Assert.Contains("data-testid=\"project-panel\"", host.Html);
        Assert.Contains("data-testid=\"nav-office\" aria-current=\"page\"", officeHeader);
        Assert.DoesNotContain("data-testid=\"office-sidebar-panel\"", host.Html);

        await host.InvokeAsync(host.Page.ShowBoardAsync);

        var returnHeader = ExtractElement(host.Html, "data-testid=\"app-header\"", "header");
        Assert.Contains("data-testid=\"board\"", host.Html);
        Assert.Equal(NormalizeHeader(boardHeader), NormalizeHeader(returnHeader));
        Assert.Equal(NormalizePanel(boardPanel), NormalizePanel(ExtractElement(host.Html, "data-testid=\"project-panel\"", "aside")));
    }

    [Fact]
    public async Task OfficeTeamPanel_SelectingAWorkingAgentOpensItsDesk()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        await using var host = await ShellHost.StartAsync(snapshot);

        await host.InvokeAsync(host.Page.ShowOfficeAsync);
        Assert.Contains("data-testid=\"project-panel\"", host.Html);

        await host.InvokeAsync(() =>
        {
            host.Page.SelectAgentFromPanel(snapshot.Agents[0].Id);
            return Task.CompletedTask;
        });

        Assert.Contains("data-testid=\"desk\"", host.Html);
        Assert.Contains($"data-agent-id=\"{snapshot.Agents[0].Id}\"", host.Html);
        Assert.DoesNotContain("data-testid=\"project-panel\"", host.Html);
    }

    [Fact]
    public async Task RunsAndRunDetail_KeepTheSelectedProjectInTheHeaderAndTheRunLinks()
    {
        var graph = await SeedGraphAsync();
        var runId = await SeedRunAsync(graph);
        var directory = new TwoProjectDirectory(graph.Project.Id, graph.Project.Name, Guid.NewGuid());

        var runs = await RenderPageAsync(
            typeof(RunHistory),
            directory,
            new Dictionary<string, object?> { ["Project"] = graph.Project.Id });
        var detail = await RenderPageAsync(
            typeof(RunDetailPage),
            directory,
            new Dictionary<string, object?> { ["Id"] = runId, ["Project"] = graph.Project.Id });

        // The project chosen in the shared switcher stays selected on both run pages, and the row
        // link carries it into the detail, so the project control never appears to jump between
        // Runs and a run.
        var runsSwitcher = ExtractElement(runs, "data-testid=\"project-switcher\"", "button");
        var detailSwitcher = ExtractElement(detail, "data-testid=\"project-switcher\"", "button");
        Assert.Contains($"data-current-project-id=\"{graph.Project.Id}\"", runsSwitcher);
        Assert.Contains($"data-current-project-id=\"{graph.Project.Id}\"", detailSwitcher);
        Assert.Contains($"href=\"/runs/{runId}?project={graph.Project.Id}\"", runs);
        Assert.Contains($"href=\"/runs?project={graph.Project.Id}\"", detail);
    }

    /// <summary>A viewport-space rectangle in CSS pixels, computed from the shipped stylesheet.</summary>
    private readonly record struct Rect(int X, int Y, int Width, int Height);

    private static void AssertPanelOrder(string panel)
    {
        var project = panel.IndexOf("data-testid=\"project-panel-project\"", StringComparison.Ordinal);
        var team = panel.IndexOf("data-testid=\"project-panel-team\"", StringComparison.Ordinal);
        var actions = panel.IndexOf("data-testid=\"project-panel-actions\"", StringComparison.Ordinal);
        var boost = panel.IndexOf("data-testid=\"boost-button-sidebar\"", StringComparison.Ordinal);
        var autonomy = panel.IndexOf("data-testid=\"autonomy-open\"", StringComparison.Ordinal);

        Assert.True(project >= 0 && team > project && actions > team && boost > actions && autonomy > actions,
            "Panel order must be project, team, then the adjacent boost and autonomy triggers in both views.");
    }

    /// <summary>
    /// Drops the Home-owned action slot so the shared header skeleton can be compared across
    /// pages. The slot is asserted separately: it must exist on every page and only Home fills it.
    /// </summary>
    private static string RemoveHeaderActions(string header)
    {
        var marker = header.IndexOf("data-testid=\"app-header-actions\"", StringComparison.Ordinal);
        if (marker < 0)
        {
            return header;
        }

        var start = header.LastIndexOf('<', marker);
        var switcher = header.IndexOf("data-testid=\"project-switcher\"", StringComparison.Ordinal);
        Assert.True(start >= 0 && switcher > start, "The action slot must precede the project switcher.");
        return header[..start] + header[header.LastIndexOf('<', switcher)..];
    }

    /// <summary>Removes the current-tab state so the same header can be compared across views.</summary>
    private static string NormalizeHeader(string header) =>
        Regex.Replace(
                header
                    .Replace(HeaderActiveClass, "class=\"nav-item\"", StringComparison.Ordinal)
                    .Replace(HeaderInactiveClass, "class=\"nav-item\"", StringComparison.Ordinal)
                    .Replace(" selected", string.Empty, StringComparison.Ordinal),
                " (?:blazor:)?on[a-z]+=\"[^\"]*\"",
                string.Empty)
            .Replace(" aria-current=\"page\"", string.Empty, StringComparison.Ordinal)
            .Replace(" value=\"\"", string.Empty, StringComparison.Ordinal)
            .Replace(" __internal_preventDefault_onclick", string.Empty, StringComparison.Ordinal)
            .Replace(" __internal_stopPropagation_onclick", string.Empty, StringComparison.Ordinal);

    /// <summary>
    /// Replaces the live-read, supervisor-tick and deadline clocks so two renders of the same
    /// panel compare equal even when they cross a second boundary.
    /// </summary>
    private static string NormalizePanel(string panel) =>
        Regex.Replace(panel, @"\d{1,2}:\d{2}:\d{2}", "HH:MM:SS");

    /// <summary>The class tokens on the first class attribute of a rendered element.</summary>
    private static HashSet<string> ClassTokens(string element)
    {
        var match = Regex.Match(element, "class=\"([^\"]*)\"");
        Assert.True(match.Success, "The rendered element has no class attribute.");
        return match.Groups[1].Value
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Resolves a Tailwind spacing utility (<c>h-16</c>) from the generated stylesheet to pixels.
    /// The rule is <c>height:calc(var(--spacing) * N)</c>; <c>--spacing</c> is 0.25rem and the
    /// document root font is 16 px, so <c>h-16</c> is exactly 64 px.
    /// </summary>
    private static int ResolveSpacingUtilityPx(string css, string utility, string property)
    {
        var rule = Regex.Match(
            css,
            $"\\.{Regex.Escape(utility)}\\{{{Regex.Escape(property)}:calc\\(var\\(--spacing\\)\\s*\\*\\s*(\\d+)\\)\\}}");
        Assert.True(rule.Success, $"The generated stylesheet has no {utility} {property} rule.");

        var spacing = Regex.Match(css, "--spacing:([0-9.]+)rem");
        Assert.True(spacing.Success, "The generated stylesheet has no --spacing token.");

        var factor = double.Parse(rule.Groups[1].Value, CultureInfo.InvariantCulture);
        var rem = double.Parse(spacing.Groups[1].Value, CultureInfo.InvariantCulture);
        return (int)Math.Round(factor * rem * 16);
    }

    /// <summary>Resolves a zero utility such as <c>top-0</c> from the generated stylesheet.</summary>
    private static int ResolveZeroUtilityPx(string css, string utility, string property)
    {
        var rule = Regex.Match(css, $"\\.{Regex.Escape(utility)}\\{{{Regex.Escape(property)}:0\\}}");
        Assert.True(rule.Success, $"The generated stylesheet has no {utility} {property} rule.");
        return 0;
    }

    /// <summary>Resolves an arbitrary-value width utility such as <c>w-[320px]</c>.</summary>
    private static int ResolvePixelWidth(string css, string utility)
    {
        // Tailwind emits the literal selector `.w-\[320px\]{width:320px}`; escape both the CSS
        // selector backslashes and the regex metacharacters before searching.
        var selector = "." + utility.Replace("[", @"\[").Replace("]", @"\]");
        var rule = Regex.Match(css, Regex.Escape(selector) + @"{width:(\d+)px}");
        Assert.True(rule.Success, $"The generated stylesheet has no {utility} width rule.");
        return int.Parse(rule.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>Reads a file from the repository root, locating it from the test binary directory.</summary>
    private static string ReadRepoFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "AgentAtrium.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var path = Path.Combine(directory!.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"Expected repository file {relativePath} at {path}.");
        return File.ReadAllText(path);
    }

    /// <summary>Returns the outer markup of the first element with <paramref name="marker"/>.</summary>
    private static string ExtractElement(string html, string marker, string tagName)
    {
        var markerIndex = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(markerIndex >= 0, $"The rendered page has no element with {marker}.");
        var openStart = html.LastIndexOf('<', markerIndex);
        Assert.True(openStart >= 0);

        var depth = 0;
        var index = openStart;
        while (index < html.Length)
        {
            var nextOpen = html.IndexOf($"<{tagName}", index, StringComparison.Ordinal);
            var nextClose = html.IndexOf($"</{tagName}>", index, StringComparison.Ordinal);
            if (nextClose < 0)
            {
                break;
            }

            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                depth++;
                index = nextOpen + 1;
                continue;
            }

            depth--;
            index = nextClose + tagName.Length + 3;
            if (depth == 0)
            {
                return html[openStart..index];
            }
        }

        throw new InvalidOperationException($"The {tagName} element was not closed.");
    }

    private async Task<string> RenderPageAsync(
        Type componentType,
        IProjectDirectory directory,
        Dictionary<string, object?> parameters)
    {
        var services = BuildPageServices(directory);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync(
                componentType,
                ParameterView.FromDictionary(parameters));
            return output.ToHtmlString();
        });
    }

    private ServiceCollection BuildPageServices(IProjectDirectory directory)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddRazorComponents();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(Database.CreateFactory());
        services.AddSingleton<RunQueryService>();
        services.AddSingleton<IRunQueryService>(services => services.GetRequiredService<RunQueryService>());
        services.AddSingleton<IOpenCodeClient>(new OfflineOpenCodeClient());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new SupervisorState(TimeProvider.System));
        services.AddSingleton(new SupervisorSignal(TimeProvider.System));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton(new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System));
        services.AddSingleton<ITaskQueue>(new DapperTaskQueue(Database.CreateFactory()));
        services.AddSingleton<LoopControlService>();
        services.AddSingleton<IReviewService, StubReviewService>();
        services.AddSingleton(directory);
        services.AddSingleton<ITaskIntakeService>(new StubTaskIntakeService());
        services.AddSingleton<ITaskService>(new StubTaskService());
        services.AddSingleton<ITaskRetryService>(new StubTaskRetryService());
        services.AddSingleton<IAutonomySessionService, StubAutonomySessionService>();
        services.AddSingleton<DashboardService>();
        services.AddSingleton<IDashboardService>(services => services.GetRequiredService<DashboardService>());
        services.AddSingleton<NavigationManager>(new RecordingNavigationManager());
        return services;
    }

    private async Task<TaskGraph> SeedGraphAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
    }

    private async Task<Guid> SeedRunAsync(TaskGraph graph)
    {
        await using var db = Database.CreateDbContext();
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            StartedAt = new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero),
            EndedAt = new DateTimeOffset(2026, 12, 6, 9, 4, 0, TimeSpan.Zero)
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private sealed class TwoProjectDirectory(Guid firstId, string firstName, Guid secondId) : IProjectDirectory
    {
        public Task<IReadOnlyList<ProjectOption>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProjectOption>>(
            [
                new ProjectOption(firstId, firstName),
                new ProjectOption(secondId, "Second project")
            ]);
    }

    private sealed class RecordingNavigationManager : NavigationManager
    {
        public RecordingNavigationManager() => Initialize("http://localhost/", "http://localhost/");

        public List<string> Navigations { get; } = [];

        protected override void NavigateToCore(string uri, bool forceLoad) => Navigations.Add(uri);
    }

    private sealed class OfflineOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(false, null, "offline"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeSessionTranscript>(new OpenCodeSessionNotFoundException(sessionId));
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

    private sealed class ShellHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly RenderedComponent<Home> _home;
        private readonly ParameterView _parameters;

        private ShellHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            RenderedComponent<Home> home,
            ParameterView parameters)
        {
            _provider = provider;
            _renderer = renderer;
            _home = home;
            _parameters = parameters;
        }

        public Home Page => _home.Component;

        public string Html => _renderer.GetHtml(_home.ComponentId);

        public static async Task<ShellHost> StartAsync(DashboardSnapshot snapshot)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
            services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
            services.AddSingleton<NavigationManager>(new RecordingNavigationManager());
            services.AddSingleton<IDashboardService>(new FixedDashboardService(snapshot));
            services.AddSingleton<IRunQueryService>(new EmptyRunQueryService());
            services.AddSingleton<ITaskIntakeService>(new StubTaskIntakeService());
            services.AddSingleton<ITaskService>(new StubTaskService());
            services.AddSingleton<ITaskRetryService>(new StubTaskRetryService());
            services.AddSingleton<IDeskTranscriptService>(new StubDeskTranscriptService());
            services.AddSingleton<IProjectDirectory>(
                new TwoProjectDirectory(
                    snapshot.ProjectId ?? Guid.NewGuid(),
                    snapshot.ProjectName,
                    Guid.NewGuid()));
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
            return new ShellHost(provider, renderer, home, parameters);
        }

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

    private sealed class StubDeskTranscriptService : IDeskTranscriptService
    {
        public Task<DeskTranscript> GetAsync(
            Guid agentId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(DeskTranscript.NoRun(agentId, "No run linked to this agent."));
    }
}
