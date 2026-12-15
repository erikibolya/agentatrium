using System.Reflection;
using Microsoft.AspNetCore.Components;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The UI polish pass is a design contract as well as code. These tests keep the documented
/// palette, the shared card language and the office canvas dimensions from drifting silently.
/// </summary>
public sealed class UiPolishContractTests
{
    [Fact]
    public void UiPolishDoc_RecordsThePaletteTypographyAndOfficeLayout()
    {
        var doc = ReadRepoFile("docs/UI_POLISH.md");

        foreach (var token in new[]
                 {
                     "#0f172a", "#111827", "#1e293b", "#172033", "#334155",
                     "#e2e8f0", "#94a3b8", "#38bdf8", "#f472b6", "#fbbf24",
                     "#a3e635", "#f87171", "#34d399"
                 })
        {
            Assert.Contains(token, doc, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("rounded-2xl", doc);
        Assert.Contains("1440x810", doc);
        Assert.Contains("12–13", doc);
        Assert.Contains("ORIGINAL", doc, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GeneratedCss_ContainsTheSharedPaletteAndCardUtilities()
    {
        var css = ReadRepoFile("src/AgentAtrium.Web/wwwroot/app.css");

        foreach (var token in new[]
                 {
                     "#0f172a", "#111827", "#1e293b", "#334155",
                     "#e2e8f0", "#94a3b8", "#38bdf8", "#f472b6",
                     "#fbbf24", "#a3e635", "#f87171", "#34d399"
                 })
        {
            Assert.Contains(token, css, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains(".atrium-panel", css);
        Assert.Contains(".atrium-card", css);
        Assert.Contains(".atrium-label", css);
    }

    [Fact]
    public void NarrowScreens_ExposeTheProjectPanelDrawerAndSupervisorModalWithoutChangingTheDesktopSidebar()
    {
        var home = ReadRepoFile("src/AgentAtrium.Web/Components/Pages/Home.razor");
        var panelFile = ReadRepoFile("src/AgentAtrium.Web/Components/Dashboard/ProjectPanel.razor");
        var modal = ReadRepoFile("src/AgentAtrium.Web/Components/Dashboard/SupervisorModal.razor");
        var openCode = ReadRepoFile("src/AgentAtrium.Web/Components/Dashboard/OpenCodePanel.razor");
        var panel = ReadRepoFile("src/AgentAtrium.Web/Components/Dashboard/LoopPanel.razor");

        Assert.Contains("<ProjectPanel Snapshot=\"Snapshot\"", home);
        Assert.Contains("<SupervisorModal Snapshot=\"Snapshot\"", home);
        Assert.Contains("data-testid=\"project-panel-toggle\"", home);
        Assert.Contains("data-testid=\"project-panel-backdrop\"", home);
        Assert.DoesNotContain("<LoopPanelDrawer", home);
        Assert.Contains("hidden h-full w-[320px] shrink-0 flex-col overflow-hidden border-r border-[#334155] bg-[#0f172a]/70 lg:flex", panelFile);
        Assert.Contains("data-testid=\"boost-button-sidebar\"", panelFile);
        Assert.Contains("AutonomyDevelopmentDialog", panelFile);
        Assert.DoesNotContain("LoopPanel", panelFile);
        Assert.DoesNotContain("OpenCodePanel", panelFile);

        Assert.Contains("fixed bottom-4 left-4", modal);
        Assert.Contains("data-testid=\"supervisor-modal-trigger\"", modal);
        Assert.Contains("data-testid=\"supervisor-modal\"", modal);
        Assert.Contains("aria-modal=\"true\"", modal);
        Assert.Contains("@onkeydown=\"OnKeyDown\"", modal);
        Assert.Contains("Escape", modal);
        Assert.Contains("<LoopPanel", modal);
        Assert.Contains("<OpenCodePanel", modal);
        Assert.Contains("data-testid=\"supervisor-modal-opencode\"", openCode);

        // Keyboard entry and exit: focus moves into the dialog and back to the trigger; Escape
        // closes it, as it does for every other modal surface.
        Assert.Contains("tabindex=\"-1\"", modal);
        Assert.Contains("autofocus", modal);
        Assert.Contains("UiText.ProjectPanel.SupervisorOpenHint", modal);
        Assert.Contains("FocusAsync(_closeButton)", modal);
        Assert.Contains("FocusAsync(_triggerButton)", modal);

        // The loop panel keeps the unprefixed desktop ids while supporting the narrow prefix.
        Assert.Contains("public string IdPrefix { get; set; } = string.Empty;", panel);
        Assert.Contains("public string ActionPrefix { get; set; } = string.Empty;", panel);
        Assert.Contains("data-testid=\"@($\"{IdPrefix}loop-concurrency\")\"", panel);
        Assert.Contains("data-loop-action=\"@($\"{ActionPrefix}pause\")\"", panel);
    }

    [Fact]
    public void NarrowScreens_AreHiddenFromLgUpByTheGeneratedUtility()
    {
        var css = ReadRepoFile("src/AgentAtrium.Web/wwwroot/app.css");

        // Tailwind's lg breakpoint is 64rem (1024 px). The drawer wrapper is inside that media
        // query, so the narrow doorway covers 360-1023 px and disappears at 1024 px and above.
        Assert.Contains("@media (min-width:64rem){", css);
        Assert.Contains(".lg\\:hidden{display:none}", css);
        Assert.Contains(".sm\\:w-\\[420px\\]{width:420px}", css);
        Assert.Contains(".max-h-\\[85vh\\]{max-height:85vh}", css);
    }

    [Fact]
    public void TemporaryBoostOverlay_HasACompiledFixedWidthAndShrinkCap()
    {
        // The office badge floats over the canvas at a fixed 360 px and shrinks below that on a
        // phone. This is geometry, not decoration: the previous arbitrary value was missing the
        // spaces `calc()` requires, so it compiled to nothing and the card stretched across the
        // floor. Assert both the source classes and the rules in the ship artifact.
        var razor = ReadRepoFile("src/AgentAtrium.Web/Components/Office/PixelOfficeView.razor");
        var css = ReadRepoFile("src/AgentAtrium.Web/wwwroot/app.css");

        Assert.Contains("w-[360px]", razor);
        Assert.Contains("max-w-[calc(100%_-_2rem)]", razor);
        Assert.DoesNotContain("w-[min(360px,calc(100%-2rem))]", razor);

        Assert.Contains(".w-\\[360px\\]{width:360px}", css);
        Assert.Contains(
            ".max-w-\\[calc\\(100\\%_-_2rem\\)\\]{max-width:calc(100% - 2rem)}",
            css);
    }

    [Fact]
    public void GeneratedCss_ContainsTheTemporaryBoostBadgeUtilities()
    {
        // These utilities appear only in the boost badge, its dialog and the office overlay. A
        // stale bundle once dropped them, so the deployed card lost its padding, stacking and
        // hover states. Keep the ship artifact in sync with the markup.
        var css = ReadRepoFile("src/AgentAtrium.Web/wwwroot/app.css");

        foreach (var utility in new[]
                 {
                     ".top-4{", ".z-10{", ".pointer-events-auto{", ".mr-auto{",
                     ".duration-300{", ".transition-\\[width\\]{",
                     ".border-red-300\\/35{", ".hover\\:border-red-300\\/70:hover{",
                     ".max-h-\\[92vh\\]{"
                 })
        {
            Assert.Contains(utility, css, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void GeneratedCss_ContainsThePriorityPickerUtilities()
    {
        // The picker is an absolutely positioned popover with a five-column grid. These classes
        // are only produced by the Tailwind build, so a stale bundle silently breaks the control.
        var css = ReadRepoFile("src/AgentAtrium.Web/wwwroot/app.css");

        foreach (var utility in new[]
                 {
                     ".right-0", ".top-full", ".z-30", ".z-40", ".grid-cols-5"
                 })
        {
            Assert.Contains(utility, css, StringComparison.Ordinal);
        }

        Assert.Contains(".w-\\[208px\\]", css, StringComparison.Ordinal);
    }

    [Fact]
    public void SharedProjectPanel_UsesTheSharedCardLanguageAndReadableType()
    {
        var razor = ReadRepoFile("src/AgentAtrium.Web/Components/Dashboard/ProjectPanel.razor");
        var modal = ReadRepoFile("src/AgentAtrium.Web/Components/Dashboard/SupervisorModal.razor");

        Assert.Contains("rounded-2xl", razor);
        Assert.Contains("border-[#334155]", razor);
        Assert.Contains("bg-[#0f172a]", razor);
        Assert.Contains("bg-[#172033]", razor);
        Assert.Contains("text-[13px]", razor);
        Assert.Contains("AutonomyDevelopmentDialog", razor);
        Assert.Contains("UiText.ProjectPanel.Team", razor);
        Assert.Contains("data-testid=\"project-panel\"", razor);
        Assert.Contains("UiText.ProjectPanel.SupervisorOpen", modal);
        Assert.Contains("LoopPanel", modal);
        Assert.Contains("OpenCodePanel", modal);
    }

    [Fact]
    public void PixelOfficeView_IsCanvasOnlyWithoutARightHandPanel()
    {
        var razor = ReadRepoFile("src/AgentAtrium.Web/Components/Office/PixelOfficeView.razor");

        Assert.Contains("data-layout=\"canvas\"", razor);
        Assert.DoesNotContain("xl:flex-row", razor);
        Assert.DoesNotContain("xl:w-[360px]", razor);
        Assert.DoesNotContain("2xl:w-[380px]", razor);
        Assert.DoesNotContain("data-testid=\"office-sidebar-panel\"", razor);
        Assert.DoesNotContain("OfficeSidebar", razor);
        Assert.DoesNotContain("data-office-action=\"back-to-board\"", razor);
        Assert.DoesNotContain("data-office-action=\"runs\"", razor);
    }

    [Fact]
    public void PixelCanvas_KeepsThe1440x810GridAndDropsTheDecorativeClutter()
    {
        var canvas = ReadRepoFile("web/src/office-pixel.ts");
        var geometry = ReadRepoFile("web/src/office-geometry.ts");

        Assert.Contains("export const DESIGN_WIDTH = 1440;", geometry);
        Assert.Contains("export const DESIGN_HEIGHT = 810;", geometry);
        Assert.Contains("export const PIXEL = 2;", geometry);
        Assert.Contains("export const DESK_WIDTH = 300;", geometry);
        Assert.Contains("export const DESK_HEIGHT = 108;", geometry);
        Assert.Contains("export const DESK_COLUMNS = 4;", geometry);
        Assert.Contains("export const APPROVAL_MIN_Y = 680;", geometry);
        Assert.Contains("export function approvalHitRect", geometry);
        Assert.Contains("export function worldHeight", geometry);
        Assert.Contains("export const STATE_RINGS", geometry);
        Assert.Contains("officeHitAreas", geometry);
        Assert.Contains("Assets.load", canvas);
        Assert.Contains("SPRITE_FILES", canvas);
        Assert.Contains("LOUNGE", canvas);
        Assert.Contains("KITCHEN", canvas);
        Assert.Contains("MEETING · DECORATION", canvas);
        Assert.DoesNotContain("OPEN DESK", canvas, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("drawEmptyRow", canvas);
        Assert.Contains("hitTest", canvas);
        Assert.Contains("deskIndex", canvas);
    }

    [Fact]
    public void LightMode_LivesInAccountPreferencesAndKeepsItsPaletteOverride()
    {
        var navigation = ReadRepoFile("src/AgentAtrium.Web/Components/Layout/AppNavigation.razor");
        var preferences = ReadRepoFile("src/AgentAtrium.Web/Components/Layout/AccountPreferences.razor");
        var account = ReadRepoFile("src/AgentAtrium.Web/Components/Pages/AccountPage.razor");
        Assert.DoesNotContain("ThemeToggle", navigation);
        Assert.DoesNotContain("language-switcher", navigation);
        Assert.Contains("data-testid=\"preferences-theme-dark\"", preferences);
        Assert.Contains("data-testid=\"preferences-theme-light\"", preferences);
        Assert.Contains("data-testid=\"preferences-language-en\"", preferences);
        Assert.Contains("data-testid=\"preferences-language-cs\"", preferences);
        Assert.Contains("atriumSetTheme", preferences);
        Assert.Contains("<AccountPreferences />", account);

        var css = ReadRepoFile("web/src/app.css");
        Assert.Contains("html.light", css);
        Assert.Contains("--color-atrium-bg: #f4f7fb", css);
        Assert.Contains("[class^=\"bg-[#0b1120]\"]", css);

        var script = ReadRepoFile("src/AgentAtrium.Web/wwwroot/js/theme.js");
        Assert.Contains("atriumToggleTheme", script);
        Assert.Contains("atriumSetTheme", script);
        Assert.Contains("atriumGetTheme", script);
    }

    [Fact]
    public void OfficeRoute_ExistsForTheSharedNavigation()
    {
        var route = typeof(AgentAtrium.Web.Components.Pages.OfficePage)
            .GetCustomAttributes<RouteAttribute>()
            .Single();

        Assert.Equal("/office", route.Template);
    }

    [Fact]
    public void OfficeLayoutDoc_IsLinkedFromOfficeAndSpec()
    {
        var layout = ReadRepoFile("docs/OFFICE_LAYOUT.md");
        var office = ReadRepoFile("docs/OFFICE.md");
        var spec = ReadRepoFile("docs/SPEC.md");

        Assert.Contains("[OFFICE_LAYOUT.md](OFFICE_LAYOUT.md)", office);
        Assert.Contains("docs/OFFICE_LAYOUT.md", spec);

        foreach (var token in new[]
                 {
                     "1440 x 810",
                     "52.5",
                     "397.5",
                     "742.5",
                     "1087.5",
                     "No tasks in review.",
                     "MEETING · DECORATION",
                     "Meeting room — decoration only. AgentAtrium does not schedule or record meetings.",
                     "Rooms are decoration. Coordination happens in tasks and review.",
                     "approval",
                     "hit-target",
                     "status rings"
                 })
        {
            Assert.Contains(token, layout, StringComparison.OrdinalIgnoreCase);
        }
    }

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
}
