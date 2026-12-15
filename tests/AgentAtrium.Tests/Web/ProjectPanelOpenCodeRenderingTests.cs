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
/// The board and the office render the same <see cref="ProjectPanel"/>. These tests pin the
/// OpenCode card to the run's worker: an active worker session is live, a reachable worker without
/// a session is an honest empty state, and the app container's own OpenCode never fills the card.
/// </summary>
public sealed class ProjectPanelOpenCodeRenderingTests
{
    private static readonly Guid WorkerId = Guid.Parse("88888888-8888-4888-8888-888888888888");

    [Fact]
    public async Task WorkerActiveSession_RendersTheWorkerSessionToolAndConnectedStream()
    {
        var session = new OpenCodeLiveSession(
            "ses_panel_worker",
            "Fix the live stream",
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
        var snapshot = OfficeTestSupport.CreateSnapshot() with
        {
            OpenCode = new OpenCodeHealth(
                true,
                "1.4.2",
                "Worker 'erik-pc' OpenCode is connected with 1 active session(s)."),
            SessionCount = 1,
            LiveSessions = [session],
            OpenCodeStreamConnected = true,
            OpenCodeWorkerId = WorkerId,
            OpenCodeWorkerName = "erik-pc"
        };

        var html = await RenderOpenCodeAsync(snapshot);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"opencode-worker\"", html);
        Assert.Contains("data-worker=\"erik-pc\"", html);
        Assert.Contains("worker erik-pc", rendered);
        Assert.Contains("data-testid=\"opencode-stream-state\"", html);
        Assert.Contains("data-connected=\"true\"", html);
        Assert.Contains("stream live", rendered);
        Assert.Contains("data-testid=\"opencode-session\"", html);
        Assert.Contains("data-session-id=\"ses_panel_worker\"", html);
        Assert.Contains("Fix the live stream", rendered);
        Assert.Contains("bash · running", rendered);
        Assert.Contains("data-tool-name=\"bash\"", html);
        Assert.DoesNotContain("stream offline", rendered);
    }

