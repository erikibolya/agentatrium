using System.Net;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The approved Compact rail replaces the two stacked project cards with one two-line fixed rail.
/// These tests pin the user-visible result: the rail carries the real snapshot, the path and the
/// repository sync live in the scroll flow, and the project mark is derived from the project name
/// instead of the mock "AA".
/// </summary>
public sealed class ProjectPanelCompactRailRenderingTests
{
    [Fact]
    public async Task Rail_CarriesTheRealSnapshot_andLeavesPathAndSyncInTheScrollFlow()
    {
        var at = OfficeTestSupport.Now;
        var snapshot = OfficeTestSupport.CreateSnapshot() with
        {
            ProjectSync = new ProjectSyncReport(
                Guid.Parse("99999999-9999-4999-8999-999999999999"),
                Guid.Parse("88888888-8888-4888-8888-888888888888"),
                ProjectSyncState.Synchronized,
                "Pushed 2 commits to origin/dev",
                at,
                new ProjectCheckoutStatus(
                    ProjectCheckoutState.Ready,
                    "dev",
                    "dev",
                    "1111111111111111111111111111111111111111",
                    "refs/remotes/origin/dev",
                    "1111111111111111111111111111111111111111",
                    0,
                    0,
                    null),
                "dev",
                "1111111111111111111111111111111111111111",
                "https://example.test/pr/102")
        };

        var html = await RenderAsync(snapshot);
        var rendered = WebUtility.HtmlDecode(html);

        var railStart = html.IndexOf("data-testid=\"project-panel-project\"", StringComparison.Ordinal);
        var scrollStart = html.IndexOf("overflow-y-auto scrollbar-thin", StringComparison.Ordinal);
        var pathStart = html.IndexOf("data-testid=\"project-panel-path\"", StringComparison.Ordinal);
        var syncStart = html.IndexOf("data-testid=\"project-sync\"", StringComparison.Ordinal);
        var teamStart = html.IndexOf("data-testid=\"project-panel-team\"", StringComparison.Ordinal);

        Assert.True(railStart >= 0, "The panel must render the project rail.");
        Assert.True(scrollStart > railStart, "Only the rail stays fixed; the rest must sit in the scroll container.");
        Assert.True(pathStart > scrollStart, "The project path belongs to the scroll flow, not the fixed rail.");
        Assert.True(syncStart > pathStart, "The repository sync strip follows the path inside the scroll flow.");
        Assert.True(teamStart > syncStart, "The roster still follows the sync strip.");

        // The rail itself holds the real project identity and the compact meta line, never the
        // path or the sync detail, which are now one scroll away.
        var railHtml = WebUtility.HtmlDecode(html[railStart..scrollStart]);
        Assert.Contains("AgentAtrium", railHtml);
        Assert.Contains("data-testid=\"live-indicator\"", railHtml);
        Assert.Contains("data-live=\"live\"", railHtml);
        Assert.Contains("6 agents", railHtml);
        Assert.Contains("5 tasks", railHtml);
        Assert.Contains("dev", railHtml);
        Assert.DoesNotContain("/srv/dev/agentatrium", railHtml);
        Assert.DoesNotContain("project-sync", railHtml);
        Assert.DoesNotContain("Pushed 2 commits", railHtml);

        // The path and sync are still on the page, with the real data.
        Assert.Contains("/srv/dev/agentatrium", rendered);
        Assert.Contains("Pushed 2 commits to origin/dev", rendered);
        Assert.Contains("https://example.test/pr/102", html);
    }

    [Theory]
    [InlineData("Agent Atrium", "AA")]
    [InlineData("Gablora", "GA")]
    public async Task ProjectMark_IsDerivedFromTheRealProjectName(string projectName, string expectedMark)
    {
        var snapshot = OfficeTestSupport.CreateSnapshot() with { ProjectName = projectName };

        var html = WebUtility.HtmlDecode(await RenderAsync(snapshot));
        var markStart = html.IndexOf("data-testid=\"project-panel-mark\"", StringComparison.Ordinal);
        Assert.True(markStart >= 0, "The rail must render a project mark.");

        var tagEnd = html.IndexOf('>', markStart);
        var markEnd = html.IndexOf("</span>", markStart, StringComparison.Ordinal);
        Assert.Equal(expectedMark, html[(tagEnd + 1)..markEnd].Trim());
    }

    [Fact]
    public async Task Rail_Tooltip_KeepsTheLiveReadAndTheRefreshHint()
    {
        var html = await RenderAsync(
            OfficeTestSupport.CreateSnapshot(),
            liveText: "Live · updated 10:15:00",
            liveTitle: "Re-reads PostgreSQL on every tick.");

        Assert.Contains("title=\"Live · updated 10:15:00 · Re-reads PostgreSQL on every tick.\"", WebUtility.HtmlDecode(html));
    }

    private static async Task<string> RenderAsync(
        DashboardSnapshot snapshot,
        string liveText = "Live",
        string liveTitle = "")
    {
        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<ProjectPanel>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Snapshot"] = snapshot,
                    ["ProjectId"] = snapshot.ProjectId,
                    ["SelectedAgentId"] = snapshot.Agents[0].Id,
                    ["LiveState"] = "live",
                    ["LiveText"] = liveText,
                    ["LiveTitle"] = liveTitle
                }));
            return output.ToHtmlString();
        });
    }
}
