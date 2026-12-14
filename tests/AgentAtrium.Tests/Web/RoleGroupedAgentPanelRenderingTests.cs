#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Independent verification of the role grouping in the shared left project panel. The roster has
/// one repeated role (two Programmers) and one single-agent role (one Designer), so one render
/// proves both branches at once:
/// <list type="bullet">
///   <item>a role with one agent keeps the pre-change row markup and is not wrapped in group chrome;</item>
///   <item>a role with two or more agents renders exactly one group, headed by the role display
///         name, containing only that role's rows and showing the role text once;</item>
///   <item>the board and the office render the same panel, selection still maps to the clicked
///         agent, and Czech mode localizes the role heading and the single row's role label.</item>
/// </list>
/// Static assertions use <see cref="HtmlRenderer"/> over the real <see cref="Home"/> page, matching
/// the shell-layout and project-panel rendering tests. The click assertions use
/// <see cref="ComponentTestRenderer"/> so the real <c>onclick</c> callback runs and the page
/// re-renders.
/// </summary>
public sealed class RoleGroupedAgentPanelRenderingTests
{
    private static readonly Guid MiloId = Guid.Parse("a1111111-1111-4111-8111-111111111111");
    private static readonly Guid SolId = Guid.Parse("a2222222-2222-4222-8222-222222222222");
    private static readonly Guid NovaId = Guid.Parse("a3333333-3333-4333-8333-333333333333");

    private const string UnselectedAgentRowClass =
        "flex w-full items-center gap-2.5 rounded-xl border px-2.5 py-2 transition border-transparent hover:border-[#334155] hover:bg-[#172033]";

    [Fact]
    public async Task Board_SingleAgentRole_KeepsThePreChangeRow_andHasNoGroupChrome()
    {
        var html = await RenderHomeAsync("board");
        var panel = ParsePanel(html);
        var team = ParseTeam(panel);
        var rows = AgentRows(team);

        var designer = Assert.Single(rows, row => AgentId(row) == NovaId);

        // The single-agent role keeps exactly the row structure and classes it had before grouping:
        // the avatar, the name/role stack and the state dot, with the role shown in the row.
        Assert.Equal(UnselectedAgentRowClass, (string?)designer.Attribute("class"));
        Assert.NotNull(designer.Descendants().SingleOrDefault(e => TestId(e) == "agent-look"));
        Assert.Contains("Nova", ElementText(designer));
        Assert.Contains("Designer", ElementText(designer));
        Assert.Equal("false", (string?)designer.Attribute("data-selected"));

        // No role heading exists for the single-agent role, and no ancestor between the row and the
        // team section supplies group chrome.
        Assert.Empty(RoleHeadings(team, "Designer"));
        Assert.DoesNotContain(
            designer.Ancestors().TakeWhile(ancestor => ancestor != team),
            ancestor => TestId(ancestor) == "project-panel-agent-group");
        Assert.DoesNotContain(
            designer.Ancestors().TakeWhile(ancestor => ancestor != team),
            ancestor => RoleHeadings(ancestor, "Designer").Count > 0);
    }

