using System.Text.RegularExpressions;
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Components.Office;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The office roster groups the persisted desks under the same snapshot teams the board reads. The
/// canvas is untouched by the grouping: every desk stays in <see cref="OfficeFloor.BuildDesks"/>
/// order and its payload carries the team identity from the snapshot.
/// </summary>
public sealed class OfficeTeamGroupingTests
{
    private static readonly Guid DevelopmentTeamId = Guid.Parse("c1111111-1111-4111-8111-111111111111");
    private static readonly Guid MarketingTeamId = Guid.Parse("c2222222-2222-4222-8222-222222222222");
    private static readonly Guid LegacyTeamId = Guid.Parse("c3333333-3333-4333-8333-333333333333");
    private static readonly Guid MiloId = Guid.Parse("a1111111-1111-4111-8111-111111111111");
    private static readonly Guid SolId = Guid.Parse("a2222222-2222-4222-8222-222222222222");
    private static readonly Guid NovaId = Guid.Parse("a3333333-3333-4333-8333-333333333333");

    [Fact]
    public async Task RosterGroupsByTeamWithCountsAndKeepsEveryDesk()
    {
        var snapshot = CreateSnapshot();
        await using var host = await OfficeVerificationHost.StartAsync(snapshot, "live", OfficeTestSupport.Now);
        await host.WaitForInitAsync();

        var html = host.Html;
        Assert.Contains("data-testid=\"office-floor-roster\"", html);
        var groups = TeamGroupBlocks(html);
        Assert.Equal(3, groups.Count);

        Assert.Equal(
            new[] { DevelopmentTeamId, MarketingTeamId, LegacyTeamId },
            groups.Select(BlockTeamId));
        Assert.Equal(
            new[] { "false", "false", "true" },
            groups.Select(block => AttributeValue(block, "data-archived")));
        Assert.Equal(
            new[]
            {
                "office-team-title-" + DevelopmentTeamId.ToString("D"),
                "office-team-title-" + MarketingTeamId.ToString("D"),
                "office-team-title-" + LegacyTeamId.ToString("D")
            },
            groups.Select(BlockTitleId));

        Assert.Contains(OfficeDisplay.TeamCount(1, 2), BlockText(groups[0]));
        Assert.Contains(OfficeDisplay.TeamCount(1, 1), BlockText(groups[1]));
        Assert.Contains("data-testid=\"office-team-archived-badge\"", groups[2]);
        Assert.Contains("data-testid=\"office-team-agents-empty\"", groups[2]);

        // Every desk is still a roster item; the group only nests it one level deeper.
        Assert.Equal(3, CountOccurrences(html, "data-testid=\"office-desk\""));
        Assert.Equal(1, CountOccurrences(html, "data-agent-id=\"" + MiloId + "\""));
        Assert.Equal(1, CountOccurrences(html, "data-agent-id=\"" + SolId + "\""));
        Assert.Equal(1, CountOccurrences(html, "data-agent-id=\"" + NovaId + "\""));

        // The accessible team marker is a span inside each desk and carries the snapshot identity.
        Assert.Equal(3, CountOccurrences(html, "data-testid=\"office-desk-team\""));
        var marker = Regex.Match(
            html,
            "data-testid=\"office-desk-team\"[^>]*data-team-id=\"" + DevelopmentTeamId + "\"[^>]*data-team-color=\"#38bdf8\"");
        Assert.True(marker.Success, "The development desk marker must carry the snapshot team id and colour.");
        Assert.Contains("Development", StripTags(html[marker.Index..(marker.Index + 400)]));

        // The canvas payload keeps every desk in DeskIndex order and names its team.
        var payload = host.InitPayload();
        var desksPayload = payload.GetProperty("desks");
        Assert.Equal(3, desksPayload.GetArrayLength());
        var indexes = desksPayload.EnumerateArray()
            .Select(desk => desk.GetProperty("deskIndex").GetInt32())
            .ToArray();
        Assert.Equal(indexes.OrderBy(index => index), indexes);
        foreach (var desk in desksPayload.EnumerateArray())
        {
            Assert.False(string.IsNullOrWhiteSpace(desk.GetProperty("teamId").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(desk.GetProperty("teamName").GetString()));
            Assert.StartsWith("#", desk.GetProperty("teamColor").GetString()!);
        }

        var agentsPayload = payload.GetProperty("agents");
        Assert.Equal(3, agentsPayload.GetArrayLength());
        Assert.All(
            agentsPayload.EnumerateArray(),
            agent => Assert.False(string.IsNullOrWhiteSpace(agent.GetProperty("teamId").GetString())));
    }

    [Fact]
    public async Task CollapseHidesTheGroupsDeskRowsOnlyAndKeepsTheCanvasDesks()
    {
        var snapshot = CreateSnapshot();
        await using var host = await OfficeVerificationHost.StartAsync(snapshot, "live", OfficeTestSupport.Now);
        await host.WaitForInitAsync();

        var before = host.Html;
        Assert.Equal(3, CountOccurrences(before, "data-testid=\"office-desk\""));
        var developmentMembersId = Regex.Match(
            TeamGroupBlocks(before)[0],
            "data-testid=\"office-team-toggle\" aria-expanded=\"true\" aria-controls=\"([^\"]+)\"")
            .Groups[1].Value;
        Assert.Equal($"office-team-desks-{DevelopmentTeamId:D}", developmentMembersId);

        await host.View.Component.ToggleTeamAsync(DevelopmentTeamId);
        await BoundedWait.UntilAsync(
            () => host.Html.Contains("aria-expanded=\"false\"", StringComparison.Ordinal),
            "the collapsed office team");

        var after = host.Html;
        var development = TeamGroupBlocks(after)[0];
        Assert.Contains("aria-expanded=\"false\"", development);
        Assert.Contains("aria-controls=\"" + developmentMembersId + "\"", development);
        Assert.DoesNotContain("data-testid=\"office-desk\"", development);

        // Only the collapsed group's rows disappear; the other team and the canvas keep everything.
        Assert.Equal(1, CountOccurrences(after, "data-testid=\"office-desk\""));
        var marketing = TeamGroupBlocks(after)[1];
        Assert.Equal(MarketingTeamId, BlockTeamId(marketing));
        Assert.Contains("data-testid=\"office-desk\"", marketing);
        Assert.Equal(3, host.InitPayload().GetProperty("desks").GetArrayLength());
        Assert.Single(host.Js.Module.CallsFor("setCollapsed"));
    }

    [Fact]
    public async Task CzechMode_RendersTheOfficeTeamChromeFromTheCatalog()
    {
        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        var previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("cs");
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("cs");

            await using var host = await OfficeVerificationHost.StartAsync(CreateSnapshot(), "live", OfficeTestSupport.Now);
            await host.WaitForInitAsync();

            var development = TeamGroupBlocks(host.Html)[0];
            Assert.Contains(CzechText.Instance.Team.DefaultBadge, development);
            Assert.Contains(CzechText.Instance.Office.TeamCount(1, 2), BlockText(development));
            Assert.Contains(CzechText.Instance.Team.ArchivedBadge, host.Html);
            Assert.Contains(CzechText.Instance.Office.TeamArchived, host.Html);
            Assert.Contains(CzechText.Instance.Office.TeamNoAgents, host.Html);
            Assert.DoesNotContain(">Default<", development);
            Assert.DoesNotContain("1 busy / 2 agents", host.Html);
            Assert.DoesNotContain("No agents in this team.", host.Html);
            Assert.DoesNotContain("Archived team", host.Html);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
            System.Globalization.CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [Fact]
    public async Task EnglishMode_RendersTheOfficeTeamChromeFromTheCatalog()
    {
        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        var previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");

            await using var host = await OfficeVerificationHost.StartAsync(CreateSnapshot(), "live", OfficeTestSupport.Now);
            await host.WaitForInitAsync();

            var development = TeamGroupBlocks(host.Html)[0];
            Assert.Contains(EnglishText.Instance.Team.DefaultBadge, development);
            Assert.Contains(EnglishText.Instance.Office.TeamCount(1, 2), BlockText(development));
            Assert.Contains(EnglishText.Instance.Team.ArchivedBadge, host.Html);
            Assert.Contains(EnglishText.Instance.Office.TeamArchived, host.Html);
            Assert.Contains(EnglishText.Instance.Office.TeamNoAgents, host.Html);
            Assert.DoesNotContain("Výchozí", development);
            Assert.DoesNotContain("1 zaneprázdněno / 2 agenti", host.Html);
            Assert.DoesNotContain("V tomto týmu nejsou žádní agenti.", host.Html);
            Assert.DoesNotContain("Archivovaný tým", host.Html);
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
            new(NovaId, "Nova", "Designer", "NO", "#a78bfa", AgentState.Thinking,
                "Draw the floor", 2, now.AddMinutes(-4), 0.94m, "ember",
                TeamId: MarketingTeamId, TeamName: "Marketing", TeamColor: "#f472b6")
        };

        var teams = new List<TeamCard>
        {
            new(DevelopmentTeamId, "Development", "development", "#38bdf8", null,
                IsDefault: true, Archived: false, AgentCount: 2, RetainedAgentCount: 0,
                BusyAgentCount: 1, RoleCount: 0, TaskCount: 0),
            new(MarketingTeamId, "Marketing", "marketing", "#f472b6", null,
                IsDefault: false, Archived: false, AgentCount: 1, RetainedAgentCount: 0,
                BusyAgentCount: 1, RoleCount: 0, TaskCount: 0),
            new(LegacyTeamId, "Legacy", "legacy", "#94a3b8", null,
                IsDefault: false, Archived: true, AgentCount: 0, RetainedAgentCount: 0,
                BusyAgentCount: 0, RoleCount: 0, TaskCount: 0)
        };

        return OfficeTestSupport.CreateSnapshot(agents: agents, tasks: []) with { Teams = teams };
    }

    private static IReadOnlyList<string> TeamGroupBlocks(string html)
    {
        var blocks = new List<string>();
        var index = 0;
        while ((index = html.IndexOf("<li data-testid=\"office-team-group\"", index, StringComparison.Ordinal)) >= 0)
        {
            var end = FindElementEnd(html, index, "li");
            blocks.Add(html[index..end]);
            index = end;
        }

        return blocks;
    }

    private static int FindElementEnd(string html, int start, string tag)
    {
        var depth = 0;
        var index = start;
        while (index < html.Length)
        {
            var nextOpen = html.IndexOf("<" + tag, index, StringComparison.Ordinal);
            var nextClose = html.IndexOf("</" + tag + ">", index, StringComparison.Ordinal);
            if (nextClose < 0)
            {
                return html.Length;
            }

            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                depth++;
                index = nextOpen + tag.Length + 1;
                continue;
            }

            depth--;
            index = nextClose + tag.Length + 3;
            if (depth == 0)
            {
                return index;
            }
        }

        return html.Length;
    }

    private static Guid BlockTeamId(string block) =>
        Guid.Parse(AttributeValue(block, "data-team-id"));

    private static string BlockTitleId(string block) =>
        Regex.Match(block, "id=\"(office-team-title-[^\"]+)\"").Groups[1].Value;

    /// <summary>The first occurrence of an attribute in the block; tests only read group-level ones.</summary>
    private static string AttributeValue(string block, string attribute) =>
        Regex.Match(block, attribute + "=\"([^\"]+)\"").Groups[1].Value;

    private static string BlockText(string block) => Normalize(StripTags(block));

    private static string StripTags(string value) => Regex.Replace(value, "<[^>]+>", " ");

    private static string Normalize(string value) => Regex.Replace(value, @"\s+", " ").Trim();

    private static int CountOccurrences(string html, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = html.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }
}
