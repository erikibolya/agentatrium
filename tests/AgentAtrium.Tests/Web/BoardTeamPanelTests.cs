#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Xml.Linq;
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The shared left panel groups the roster under the snapshot's teams. The tests render the real
/// <see cref="ProjectPanel"/> and read the rendered markup, its ARIA ids and the canvas-free
/// collapse state; a snapshot without teams keeps the shipped flat role list, so the older
/// single-role assertions still pass unchanged.
/// </summary>
public sealed class BoardTeamPanelTests
{
    private static readonly Guid DevelopmentTeamId = Guid.Parse("c1111111-1111-4111-8111-111111111111");
    private static readonly Guid MarketingTeamId = Guid.Parse("c2222222-2222-4222-8222-222222222222");
    private static readonly Guid LegacyTeamId = Guid.Parse("c3333333-3333-4333-8333-333333333333");
    private static readonly Guid MiloId = Guid.Parse("a1111111-1111-4111-8111-111111111111");
    private static readonly Guid SolId = Guid.Parse("a2222222-2222-4222-8222-222222222222");
    private static readonly Guid NovaId = Guid.Parse("a3333333-3333-4333-8333-333333333333");
    private static readonly Guid AdaId = Guid.Parse("a4444444-4444-4444-8444-444444444444");
    private static readonly Guid IrisId = Guid.Parse("a5555555-5555-4555-8555-555555555555");

    [Fact]
    public async Task RendersTeamsInServerOrderWithCountsBadgesAndEmptyTeam()
    {
        var (html, _) = await RenderPanelAsync(CreateSnapshot());
        var team = ParseTeam(html);
        var groups = TeamGroups(team);

        Assert.Equal(
            new[] { DevelopmentTeamId, MarketingTeamId, LegacyTeamId },
            groups.Select(GroupTeamId));
        Assert.Equal(new[] { "Development", "Marketing", "Legacy" }, groups.Select(GroupName));
        Assert.Equal(new[] { "false", "false", "true" }, groups.Select(group => (string?)group.Attribute("data-archived")));

        var development = groups[0];
        Assert.Contains("data-testid=\"project-panel-team-default-badge\"", development.ToString());
        Assert.Contains(UiText.Team.Capacity(1, 2), ElementText(development));
        Assert.Contains(UiText.Team.RoleCount(1), ElementText(development));
        Assert.Contains(UiText.Team.TaskCount(2), ElementText(development));

        var marketing = groups[1];
        Assert.DoesNotContain("project-panel-team-default-badge", marketing.ToString());
        Assert.Contains(UiText.Team.Capacity(0, 3), ElementText(marketing));

        var legacy = groups[2];
        Assert.Contains("data-testid=\"project-panel-team-archived-badge\"", legacy.ToString());
        Assert.Contains("data-testid=\"project-panel-team-archived\"", legacy.ToString());
        Assert.Contains("data-testid=\"project-panel-team-agents-empty\"", legacy.ToString());

        // Every persisted agent is rendered exactly once, under its own team.
        var allRows = AgentRows(team);
        Assert.Equal(5, allRows.Count);
        Assert.Equal(5, allRows.Select(AgentId).Distinct().Count());
        Assert.Contains(AgentRows(development), row => AgentId(row) == MiloId);
        Assert.Contains(AgentRows(marketing), row => AgentId(row) == NovaId);

        // The zero-agent team is present, so hiring into it stays possible.
        Assert.Empty(AgentRows(legacy));
    }

    [Fact]
    public async Task CollapsePersistsInLocalStorageAndDoesNotChangeTheSnapshot()
    {
        var snapshot = CreateSnapshot();
        var (renderer, componentId, js) = await RenderWithRendererAsync(snapshot);

        var before = renderer.GetHtml(componentId);
        var developmentMembersId = ((string?)TeamGroups(ParseTeam(before))[0]
            .Descendants().Single(element => TestId(element) == "project-panel-team-members")
            .Attribute("id"))!;

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(componentId, "project-panel-team-toggle"));

        var after = renderer.GetHtml(componentId);
        var development = TeamGroups(ParseTeam(after))[0];
        var toggle = development.Descendants().Single(element => TestId(element) == "project-panel-team-toggle");
        Assert.Equal("false", (string?)toggle.Attribute("aria-expanded"));
        Assert.Equal(developmentMembersId, (string?)toggle.Attribute("aria-controls"));
        Assert.Empty(AgentRows(development));

        // The second group stays expanded; only the clicked team collapsed.
        Assert.NotEmpty(AgentRows(TeamGroups(ParseTeam(after))[1]));

        var stored = Assert.Single(js.Module.CallsFor("setCollapsed"));
        Assert.Equal(
            new[] { DevelopmentTeamId.ToString() },
            stored.Args!.Select(value => value?.ToString()));