    [Fact]
    public async Task Board_RepeatedRole_RendersOneRoleHeadedGroup_withOnlyItsAgents_andNoDuplicates()
    {
        var html = await RenderHomeAsync("board");
        var panel = ParsePanel(html);
        var team = ParseTeam(panel);

        // One heading, above the rows, named with the role display name.
        var heading = AssertSingleRoleHeading(team, "Programmer");

        // The repeated role renders exactly one group container, labelled by its role heading and
        // carrying the localized role display name.
        var group = Assert.Single(
            team.Descendants(),
            element => TestId(element) == "project-panel-agent-group");
        Assert.Equal("Programmer", (string?)group.Attribute("data-role"));
        Assert.Equal(heading, group.Descendants().Single(element => TestId(element) == "project-panel-role-heading"));
        Assert.Equal(
            heading.Attribute("id")!.Value,
            (string?)group.Attribute("aria-labelledby"));

        var inside = AgentRows(group);
        Assert.Equal(2, inside.Count);
        Assert.Equal(
            new[] { MiloId, SolId }.OrderBy(id => id),
            inside.Select(AgentId).OrderBy(id => id));

        // The only rows inside the group are the repeated role's two agents: the single Designer
        // row is outside it.
        Assert.DoesNotContain(inside, row => AgentId(row) == NovaId);

        // The heading renders before every row in its group.
        var documentOrder = team.Descendants().ToList();
        Assert.True(
            documentOrder.IndexOf(heading) < documentOrder.IndexOf(inside[0]),
            "The role heading must render above its agent rows.");

        // The group reduces repeated role text: the role name appears once, as the heading, not
        // once per agent row.
        Assert.Equal(1, RoleTextCount(team, "Programmer"));
        Assert.Equal(1, RoleTextCount(team, "Designer"));

        // No agent renders twice anywhere in the shared panel.
        var panelIds = AllAgentIds(panel);
        Assert.Equal(3, panelIds.Count);
        Assert.Equal(3, panelIds.Distinct().Count());
        Assert.Single(panelIds, id => id == MiloId);
        Assert.Single(panelIds, id => id == SolId);
        Assert.Single(panelIds, id => id == NovaId);

        // And no second group exists for the same role.
        AssertSingleRoleHeading(team, "Programmer");
    }

    [Fact]
    public async Task BoardAndOffice_RenderTheSameRoleGroupedPanel()
    {
        var boardHtml = await RenderHomeAsync("board");
        var officeHtml = await RenderHomeAsync("office");

        var boardPanel = ExtractElement(boardHtml, "data-testid=\"project-panel\"", "aside");
        var officePanel = ExtractElement(officeHtml, "data-testid=\"project-panel\"", "aside");

        // This is the ShellLayoutRenderingTests parity contract: one shared 320 px panel, same
        // content and order on both surfaces once the live clock is normalised.
        Assert.Equal(NormalizePanel(boardPanel), NormalizePanel(officePanel));
        Assert.Contains("w-[320px]", boardPanel);
        Assert.Contains("w-[320px]", officePanel);

        foreach (var panel in new[] { ParsePanel(boardHtml), ParsePanel(officeHtml) })
        {
            var team = ParseTeam(panel);
            AssertSingleRoleHeading(team, "Programmer");
            Assert.Empty(RoleHeadings(team, "Designer"));
            Assert.Single(AgentRows(team), row => AgentId(row) == NovaId);
        }
    }

    [Fact]
    public async Task ClickingAnAgentInsideAGroup_RaisesOnSelectAgentWithThatId()
    {
        Guid? received = null;
        var snapshot = CreateSnapshot();

        var services = BuildServices(snapshot);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);