    [Fact]
    public async Task WorkerConnectedWithoutASession_RendersTheHonestEmptyState()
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
            OpenCodeWorkerId = WorkerId,
            OpenCodeWorkerName = "erik-pc"
        };

        var html = await RenderOpenCodeAsync(snapshot);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"opencode-worker\"", html);
        Assert.Contains("worker erik-pc", rendered);
        Assert.Contains("data-connected=\"true\"", html);
        Assert.Contains("stream live", rendered);
        Assert.Contains("0 active session(s)", rendered);
        Assert.Contains("data-testid=\"opencode-offline\"", html);
        Assert.Contains("no session is active", rendered);
        Assert.DoesNotContain("data-testid=\"opencode-session\"", html);
        Assert.DoesNotContain("stream offline", rendered);
    }

    [Fact]
    public async Task WorkerUnreachable_ReflectsTheWorkerNotTheAppOpenCode()
    {
        // The app container's own OpenCode is reachable, but the active run belongs to the worker.
        // The projection reports the worker's offline state; the card must not show the app's
        // "API reachable" or any app session.
        var snapshot = OfficeTestSupport.CreateSnapshot() with
        {
            OpenCode = new OpenCodeHealth(
                false,
                null,
                "Worker 'erik-pc' OpenCode is unreachable: the worker did not answer."),
            SessionCount = 0,
            LiveSessions = [],
            OpenCodeStreamConnected = false,
            OpenCodeWorkerId = WorkerId,
            OpenCodeWorkerName = "erik-pc"
        };

        var html = await RenderOpenCodeAsync(snapshot);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"opencode-worker\"", html);
        Assert.Contains("worker erik-pc", rendered);
        Assert.Contains("Offline", rendered);
        Assert.Contains("unreachable", rendered);
        Assert.Contains("data-testid=\"opencode-offline\"", html);
        Assert.DoesNotContain("OpenCode API reachable", rendered);
        Assert.DoesNotContain("data-testid=\"opencode-session\"", html);
        Assert.DoesNotContain("stream live", rendered);
    }

    [Fact]
    public async Task DelayedProbe_ShowsLiveViewDelayedInsteadOfOffline()
    {
        // The worker answers its heartbeat, but the live probe crossed its deadline while the
        // OpenCode server was busy. That is a delayed view, not an offline worker.
        var snapshot = OfficeTestSupport.CreateSnapshot() with
        {
            OpenCode = new OpenCodeHealth(
                false,
                null,
                "Worker 'erik-pc' OpenCode has not answered the live probe within 20 s."),
            SessionCount = 0,
            LiveSessions = [],
            OpenCodeStreamConnected = false,
            OpenCodeWorkerId = WorkerId,
            OpenCodeWorkerName = "erik-pc",
            OpenCodeProbeDelayed = true
        };

        var html = await RenderOpenCodeAsync(snapshot);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("Live view delayed", rendered);
        Assert.Contains("probe delayed", rendered);
        Assert.Contains("has not answered the live probe", rendered);
        Assert.Contains("Worker 'erik-pc' is online", rendered);
        Assert.DoesNotContain("OpenCode is offline", rendered);
    }

    [Fact]
    public async Task StaleWorkerRead_ShowsLastSeenWhileTheRefreshRuns()
    {
        var fetchedAt = OfficeTestSupport.Now.AddSeconds(-9);
        var session = new OpenCodeLiveSession(
            "ses_panel_stale",
            "Fix the live stream",
            @"D:\dev\AgentAtrium",
            "running",
            "bash",
            "running",
            WaitingForApproval: false,
            IsReasoning: false,
            LastEventAt: fetchedAt,
            Connected: true,
            CostUsd: 0.2m,
            InputTokens: 800,
            OutputTokens: 40,
            Tools: [new OpenCodeLiveTool("bash", "running", "call_bash", fetchedAt)],
            EventCount: 6);
        var snapshot = OfficeTestSupport.CreateSnapshot() with
        {
            OpenCode = new OpenCodeHealth(
                true,
                "1.4.2",
                "Worker 'erik-pc' OpenCode is connected with 1 active session(s)."),
            SessionCount = 1,
            LiveSessions = [session],
            OpenCodeStreamConnected = true,
            OpenCodeWorkerId = WorkerId,
            OpenCodeWorkerName = "erik-pc",
            OpenCodeWorkerFetchedAt = fetchedAt,
            OpenCodeWorkerStale = true
        };

        var html = await RenderOpenCodeAsync(snapshot);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"opencode-last-seen\"", html);
        Assert.Contains($"data-last-seen=\"{fetchedAt:O}\"", rendered);
        Assert.Contains("last seen", rendered);
        Assert.Contains("refreshing", rendered);
        Assert.Contains("Fix the live stream", rendered);
        Assert.Contains("stream live", rendered);
        Assert.DoesNotContain("stream offline", rendered);
    }

    [Fact]
    public async Task StreamFailure_MarksTheSessionOfflineAndNeverClaimsLive()
    {
        var staleSession = new OpenCodeLiveSession(
            "ses_panel_failed",
            "Fix the live stream",
            @"D:\dev\AgentAtrium",
            "running",
            "bash",
            "running",
            WaitingForApproval: false,
            IsReasoning: false,
            LastEventAt: OfficeTestSupport.Now.AddSeconds(-20),
            Connected: false,
            CostUsd: 0.2m,
            InputTokens: 800,
            OutputTokens: 40,
            Tools: [new OpenCodeLiveTool("bash", "running", "call_bash", OfficeTestSupport.Now.AddSeconds(-20))],
            EventCount: 6);
        var snapshot = OfficeTestSupport.CreateSnapshot() with
        {
            SessionCount = 1,
            LiveSessions = [staleSession],
            OpenCodeStreamConnected = false
        };

        var html = await RenderOpenCodeAsync(snapshot);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("stream offline", rendered);
        Assert.DoesNotContain("stream live", rendered);
        Assert.Contains("data-testid=\"opencode-session\"", html);
        Assert.Contains("data-session-id=\"ses_panel_failed\"", html);
        Assert.Contains("data-connected=\"false\"", html);
        Assert.Contains("Fix the live stream", rendered);
        Assert.Contains("bash · running", rendered);
        Assert.DoesNotContain("data-testid=\"opencode-offline\"", html);
    }

    [Fact]
    public async Task PlatformSyncResult_RendersTheTypedStateMessageAndPullRequest()
    {
        var at = OfficeTestSupport.Now;
        var snapshot = OfficeTestSupport.CreateSnapshot() with
        {
            ProjectSync = new ProjectSyncReport(
                Guid.Parse("99999999-9999-4999-8999-999999999999"),
                WorkerId,
                ProjectSyncState.Superseded,
                "Backed up and closed the stale auto-sync pull request, then opened the replacement.",
                at,
                new ProjectCheckoutStatus(
                    ProjectCheckoutState.Ready,
                    "dev",
                    "dev",
                    "1111111111111111111111111111111111111111",
                    "refs/remotes/origin/dev",
                    "2222222222222222222222222222222222222222",
                    3,
                    0,
                    null),
                "chore/auto-sync-202612090030",
                "1111111111111111111111111111111111111111",
                "https://example.test/pr/77",
                SupersededBranches: ["chore/auto-sync-202612080000"],
                BackupBranches: ["atrium-backup/chore-auto-sync-202612080000-202612090030"],
                SupersededPullRequests: ["https://example.test/pr/70"])
        };

        var html = await RenderAsync(snapshot);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"project-sync\"", html);
        Assert.Contains("data-sync-state=\"Superseded\"", html);
        Assert.Contains("Repository sync", rendered);
        Assert.Contains("Superseded", rendered);
        Assert.Contains("Backed up and closed the stale auto-sync pull request", rendered);
        Assert.Contains("chore/auto-sync-202612090030", rendered);
        Assert.Contains("data-testid=\"project-sync-pr\"", html);
        Assert.Contains("https://example.test/pr/77", html);
    }

    [Fact]
    public async Task PlatformSyncFailure_RendersTheTypedFailedStateWithItsMessage()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot() with
        {
            ProjectSync = new ProjectSyncReport(
                Guid.Parse("99999999-9999-4999-8999-999999999999"),
                WorkerId,
                ProjectSyncState.Failed,
                "Publishing the auto-sync branch failed: gh pr create failed: not authenticated",
                OfficeTestSupport.Now,
                Error: "gh pr create failed: not authenticated")
        };

        var html = await RenderAsync(snapshot);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"project-sync\"", html);
        Assert.Contains("data-sync-state=\"Failed\"", html);
        Assert.Contains("Publishing the auto-sync branch failed", rendered);
        Assert.Contains("not authenticated", rendered);
        Assert.DoesNotContain("data-testid=\"project-sync-pr\"", html);
    }

    private static async Task<string> RenderOpenCodeAsync(DashboardSnapshot snapshot)
    {
        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<OpenCodePanel>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Snapshot"] = snapshot
                }));
            return output.ToHtmlString();
        });
    }

    private static async Task<string> RenderAsync(DashboardSnapshot snapshot)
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
                    ["LiveText"] = "Live"
                }));
            return output.ToHtmlString();
        });
    }
}
