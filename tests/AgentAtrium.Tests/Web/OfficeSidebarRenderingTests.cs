#pragma warning disable BL0006 // Test-only renderer walks the render tree directly.
using AgentAtrium.Core.Domain;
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
        var snapshot = OfficeTestSupport.CreateSnapshot();
        await using var host = await OfficeSidebarHost.StartAsync(
            snapshot,
            snapshot.Agents[2].Id,
            liveState: "live",
            snapshotAt: OfficeTestSupport.Now);
        var html = host.Html;

        Assert.Contains("AGENT ATRIUM", html);
        Assert.Contains("OPERATIONS FLOOR", html);
        Assert.Contains("5 online", html);
        Assert.Contains("6 on floor", html);
        Assert.Contains("data-live=\"live\"", html);
        Assert.Contains("Live", html);
        Assert.Contains(OfficeTestSupport.Now.ToLocalTime().ToString("HH:mm:ss"), html);

        AssertStat(html, "working", "2");
        AssertStat(html, "idle", "1");
        AssertStat(html, "needs-you", "1");
        AssertStat(html, "done-tasks", "2");
        Assert.Contains(">Done tasks<", html);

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
        Assert.Contains(">Activity<", html);
        Assert.Contains("Wire the OpenCode event stream", html);
        Assert.Contains("Review the database schema", html);
        Assert.Contains("Draw the pixel office", html);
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
    }

    [Fact]
    public async Task LatestRunWithAReviewerVerdict_RendersThePersistedReviewState()
    {
        var review = new ReviewEvidence(
            Guid.NewGuid(),
            AgentAtrium.Core.Reviews.ReviewVerdict.Approve,
            "The indexes match the spec.",
            [
                new AgentAtrium.Core.Reviews.ReviewFinding(
                    "src/AgentAtrium.Infrastructure/Data/AtriumDbContext.cs",
                    55,
                    AgentAtrium.Core.Reviews.ReviewFindingSeverity.Nit,
                    "Name the index consistently.")
            ],
            "Ship it.",
            null,
            null,
            "reviewer",
            "Reviewer",
            "ses_review_office",
            "0123456789abcdef0123456789abcdef01234567",
            "1 file changed",
            OfficeTestSupport.Now);
        var tasks = OfficeTestSupport.CreateTasks().ToList();
        var index = tasks.FindIndex(task => task.Title == "Review the database schema");
        var reviewTask = tasks[index];
        tasks[index] = reviewTask with
        {
            LatestRun = reviewTask.LatestRun! with
            {
                Status = RunStatus.Succeeded,
                FailureReason = null,
                VerifyExitCode = 0,
                Review = review
            }
        };

        var snapshot = OfficeTestSupport.CreateSnapshot(tasks: tasks);
        await using var host = await OfficeSidebarHost.StartAsync(
            snapshot,
            snapshot.Agents[3].Id,
            liveState: "live",
            snapshotAt: OfficeTestSupport.Now);
        var html = host.Html;
        var rendered = System.Net.WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"office-review\"", html);
        Assert.Contains("data-review=\"Approve\"", html);
        Assert.Contains("reviewer approved", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("1 finding", rendered);
        Assert.DoesNotContain("data-testid=\"office-review-decision\"", html);
    }

    [Fact]
    public async Task LatestRuns_UseThePersistedRunEvidenceAndLinkToTheRunPage()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var running = snapshot.Tasks.Single(task => task.Title == "Wire the OpenCode event stream");
        var review = snapshot.Tasks.Single(task => task.Title == "Review the database schema");
        var ready = snapshot.Tasks.Single(task => task.Title == "Draw the pixel office");

        await using var host = await OfficeSidebarHost.StartAsync(
            snapshot,
            snapshot.Agents[0].Id,
            liveState: "live",
            snapshotAt: OfficeTestSupport.Now);
        var html = host.Html;
        var rendered = System.Net.WebUtility.HtmlDecode(html);

        Assert.NotNull(running.LatestRun);
        Assert.NotNull(review.LatestRun);
        Assert.Null(ready.LatestRun);

        var runningRun = running.LatestRun!;
        var reviewRun = review.LatestRun!;

        Assert.Contains($"href=\"/runs/{runningRun.Id}\"", html);
        Assert.Contains($"data-run-id=\"{runningRun.Id}\"", html);
        Assert.Contains("data-verify=\"verified\"", html);
        Assert.Contains(">verified<", rendered);
        Assert.Contains("#2 · Succeeded", rendered);
        Assert.Contains("atrium/pixel-office · 0123456", rendered);

        Assert.Contains($"href=\"/runs/{reviewRun.Id}\"", html);
        Assert.Contains($"data-run-id=\"{reviewRun.Id}\"", html);
        Assert.Contains("data-verify=\"failed\"", html);
        Assert.Contains(">verify failed<", rendered);
        Assert.Contains("#1 · Failed", rendered);
        Assert.Contains("VerifyFailed", rendered);
        Assert.Contains("atrium/review-schema", rendered);
        Assert.Contains("No run yet", rendered);
    }

    [Fact]
    public async Task Sidebar_UsesTheSharedCardLanguageAndLargerReadableType()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        await using var host = await OfficeSidebarHost.StartAsync(
            snapshot,
            snapshot.Agents[0].Id,
            liveState: "live",
            snapshotAt: OfficeTestSupport.Now);
        var html = host.Html;

        Assert.Contains("data-panel=\"office\"", html);
        Assert.Contains("rounded-2xl border border-[#334155] bg-[#111827]", html);
        Assert.Contains("bg-[#172033]", html);
        Assert.Contains("text-base font-bold uppercase", html);
        Assert.Contains("text-[13px] font-semibold text-white", html);
        Assert.Contains("text-[11px] font-semibold uppercase tracking-[0.18em] text-[#94a3b8]", html);
        Assert.Contains(">Activity<", html);
        Assert.Contains("Latest tasks", html);
        Assert.Contains("data-testid=\"office-loop-panel\"", html);
        Assert.DoesNotContain("w-[320px]", html);
    }

    [Fact]
    public async Task SelectedAgent_RendersTheHighlightOnItsRowAndTheCallbackFires()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var selected = snapshot.Agents[3];
        Guid? callbackId = null;

        await using var host = await OfficeSidebarHost.StartAsync(
            snapshot,
            selected.Id,
            liveState: "live",
            snapshotAt: OfficeTestSupport.Now,
            onSelectAgent: EventCallback.Factory.Create<Guid>(this, id => { callbackId = id; }));
        var html = host.Html;

        Assert.Contains($"data-agent-id=\"{selected.Id}\" data-selected=\"true\"", html);
        Assert.Contains("rounded-xl border border-[#38bdf8]/50 bg-[#38bdf8]/10", html);

        foreach (var other in snapshot.Agents.Where(agent => agent.Id != selected.Id))
        {
            Assert.Contains($"data-agent-id=\"{other.Id}\" data-selected=\"false\"", html);
        }

        await host.Sidebar.Component.SelectAgentAsync(snapshot.Agents[4].Id);
        Assert.Equal(snapshot.Agents[4].Id, callbackId);
    }

    [Fact]
    public async Task LiveOpenCodeSessions_RenderTitleToolWaitingReasoningAndTheOfflineState()
    {
        var session = new OpenCodeLiveSession(
            "ses_office",
            "Wire the event pipeline",
            "/srv/dev/agentatrium",
            "running",
            "bash",
            "running",
            WaitingForApproval: true,
            IsReasoning: true,
            LastEventAt: OfficeTestSupport.Now,
            Connected: true,
            CostUsd: 0.2m,
            InputTokens: 400,
            OutputTokens: 30,
            Tools: [new OpenCodeLiveTool("bash", "running", "call_bash", OfficeTestSupport.Now)],
            EventCount: 4);
        var snapshot = OfficeTestSupport.CreateSnapshot() with
        {
            SessionCount = 1,
            LiveSessions = [session],
            OpenCodeStreamConnected = true
        };

        await using var host = await OfficeSidebarHost.StartAsync(
            snapshot,
            snapshot.Agents[0].Id,
            liveState: "live",
            snapshotAt: OfficeTestSupport.Now);
        var html = host.Html;

        Assert.Contains("data-testid=\"office-opencode-session\"", html);
        Assert.Contains("Wire the event pipeline", html);
        Assert.Contains("data-testid=\"office-opencode-current-tool\"", html);
        Assert.Contains("data-tool-status=\"running\"", html);
        Assert.Contains("bash · running", html);
        Assert.Contains("data-testid=\"office-opencode-reasoning\"", html);
        Assert.Contains("data-testid=\"office-opencode-waiting\"", html);
        Assert.Contains("stream live", html);

        await using var offlineHost = await OfficeSidebarHost.StartAsync(
            OfficeTestSupport.CreateSnapshot() with
            {
                OpenCode = new OpenCodeHealth(false, null, "OpenCode is not running."),
                SessionCount = 0,
                LiveSessions = [],
                OpenCodeStreamConnected = false
            },
            selectedAgentId: null,
            liveState: "paused",
            snapshotAt: OfficeTestSupport.Now);
        var offlineHtml = offlineHost.Html;

        Assert.Contains("data-testid=\"office-opencode-offline\"", offlineHtml);
        Assert.Contains("OpenCode is offline", offlineHtml);
        Assert.DoesNotContain("data-testid=\"office-opencode-session\"", offlineHtml);
    }

    [Fact]
    public async Task WorkerConnectedWithoutAnActiveSession_ShowsTheWorkerAndAnHonestEmptyState()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot() with
        {
            OpenCode = new OpenCodeHealth(
                true,
                "1.4.2",
                "Worker 'erik-pc' OpenCode is connected; no session is active."),
            SessionCount = 0,
            LiveSessions = [],
            OpenCodeStreamConnected = true,
            OpenCodeWorkerId = Guid.Parse("88888888-8888-4888-8888-888888888888"),
            OpenCodeWorkerName = "erik-pc"
        };

        await using var host = await OfficeSidebarHost.StartAsync(
            snapshot,
            selectedAgentId: null,
            liveState: "live",
            snapshotAt: OfficeTestSupport.Now);
        var html = host.Html;

        Assert.Contains("data-testid=\"office-opencode-worker\"", html);
        Assert.Contains("worker erik-pc", html);
        Assert.Contains("data-testid=\"office-opencode-offline\"", html);
        Assert.Contains("no session is active", html);
        Assert.Contains("stream live", html);
        Assert.DoesNotContain("stream offline", html);
        Assert.DoesNotContain("data-testid=\"office-opencode-session\"", html);
    }

    [Fact]
    public async Task StaleWorkerRead_ShowsLastSeenWhileTheRefreshRuns()
    {
        var fetchedAt = OfficeTestSupport.Now.AddSeconds(-9);
        var session = new OpenCodeLiveSession(
            "ses_office_stale",
            "Wire the event pipeline",
            "/srv/dev/agentatrium",
            "running",
            "bash",
            "running",
            WaitingForApproval: false,
            IsReasoning: false,
            LastEventAt: fetchedAt,
            Connected: true,
            CostUsd: 0.2m,
            InputTokens: 400,
            OutputTokens: 30,
            Tools: [new OpenCodeLiveTool("bash", "running", "call_bash", fetchedAt)],
            EventCount: 5);
        var snapshot = OfficeTestSupport.CreateSnapshot() with
        {
            OpenCode = new OpenCodeHealth(
                true,
                "1.4.2",
                "Worker 'erik-pc' OpenCode is connected with 1 active session(s)."),
            SessionCount = 1,
            LiveSessions = [session],
            OpenCodeStreamConnected = true,
            OpenCodeWorkerId = Guid.Parse("88888888-8888-4888-8888-888888888888"),
            OpenCodeWorkerName = "erik-pc",
            OpenCodeWorkerFetchedAt = fetchedAt,
            OpenCodeWorkerStale = true
        };

        await using var host = await OfficeSidebarHost.StartAsync(
            snapshot,
            snapshot.Agents[0].Id,
            liveState: "live",
            snapshotAt: OfficeTestSupport.Now);
        var html = host.Html;
        var rendered = System.Net.WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"office-opencode-last-seen\"", html);
        Assert.Contains($"data-last-seen=\"{fetchedAt:O}\"", rendered);
        Assert.Contains("last seen", rendered);
        Assert.Contains("refreshing", rendered);
        Assert.Contains("Wire the event pipeline", html);
        Assert.Contains("stream live", html);
        Assert.DoesNotContain("stream offline", html);
    }

    [Fact]
    public async Task StreamFailure_MarksTheOfficeSessionOfflineAndNeverClaimsLive()
    {
        var staleSession = new OpenCodeLiveSession(
            "ses_office_failed",
            "Wire the event pipeline",
            "/srv/dev/agentatrium",
            "running",
            "bash",
            "running",
            WaitingForApproval: false,
            IsReasoning: false,
            LastEventAt: OfficeTestSupport.Now.AddSeconds(-20),
            Connected: false,
            CostUsd: 0.2m,
            InputTokens: 400,
            OutputTokens: 30,
            Tools: [new OpenCodeLiveTool("bash", "running", "call_bash", OfficeTestSupport.Now.AddSeconds(-20))],
            EventCount: 5);
        var snapshot = OfficeTestSupport.CreateSnapshot() with
        {
            SessionCount = 1,
            LiveSessions = [staleSession],
            OpenCodeStreamConnected = false
        };

        await using var host = await OfficeSidebarHost.StartAsync(
            snapshot,
            snapshot.Agents[0].Id,
            liveState: "live",
            snapshotAt: OfficeTestSupport.Now);
        var html = host.Html;

        Assert.Contains("stream offline", html);
        Assert.DoesNotContain("stream live", html);

        // The last known session and its tool stay visible, but the row is marked disconnected
        // by the same projection that the board card reads.
        Assert.Contains("data-testid=\"office-opencode-session\"", html);
        Assert.Contains("data-session-id=\"ses_office_failed\"", html);
        Assert.Contains("data-connected=\"false\"", html);
        Assert.Contains("Wire the event pipeline", html);
        Assert.Contains("bash · running", html);
        Assert.Contains("data-tool-status=\"running\"", html);
        Assert.DoesNotContain("data-testid=\"office-opencode-offline\"", html);
    }

    [Fact]
    public async Task PausedReadState_NeverRendersTheSidebarAsLive()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        await using var host = await OfficeSidebarHost.StartAsync(
            snapshot,
            snapshot.Agents[0].Id,
            liveState: "paused",
            snapshotAt: OfficeTestSupport.Now.AddMinutes(-1));
        var html = host.Html;

        Assert.Contains("data-live=\"paused\"", html);
        Assert.Contains("Paused", html);
        Assert.DoesNotContain("data-live=\"live\"", html);
    }

    [Fact]
    public async Task EmptySnapshot_RendersExplicitEmptyStatesAndNoDemoFallback()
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
            new SupervisorSnapshot(false, string.Empty, "idle", null, null));

        await using var host = await OfficeSidebarHost.StartAsync(
            snapshot,
            selectedAgentId: null,
            liveState: "unknown",
            snapshotAt: null);
        var html = host.Html;

        Assert.Contains("No agents on the floor.", html);
        Assert.Contains("No tasks recorded.", html);
        Assert.Contains("No persisted project.", html);
        Assert.Contains("OpenCode is not running.", html);
        Assert.Contains("0 active session(s)", html);
        Assert.Contains("data-supervisor-status>idle</dd>", html);
        Assert.Contains("data-supervisor-tick>—</dd>", html);
        Assert.Contains("data-supervisor-task title=\"None\">None</dd>", html);
        Assert.Contains("data-live=\"unknown\"", html);
        Assert.Contains("No snapshot", html);
        AssertStat(html, "working", "0");
        AssertStat(html, "idle", "0");
        AssertStat(html, "needs-you", "0");
        AssertStat(html, "done-tasks", "0");
        Assert.DoesNotContain("Demo", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Sidebar_DoesNotRenderInventedMeetingLeaderboardOrChatSections()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        await using var host = await OfficeSidebarHost.StartAsync(
            snapshot,
            snapshot.Agents[0].Id,
            liveState: "live",
            snapshotAt: OfficeTestSupport.Now);
        var html = host.Html;

        Assert.DoesNotContain("Leaderboard", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Chat", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Meeting", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Standup", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Activity feed", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Achievements", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Demo", html, StringComparison.OrdinalIgnoreCase);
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
            Guid? selectedAgentId,
            string liveState,
            DateTimeOffset? snapshotAt,
            EventCallback<Guid> onSelectAgent = default)
        {
            var services = new ServiceCollection();
            OfficeTestSupport.AddLoopServices(services);

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["ProjectId"] = snapshot.ProjectId,
                ["SelectedAgentId"] = selectedAgentId,
                ["LiveState"] = liveState,
                ["SnapshotAt"] = snapshotAt,
                ["OnSelectAgent"] = onSelectAgent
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