        // The snapshot itself never changed and no second render invents state.
        Assert.Equal(3, snapshot.Teams!.Count);
        Assert.Equal(5, snapshot.Agents.Count);
    }

    [Fact]
    public async Task SingleAgentRoleStillRendersTheOriginalPlainRowAndRoleHeadingsStayUnique()
    {
        var (html, _) = await RenderPanelAsync(CreateSnapshot());
        var team = ParseTeam(html);
        var groups = TeamGroups(team);

        // Marketing has a Designer pair (one role group) and Iris alone (a plain row with the role).
        var marketing = groups[1];
        var designerGroup = Assert.Single(
            marketing.Descendants(),
            element => TestId(element) == "project-panel-agent-group");
        var heading = Assert.Single(
            designerGroup.Descendants(),
            element => TestId(element) == "project-panel-role-heading");
        Assert.Equal(
            $"project-panel-role-heading-{MarketingTeamId:D}-0",
            (string?)heading.Attribute("id"));
        Assert.Equal((string?)heading.Attribute("id"), (string?)designerGroup.Attribute("aria-labelledby"));

        var iris = Assert.Single(AgentRows(marketing), row => AgentId(row) == IrisId);
        Assert.Contains("Reviewer", ElementText(iris));
        Assert.DoesNotContain(
            iris.Ancestors().TakeWhile(ancestor => ancestor != marketing),
            ancestor => TestId(ancestor) == "project-panel-agent-group");

        // Development's role group uses the same role index but its own team-suffixed id.
        var developmentGroup = Assert.Single(
            groups[0].Descendants(),
            element => TestId(element) == "project-panel-agent-group");
        var developmentHeading = Assert.Single(
            developmentGroup.Descendants(),
            element => TestId(element) == "project-panel-role-heading");
        Assert.Equal(
            $"project-panel-role-heading-{DevelopmentTeamId:D}-0",
            (string?)developmentHeading.Attribute("id"));
        Assert.NotEqual(
            (string?)heading.Attribute("id"),
            (string?)developmentHeading.Attribute("id"));
    }

    [Fact]
    public async Task NullTeamsKeepsTheShippedFlatRoleListAndAnEmptyListShowsTheReadFailure()
    {
        var flat = CreateSnapshot() with { Teams = null };
        var (flatHtml, _) = await RenderPanelAsync(flat);
        var flatTeam = ParseTeam(flatHtml);
        Assert.Equal(5, AgentRows(flatTeam).Count);
        Assert.DoesNotContain("project-panel-team-group", flatHtml);
        Assert.DoesNotContain("project-panel-team-empty", flatHtml);

        var corrupt = CreateSnapshot() with { Teams = [] };
        var (corruptHtml, _) = await RenderPanelAsync(corrupt);
        Assert.Contains("data-testid=\"project-panel-team-empty\"", corruptHtml);
        Assert.Contains(UiText.ProjectPanel.TeamEmpty, corruptHtml);
    }

    [Fact]
    public async Task CzechMode_RendersTheTeamHeadingsAndCountsFromTheCatalog()
    {
        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        var previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("cs");
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("cs");

            var (html, _) = await RenderPanelAsync(CreateSnapshot());
            Assert.Contains(CzechText.Instance.ProjectPanel.Teams, html);
            Assert.Contains(CzechText.Instance.Team.Capacity(1, 2), html);
            Assert.Contains(CzechText.Instance.Team.RoleCount(1), html);
            Assert.Contains(CzechText.Instance.Team.TaskCount(2), html);
            Assert.Contains(CzechText.Instance.Team.DefaultBadge, html);
            Assert.Contains(CzechText.Instance.Team.ArchivedBadge, html);
            Assert.Contains(CzechText.Instance.ProjectPanel.TeamNoAgents, html);
            Assert.Contains(CzechText.Instance.ProjectPanel.TeamArchived, html);
            Assert.DoesNotContain(">Teams<", html);
            Assert.DoesNotContain("1 busy / 2 agents", html);
            Assert.DoesNotContain("No agents in this team.", html);
            Assert.DoesNotContain(">Default<", html);
            Assert.DoesNotContain(">Archived<", html);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
            System.Globalization.CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [Fact]
    public async Task EnglishMode_RendersTheTeamHeadingsAndCountsFromTheCatalog()
    {
        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        var previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");

            var (html, _) = await RenderPanelAsync(CreateSnapshot());
            Assert.Contains(EnglishText.Instance.ProjectPanel.Teams, html);
            Assert.Contains(EnglishText.Instance.Team.Capacity(1, 2), html);
            Assert.Contains(EnglishText.Instance.Team.RoleCount(1), html);
            Assert.Contains(EnglishText.Instance.Team.TaskCount(2), html);
            Assert.Contains(EnglishText.Instance.Team.DefaultBadge, html);
            Assert.Contains(EnglishText.Instance.Team.ArchivedBadge, html);
            Assert.Contains(EnglishText.Instance.ProjectPanel.TeamNoAgents, html);
            Assert.Contains(EnglishText.Instance.ProjectPanel.TeamArchived, html);
            Assert.DoesNotContain("Týmy", html);
            Assert.DoesNotContain("1 zaneprázdněno / 2 agenti", html);
            Assert.DoesNotContain("V tomto týmu nejsou žádní agenti.", html);
            Assert.DoesNotContain("Archivovaný tým", html);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
            System.Globalization.CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    private static DashboardSnapshot CreateSnapshot()
    {
        var now = OfficeTestSupport.Now;
        var agents = new List<AgentCard>
        {
            new(MiloId, "Milo", "Programmer", "MI", "#67e8f9", AgentState.Working,
                "Wire the stream", 0, now.AddMinutes(-6), 1.82m, "sprout",
                TeamId: DevelopmentTeamId, TeamName: "Development", TeamColor: "#38bdf8"),
            new(SolId, "Sol", "Programmer", "SO", "#f472b6", AgentState.Idle,
                null, 1, now.AddMinutes(-40), 2.10m, "tide",
                TeamId: DevelopmentTeamId, TeamName: "Development", TeamColor: "#38bdf8"),
            new(NovaId, "Nova", "Designer", "NO", "#a78bfa", AgentState.Idle,
                null, 2, now.AddMinutes(-4), 0.94m, "ember",
                TeamId: MarketingTeamId, TeamName: "Marketing", TeamColor: "#f472b6"),
            new(AdaId, "Ada", "Designer", "AD", "#34d399", AgentState.Idle,
                null, 3, now.AddMinutes(-9), 0.41m, "ember",
                TeamId: MarketingTeamId, TeamName: "Marketing", TeamColor: "#f472b6"),
            new(IrisId, "Iris", "Reviewer", "IR", "#fbbf24", AgentState.WaitingForApproval,
                "Review the schema", 4, now.AddMinutes(-25), 0.37m, "ember",
                TeamId: MarketingTeamId, TeamName: "Marketing", TeamColor: "#f472b6")
        };

        var teams = new List<TeamCard>
        {
            new(DevelopmentTeamId, "Development", "development", "#38bdf8", "Core product",
                IsDefault: true, Archived: false, AgentCount: 2, RetainedAgentCount: 0,
                BusyAgentCount: 1, RoleCount: 1, TaskCount: 2),
            new(MarketingTeamId, "Marketing", "marketing", "#f472b6", null,
                IsDefault: false, Archived: false, AgentCount: 3, RetainedAgentCount: 0,
                BusyAgentCount: 0, RoleCount: 1, TaskCount: 0),
            new(LegacyTeamId, "Legacy", "legacy", "#94a3b8", null,
                IsDefault: false, Archived: true, AgentCount: 0, RetainedAgentCount: 0,
                BusyAgentCount: 0, RoleCount: 0, TaskCount: 0)
        };

        return OfficeTestSupport.CreateSnapshot(agents: agents, tasks: []) with { Teams = teams };
    }

    private static async Task<(string Html, FakeJSRuntime Js)> RenderPanelAsync(DashboardSnapshot snapshot)
    {
        var (renderer, componentId, js) = await RenderWithRendererAsync(snapshot);
        return (renderer.GetHtml(componentId), js);
    }

    private static Task<(ComponentTestRenderer Renderer, int ComponentId, FakeJSRuntime Js)> RenderWithRendererAsync(
        DashboardSnapshot snapshot)
    {
        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        var js = new FakeJSRuntime();
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(js);
        var provider = services.BuildServiceProvider();
        var renderer = new ComponentTestRenderer(provider);

        return RenderCoreAsync(renderer, snapshot, js);
    }

    private static async Task<(ComponentTestRenderer Renderer, int ComponentId, FakeJSRuntime Js)> RenderCoreAsync(
        ComponentTestRenderer renderer,
        DashboardSnapshot snapshot,
        FakeJSRuntime js)
    {
        var view = await renderer.RenderAsync<ProjectPanel>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["ProjectId"] = snapshot.ProjectId,
                ["LiveState"] = "live",
                ["LiveText"] = "Live"
            }));
        return (renderer, view.ComponentId, js);
    }

    private static XElement ParseTeam(string html) =>
        XElement.Parse("<root>" + html + "</root>", LoadOptions.PreserveWhitespace)
            .Descendants()
            .Single(element => TestId(element) == "project-panel-team");

    private static IReadOnlyList<XElement> TeamGroups(XElement team) =>
        team.Descendants().Where(element => TestId(element) == "project-panel-team-group").ToList();

    private static Guid GroupTeamId(XElement group) =>
        Guid.Parse((string)group.Attribute("data-team-id")!);

    private static string GroupName(XElement group) =>
        ElementText(group.Descendants().Single(element => TestId(element) == "project-panel-team-title"));

    private static IReadOnlyList<XElement> AgentRows(XElement scope) =>
        scope.Descendants().Where(element => TestId(element) == "project-panel-agent").ToList();

    private static Guid AgentId(XElement row) =>
        Guid.Parse((string)row.Attribute("data-agent-id")!);

    private static string? TestId(XElement element) => (string?)element.Attribute("data-testid");

    private static string ElementText(XElement element) =>
        System.Text.RegularExpressions.Regex.Replace(
            string.Join(" ", element.DescendantNodes().OfType<XText>().Select(text => text.Value)),
            @"\s+",
            " ").Trim();
}