        var panel = await renderer.RenderAsync<ProjectPanel>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["ProjectId"] = snapshot.ProjectId,
                ["SelectedAgentId"] = null,
                ["OnSelectAgent"] = EventCallback.Factory.Create<Guid>(
                    this,
                    id =>
                    {
                        received = id;
                    }),
                ["LiveState"] = "live",
                ["LiveText"] = "Live"
            }));

        // Sol is the second Programmer, i.e. a row inside the repeated role's group.
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            panel.ComponentId,
            "data-agent-id",
            SolId.ToString(),
            "onclick",
            new MouseEventArgs()));

        Assert.Equal(SolId, received);

        var rows = AgentRows(ParseTeam(ParsePanel(renderer.GetHtml(panel.ComponentId))));
        Assert.Single(rows, row => AgentId(row) == SolId);
    }

    [Fact]
    public async Task ClickingAGroupedAgentOnTheBoard_KeepsThatRowSelected()
    {
        var snapshot = CreateSnapshot();
        await using var host = await HomeHost.StartAsync(snapshot);

        await host.ClickAgentAsync(SolId);

        var rows = AgentRows(ParseTeam(ParsePanel(host.Html)));

        Assert.Equal(
            "true",
            (string?)Assert.Single(rows, row => AgentId(row) == SolId).Attribute("data-selected"));
        Assert.Equal(
            "false",
            (string?)Assert.Single(rows, row => AgentId(row) == MiloId).Attribute("data-selected"));
        Assert.Equal(
            "false",
            (string?)Assert.Single(rows, row => AgentId(row) == NovaId).Attribute("data-selected"));
    }

    [Fact]
    public async Task MixedRoster_GroupsOnlyTheRepeatedRole_andKeepsTheSelectedAgentMarked()
    {
        var snapshot = CreateSnapshot();
        var html = await RenderPanelAsync(snapshot, SolId);
        var team = ParseTeam(ParsePanel(html));

        // Exactly one group exists, for the repeated Programmer role, carrying the role display
        // name as data-role and its heading as the accessible name.
        var group = Assert.Single(
            team.Descendants(),
            element => TestId(element) == "project-panel-agent-group");
        Assert.Equal("Programmer", (string?)group.Attribute("data-role"));

        var heading = Assert.Single(
            group.Descendants(),
            element => TestId(element) == "project-panel-role-heading");
        Assert.Equal("Programmer", ElementText(heading));
        Assert.Equal(
            heading.Attribute("id")!.Value,
            (string?)group.Attribute("aria-labelledby"));

        // Only the repeated role's agents are listed inside the group, in roster order, with both
        // names, and without the redundant per-row role label.
        var rows = AgentRows(group);
        Assert.Equal(new[] { MiloId, SolId }, rows.Select(AgentId));
        Assert.Equal(new[] { "Milo", "Sol" }, rows.Select(ElementText));
        Assert.Equal(1, RoleTextCount(group, "Programmer"));

        // The heading renders above the first agent row of its group.
        var documentOrder = group.Descendants().ToList();
        Assert.True(
            documentOrder.IndexOf(heading) < documentOrder.IndexOf(rows[0]),
            "The role heading must render above its agent rows.");

        // Selection still marks exactly the selected agent inside the group.
        Assert.Equal(
            "true",
            (string?)Assert.Single(rows, row => AgentId(row) == SolId).Attribute("data-selected"));
        Assert.Equal(
            "false",
            (string?)Assert.Single(rows, row => AgentId(row) == MiloId).Attribute("data-selected"));

        // The single-agent role keeps the unchanged plain row: same classes, its role label and no
        // group chrome around it.
        var designer = Assert.Single(AgentRows(team), row => AgentId(row) == NovaId);
        Assert.Equal(UnselectedAgentRowClass, (string?)designer.Attribute("class"));
        Assert.Equal("Nova Designer", ElementText(designer));
        Assert.Equal("false", (string?)designer.Attribute("data-selected"));
        Assert.DoesNotContain(
            designer.Ancestors().TakeWhile(ancestor => ancestor != team),
            ancestor => TestId(ancestor) == "project-panel-agent-group");

        // The full team order matches the roster: the repeated role's rows stay together in
        // first-seen role order, followed by the single-agent role.
        Assert.Equal(new[] { MiloId, SolId, NovaId }, AgentRows(team).Select(AgentId));
    }

    [Fact]
    public async Task CzechMode_RendersTheCzechRoleHeading_andTheCzechSingleRowLabel()
    {
        using var culture = CultureScope.Use("cs");

        var html = await RenderHomeAsync("board");
        var team = ParseTeam(ParsePanel(html));

        // The group heading and the single-agent row both use the catalog's Czech display name,
        // while the automation hooks stay English.
        AssertSingleRoleHeading(team, "Programátor");
        Assert.Empty(RoleHeadings(team, "Programmer"));

        // The group container carries the Czech display name, not the stored role identifier.
        var group = Assert.Single(
            team.Descendants(),
            element => TestId(element) == "project-panel-agent-group");
        Assert.Equal("Programátor", (string?)group.Attribute("data-role"));

        var designer = Assert.Single(AgentRows(team), row => AgentId(row) == NovaId);
        Assert.Contains("Designér", ElementText(designer));
        Assert.DoesNotContain("Programátor", ElementText(designer));
        Assert.Equal(1, RoleTextCount(team, "Programátor"));
        Assert.Equal(1, RoleTextCount(team, "Designér"));

        Assert.Contains("data-testid=\"project-panel-agent\"", WebUtility.HtmlDecode(html));
    }

    private static IReadOnlyList<AgentCard> Roster() =>
    [
        new(MiloId, "Milo", "Programmer", "MI", "#67e8f9", AgentState.Idle,
            null, 1, OfficeTestSupport.Now.AddMinutes(-12), 3.41m, "tide"),
        new(SolId, "Sol", "Programmer", "SO", "#f472b6", AgentState.Idle,
            null, 2, OfficeTestSupport.Now.AddMinutes(-40), 2.10m, "sprout"),
        new(NovaId, "Nova", "Designer", "NO", "#a78bfa", AgentState.Idle,
            null, 3, OfficeTestSupport.Now.AddMinutes(-4), 0.94m, "ember")
    ];

    private static DashboardSnapshot CreateSnapshot() =>
        OfficeTestSupport.CreateSnapshot(agents: Roster(), tasks: []);

    private static async Task<string> RenderHomeAsync(string view)
    {
        var services = BuildServices(CreateSnapshot());
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = view == "board"
                ? ParameterView.Empty
                : ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["InitialView"] = "office"
                });
            var output = await renderer.RenderComponentAsync<Home>(parameters);
            return output.ToHtmlString();
        });
    }

    /// <summary>Renders the shared panel alone with an explicit selection, as the board does.</summary>
    private static async Task<string> RenderPanelAsync(DashboardSnapshot snapshot, Guid? selectedAgentId)
    {
        var services = BuildServices(snapshot);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<ProjectPanel>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Snapshot"] = snapshot,
                    ["ProjectId"] = snapshot.ProjectId,
                    ["SelectedAgentId"] = selectedAgentId,
                    ["LiveState"] = "live",
                    ["LiveText"] = "Live"
                }));
            return output.ToHtmlString();
        });
    }

    private static ServiceCollection BuildServices(DashboardSnapshot snapshot)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new FakeJSRuntime());
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        services.AddSingleton<IDashboardService>(new FixedDashboardService(snapshot));
        services.AddSingleton<IRunQueryService>(new EmptyRunQueryService());
        services.AddSingleton<ITaskIntakeService>(new StubTaskIntakeService());
        services.AddSingleton<IDeskTranscriptService>(new StubDeskTranscriptService());
        HomeLiveRenderingTests.AddBoardServices(services);
        services.AddRazorComponents();
        return services;
    }

    /// <summary>The rendered project panel, parsed from the page so ancestor/sibling rules are real DOM rules.</summary>
    private static XElement ParsePanel(string html) =>
        ParseFragment(ExtractElement(html, "data-testid=\"project-panel\"", "aside"));

    private static XElement ParseTeam(XElement panel) =>
        Assert.Single(
            panel.Descendants(),
            element => TestId(element) == "project-panel-team");

    private static XElement ParseFragment(string html) =>
        XElement.Parse("<root>" + html + "</root>", LoadOptions.PreserveWhitespace);

    private static IReadOnlyList<XElement> AgentRows(XElement scope) =>
        scope.Descendants()
            .Where(element => TestId(element) == "project-panel-agent")
            .ToList();

    private static IReadOnlyList<Guid> AllAgentIds(XElement panel) =>
        AgentRows(panel).Select(AgentId).ToList();

    private static Guid AgentId(XElement row) =>
        Guid.Parse((string)row.Attribute("data-agent-id")!);

    private static string? TestId(XElement element) =>
        (string?)element.Attribute("data-testid");

    /// <summary>
    /// The role's heading elements, whether the implementation uses a semantic heading or the
    /// project panel's styled paragraph convention. Role labels inside agent rows are excluded, so
    /// the old flat list (one role label per row) has no heading. Only the outermost matching
    /// element counts, so a heading with a nested count badge is still one heading.
    /// </summary>
    private static IReadOnlyList<XElement> RoleHeadings(XElement scope, string displayName)
    {
        var rows = AgentRows(scope).ToHashSet();
        var candidates = scope.Descendants()
            .Where(element => !rows.Contains(element))
            .Where(element => !element.Ancestors().Any(rows.Contains))
            .Where(element => HeadingMatches(element, displayName))
            .ToList();

        return candidates
            .Where(element => !element.Ancestors().Any(candidates.Contains))
            .ToList();
    }

    /// <summary>
    /// The role display name exactly, or with a count suffix. A group wrapper containing the
    /// heading and its agent names does not match, because the names follow the role text.
    /// </summary>
    private static bool HeadingMatches(XElement element, string displayName) =>
        Regex.IsMatch(
            ElementText(element),
            $"^{Regex.Escape(displayName)}(?:\\s+\\d+|\\s*\\(\\d+\\)|\\s*·\\s*\\d+)?$");

    /// <summary>
    /// Exactly one role heading with the display name, so a repeated role cannot render one heading
    /// per row. The message names the contract when the implementation has no grouping at all.
    /// </summary>
    private static XElement AssertSingleRoleHeading(XElement team, string displayName)
    {
        var headings = RoleHeadings(team, displayName);

        Assert.True(
            headings.Count == 1,
            $"Expected exactly one role heading '{displayName}' above its agent rows in the shared "
            + $"team panel, found {headings.Count}. The repeated role must render one group heading "
            + "instead of repeating the role text in every agent row.");

        return headings[0];
    }

    private static string ElementText(XElement element) =>
        NormalizeText(string.Join(
            " ",
            element.DescendantNodes().OfType<XText>().Select(text => text.Value)));

    private static int RoleTextCount(XElement team, string role)
    {
        var text = NormalizeText(string.Join(
            " ",
            team.DescendantNodes().OfType<XText>().Select(node => node.Value)));
        return Regex.Matches(text, Regex.Escape(role)).Count;
    }

    private static string NormalizeText(string value) =>
        Regex.Replace(value, @"\s+", " ").Trim();

    private static string NormalizePanel(string panel) =>
        Regex.Replace(panel, @"\d{1,2}:\d{2}:\d{2}", "HH:MM:SS");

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

    private sealed class HomeHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly RenderedComponent<Home> _home;
        private readonly ParameterView _parameters;

        private HomeHost(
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

        public static async Task<HomeHost> StartAsync(DashboardSnapshot snapshot)
        {
            var services = BuildServices(snapshot);
            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["RefreshInterval"] = TimeSpan.Zero
            });

            var home = await renderer.RenderAsync<Home>(parameters);
            return new HomeHost(provider, renderer, home, parameters);
        }

        /// <summary>Dispatches the real <c>onclick</c> handler on the row with this agent id.</summary>
        public async Task ClickAgentAsync(Guid agentId)
        {
            Task nextRender = Task.CompletedTask;

            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                nextRender = _renderer.NextRenderAsync();
                await _renderer.DispatchEventAsync(
                    _home.ComponentId,
                    "data-agent-id",
                    agentId.ToString(),
                    "onclick",
                    new MouseEventArgs());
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

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _previous;
        private readonly CultureInfo _previousUi;

        private CultureScope(string culture)
        {
            _previous = CultureInfo.CurrentCulture;
            _previousUi = CultureInfo.CurrentUICulture;
            var next = CultureInfo.GetCultureInfo(culture);
            CultureInfo.CurrentCulture = next;
            CultureInfo.CurrentUICulture = next;
        }

        public static CultureScope Use(string culture) => new(culture);

        public void Dispose()
        {
            CultureInfo.CurrentCulture = _previous;
            CultureInfo.CurrentUICulture = _previousUi;
        }
    }
}
