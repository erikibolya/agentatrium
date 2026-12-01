#pragma warning disable BL0006 // Test-only renderer walks the render tree directly.
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Components.Office;
using AgentAtrium.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Renders the office sidebar from a real <see cref="DashboardSnapshot"/>. The embedded LoopPanel
/// is a child component, which this renderer intentionally skips; its wrapper is asserted here and
/// the controls themselves are covered by <see cref="LoopPanelRenderingTests"/>.
/// </summary>
public sealed class OfficeSidebarRenderingTests
{
    [Fact]
    public async Task RendersRealCountsAgentsProjectTaskAndSystemValues()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot(projectId: Guid.NewGuid());
        await using var host = await OfficeSidebarHost.StartAsync(snapshot, snapshot.Agents[2].Id);
        var html = host.Html;

        Assert.Contains("AGENT ATRIUM", html);
        Assert.Contains("OPERATIONS FLOOR", html);
        Assert.Contains("5 online", html);
        Assert.Contains("6 on floor", html);

        AssertStat(html, "working", "2");
        AssertStat(html, "idle", "1");
        AssertStat(html, "needs-you", "1");
        AssertStat(html, "done-tasks", "2");

        foreach (var agent in snapshot.Agents)
        {
            Assert.Contains($"data-agent-id=\"{agent.Id}\"", html);
            Assert.Contains(agent.Name, html);
            Assert.Contains(agent.Role, html);
        }

        Assert.Contains(">Working<", html);
        Assert.Contains(">Thinking<", html);
        Assert.Contains(">Needs you<", html);
        Assert.Contains(">Idle<", html);
        Assert.Contains(">Offline<", html);

        Assert.Contains("AgentAtrium", html);
        Assert.Contains(">dev<", html);
        Assert.Contains("/srv/dev/agentatrium", html);
        Assert.Contains("data-project-task-count=\"total\">5</p>", html);
        Assert.Contains("data-project-task-count=\"ready\">1</p>", html);
        Assert.Contains("data-project-task-count=\"done\">2</p>", html);

        Assert.Contains("Latest tasks", html);
        Assert.Contains("Wire the OpenCode event stream", html);
        Assert.Contains("Review the database schema", html);
        Assert.Contains("Draw the pixel office", html);
        Assert.Contains("Scaffold the solution", html);
        Assert.Contains("Milo", html);

        Assert.Contains("OpenCode API reachable", html);
        Assert.Contains("3 active session(s)", html);
        Assert.Contains("data-supervisor-status>running</dd>", html);
        Assert.Contains(
            $"data-supervisor-tick>{OfficeTestSupport.Now.AddSeconds(-2).ToLocalTime():HH:mm:ss}</dd>",
            html);
        Assert.Contains("data-supervisor-task", html);
        Assert.Contains("Wire the OpenCode event stream", html);
        Assert.Contains("data-testid=\"office-loop-panel\"", html);
        Assert.DoesNotContain("Demo snapshot", html);
    }

    [Fact]
    public async Task SelectedAgent_RendersTheHighlightOnItsRowOnly()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var selected = snapshot.Agents[3];

        await using var host = await OfficeSidebarHost.StartAsync(snapshot, selected.Id);
        var html = host.Html;

        Assert.Contains($"data-agent-id=\"{selected.Id}\" data-selected=\"true\"", html);
        Assert.Contains("border border-lime-300/40 bg-lime-300/[0.08]", html);

        foreach (var other in snapshot.Agents.Where(agent => agent.Id != selected.Id))
        {
            Assert.Contains($"data-agent-id=\"{other.Id}\" data-selected=\"false\"", html);
        }
    }

    [Fact]
    public async Task EmptySnapshot_RendersExplicitEmptyStatesAndTheDemoBadge()
    {
        var snapshot = new DashboardSnapshot(
            null,
            "AgentAtrium",
            "/srv/dev/agentatrium",
            "dev",
            [],
            [],
            new OpenCodeHealth(false, null, "OpenCode is not running."),
            0,
            new SupervisorSnapshot(false, string.Empty, "idle", null, null),
            true);

        await using var host = await OfficeSidebarHost.StartAsync(snapshot, selectedAgentId: null);
        var html = host.Html;

        Assert.Contains("Demo snapshot — no persisted project data", html);
        Assert.Contains("No agents on the floor.", html);
        Assert.Contains("No tasks recorded.", html);
        Assert.Contains("Demo project — no persisted row.", html);
        Assert.Contains("OpenCode is not running.", html);
        Assert.Contains("0 active session(s)", html);
        Assert.Contains("data-supervisor-status>idle</dd>", html);
        Assert.Contains("data-supervisor-tick>—</dd>", html);
        Assert.Contains("data-supervisor-task title=\"None\">None</dd>", html);
        AssertStat(html, "working", "0");
        AssertStat(html, "idle", "0");
        AssertStat(html, "needs-you", "0");
        AssertStat(html, "done-tasks", "0");
    }

    [Fact]
    public async Task Sidebar_DoesNotRenderInventedMeetingLeaderboardOrChatSections()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot(projectId: Guid.NewGuid());
        await using var host = await OfficeSidebarHost.StartAsync(snapshot, snapshot.Agents[0].Id);
        var html = host.Html;

        Assert.DoesNotContain("Leaderboard", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Chat", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Meeting", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Standup", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Activity feed", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Achievements", html, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertStat(string html, string stat, string value)
    {
        var index = html.IndexOf($"data-stat=\"{stat}\"", StringComparison.Ordinal);
        Assert.True(index >= 0, $"The {stat} stat tile was not rendered.");
        var fragment = html[index..Math.Min(html.Length, index + 500)];
        Assert.Contains($">{value}</p>", fragment);
    }

    private sealed class OfficeSidebarHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;

        private OfficeSidebarHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            RenderedComponent<OfficeSidebar> sidebar)
        {
            _provider = provider;
            _renderer = renderer;
            Sidebar = sidebar;
        }

        public RenderedComponent<OfficeSidebar> Sidebar { get; }

        public string Html => _renderer.GetHtml(Sidebar.ComponentId);

        public static async Task<OfficeSidebarHost> StartAsync(
            DashboardSnapshot snapshot,
            Guid? selectedAgentId)
        {
            var services = new ServiceCollection();
            OfficeTestSupport.AddLoopServices(services);

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["SelectedAgentId"] = selectedAgentId
            });

            var sidebar = await renderer.RenderAsync<OfficeSidebar>(parameters);
            return new OfficeSidebarHost(provider, renderer, sidebar);
        }

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }
}
