#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Globalization;
using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Components.Office;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The board is live and honest: a refresh keeps the user's selection and the last good snapshot,
/// a failed read says so, and the sidebar only ever shows persisted run evidence. Static renders
/// use <see cref="HtmlRenderer"/>; interaction and refresh use <see cref="ComponentTestRenderer"/>,
/// which runs the real timer loop against a fake dashboard service.
/// </summary>
public sealed class HomeLiveRenderingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
    private static readonly Guid AriaId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid NovaId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid TaskId = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid RunIdA = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private static readonly Guid RunIdB = Guid.Parse("55555555-5555-4555-8555-555555555555");
    private static readonly Guid ActiveTaskId = Guid.Parse("a1111111-1111-4111-8111-111111111111");
    private static readonly Guid ReviewTaskId = Guid.Parse("a2222222-2222-4222-8222-222222222222");
    private static readonly Guid ActiveGoalId = Guid.Parse("a3333333-3333-4333-8333-333333333333");
    private static readonly Guid ActiveStepId = Guid.Parse("a4444444-4444-4444-8444-444444444444");
    private static readonly Guid ActiveStepDoneId = Guid.Parse("a5555555-5555-4555-8555-555555555555");
    private static readonly Guid DoneTaskId = Guid.Parse("d1111111-1111-4111-8111-111111111111");
    private static readonly Guid DoneGoalId = Guid.Parse("d2222222-2222-4222-8222-222222222222");
    private static readonly Guid DoneStepOneId = Guid.Parse("d3333333-3333-4333-8333-333333333333");
    private static readonly Guid DoneStepTwoId = Guid.Parse("d4444444-4444-4444-8444-444444444444");
    private static readonly Guid TabRunId = Guid.Parse("e1111111-1111-4111-8111-111111111111");
    private static readonly Guid QueuedTaskId = Guid.Parse("a6666666-6666-4666-8666-666666666666");
    private static readonly Guid FailedTaskId = Guid.Parse("a7777777-7777-4777-8777-777777777777");
    private static readonly Guid BlockedTaskId = Guid.Parse("b1111111-1111-4111-8111-111111111111");
    private static readonly Guid GuidanceTaskId = Guid.Parse("b2222222-2222-4222-8222-222222222222");

    [Fact]
    public async Task Home_RendersThePersistedRunEvidenceAndNotTheRemovedFakeScript()
    {
        var run = new TaskRunEvidence(
            RunIdA,
            RunStatus.Failed,
            2,
            "VerifyFailed",
            1,
            "0123456789abcdef0123456789abcdef01234567",
            "atrium/live-board",
            0.84m,
            Now.AddMinutes(-10),
            Now.AddMinutes(-2));

        var dashboard = new SequenceDashboardService(BuildSnapshot(
            "Live project",
            "Persisted board task",
            [Agent(AriaId, "Aria", AgentState.Working, "Plan the loop")],
            run));

        var html = await RenderHtmlAsync(dashboard, new FakeRunQueryService());
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"task-run-evidence\"", html);
        Assert.Contains("data-verify=\"failed\"", html);
        Assert.Contains(">verify failed<", rendered);
        Assert.Contains("VerifyFailed", rendered);
        Assert.Contains("atrium/live-board", rendered);
        Assert.Contains("0123456", rendered);
        Assert.Contains("exit 1", rendered);
        Assert.Contains("Persisted board task", rendered);

        // The initial selection is an agent, never an invented run.
        Assert.Contains("data-testid=\"agent-run-panel\"", html);
        Assert.Contains("No run selected.", rendered);
        Assert.Contains("Plan the loop", rendered);
        Assert.Contains("$1.25 today", rendered);

        Assert.Contains("data-testid=\"live-indicator\"", html);
        Assert.Contains("data-live=\"live\"", html);
        Assert.Contains("Live · updated ", rendered);

        // The M0 placeholder script is gone for good.
        Assert.DoesNotContain("Editing Home.razor", rendered);
        Assert.DoesNotContain("Will run dotnet build before reporting back.", rendered);
        Assert.DoesNotContain("dotnet build", rendered);
        Assert.DoesNotContain("Bash dotnet build", rendered);
        Assert.DoesNotContain("Waiting for permission", rendered);
        Assert.DoesNotContain("Tool calls", rendered);
        Assert.DoesNotContain("No active run. Waiting for a ready task.", rendered);
        Assert.DoesNotContain("A permission request is blocking this agent.", rendered);
        Assert.DoesNotContain(">Pause<", rendered);
        Assert.DoesNotContain(">Stop<", rendered);
        Assert.DoesNotContain("Review request", rendered);
    }

    [Fact]
    public async Task Home_OpenCodeCard_RendersLiveSessionTitleToolStatusReasoningAndTimeline()
    {
        var session = new OpenCodeLiveSession(
            "ses_live_board",
            "Fix the flaky supervisor test",
            "/srv/dev/agentatrium",
            "running",
            "bash",
            "running",
            WaitingForApproval: true,
            IsReasoning: true,
            LastEventAt: Now,
            Connected: true,
            CostUsd: 0.31m,
            InputTokens: 900,
            OutputTokens: 120,
            Tools:
            [
                new OpenCodeLiveTool("read", "completed", "call_read", Now.AddSeconds(-3)),
                new OpenCodeLiveTool("bash", "running", "call_bash", Now)
            ],
            EventCount: 12);

        var snapshot = BuildSnapshot(
            "Live project",
            "Persisted board task",
            [Agent(AriaId, "Aria", AgentState.Working, "Plan the loop")],
            latestRun: null) with
        {
            OpenCode = new OpenCodeHealth(true, "1.4.2", "OpenCode API reachable"),
            SessionCount = 1,
            LiveSessions = [session],
            OpenCodeStreamConnected = true
        };

        var html = await RenderSupervisorModalAsync(snapshot);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"opencode-session\"", html);
        Assert.Contains("data-session-id=\"ses_live_board\"", html);
        Assert.Contains("Fix the flaky supervisor test", rendered);
        Assert.Contains("/srv/dev/agentatrium", rendered);

        // Current tool and its reported status, plus the bounded timeline.
        Assert.Contains("data-testid=\"opencode-current-tool\"", html);
        Assert.Contains("data-tool-status=\"running\"", html);
        Assert.Contains("bash · running", rendered);
        Assert.Contains("data-testid=\"opencode-tool-timeline\"", html);
        Assert.Contains("data-tool-name=\"read\"", html);
        Assert.Contains("data-tool-name=\"bash\"", html);

        // A reasoning indicator, never the raw reasoning text.
        Assert.Contains("data-testid=\"opencode-reasoning\"", html);
        Assert.Contains(">Reasoning<", rendered);
        Assert.Contains("data-testid=\"opencode-waiting\"", html);
        Assert.Contains(">Needs approval<", rendered);
        Assert.Contains("data-testid=\"opencode-stream-state\"", html);
        Assert.Contains("data-connected=\"true\"", html);
        Assert.Contains("stream live", rendered);
        Assert.DoesNotContain("chain of thought", rendered);
    }

    [Fact]
    public async Task Home_OpenCodeCard_OfflineStateIsHonestAndInventsNoSession()
    {
        var snapshot = BuildSnapshot(
            "Offline project",
            "Persisted board task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null) with
        {
            OpenCode = new OpenCodeHealth(false, null, "OpenCode API unreachable"),
            SessionCount = 0,
            LiveSessions = [],
            OpenCodeStreamConnected = false
        };

        var html = await RenderSupervisorModalAsync(snapshot);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"opencode-offline\"", html);
        Assert.Contains("data-connected=\"false\"", html);
        Assert.Contains("OpenCode is offline", rendered);
        Assert.Contains(">Offline<", rendered);
        Assert.DoesNotContain("data-testid=\"opencode-session\"", html);
        Assert.DoesNotContain("data-testid=\"opencode-tool-timeline\"", html);
        Assert.DoesNotContain(">Reasoning<", rendered);
    }

    [Fact]
    public async Task Home_OpenCodeCard_AfterAStreamFailure_SaysStreamOfflineAndNeverLive()
    {
        // The API is reachable but the SSE stream has just failed. The last known session still
        // renders, but every surface must say the stream is offline and must not claim "live".
        var staleSession = new OpenCodeLiveSession(
            "ses_stream_failed",
            "Read the failing test",
            "/srv/dev/agentatrium",
            "running",
            "bash",
            "running",
            WaitingForApproval: false,
            IsReasoning: false,
            LastEventAt: Now.AddSeconds(-30),
            Connected: false,
            CostUsd: 0.12m,
            InputTokens: 500,
            OutputTokens: 40,
            Tools: [new OpenCodeLiveTool("bash", "running", "call_bash", Now.AddSeconds(-30))],
            EventCount: 6);

        var snapshot = BuildSnapshot(
            "Live project",
            "Persisted board task",
            [Agent(AriaId, "Aria", AgentState.Working, "Plan the loop")],
            latestRun: null) with
        {
            OpenCode = new OpenCodeHealth(true, "1.4.2", "OpenCode API reachable"),
            SessionCount = 1,
            LiveSessions = [staleSession],
            OpenCodeStreamConnected = false
        };

        var html = await RenderSupervisorModalAsync(snapshot);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"opencode-stream-state\"", html);
        Assert.Contains("data-connected=\"false\"", html);
        Assert.Contains("stream offline", rendered);
        Assert.DoesNotContain("stream live", rendered);

        // The last known session is shown honestly, marked disconnected, with its title and
        // current tool, not hidden as if it never existed and not presented as live.
        Assert.Contains("data-testid=\"opencode-session\"", html);
        Assert.Contains("data-session-id=\"ses_stream_failed\"", html);
        Assert.Contains("Read the failing test", rendered);
        Assert.Contains("bash · running", rendered);
        Assert.Contains("data-tool-status=\"running\"", html);
        Assert.DoesNotContain("data-testid=\"opencode-offline\"", html);
    }

    [Fact]
    public async Task Home_OpenCodeCard_WithAWorkerSession_ShowsTheWorkerAndAConnectedStream()
    {
        var session = new OpenCodeLiveSession(
            "ses_worker_board",
            "Fix the live stream",
            @"D:\dev\AgentAtrium",
            "running",
            "bash",
            "running",
            WaitingForApproval: false,
            IsReasoning: false,
            LastEventAt: Now,
            Connected: true,
            CostUsd: 0.2m,
            InputTokens: 800,
            OutputTokens: 40,
            Tools: [new OpenCodeLiveTool("bash", "running", "call_bash", Now)],
            EventCount: 5);

        var snapshot = BuildSnapshot(
            "Live project",
            "Persisted board task",
            [Agent(AriaId, "Aria", AgentState.Working, "Plan the loop")],
            latestRun: null) with
        {
            OpenCode = new OpenCodeHealth(
                true,
                "1.4.2",
                "Worker 'erik-pc' OpenCode is connected with 1 active session(s)."),
            SessionCount = 1,
            LiveSessions = [session],
            OpenCodeStreamConnected = true,
            OpenCodeWorkerId = Guid.Parse("77777777-7777-4777-8777-777777777777"),
            OpenCodeWorkerName = "erik-pc"
        };

        var html = await RenderSupervisorModalAsync(snapshot);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"opencode-worker\"", html);
        Assert.Contains("data-worker=\"erik-pc\"", html);
        Assert.Contains("worker erik-pc", rendered);
        Assert.Contains("data-testid=\"opencode-session\"", html);
        Assert.Contains("data-session-id=\"ses_worker_board\"", html);
        Assert.Contains("Fix the live stream", rendered);
        Assert.Contains("bash · running", rendered);
        Assert.Contains("stream live", rendered);
        Assert.DoesNotContain("stream offline", rendered);
    }

    [Fact]
    public async Task Home_OpenCodeCard_WhenTheWorkerReadIsStale_ShowsLastSeenInsteadOfReadingAsFreshlyLive()
    {
        var fetchedAt = Now.AddSeconds(-9);
        var session = new OpenCodeLiveSession(
            "ses_worker_stale",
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
            EventCount: 5);

        var snapshot = BuildSnapshot(
            "Live project",
            "Persisted board task",
            [Agent(AriaId, "Aria", AgentState.Working, "Plan the loop")],
            latestRun: null) with
        {
            OpenCode = new OpenCodeHealth(
                true,
                "1.4.2",
                "Worker 'erik-pc' OpenCode is connected with 1 active session(s)."),
            SessionCount = 1,
            LiveSessions = [session],
            OpenCodeStreamConnected = true,
            OpenCodeWorkerId = Guid.Parse("77777777-7777-4777-8777-777777777777"),
            OpenCodeWorkerName = "erik-pc",
            OpenCodeWorkerFetchedAt = fetchedAt,
            OpenCodeWorkerStale = true
        };

        var html = await RenderSupervisorModalAsync(snapshot);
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
    public async Task Home_OpenCodeCard_WhenTheWorkerIsUnreachable_ReflectsTheWorkerNotTheApp()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Persisted board task",
            [Agent(AriaId, "Aria", AgentState.Working, "Plan the loop")],
            latestRun: null) with
        {
            OpenCode = new OpenCodeHealth(
                false,
                null,
                "Worker 'erik-pc' OpenCode is unreachable: the worker did not answer."),
            SessionCount = 0,
            LiveSessions = [],
            OpenCodeStreamConnected = false,
            OpenCodeWorkerId = Guid.Parse("77777777-7777-4777-8777-777777777777"),
            OpenCodeWorkerName = "erik-pc"
        };

        var html = await RenderSupervisorModalAsync(snapshot);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"opencode-worker\"", html);
        Assert.Contains("worker erik-pc", rendered);
        Assert.Contains("data-testid=\"opencode-offline\"", html);
        Assert.Contains("Offline", rendered);
        Assert.Contains("unreachable", rendered);
        Assert.DoesNotContain("OpenCode API reachable", rendered);
        Assert.DoesNotContain("data-testid=\"opencode-session\"", html);
        Assert.DoesNotContain("stream live", rendered);
    }

    [Fact]
    public async Task Home_ProjectSwitcher_ListsEveryProjectAndLoadsTheSelectedBoard()
    {
        var projectA = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        var projectB = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
        ProjectSummary[] projects =
        [
            new(projectA, "Project A"),
            new(projectB, "Project B")
        ];
        var first = BuildSnapshot(
            "Project A",
            "Board task A",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectA,
            projects);
        var second = BuildSnapshot(
            "Project B",
            "Board task B",
            [Agent(NovaId, "Nova", AgentState.Working, "Task B")],
            latestRun: null,
            projectB,
            projects);
        var dashboard = new SelectingDashboardService(first, second);

        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero);

        Assert.Contains("Aria", host.Html);

        // A project switch never inherits the previous project's tab.
        await host.InvokeAsync(() => { host.Page.SelectBoardTab("failed"); return Task.CompletedTask; });
        Assert.Contains("data-board-tab=\"failed\"", ExtractTag(host.Html, "data-testid=\"board-panel\""));

        await host.InvokeAsync(() => host.Page.SelectProjectAsync(
            new ChangeEventArgs { Value = projectB.ToString() }));

        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("Nova"),
            "the selected project's team");
        Assert.Equal(projectB, dashboard.LastProjectId);
        Assert.DoesNotContain("Aria", host.Html);
        Assert.Contains("data-board-tab=\"queued\"", ExtractTag(host.Html, "data-testid=\"board-panel\""));
        Assert.Contains(
            host.Js.RuntimeCalls,
            call => call.Identifier == "history.replaceState" &&
                call.Args is { Length: >= 3 } &&
                call.Args[2]?.ToString() == $"/?project={projectB}");
    }

    [Fact]
    public async Task Home_SelectedGoal_ListsItsFeatureChildrenAndTheChildLinksBack()
    {
        var parent = new TaskCard(
            TaskId,
            "Vrchní menu",
            "Orchestrator",
            WorkItemStatus.Done,
            2,
            null,
            null,
            null,
            Now.AddMinutes(-5),
            "Make the menu stable.",
            Now.AddHours(-1),
            LatestRun: null,
            ChildTaskCount: 2,
            ChildTasksDone: 1);
        var child = new TaskCard(
            Guid.Parse("66666666-6666-4666-8666-666666666666"),
            "Unify the top menu",
            "Programmer",
            WorkItemStatus.Ready,
            2,
            null,
            null,
            null,
            null,
            "Implement the shared header.",
            Now.AddMinutes(-2),
            LatestRun: null,
            ParentTaskId: TaskId,
            ParentTitle: "Vrchní menu");
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa")) with
        {
            Tasks = BoardOrdering.Sort([parent, child])
        };
        var dashboard = new SequenceDashboardService(snapshot);

        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.SelectTaskAsync(parent));
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-testid=\"goal-children\""),
            "the goal's feature children");
        Assert.Contains("Unify the top menu", host.Html);
        Assert.Contains("Feature tasks", host.Html);

        await host.InvokeAsync(() => host.Page.SelectTaskAsync(child));
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-testid=\"task-parent-link\""),
            "the child's parent link");
        Assert.Contains("Part of goal", host.Html);
    }

    [Fact]
    public async Task Home_NewTask_ModalSendsTheMessageToAriaAndReloadsTheBoard()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        var dashboard = new SequenceDashboardService(snapshot, snapshot);
        var intake = new RecordingIntakeService();
        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero,
            intake);

        await host.InvokeAsync(() => host.Page.OpenNewTaskAsync());
        Assert.Contains("data-testid=\"new-task-modal\"", host.Html);
        Assert.Contains("Talk to Aria", host.Html);
        Assert.Contains("data-testid=\"new-task-message\"", host.Html);

        host.Page.IntakeText = "Make the top menu stable and keep the steps under one feature.";

        await host.InvokeAsync(() => host.Page.SendIntakeAsync());

        Assert.NotNull(intake.LastProjectId);
        Assert.Equal("Make the top menu stable and keep the steps under one feature.", intake.LastMessage);
        Assert.Contains("Sent to Aria", host.Html);
        Assert.Equal(2, dashboard.Calls);
    }

    [Fact]
    public async Task Home_NewTask_RendersTheTaskBudgetFieldWithTheNoCapHint()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        var dashboard = new SequenceDashboardService(snapshot);
        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.OpenNewTaskAsync());

        Assert.Contains("data-testid=\"new-task-budget\"", host.Html);
        Assert.Contains("id=\"new-task-budget\"", host.Html);
        Assert.Contains("min=\"0\"", host.Html);
        Assert.Contains("placeholder=\"No per-task cap\"", host.Html);
        Assert.Contains("Task budget (USD)", host.Html);
        Assert.Contains("Blank leaves the task uncapped; 0 means no spend.", host.Html);
    }

    [Fact]
    public async Task Home_NewTask_SendForwardsTheParsedTaskBudget()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        var dashboard = new SequenceDashboardService(snapshot, snapshot);
        var intake = new RecordingIntakeService();
        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero,
            intake);

        await host.InvokeAsync(() => host.Page.OpenNewTaskAsync());
        await host.ChangeAsync("new-task-budget", "12.50");
        Assert.Contains("value=\"12.50\"", host.Html);

        host.Page.IntakeText = "Keep the menu work capped.";

        await host.InvokeAsync(() => host.Page.SendIntakeAsync());

        Assert.Equal(12.50m, intake.LastBudgetUsd);
        Assert.Contains("Sent to Aria", host.Html);
    }

    [Fact]
    public async Task Home_NewTask_ZeroBudgetForwardsANoSpendCap()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        var dashboard = new SequenceDashboardService(snapshot, snapshot);
        var intake = new RecordingIntakeService();
        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero,
            intake);

        await host.InvokeAsync(() => host.Page.OpenNewTaskAsync());
        await host.ChangeAsync("new-task-budget", "0");
        host.Page.IntakeText = "No spend allowed for this task.";

        await host.InvokeAsync(() => host.Page.SendIntakeAsync());

        Assert.Equal(0m, intake.LastBudgetUsd);
        Assert.Contains("Sent to Aria", host.Html);
    }

    [Fact]
    public async Task Home_NewTask_BlankBudgetForwardsNoCap()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        var dashboard = new SequenceDashboardService(snapshot, snapshot);
        var intake = new RecordingIntakeService();
        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero,
            intake);

        await host.InvokeAsync(() => host.Page.OpenNewTaskAsync());
        host.Page.IntakeText = "Uncapped work.";

        await host.InvokeAsync(() => host.Page.SendIntakeAsync());

        Assert.Null(intake.LastBudgetUsd);
        Assert.Contains("Sent to Aria", host.Html);
    }

    [Fact]
    public async Task Home_NewTask_NegativeBudgetShowsTheValidationErrorAndDoesNotSend()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        var dashboard = new SequenceDashboardService(snapshot);
        var intake = new RecordingIntakeService();
        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero,
            intake);

        await host.InvokeAsync(() => host.Page.OpenNewTaskAsync());
        await host.ChangeAsync("new-task-budget", "-5");
        host.Page.IntakeText = "A negative cap must never reach the database.";

        await host.InvokeAsync(() => host.Page.SendIntakeAsync());

        Assert.Null(intake.LastProjectId);
        Assert.Contains("data-testid=\"new-task-error\"", host.Html);
        Assert.Contains(
            "The task budget must be zero or greater; leave it blank for no per-task cap.",
            host.Html);
        Assert.Contains("data-testid=\"new-task-modal\"", host.Html);
    }

    [Fact]
    public async Task Home_NewTask_ModalExplainsThatAriaOwnsTheIntake()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        var dashboard = new SequenceDashboardService(snapshot);
        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.OpenNewTaskAsync());

        Assert.Contains("split it into tasks", host.Html);
        Assert.Contains("data-testid=\"new-task-send\"", host.Html);
    }

    [Fact]
    public async Task Home_Search_OpensFromTheButtonWithTheEmptyQueryHintAndRegistersTheShortcut()
    {
        var task = SearchTask(Guid.NewGuid(), "Menu header");
        var dashboard = new SequenceDashboardService(BuildSearchSnapshot(task));
        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero);

        Assert.Contains("data-testid=\"search-button\"", host.Html);
        Assert.Contains(
            host.Js.RuntimeCalls,
            call => call.Identifier == "import" && call.Args?[0]?.ToString() == "./js/task-search.js");
        Assert.Contains(
            host.Js.Module.Calls,
            call => call.Identifier == "registerShortcut" && call.Args is { Length: 1 });

        await host.InvokeAsync(() => host.Page.OpenSearchAsync());

        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-testid=\"search-dialog\""),
            "the search dialog");
        var rendered = WebUtility.HtmlDecode(host.Html);
        Assert.Contains("data-testid=\"search-input\"", host.Html);
        Assert.Contains("Search queued, in-progress and failed tasks…", rendered);
        Assert.Contains("data-testid=\"search-hint\"", host.Html);
        Assert.True(host.Page.SearchOpen);
        Assert.NotNull(host.Page.SearchDialog);

        await host.InvokeAsync(() => host.Page.CloseSearchAsync());
        Assert.False(host.Page.SearchOpen);
        Assert.DoesNotContain("data-testid=\"search-dialog\"", host.Html);

        // Ctrl/Cmd+K reaches the same open path through the JSInvokable bridge.
        await host.InvokeAsync(() => host.Page.OpenSearchFromShortcutAsync());
        Assert.True(host.Page.SearchOpen);
        Assert.Contains("data-testid=\"search-dialog\"", host.Html);
    }

    [Fact]
    public async Task Home_Search_FiltersLiveAndHighlightsMatches()
    {
        var menu = SearchTask(Guid.NewGuid(), "Vrchní menu", description: "Opravit české znaky");
        var other = SearchTask(Guid.NewGuid(), "Platební tok");
        var dashboard = new SequenceDashboardService(BuildSearchSnapshot(menu, other));
        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.OpenSearchAsync());
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-testid=\"search-dialog\""),
            "the search dialog");

        await host.InvokeAsync(() => host.Page.SearchDialog!.SetQuery("vrchni"));

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);
        Assert.Contains("data-testid=\"search-results\"", html);
        Assert.Contains($"data-task-id=\"{menu.Id}\"", html);
        Assert.Equal(menu.Id, Assert.Single(host.Page.SearchDialog!.Results).Task.Id);
        Assert.Contains("1 result", rendered);
        Assert.Contains("data-testid=\"search-highlight\"", html);
        Assert.Contains(">Vrchní<", rendered);
    }

    [Fact]
    public async Task Home_Search_StaysInTheOpenWorkScopeAndSearchesAcceptanceCriteriaAndGoalSteps()
    {
        var active = SearchTask(
            Guid.NewGuid(),
            "Live endpoint",
            acceptance: "The endpoint returns 200 and stays fast");
        var blocked = SearchTask(
            Guid.NewGuid(),
            "Endpoint blocked",
            status: WorkItemStatus.Blocked,
            acceptance: "The endpoint returns 200");
        var done = SearchTask(
            Guid.NewGuid(),
            "Endpoint done",
            status: WorkItemStatus.Done,
            acceptance: "The endpoint returns 200");
        var goalId = Guid.NewGuid();
        var goal = SearchTask(
            goalId,
            "Endpoint feature",
            status: WorkItemStatus.Backlog,
            childCount: 1,
            childDone: 0);
        var step = SearchTask(
            Guid.NewGuid(),
            "Wire the endpoint",
            parentId: goalId,
            parentTitle: "Endpoint feature");
        var doneChild = SearchTask(
            Guid.NewGuid(),
            "Endpoint finished step",
            status: WorkItemStatus.Done,
            parentId: goalId,
            parentTitle: "Endpoint feature");

        var dashboard = new SequenceDashboardService(
            BuildSearchSnapshot(active, blocked, done, goal, step, doneChild));
        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.OpenSearchAsync());
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-testid=\"search-dialog\""),
            "the search dialog");

        await host.InvokeAsync(() => host.Page.SearchDialog!.SetQuery("endpoint"));

        var html = host.Html;
        Assert.Contains($"data-task-id=\"{active.Id}\"", html);
        Assert.Contains($"data-task-id=\"{blocked.Id}\"", html);
        Assert.Contains($"data-task-id=\"{step.Id}\"", html);
        Assert.DoesNotContain($"data-task-id=\"{done.Id}\"", html);
        Assert.DoesNotContain($"data-task-id=\"{doneChild.Id}\"", html);
        Assert.Equal(
            new[] { active.Id, blocked.Id, goal.Id, step.Id }.OrderBy(id => id).ToArray(),
            host.Page.SearchDialog!.ActiveTasks.Select(task => task.Id).OrderBy(id => id).ToArray());
    }

    [Fact]
    public async Task Home_Search_ArrowKeysAndEnterSelectTheTaskCloseAndScrollItIntoView()
    {
        var alpha = SearchTask(Guid.NewGuid(), "Menu alpha");
        var beta = SearchTask(Guid.NewGuid(), "Menu beta");
        var dashboard = new SequenceDashboardService(BuildSearchSnapshot(alpha, beta));
        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.OpenSearchAsync());
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-testid=\"search-dialog\""),
            "the search dialog");
        await host.InvokeAsync(() => host.Page.SearchDialog!.SetQuery("menu"));

        Assert.Equal(0, host.Page.SearchDialog!.ActiveIndex);
        Assert.Equal(2, host.Page.SearchDialog!.Results.Count);
        await host.InvokeAsync(() =>
            host.Page.SearchDialog!.HandleKeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" }));
        Assert.Equal(1, host.Page.SearchDialog!.ActiveIndex);
        var expectedSelection = host.Page.SearchDialog!.Results[1].Task.Id;

        await host.InvokeAsync(() =>
            host.Page.SearchDialog!.HandleKeyDownAsync(new KeyboardEventArgs { Key = "Enter" }));

        Assert.False(host.Page.SearchOpen);
        Assert.Equal(expectedSelection, host.Page.SelectedTaskId);
        Assert.DoesNotContain("data-testid=\"search-dialog\"", host.Html);
        Assert.Contains(
            host.Js.Module.CallsFor("scrollToTask"),
            call => call.Args?[0]?.ToString() == expectedSelection.ToString());
        Assert.Contains(
            host.Js.Module.CallsFor("focus"),
            call => call.Args?[0]?.ToString() == "board-search-trigger");
    }

    [Fact]
    public async Task Home_Search_ClickingASuggestionSelectsItAndClosesTheDialog()
    {
        var alpha = SearchTask(Guid.NewGuid(), "Menu alpha");
        var dashboard = new SequenceDashboardService(BuildSearchSnapshot(alpha));
        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.OpenSearchAsync());
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-testid=\"search-dialog\""),
            "the search dialog");
        await host.InvokeAsync(() => host.Page.SearchDialog!.SetQuery("menu"));

        await host.InvokeAsync(() =>
            host.Page.SearchDialog!.SelectAndCloseAsync(alpha));

        Assert.False(host.Page.SearchOpen);
        Assert.Equal(alpha.Id, host.Page.SelectedTaskId);
        Assert.DoesNotContain("data-testid=\"search-dialog\"", host.Html);
        Assert.Contains("Menu alpha", host.Html);
    }

    [Fact]
    public async Task Home_Search_ShowsNoResultsAndEscapeClosesTheDialog()
    {
        var task = SearchTask(Guid.NewGuid(), "Menu alpha");
        var dashboard = new SequenceDashboardService(BuildSearchSnapshot(task));
        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.OpenSearchAsync());
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-testid=\"search-dialog\""),
            "the search dialog");
        await host.InvokeAsync(() => host.Page.SearchDialog!.SetQuery("nothing matches this"));

        var rendered = WebUtility.HtmlDecode(host.Html);
        Assert.Contains("data-testid=\"search-no-results\"", host.Html);
        Assert.Contains("0 results", rendered);
        Assert.DoesNotContain("data-testid=\"search-results\"", host.Html);

        await host.InvokeAsync(() =>
            host.Page.SearchDialog!.HandleKeyDownAsync(new KeyboardEventArgs { Key = "Escape" }));

        Assert.False(host.Page.SearchOpen);
        Assert.DoesNotContain("data-testid=\"search-dialog\"", host.Html);
        Assert.Contains(
            host.Js.Module.CallsFor("focus"),
            call => call.Args?[0]?.ToString() == "board-search-trigger");
    }

    [Fact]
    public async Task Home_Search_SelectingAGoalStepExpandsTheGoalAndSelectsTheStep()
    {
        var goalId = Guid.NewGuid();
        var goal = SearchTask(
            goalId,
            "Search feature",
            status: WorkItemStatus.Backlog,
            childCount: 1,
            childDone: 0);
        var step = SearchTask(
            Guid.NewGuid(),
            "Search step",
            parentId: goalId,
            parentTitle: "Search feature");
        var dashboard = new SequenceDashboardService(BuildSearchSnapshot(goal, step));
        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.OpenSearchAsync());
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-testid=\"search-dialog\""),
            "the search dialog");
        await host.InvokeAsync(() => host.Page.SearchDialog!.SetQuery("step"));

        await host.InvokeAsync(() =>
            host.Page.SearchDialog!.SelectAndCloseAsync(step));

        Assert.Equal(step.Id, host.Page.SelectedTaskId);
        Assert.Contains("data-testid=\"goal-steps\"", host.Html);
        Assert.Contains("Search step", host.Html);
    }

    [Fact]
    public async Task Home_NewTask_ModalShowsThePasteHintAndTheAttachmentCounter()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.OpenNewTaskAsync());

        await BoundedWait.UntilAsync(
            () => host.Js.Module.CallsFor("init").Any(call => (call.Args?[0] as string) == "intake-composer"),
            "the composer paste bridge");

        Assert.Contains("id=\"intake-composer\"", host.Html);
        Assert.Contains("data-testid=\"intake-paste-hint\"", host.Html);
        Assert.Contains("Paste images or files with Ctrl+V", host.Html);

        // The counter is part of the opened modal, before anything is attached.
        Assert.Contains("0/5 · max 10 MB", host.Html);

        var init = Assert.Single(host.Js.Module.CallsFor("init"));
        Assert.Equal("intake-composer", init.Args?[0] as string);
        Assert.IsType<DotNetObjectReference<Home>>(init.Args?[1]);

        await host.InvokeAsync(() => host.Page.IntakeText = "Keep this message in the textarea");

        Assert.Contains("data-testid=\"new-task-message\"", host.Html);
        Assert.Contains("Keep this message in the textarea", host.Html);
    }

    [Fact]
    public async Task Home_NewTask_PasteAddsAnImagePreviewAndAFileChip()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.OpenNewTaskAsync());
        await host.InvokeAsync(() => host.Page.OnPasteAttachmentsAsync(
        [
            Pasted("pasted-shot.png", "image/png", [0x89, 0x50, 0x4E, 0x47]),
            Pasted("notes.txt", "text/plain", "hello"u8.ToArray())
        ]));

        Assert.Equal(2, host.Page.IntakeAttachments.Count);
        Assert.Equal("pasted-shot.png", host.Page.IntakeAttachments[0].FileName);
        Assert.Equal("notes.txt", host.Page.IntakeAttachments[1].FileName);

        var html = host.Html;
        Assert.Equal(2, CountOccurrences(html, "data-testid=\"intake-attachment\""));
        Assert.Contains("data:image/png;base64,", html);
        Assert.Contains("<img", html);
        Assert.Contains("alt=\"pasted-shot.png\"", html);
        Assert.Contains(">FILE</span>", html);
        Assert.Contains("pasted-shot.png", html);
        Assert.Contains("notes.txt", html);
        Assert.Contains("2/5 · max 10 MB", html);
        Assert.DoesNotContain("data-testid=\"new-task-error\"", html);
    }

    [Fact]
    public async Task Home_NewTask_RemoveAttachmentDropsItAndUpdatesTheCounter()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.OpenNewTaskAsync());
        await host.InvokeAsync(() => host.Page.OnPasteAttachmentsAsync(
        [
            Pasted("pasted-shot.png", "image/png", [0x89, 0x50, 0x4E, 0x47]),
            Pasted("notes.txt", "text/plain", "hello"u8.ToArray())
        ]));

        Assert.Equal(2, host.Page.IntakeAttachments.Count);
        Assert.Equal(2, CountOccurrences(host.Html, "data-testid=\"intake-attachment\""));
        Assert.Contains("aria-label=\"Remove pasted-shot.png\"", host.Html);
        Assert.Contains("aria-label=\"Remove notes.txt\"", host.Html);

        await host.InvokeAsync(() => host.Page.RemoveIntakeAttachment(host.Page.IntakeAttachments[0]));

        Assert.Single(host.Page.IntakeAttachments);
        Assert.Equal("notes.txt", host.Page.IntakeAttachments[0].FileName);
        Assert.Equal(1, CountOccurrences(host.Html, "data-testid=\"intake-attachment\""));
        Assert.DoesNotContain("pasted-shot.png", host.Html);
        Assert.DoesNotContain("data:image/png;base64,", host.Html);
        Assert.Contains("notes.txt", host.Html);
        Assert.Contains("1/5 · max 10 MB", host.Html);

        await host.InvokeAsync(() => host.Page.RemoveIntakeAttachment(host.Page.IntakeAttachments[0]));

        Assert.Empty(host.Page.IntakeAttachments);
        Assert.DoesNotContain("data-testid=\"intake-attachment\"", host.Html);
        Assert.Contains("0/5 · max 10 MB", host.Html);
    }

    [Fact]
    public async Task Home_NewTask_PasteRejectsTheSixthAttachmentWithTheFiveAttachmentError()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.OpenNewTaskAsync());
        await host.InvokeAsync(() => host.Page.OnPasteAttachmentsAsync(
        [
            Pasted("one.txt", "text/plain", [1]),
            Pasted("two.txt", "text/plain", [2]),
            Pasted("three.txt", "text/plain", [3]),
            Pasted("four.txt", "text/plain", [4]),
            Pasted("five.txt", "text/plain", [5])
        ]));
        Assert.Equal(5, host.Page.IntakeAttachments.Count);

        await host.InvokeAsync(() => host.Page.OnPasteAttachmentsAsync(
            [Pasted("six.txt", "text/plain", [6])]));

        Assert.Equal(5, host.Page.IntakeAttachments.Count);
        Assert.DoesNotContain("six.txt", host.Page.IntakeAttachments.Select(a => a.FileName));
        Assert.Contains("At most 5 attachments are allowed.", host.Html);
    }

    [Fact]
    public async Task Home_NewTask_PasteRejectsAFileOverFiveMegabytes()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.OpenNewTaskAsync());
        await host.InvokeAsync(() => host.Page.OnPasteAttachmentsAsync(
        [
            Pasted("too-big.bin", "application/octet-stream",
                new byte[TaskIntakeService.MaxAttachmentBytes + 1])
        ]));

        Assert.Empty(host.Page.IntakeAttachments);
        Assert.Contains("too-big.bin is larger than the 5 MB limit.", host.Html);
    }

    [Fact]
    public async Task Home_NewTask_PasteRejectsATotalOverTenMegabytes()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.OpenNewTaskAsync());
        await host.InvokeAsync(() => host.Page.OnPasteAttachmentsAsync(
        [
            Pasted("first.bin", "application/octet-stream", new byte[TaskIntakeService.MaxAttachmentBytes]),
            Pasted("second.bin", "application/octet-stream", new byte[TaskIntakeService.MaxAttachmentBytes])
        ]));
        Assert.Equal(2, host.Page.IntakeAttachments.Count);

        await host.InvokeAsync(() => host.Page.OnPasteAttachmentsAsync(
            [Pasted("overflow.bin", "application/octet-stream", [1])]));

        Assert.Equal(2, host.Page.IntakeAttachments.Count);
        Assert.Contains("Attachments exceed the 10 MB total limit.", host.Html);
    }

    [Fact]
    public async Task Home_NewTask_EmptyOrTextOnlyPasteAddsNoAttachments()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.OpenNewTaskAsync());
        const string typed = "A message typed before a text-only clipboard paste.";
        await host.InvokeAsync(() => host.Page.IntakeText = typed);

        // The script never calls .NET for a text-only paste; the entry point still has to be
        // idempotent when it is invoked with no files, and the typed message must survive.
        await host.InvokeAsync(() => host.Page.OnPasteAttachmentsAsync([]));
        await host.InvokeAsync(() => host.Page.OnPasteAttachmentsAsync(
        [
            new Home.PastedAttachment(null, null, null),
            new Home.PastedAttachment("", "", "")
        ]));

        Assert.Empty(host.Page.IntakeAttachments);
        Assert.Equal(typed, host.Page.IntakeText);
        Assert.Contains(typed, host.Html);
        Assert.Contains("0/5 · max 10 MB", host.Html);
        Assert.DoesNotContain("data-testid=\"intake-attachment\"", host.Html);
        Assert.DoesNotContain("data-testid=\"new-task-error\"", host.Html);
    }

    [Fact]
    public async Task Home_NewTask_SendForwardsPastedAttachments()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        var intake = new RecordingIntakeService();
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot, snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero,
            intake);

        await host.InvokeAsync(() => host.Page.OpenNewTaskAsync());
        await host.InvokeAsync(() => host.Page.OnPasteAttachmentsAsync(
        [
            Pasted("pasted-shot.png", "image/png", [0x89, 0x50, 0x4E, 0x47]),
            Pasted("notes.txt", "text/plain", "keep me"u8.ToArray())
        ]));
        host.Page.IntakeText = "Use the pasted screenshot and notes.";

        await host.InvokeAsync(() => host.Page.SendIntakeAsync());

        Assert.Equal("Use the pasted screenshot and notes.", intake.LastMessage);
        Assert.Equal(2, intake.LastAttachments.Count);
        Assert.Equal("pasted-shot.png", intake.LastAttachments[0].FileName);
        Assert.Equal("image/png", intake.LastAttachments[0].ContentType);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, intake.LastAttachments[0].Bytes);
        Assert.Equal("notes.txt", intake.LastAttachments[1].FileName);
        Assert.Equal("keep me"u8.ToArray(), intake.LastAttachments[1].Bytes);
        Assert.Contains("Sent to Aria", host.Html);
    }

    [Fact]
    public async Task Home_NewTask_ClosingTheModalDestroysThePasteBridge()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null,
            projectId: Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => host.Page.OpenNewTaskAsync());
        await BoundedWait.UntilAsync(
            () => host.Js.Module.CallsFor("init").Any(call => (call.Args?[0] as string) == "intake-composer"),
            "the composer paste bridge");

        await host.InvokeAsync(() => host.Page.CloseNewTaskAsync());

        Assert.DoesNotContain("data-testid=\"new-task-modal\"", host.Html);
        Assert.Single(host.Js.Module.CallsFor("destroy"));
        Assert.True(host.Js.Module.Disposed, "Closing the modal must dispose the paste module.");
    }

    [Fact]
    public async Task Home_DetailSidebar_IsTheSingleScrollContainerForLongTaskText()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "A task with a lot of detail",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null);
        var task = snapshot.Tasks.Single();
        snapshot = snapshot with
        {
            Tasks = [task with { Description = string.Join(" ", Enumerable.Repeat("Long detail", 120)) }]
        };

        var html = await RenderHtmlAsync(new SequenceDashboardService(snapshot), new FakeRunQueryService());
        var sidebar = ExtractTag(html, "data-testid=\"board-detail-sidebar\"");
        Assert.Contains("overflow-y-auto", sidebar);
        Assert.Contains("min-h-0", sidebar);

        var agentPanel = ExtractTag(html, "data-testid=\"agent-run-panel\"");
        Assert.DoesNotContain("overflow-y-auto", agentPanel);
    }

    private static string ExtractTag(string html, string marker)
    {
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing {marker}.");
        var end = html.IndexOf('>', start);
        Assert.True(end > start, $"The tag containing {marker} did not close.");
        return html[start..end];
    }

    private static string ExtractWholeTag(string html, string marker)
    {
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing {marker}.");
        var tagStart = html.LastIndexOf('<', start);
        var end = html.IndexOf('>', start);
        Assert.True(tagStart >= 0 && end > start, $"The tag containing {marker} did not close.");
        return html[tagStart..end];
    }

    private static string ExtractBoardSection(string html)
    {
        var start = html.IndexOf("data-testid=\"board\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "Missing the board section.");
        var end = html.IndexOf("</section>", start, StringComparison.Ordinal);
        Assert.True(end > start, "The board section did not close.");
        return html[start..end];
    }

    [Fact]
    public async Task Home_BoardTabs_RenderQueuedByDefaultWithFourTabsAndCounts()
    {
        var snapshot = BuildTabSnapshot();
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService().Add(BuildRunDetail(TabRunId, "Tab run summary.")),
            TimeSpan.Zero);

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);
        var board = WebUtility.HtmlDecode(ExtractBoardSection(html));

        // Exactly four tabs in workflow order, Queued selected, every count in its own badge.
        Assert.Equal(4, CountOccurrences(html, "role=\"tab\""));
        var tablist = ExtractWholeTag(html, "data-testid=\"board-tabs\"");
        Assert.Contains("role=\"tablist\"", tablist);
        Assert.Contains("aria-label=\"Board tasks\"", tablist);
        Assert.Contains("flex-wrap", tablist);
        Assert.Equal(1, CountOccurrences(html, "<div id=\"board-panel\""));
        Assert.Contains("data-testid=\"board-panel\"", html);
        Assert.Contains("aria-selected=\"true\"", ExtractTag(html, "data-testid=\"board-tab-queued\""));
        Assert.Contains("aria-selected=\"false\"", ExtractTag(html, "data-testid=\"board-tab-progress\""));
        Assert.Contains("aria-selected=\"false\"", ExtractTag(html, "data-testid=\"board-tab-failed\""));
        Assert.Contains("aria-selected=\"false\"", ExtractTag(html, "data-testid=\"board-tab-done\""));
        Assert.Equal("1", TextOf(html, "data-testid=\"board-tab-queued-count\""));
        Assert.Equal("3", TextOf(html, "data-testid=\"board-tab-progress-count\""));
        Assert.Equal("1", TextOf(html, "data-testid=\"board-tab-failed-count\""));
        Assert.Equal("2", TextOf(html, "data-testid=\"board-tab-done-count\""));
        Assert.Contains("data-board-tab=\"queued\"", ExtractTag(html, "data-testid=\"board-panel\""));
        Assert.Contains("aria-labelledby=\"board-tab-queued\"", ExtractTag(html, "data-testid=\"board-panel\""));

        var tabOrder = new[]
        {
            ("board-tab-queued", "queued"),
            ("board-tab-progress", "progress"),
            ("board-tab-failed", "failed"),
            ("board-tab-done", "done")
        };
        var previousIndex = -1;
        foreach (var (testId, canonical) in tabOrder)
        {
            var tab = ExtractWholeTag(html, $"data-testid=\"{testId}\"");
            Assert.Contains($"id=\"{testId}\"", tab);
            Assert.Contains($"data-board-tab=\"{canonical}\"", tab);
            Assert.Contains("aria-controls=\"board-panel\"", tab);
            var index = html.IndexOf($"data-testid=\"{testId}\"", StringComparison.Ordinal);
            Assert.True(index > previousIndex, $"The tab {testId} is out of order.");
            previousIndex = index;
        }

        Assert.Contains("data-testid=\"board-tab-failed\"", ExtractWholeTag(html, "data-testid=\"board-tab-failed\""));
        Assert.Contains("bg-[#f87171]", ExtractBoardSection(html));

        Assert.Contains("Queued", rendered);
        Assert.Contains("In progress", rendered);
        Assert.Contains(">Failed</span>", rendered);
        Assert.Contains("Done", rendered);
        Assert.Contains("Backlog and ready work · priority first", rendered);

        // Only the Queued list is in the DOM; the old Active tab is gone.
        Assert.Contains("Waiting in queue", board);
        Assert.DoesNotContain("Running intake", board);
        Assert.DoesNotContain("Review the gate", board);
        Assert.DoesNotContain("Goal in flight", board);
        Assert.DoesNotContain("Blocked pipeline", board);
        Assert.DoesNotContain("Shipped pipeline", board);
        Assert.DoesNotContain("Completed rollout", board);
        Assert.DoesNotContain("data-testid=\"board-tab-active\"", html);
        Assert.DoesNotContain(">Active<", rendered);
    }

    [Fact]
    public async Task Home_BoardTabs_ProgressShowsOnlyInProgressTasksAndKeepsTheCounts()
    {
        var snapshot = BuildTabSnapshot();
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });

        var html = host.Html;
        var board = WebUtility.HtmlDecode(ExtractBoardSection(html));

        Assert.Contains("data-board-tab=\"progress\"", ExtractTag(html, "data-testid=\"board-panel\""));
        Assert.Contains("aria-selected=\"true\"", ExtractTag(html, "data-testid=\"board-tab-progress\""));
        Assert.Contains("aria-selected=\"false\"", ExtractTag(html, "data-testid=\"board-tab-queued\""));
        Assert.Contains("aria-selected=\"false\"", ExtractTag(html, "data-testid=\"board-tab-failed\""));
        Assert.Equal("1", TextOf(html, "data-testid=\"board-tab-queued-count\""));
        Assert.Equal("3", TextOf(html, "data-testid=\"board-tab-progress-count\""));
        Assert.Equal("1", TextOf(html, "data-testid=\"board-tab-failed-count\""));
        Assert.Equal("2", TextOf(html, "data-testid=\"board-tab-done-count\""));

        Assert.Contains("Running intake", board);
        Assert.Contains("Review the gate", board);
        Assert.Contains("Goal in flight", board);
        Assert.DoesNotContain("Waiting in queue", board);
        Assert.DoesNotContain("Blocked pipeline", board);
        Assert.DoesNotContain("Shipped pipeline", board);
        Assert.Contains("Review first · then running", WebUtility.HtmlDecode(html));
    }

    [Fact]
    public async Task Home_BoardTabs_FailedShowsOnlyBlockedTasksAndKeepsTheCounts()
    {
        var snapshot = BuildTabSnapshot();
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("failed"); return Task.CompletedTask; });

        var html = host.Html;
        var board = WebUtility.HtmlDecode(ExtractBoardSection(html));

        Assert.Contains("data-board-tab=\"failed\"", ExtractTag(html, "data-testid=\"board-panel\""));
        Assert.Contains("aria-labelledby=\"board-tab-failed\"", ExtractTag(html, "data-testid=\"board-panel\""));
        Assert.Contains("aria-selected=\"true\"", ExtractTag(html, "data-testid=\"board-tab-failed\""));
        Assert.Contains("aria-selected=\"false\"", ExtractTag(html, "data-testid=\"board-tab-progress\""));
        Assert.Equal("1", TextOf(html, "data-testid=\"board-tab-queued-count\""));
        Assert.Equal("3", TextOf(html, "data-testid=\"board-tab-progress-count\""));
        Assert.Equal("1", TextOf(html, "data-testid=\"board-tab-failed-count\""));
        Assert.Equal("2", TextOf(html, "data-testid=\"board-tab-done-count\""));

        Assert.Contains("Blocked pipeline", board);
        Assert.Contains("data-display-status=\"Blocked\"", board);
        Assert.DoesNotContain("data-display-status=\"Failed\"", board);
        Assert.DoesNotContain("Waiting in queue", board);
        Assert.DoesNotContain("Running intake", board);
        Assert.DoesNotContain("Review the gate", board);
        Assert.DoesNotContain("Shipped pipeline", board);
        Assert.Contains("Blocked work · retry or resolve", WebUtility.HtmlDecode(html));
    }

    [Fact]
    public async Task Home_BoardTabs_FailedCopyIsLocalizedInEnglishAndCzech()
    {
        var doneOnly = BuildTabSnapshot(includeQueued: false, includeActive: false, includeFailed: false);

        using (new HomeCultureScope("en"))
        {
            await using var host = await HomeHost.StartAsync(
                new SequenceDashboardService(doneOnly),
                new FakeRunQueryService(),
                TimeSpan.Zero);
            await host.InvokeAsync(() => { host.Page.SelectBoardTab("failed"); return Task.CompletedTask; });

            var html = WebUtility.HtmlDecode(host.Html);
            Assert.Contains(">Failed</span>", html);
            Assert.Contains("Blocked work · retry or resolve", html);
            Assert.Contains("Nothing is stuck right now.", html);
            Assert.Contains("Search queued, in-progress and failed tasks", html);
        }

        using (new HomeCultureScope("cs"))
        {
            await using var host = await HomeHost.StartAsync(
                new SequenceDashboardService(doneOnly),
                new FakeRunQueryService(),
                TimeSpan.Zero);
            await host.InvokeAsync(() => { host.Page.SelectBoardTab("failed"); return Task.CompletedTask; });

            var html = WebUtility.HtmlDecode(host.Html);
            Assert.Contains(">Selhané</span>", html);
            Assert.Contains("Zablokovaná práce · zkusit znovu nebo vyřešit", html);
            Assert.Contains("Nic se nezaseklo.", html);
            Assert.Contains("Hledat úkoly ve frontě, v průběhu a selhané", html);
        }
    }

    [Fact]
    public async Task Home_BoardTabs_DoneShowsOnlyDoneTasksAndKeepsTheCounts()
    {
        var snapshot = BuildTabSnapshot();
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("done"); return Task.CompletedTask; });

        var html = host.Html;
        var board = WebUtility.HtmlDecode(ExtractBoardSection(html));

        Assert.Contains("data-board-tab=\"done\"", ExtractTag(html, "data-testid=\"board-panel\""));
        Assert.Contains("aria-selected=\"true\"", ExtractTag(html, "data-testid=\"board-tab-done\""));
        Assert.Contains("aria-selected=\"false\"", ExtractTag(html, "data-testid=\"board-tab-queued\""));
        Assert.Contains("aria-selected=\"false\"", ExtractTag(html, "data-testid=\"board-tab-progress\""));
        Assert.Contains("aria-selected=\"false\"", ExtractTag(html, "data-testid=\"board-tab-failed\""));
        Assert.Equal("1", TextOf(html, "data-testid=\"board-tab-queued-count\""));
        Assert.Equal("3", TextOf(html, "data-testid=\"board-tab-progress-count\""));
        Assert.Equal("1", TextOf(html, "data-testid=\"board-tab-failed-count\""));
        Assert.Equal("2", TextOf(html, "data-testid=\"board-tab-done-count\""));

        Assert.Contains("Shipped pipeline", board);
        Assert.Contains("Completed rollout", board);
        Assert.DoesNotContain("Waiting in queue", board);
        Assert.DoesNotContain("Running intake", board);
        Assert.DoesNotContain("Review the gate", board);
        Assert.DoesNotContain("Goal in flight", board);
        Assert.DoesNotContain("Blocked pipeline", board);
        Assert.Contains("Newest first · shipped this cycle", WebUtility.HtmlDecode(html));
    }

    [Fact]
    public async Task Home_BoardTabs_RenderTheEmptyStateOfTheSelectedList()
    {
        var doneOnly = BuildTabSnapshot(includeQueued: false, includeActive: false, includeFailed: false);
        await using (var host = await HomeHost.StartAsync(
            new SequenceDashboardService(doneOnly),
            new FakeRunQueryService(),
            TimeSpan.Zero))
        {
            var html = host.Html;
            Assert.Contains("data-testid=\"board-empty\"", html);
            Assert.Contains("Nothing queued yet.", WebUtility.HtmlDecode(html));
            Assert.Contains("Backlog and ready work · priority first", WebUtility.HtmlDecode(html));
            Assert.Equal("0", TextOf(html, "data-testid=\"board-tab-queued-count\""));
            Assert.Equal("0", TextOf(html, "data-testid=\"board-tab-progress-count\""));
            Assert.Equal("0", TextOf(html, "data-testid=\"board-tab-failed-count\""));
            Assert.Equal("2", TextOf(html, "data-testid=\"board-tab-done-count\""));

            await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });
            html = host.Html;
            Assert.Contains("Nothing in progress.", WebUtility.HtmlDecode(html));
            Assert.DoesNotContain("Nothing queued yet.", WebUtility.HtmlDecode(html));

            await host.InvokeAsync(() => { host.Page.SelectBoardTab("failed"); return Task.CompletedTask; });
            html = host.Html;
            Assert.Contains("Nothing is stuck right now.", WebUtility.HtmlDecode(html));
            Assert.Contains("Blocked work · retry or resolve", WebUtility.HtmlDecode(html));
            Assert.DoesNotContain("Nothing in progress.", WebUtility.HtmlDecode(html));
            Assert.DoesNotContain("data-testid=\"task-row\"", ExtractBoardSection(html));

            await host.InvokeAsync(() => { host.Page.SelectBoardTab("done"); return Task.CompletedTask; });
            var board = WebUtility.HtmlDecode(ExtractBoardSection(host.Html));
            Assert.Contains("Shipped pipeline", board);
            Assert.DoesNotContain("Nothing in progress.", board);
            Assert.DoesNotContain("Nothing is stuck right now.", board);
            Assert.DoesNotContain("data-testid=\"board-empty\"", board);
        }

        var activeOnly = BuildTabSnapshot(includeQueued: false, includeDone: false, includeFailed: false);
        await using (var host = await HomeHost.StartAsync(
            new SequenceDashboardService(activeOnly),
            new FakeRunQueryService(),
            TimeSpan.Zero))
        {
            await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });
            Assert.Contains("Running intake", WebUtility.HtmlDecode(ExtractBoardSection(host.Html)));
            Assert.Equal("0", TextOf(host.Html, "data-testid=\"board-tab-queued-count\""));

            await host.InvokeAsync(() => { host.Page.SelectBoardTab("done"); return Task.CompletedTask; });

            var board = WebUtility.HtmlDecode(ExtractBoardSection(host.Html));
            Assert.Contains("Nothing has shipped yet.", board);
            Assert.DoesNotContain("Running intake", board);
        }
    }

    [Fact]
    public async Task Home_BoardTabs_EveryTopLevelTaskAppearsOnExactlyOneTab()
    {
        var queued = SearchTask(Guid.NewGuid(), "Queued only", status: WorkItemStatus.Backlog, priority: 3);
        var progress = SearchTask(Guid.NewGuid(), "Progress only", status: WorkItemStatus.Running);
        var failed = SearchTask(Guid.NewGuid(), "Failed only", status: WorkItemStatus.Blocked);
        var done = SearchTask(Guid.NewGuid(), "Done only", status: WorkItemStatus.Done);
        var snapshot = BuildSearchSnapshot(queued, progress, failed, done);
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        var counts = new[]
        {
            int.Parse(TextOf(host.Html, "data-testid=\"board-tab-queued-count\"")),
            int.Parse(TextOf(host.Html, "data-testid=\"board-tab-progress-count\"")),
            int.Parse(TextOf(host.Html, "data-testid=\"board-tab-failed-count\"")),
            int.Parse(TextOf(host.Html, "data-testid=\"board-tab-done-count\""))
        };
        Assert.Equal(4, counts.Sum());
        Assert.Equal([1, 1, 1, 1], counts);

        foreach (var (tab, expectedId, otherIds) in new[]
                 {
                     ("queued", queued.Id, new[] { progress.Id, failed.Id, done.Id }),
                     ("progress", progress.Id, new[] { queued.Id, failed.Id, done.Id }),
                     ("failed", failed.Id, new[] { queued.Id, progress.Id, done.Id }),
                     ("done", done.Id, new[] { queued.Id, progress.Id, failed.Id })
                 })
        {
            await host.InvokeAsync(() => { host.Page.SelectBoardTab(tab); return Task.CompletedTask; });
            var board = ExtractBoardSection(host.Html);
            Assert.Contains($"data-testid=\"task-row\" data-task-id=\"{expectedId}\"", board);
            Assert.Equal(1, CountOccurrences(board, $"data-testid=\"task-row\" data-task-id=\"{expectedId}\""));
            foreach (var otherId in otherIds)
            {
                Assert.DoesNotContain($"data-task-id=\"{otherId}\"", board);
            }
        }
    }

    [Theory]
    [InlineData(WorkItemStatus.Backlog, "queued")]
    [InlineData(WorkItemStatus.Ready, "queued")]
    [InlineData(WorkItemStatus.Running, "progress")]
    [InlineData(WorkItemStatus.Review, "progress")]
    [InlineData(WorkItemStatus.Blocked, "failed")]
    [InlineData(WorkItemStatus.Done, "done")]
    [InlineData(WorkItemStatus.Cancelled, "done")]
    public async Task Home_BoardTabs_EachStatusLandsOnItsOnlyTab(WorkItemStatus status, string tab)
    {
        var task = SearchTask(Guid.NewGuid(), "Single status row", status: status);
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(BuildSearchSnapshot(task)),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        var counts = new[]
        {
            int.Parse(TextOf(host.Html, "data-testid=\"board-tab-queued-count\"")),
            int.Parse(TextOf(host.Html, "data-testid=\"board-tab-progress-count\"")),
            int.Parse(TextOf(host.Html, "data-testid=\"board-tab-failed-count\"")),
            int.Parse(TextOf(host.Html, "data-testid=\"board-tab-done-count\""))
        };
        Assert.Equal(1, counts.Sum());
        var expectedIndex = tab switch { "queued" => 0, "progress" => 1, "failed" => 2, _ => 3 };
        Assert.Equal(
            new[] { 0, 1, 2, 3 }.Select(index => index == expectedIndex ? 1 : 0).ToArray(),
            counts);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab(tab); return Task.CompletedTask; });
        Assert.Contains("Single status row", WebUtility.HtmlDecode(ExtractBoardSection(host.Html)));
        if (tab == "failed")
        {
            Assert.Contains("data-display-status=\"Blocked\"", ExtractBoardSection(host.Html));
        }

        foreach (var other in new[] { "queued", "progress", "failed", "done" }.Where(candidate => candidate != tab))
        {
            await host.InvokeAsync(() => { host.Page.SelectBoardTab(other); return Task.CompletedTask; });
            Assert.DoesNotContain("Single status row", WebUtility.HtmlDecode(ExtractBoardSection(host.Html)));
        }
    }

    [Fact]
    public async Task Home_BoardTabs_DoneOrdersNewestRunEndFirstAndKeepsCancelled()
    {
        var finished = SearchTask(
                Guid.NewGuid(), "Finished an hour ago", status: WorkItemStatus.Done, createdAt: Now.AddDays(-3))
            with { LatestRun = TabRun(Guid.NewGuid(), Now.AddHours(-2), Now.AddHours(-1)) };
        var neverRan = SearchTask(
            Guid.NewGuid(), "Never ran, shipped last", status: WorkItemStatus.Done, createdAt: Now.AddMinutes(-30));
        var cancelled = SearchTask(
                Guid.NewGuid(), "Cancelled three hours ago", status: WorkItemStatus.Cancelled,
                priority: 1, createdAt: Now.AddDays(-2))
            with { LatestRun = TabRun(Guid.NewGuid(), Now.AddHours(-4), Now.AddHours(-3)) };
        var openRun = SearchTask(
                Guid.NewGuid(), "Run without an end", status: WorkItemStatus.Done, createdAt: Now.AddDays(-1))
            with { LatestRun = TabRun(Guid.NewGuid(), Now.AddHours(-5), null) };

        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(
                BuildSearchSnapshot(openRun, cancelled, neverRan, finished)),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("done"); return Task.CompletedTask; });

        Assert.Equal("4", TextOf(host.Html, "data-testid=\"board-tab-done-count\""));
        AssertBoardOrder(
            host.Html,
            "Never ran, shipped last",
            "Finished an hour ago",
            "Cancelled three hours ago",
            "Run without an end");
    }

    [Fact]
    public async Task Home_BoardTabs_GoalWithRunningChildStepLandsInProgressAndKeepsChildExpandable()
    {
        var goalId = Guid.NewGuid();
        var runningChildId = Guid.NewGuid();
        var doneChildId = Guid.NewGuid();
        var goal = SearchTask(goalId, "Active goal", status: WorkItemStatus.Backlog, childCount: 2, childDone: 1)
            with { ChildTasksRunning = 1 };
        var runningChild = SearchTask(
            runningChildId,
            "Step running now",
            status: WorkItemStatus.Running,
            parentId: goalId,
            parentTitle: "Active goal");
        var doneChild = SearchTask(
            doneChildId,
            "Step already done",
            status: WorkItemStatus.Done,
            parentId: goalId,
            parentTitle: "Active goal");
        var snapshot = BuildSearchSnapshot(goal, runningChild, doneChild);
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        Assert.Equal("0", TextOf(host.Html, "data-testid=\"board-tab-queued-count\""));
        Assert.Equal("1", TextOf(host.Html, "data-testid=\"board-tab-progress-count\""));
        Assert.Equal("0", TextOf(host.Html, "data-testid=\"board-tab-failed-count\""));
        Assert.Equal("0", TextOf(host.Html, "data-testid=\"board-tab-done-count\""));

        var queuedBoard = WebUtility.HtmlDecode(ExtractBoardSection(host.Html));
        Assert.DoesNotContain($"data-goal-id=\"{goalId}\"", queuedBoard);
        Assert.DoesNotContain($"data-task-id=\"{goalId}\"", queuedBoard);
        Assert.DoesNotContain("Active goal", queuedBoard);
        Assert.DoesNotContain("Step running now", queuedBoard);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });
        var progressBoard = WebUtility.HtmlDecode(ExtractBoardSection(host.Html));
        Assert.Contains($"data-testid=\"goal-row\" data-goal-id=\"{goalId}\"", progressBoard);
        Assert.Contains($"data-testid=\"task-row\" data-task-id=\"{goalId}\"", progressBoard);
        var progressGoalRow = ExtractTaskRowSection(progressBoard, goalId);
        Assert.Contains("Active goal", progressGoalRow);
        // The goal row keeps its persisted Backlog pill; the projection neither edits nor invents a status.
        AssertStatusPill(progressBoard, goalId, "Backlog");
        Assert.DoesNotContain("Delegated", progressGoalRow);
        Assert.DoesNotContain("Step running now", progressBoard);
        Assert.DoesNotContain($"data-task-id=\"{runningChildId}\"", progressBoard);
        Assert.Contains("aria-expanded=\"false\"", ExtractGoalToggle(host.Html, goalId));

        await host.InvokeAsync(() => { host.Page.ToggleGoal(goal); return Task.CompletedTask; });
        var expandedHtml = host.Html;
        var expandedBoard = WebUtility.HtmlDecode(ExtractBoardSection(expandedHtml));
        Assert.Contains("aria-expanded=\"true\"", ExtractGoalToggle(expandedHtml, goalId));
        Assert.Contains("data-testid=\"goal-steps\"", expandedBoard);
        Assert.Contains($"data-task-id=\"{runningChildId}\"", expandedBoard);
        Assert.Contains("Step running now", expandedBoard);
        Assert.Contains($"data-task-id=\"{doneChildId}\"", expandedBoard);
        Assert.Contains("Step already done", expandedBoard);
        AssertStatusPill(expandedHtml, goalId, "Backlog");
        // Child rows stay inside the goal expansion and never change the top-level tab counts.
        Assert.Equal("0", TextOf(expandedHtml, "data-testid=\"board-tab-queued-count\""));
        Assert.Equal("1", TextOf(expandedHtml, "data-testid=\"board-tab-progress-count\""));
        Assert.Equal("0", TextOf(expandedHtml, "data-testid=\"board-tab-failed-count\""));
        Assert.Equal("0", TextOf(expandedHtml, "data-testid=\"board-tab-done-count\""));

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("queued"); return Task.CompletedTask; });
        var queuedAfterExpand = WebUtility.HtmlDecode(ExtractBoardSection(host.Html));
        Assert.DoesNotContain("Active goal", queuedAfterExpand);
        Assert.DoesNotContain("Step running now", queuedAfterExpand);
    }

    [Fact]
    public async Task Home_BoardTabs_GoalWithReviewChildStepLandsInProgressInTheReviewBand()
    {
        var goalId = Guid.NewGuid();
        var reviewChildId = Guid.NewGuid();
        var goal = SearchTask(
            goalId, "Goal awaiting review", status: WorkItemStatus.Backlog, priority: 5, childCount: 1, childDone: 0);
        var reviewChild = SearchTask(
            reviewChildId,
            "Step in review",
            status: WorkItemStatus.Review,
            priority: 5,
            parentId: goalId,
            parentTitle: "Goal awaiting review");
        var runningRoot = SearchTask(
            Guid.NewGuid(), "Independent running root", status: WorkItemStatus.Running, priority: 1);
        var snapshot = BuildSearchSnapshot(goal, reviewChild, runningRoot);
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        Assert.Equal("0", TextOf(host.Html, "data-testid=\"board-tab-queued-count\""));
        Assert.Equal("2", TextOf(host.Html, "data-testid=\"board-tab-progress-count\""));
        Assert.Equal("0", TextOf(host.Html, "data-testid=\"board-tab-failed-count\""));
        Assert.Equal("0", TextOf(host.Html, "data-testid=\"board-tab-done-count\""));

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });
        var progressBoard = WebUtility.HtmlDecode(ExtractBoardSection(host.Html));
        Assert.Contains($"data-testid=\"goal-row\" data-goal-id=\"{goalId}\"", progressBoard);
        Assert.Contains($"data-testid=\"task-row\" data-task-id=\"{goalId}\"", progressBoard);
        Assert.Contains("Goal awaiting review", ExtractTaskRowSection(progressBoard, goalId));
        AssertStatusPill(progressBoard, goalId, "Backlog");
        Assert.DoesNotContain("Step in review", progressBoard);
        // A goal with a Review child joins the open approval-gate band ahead of plain Running work.
        AssertBoardOrder(host.Html, "Goal awaiting review", "Independent running root");
        Assert.Contains("aria-expanded=\"false\"", ExtractGoalToggle(host.Html, goalId));

        await host.InvokeAsync(() => { host.Page.ToggleGoal(goal); return Task.CompletedTask; });
        var expandedHtml = host.Html;
        var expandedBoard = WebUtility.HtmlDecode(ExtractBoardSection(expandedHtml));
        Assert.Contains("aria-expanded=\"true\"", ExtractGoalToggle(expandedHtml, goalId));
        Assert.Contains("data-testid=\"goal-steps\"", expandedBoard);
        Assert.Contains($"data-task-id=\"{reviewChildId}\"", expandedBoard);
        Assert.Contains("Step in review", expandedBoard);
        AssertStatusPill(expandedHtml, goalId, "Backlog");
        Assert.Equal("0", TextOf(expandedHtml, "data-testid=\"board-tab-queued-count\""));
        Assert.Equal("2", TextOf(expandedHtml, "data-testid=\"board-tab-progress-count\""));
        Assert.Equal("0", TextOf(expandedHtml, "data-testid=\"board-tab-failed-count\""));
        Assert.Equal("0", TextOf(expandedHtml, "data-testid=\"board-tab-done-count\""));

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("queued"); return Task.CompletedTask; });
        var queuedBoard = WebUtility.HtmlDecode(ExtractBoardSection(host.Html));
        Assert.DoesNotContain($"data-goal-id=\"{goalId}\"", queuedBoard);
        Assert.DoesNotContain("Goal awaiting review", queuedBoard);
        Assert.DoesNotContain("Step in review", queuedBoard);
    }

    [Fact]
    public async Task Home_BoardTabs_GoalWithOnlyBacklogOrReadyChildrenStaysInQueued()
    {
        var goalId = Guid.NewGuid();
        var backlogChildId = Guid.NewGuid();
        var readyChildId = Guid.NewGuid();
        var goal = SearchTask(goalId, "Waiting on waiters", status: WorkItemStatus.Backlog, childCount: 2, childDone: 0);
        var backlogChild = SearchTask(
            backlogChildId,
            "Backlog step",
            status: WorkItemStatus.Backlog,
            parentId: goalId,
            parentTitle: "Waiting on waiters");
        var readyChild = SearchTask(
            readyChildId,
            "Ready step",
            status: WorkItemStatus.Ready,
            parentId: goalId,
            parentTitle: "Waiting on waiters");
        var snapshot = BuildSearchSnapshot(goal, backlogChild, readyChild);
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        Assert.Equal("1", TextOf(host.Html, "data-testid=\"board-tab-queued-count\""));
        Assert.Equal("0", TextOf(host.Html, "data-testid=\"board-tab-progress-count\""));
        Assert.Equal("0", TextOf(host.Html, "data-testid=\"board-tab-failed-count\""));
        Assert.Equal("0", TextOf(host.Html, "data-testid=\"board-tab-done-count\""));

        var queuedBoard = WebUtility.HtmlDecode(ExtractBoardSection(host.Html));
        Assert.Contains($"data-testid=\"goal-row\" data-goal-id=\"{goalId}\"", queuedBoard);
        Assert.Contains($"data-testid=\"task-row\" data-task-id=\"{goalId}\"", queuedBoard);
        Assert.Contains("Waiting on waiters", ExtractTaskRowSection(queuedBoard, goalId));
        AssertStatusPill(queuedBoard, goalId, "Backlog");
        Assert.DoesNotContain("Backlog step", queuedBoard);
        Assert.DoesNotContain($"data-task-id=\"{backlogChildId}\"", queuedBoard);
        Assert.Contains("aria-expanded=\"false\"", ExtractGoalToggle(host.Html, goalId));

        await host.InvokeAsync(() => { host.Page.ToggleGoal(goal); return Task.CompletedTask; });
        var expandedHtml = host.Html;
        var expandedBoard = WebUtility.HtmlDecode(ExtractBoardSection(expandedHtml));
        Assert.Contains("aria-expanded=\"true\"", ExtractGoalToggle(expandedHtml, goalId));
        Assert.Contains("data-testid=\"goal-steps\"", expandedBoard);
        Assert.Contains($"data-task-id=\"{backlogChildId}\"", expandedBoard);
        Assert.Contains("Backlog step", expandedBoard);
        Assert.Contains($"data-task-id=\"{readyChildId}\"", expandedBoard);
        Assert.Contains("Ready step", expandedBoard);
        AssertStatusPill(expandedHtml, goalId, "Backlog");
        Assert.Equal("1", TextOf(expandedHtml, "data-testid=\"board-tab-queued-count\""));
        Assert.Equal("0", TextOf(expandedHtml, "data-testid=\"board-tab-progress-count\""));
        Assert.Equal("0", TextOf(expandedHtml, "data-testid=\"board-tab-failed-count\""));
        Assert.Equal("0", TextOf(expandedHtml, "data-testid=\"board-tab-done-count\""));

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });
        var progressBoard = WebUtility.HtmlDecode(ExtractBoardSection(host.Html));
        Assert.DoesNotContain($"data-goal-id=\"{goalId}\"", progressBoard);
        Assert.DoesNotContain("Waiting on waiters", progressBoard);
        Assert.DoesNotContain("Backlog step", progressBoard);
        Assert.DoesNotContain("Ready step", progressBoard);
    }

    [Fact]
    public async Task Home_BoardTabs_GoalWithAllDoneOrCancelledChildrenStaysInDone()
    {
        var goalId = Guid.NewGuid();
        var doneChildId = Guid.NewGuid();
        var cancelledChildId = Guid.NewGuid();
        var goal = SearchTask(goalId, "Finished goal", status: WorkItemStatus.Done, childCount: 1, childDone: 1);
        var doneChild = SearchTask(
            doneChildId,
            "Shipped step",
            status: WorkItemStatus.Done,
            parentId: goalId,
            parentTitle: "Finished goal");
        var cancelledChild = SearchTask(
            cancelledChildId,
            "Cancelled step",
            status: WorkItemStatus.Cancelled,
            parentId: goalId,
            parentTitle: "Finished goal");
        var snapshot = BuildSearchSnapshot(goal, doneChild, cancelledChild);
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        Assert.Equal("0", TextOf(host.Html, "data-testid=\"board-tab-queued-count\""));
        Assert.Equal("0", TextOf(host.Html, "data-testid=\"board-tab-progress-count\""));
        Assert.Equal("0", TextOf(host.Html, "data-testid=\"board-tab-failed-count\""));
        Assert.Equal("1", TextOf(host.Html, "data-testid=\"board-tab-done-count\""));

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("done"); return Task.CompletedTask; });
        var doneHtml = host.Html;
        var doneBoard = WebUtility.HtmlDecode(ExtractBoardSection(doneHtml));
        Assert.Contains($"data-testid=\"goal-row\" data-goal-id=\"{goalId}\"", doneBoard);
        Assert.Contains($"data-testid=\"task-row\" data-task-id=\"{goalId}\"", doneBoard);
        Assert.Contains("Finished goal", ExtractTaskRowSection(doneBoard, goalId));
        AssertStatusPill(doneBoard, goalId, "Done");
        Assert.DoesNotContain("Shipped step", doneBoard);
        Assert.DoesNotContain("Cancelled step", doneBoard);
        Assert.Contains("aria-expanded=\"false\"", ExtractGoalToggle(host.Html, goalId));

        await host.InvokeAsync(() => { host.Page.ToggleGoal(goal); return Task.CompletedTask; });
        var expandedHtml = host.Html;
        var expandedBoard = WebUtility.HtmlDecode(ExtractBoardSection(expandedHtml));
        Assert.Contains("aria-expanded=\"true\"", ExtractGoalToggle(expandedHtml, goalId));
        Assert.Contains("data-testid=\"goal-steps\"", expandedBoard);
        Assert.Contains($"data-task-id=\"{doneChildId}\"", expandedBoard);
        Assert.Contains("Shipped step", expandedBoard);
        AssertStatusPill(expandedHtml, goalId, "Done");
        Assert.DoesNotContain($"data-task-id=\"{cancelledChildId}\"", expandedBoard);
        Assert.DoesNotContain("Cancelled step", expandedBoard);
        Assert.Equal("1", TextOf(expandedHtml, "data-testid=\"board-tab-done-count\""));

        foreach (var other in new[] { "queued", "progress", "failed" })
        {
            await host.InvokeAsync(() => { host.Page.SelectBoardTab(other); return Task.CompletedTask; });
            var otherBoard = WebUtility.HtmlDecode(ExtractBoardSection(host.Html));
            Assert.DoesNotContain($"data-goal-id=\"{goalId}\"", otherBoard);
            Assert.DoesNotContain("Finished goal", otherBoard);
            Assert.DoesNotContain("Shipped step", otherBoard);
            Assert.DoesNotContain("Cancelled step", otherBoard);
        }
    }

    [Fact]
    public async Task Home_BoardTabs_BlockedGoalLandsOnFailedWhileBacklogChildGoalStaysQueued()
    {
        var openGoalId = Guid.NewGuid();
        var openGoal = SearchTask(
            openGoalId, "Open goal", status: WorkItemStatus.Backlog, childCount: 1, childDone: 0);
        var openGoalChild = SearchTask(
            Guid.NewGuid(),
            "Queued step",
            status: WorkItemStatus.Ready,
            parentId: openGoalId,
            parentTitle: "Open goal");
        var blockedGoal = SearchTask(
            Guid.NewGuid(), "Blocked goal", status: WorkItemStatus.Blocked, priority: 2, childCount: 2, childDone: 1);
        var blockedRunningChild = SearchTask(
            Guid.NewGuid(),
            "Blocked goal active step",
            status: WorkItemStatus.Running,
            parentId: blockedGoal.Id,
            parentTitle: "Blocked goal");
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(BuildSearchSnapshot(openGoal, openGoalChild, blockedGoal, blockedRunningChild)),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        Assert.Equal("1", TextOf(host.Html, "data-testid=\"board-tab-queued-count\""));
        Assert.Equal("0", TextOf(host.Html, "data-testid=\"board-tab-progress-count\""));
        Assert.Equal("1", TextOf(host.Html, "data-testid=\"board-tab-failed-count\""));
        Assert.Equal("0", TextOf(host.Html, "data-testid=\"board-tab-done-count\""));

        var queuedBoard = WebUtility.HtmlDecode(ExtractBoardSection(host.Html));
        Assert.Contains("Open goal", queuedBoard);
        Assert.DoesNotContain("Blocked goal", queuedBoard);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("failed"); return Task.CompletedTask; });
        var failedBoard = WebUtility.HtmlDecode(ExtractBoardSection(host.Html));
        Assert.Contains($"data-testid=\"goal-row\" data-goal-id=\"{blockedGoal.Id}\"", failedBoard);
        Assert.Contains($"data-testid=\"task-row\" data-task-id=\"{blockedGoal.Id}\"", failedBoard);
        Assert.Contains("Blocked goal", ExtractTaskRowSection(failedBoard, blockedGoal.Id));
        AssertStatusPill(failedBoard, blockedGoal.Id, "Blocked");
        Assert.DoesNotContain("Open goal", failedBoard);
        Assert.DoesNotContain("Blocked goal active step", failedBoard);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });
        var progressBoard = WebUtility.HtmlDecode(ExtractBoardSection(host.Html));
        Assert.DoesNotContain("Blocked goal", progressBoard);
        Assert.DoesNotContain("Blocked goal active step", progressBoard);
    }

    [Fact]
    public async Task Home_BoardTabs_IndependentRootTasksKeepCurrentPlacement()
    {
        var backlog = SearchTask(Guid.NewGuid(), "Root backlog", status: WorkItemStatus.Backlog);
        var ready = SearchTask(Guid.NewGuid(), "Root ready", status: WorkItemStatus.Ready);
        var running = SearchTask(Guid.NewGuid(), "Root running", status: WorkItemStatus.Running);
        var review = SearchTask(Guid.NewGuid(), "Root review", status: WorkItemStatus.Review);
        var blocked = SearchTask(Guid.NewGuid(), "Root blocked", status: WorkItemStatus.Blocked);
        var done = SearchTask(Guid.NewGuid(), "Root done", status: WorkItemStatus.Done);
        var cancelled = SearchTask(Guid.NewGuid(), "Root cancelled", status: WorkItemStatus.Cancelled);
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(
                BuildSearchSnapshot(backlog, ready, running, review, blocked, done, cancelled)),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        Assert.Equal("2", TextOf(host.Html, "data-testid=\"board-tab-queued-count\""));
        Assert.Equal("2", TextOf(host.Html, "data-testid=\"board-tab-progress-count\""));
        Assert.Equal("1", TextOf(host.Html, "data-testid=\"board-tab-failed-count\""));
        Assert.Equal("2", TextOf(host.Html, "data-testid=\"board-tab-done-count\""));

        var placements = new[]
        {
            ("queued", new[] { ("Root backlog", backlog.Id, "Backlog"), ("Root ready", ready.Id, "Ready") }),
            ("progress", new[] { ("Root running", running.Id, "Running"), ("Root review", review.Id, "Review") }),
            ("failed", new[] { ("Root blocked", blocked.Id, "Blocked") }),
            ("done", new[] { ("Root done", done.Id, "Done"), ("Root cancelled", cancelled.Id, "Cancelled") })
        };

        foreach (var (tab, expected) in placements)
        {
            await host.InvokeAsync(() => { host.Page.SelectBoardTab(tab); return Task.CompletedTask; });
            var board = WebUtility.HtmlDecode(ExtractBoardSection(host.Html));
            foreach (var (title, id, status) in expected)
            {
                Assert.Contains($"data-testid=\"task-row\" data-task-id=\"{id}\"", board);
                var row = ExtractTaskRowSection(board, id);
                Assert.Contains(title, row);
                Assert.Contains($"data-display-status=\"{status}\"", row);
                AssertStatusPill(board, id, status, expectedLabel: status == "Running" ? "Working" : status);
            }

            foreach (var (_, others) in placements.Where(candidate => candidate.Item1 != tab))
            {
                foreach (var (title, id, _) in others)
                {
                    Assert.DoesNotContain($"data-task-id=\"{id}\"", board);
                    Assert.DoesNotContain(title, board);
                }
            }
        }
    }

    [Fact]
    public async Task Home_BoardTabs_QueuedOrdersByPriorityThenAge()
    {
        var oldestP1 = SearchTask(
            Guid.NewGuid(), "P1 oldest", status: WorkItemStatus.Ready, priority: 1, createdAt: Now.AddHours(-3));
        var backlogP1 = SearchTask(
            Guid.NewGuid(), "P1 backlog", status: WorkItemStatus.Backlog, priority: 1, createdAt: Now.AddHours(-1));
        var readyP3 = SearchTask(
            Guid.NewGuid(), "P3 ready", status: WorkItemStatus.Ready, priority: 3, createdAt: Now.AddHours(-2));
        var snapshot = BuildSearchSnapshot(readyP3, backlogP1, oldestP1);
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        // Priority leads regardless of status; equal priorities keep the oldest first.
        AssertBoardOrder(host.Html, "P1 oldest", "P1 backlog", "P3 ready");
    }

    [Fact]
    public async Task Home_BoardTabs_ProgressOrdersReviewBeforeRunning()
    {
        var runningP1 = SearchTask(
            Guid.NewGuid(), "Running P1", status: WorkItemStatus.Running, priority: 1, createdAt: Now.AddHours(-3));
        var reviewP5 = SearchTask(
            Guid.NewGuid(), "Review P5", status: WorkItemStatus.Review, priority: 5, createdAt: Now.AddHours(-2));
        var reviewP3 = SearchTask(
            Guid.NewGuid(), "Review P3", status: WorkItemStatus.Review, priority: 3, createdAt: Now.AddHours(-1));
        var runningP2 = SearchTask(
            Guid.NewGuid(), "Running P2", status: WorkItemStatus.Running, priority: 2, createdAt: Now.AddHours(-4));
        var blocked = SearchTask(
            Guid.NewGuid(), "Blocked row", status: WorkItemStatus.Blocked, priority: 2, createdAt: Now.AddHours(-5));
        var snapshot = BuildSearchSnapshot(runningP2, runningP1, reviewP5, reviewP3, blocked);
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });

        // Review is the open approval gate and leads regardless of priority; Blocked belongs only
        // to Failed; within each band priority then creation decides.
        AssertBoardOrder(host.Html, "Review P3", "Review P5", "Running P1", "Running P2");
        Assert.DoesNotContain("Blocked row", WebUtility.HtmlDecode(ExtractBoardSection(host.Html)));

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("failed"); return Task.CompletedTask; });
        Assert.Contains("Blocked row", WebUtility.HtmlDecode(ExtractBoardSection(host.Html)));
    }

    [Fact]
    public async Task Home_BoardTabs_FailedOrdersByPriorityThenCreatedAt()
    {
        var blockedP2Old = SearchTask(
            Guid.NewGuid(), "Blocked P2 old", status: WorkItemStatus.Blocked, priority: 2,
            createdAt: Now.AddHours(-4));
        var blockedP1New = SearchTask(
            Guid.NewGuid(), "Blocked P1 new", status: WorkItemStatus.Blocked, priority: 1,
            createdAt: Now.AddHours(-1));
        var blockedP2New = SearchTask(
            Guid.NewGuid(), "Blocked P2 new", status: WorkItemStatus.Blocked, priority: 2,
            createdAt: Now.AddHours(-2));
        var snapshot = BuildSearchSnapshot(blockedP2New, blockedP1New, blockedP2Old);
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("failed"); return Task.CompletedTask; });

        AssertBoardOrder(host.Html, "Blocked P1 new", "Blocked P2 old", "Blocked P2 new");
        foreach (var title in new[] { "Blocked P1 new", "Blocked P2 old", "Blocked P2 new" })
        {
            Assert.Contains(title, WebUtility.HtmlDecode(ExtractBoardSection(host.Html)));
        }
    }

    [Fact]
    public async Task Home_BoardTabs_ProgressKeepsTheRunningGoalInTheRunningBandAndDoneGoalOnDone()
    {
        var runningGoal = SearchTask(
                Guid.NewGuid(), "Running goal", status: WorkItemStatus.Running, priority: 1,
                createdAt: Now.AddHours(-4), childCount: 2, childDone: 1);
        var doneGoal = SearchTask(
                Guid.NewGuid(), "Done goal", status: WorkItemStatus.Done, priority: 3,
                createdAt: Now.AddHours(-1), childCount: 2, childDone: 2);
        var review = SearchTask(
            Guid.NewGuid(), "Review band row", status: WorkItemStatus.Review, priority: 3,
            createdAt: Now.AddHours(-2));
        var snapshot = BuildSearchSnapshot(runningGoal, doneGoal, review);
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        Assert.Equal("2", TextOf(host.Html, "data-testid=\"board-tab-progress-count\""));
        Assert.Equal("0", TextOf(host.Html, "data-testid=\"board-tab-failed-count\""));
        Assert.Equal("1", TextOf(host.Html, "data-testid=\"board-tab-done-count\""));
        await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });

        // The persisted status decides the band: Review first, then the Running goal. The Done
        // goal is finished and belongs only to the Done tab.
        AssertBoardOrder(host.Html, "Review band row", "Running goal");
        Assert.DoesNotContain("Done goal", WebUtility.HtmlDecode(ExtractBoardSection(host.Html)));
    }

    [Fact]
    public async Task Home_BoardTabs_SelectBoardTabAcceptsOnlyCanonicalValues()
    {
        var snapshot = BuildTabSnapshot();
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });
        Assert.Contains("data-board-tab=\"progress\"", ExtractTag(host.Html, "data-testid=\"board-panel\""));

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("FAILED"); return Task.CompletedTask; });
        Assert.Contains("data-board-tab=\"failed\"", ExtractTag(host.Html, "data-testid=\"board-panel\""));

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("DONE"); return Task.CompletedTask; });
        Assert.Contains("data-board-tab=\"done\"", ExtractTag(host.Html, "data-testid=\"board-panel\""));

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("active"); return Task.CompletedTask; });
        Assert.Contains("data-board-tab=\"done\"", ExtractTag(host.Html, "data-testid=\"board-panel\""));

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("blocked"); return Task.CompletedTask; });
        Assert.Contains("data-board-tab=\"done\"", ExtractTag(host.Html, "data-testid=\"board-panel\""));

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("garbage"); return Task.CompletedTask; });
        Assert.Contains("data-board-tab=\"done\"", ExtractTag(host.Html, "data-testid=\"board-panel\""));

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("queued"); return Task.CompletedTask; });
        Assert.Contains("data-board-tab=\"queued\"", ExtractTag(host.Html, "data-testid=\"board-panel\""));
    }

    [Fact]
    public async Task Home_BoardTabs_OfficeReviewEntryOpensProgressWithoutSelection()
    {
        var snapshot = BuildTabSnapshot();
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(host.Page.ShowOfficeAsync);
        await host.InvokeAsync(host.Page.OpenBoardReviewAsync);

        var html = host.Html;
        Assert.Contains("data-board-tab=\"progress\"", ExtractTag(html, "data-testid=\"board-panel\""));
        Assert.Contains("aria-selected=\"true\"", ExtractTag(html, "data-testid=\"board-tab-progress\""));
        Assert.Null(host.Page.SelectedTaskId);
        Assert.DoesNotContain("data-testid=\"task-run-panel\"", html);
        Assert.Contains("Running intake", WebUtility.HtmlDecode(ExtractBoardSection(html)));
        Assert.DoesNotContain("Waiting in queue", WebUtility.HtmlDecode(ExtractBoardSection(html)));
        Assert.DoesNotContain("Blocked pipeline", WebUtility.HtmlDecode(ExtractBoardSection(html)));
    }

    [Fact]
    public async Task Home_BoardTabs_SearchSelectionOpensTheOwningTab()
    {
        var queued = SearchTask(Guid.NewGuid(), "Queue target", status: WorkItemStatus.Backlog);
        var failed = SearchTask(Guid.NewGuid(), "Failed target", status: WorkItemStatus.Blocked);
        var goalId = Guid.NewGuid();
        var goal = SearchTask(
            goalId, "Progress goal", status: WorkItemStatus.Running, childCount: 1, childDone: 0);
        var child = SearchTask(
            Guid.NewGuid(), "Progress step", status: WorkItemStatus.Ready, parentId: goalId, parentTitle: "Progress goal");
        var snapshot = BuildSearchSnapshot(queued, failed, goal, child);
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("done"); return Task.CompletedTask; });
        await host.InvokeAsync(() => host.Page.SelectTaskFromSearchAsync(queued));
        Assert.Contains("data-board-tab=\"queued\"", ExtractTag(host.Html, "data-testid=\"board-panel\""));
        Assert.Equal(queued.Id, host.Page.SelectedTaskId);

        await host.InvokeAsync(() => host.Page.SelectTaskFromSearchAsync(child));
        var progressHtml = host.Html;
        Assert.Contains("data-board-tab=\"progress\"", ExtractTag(progressHtml, "data-testid=\"board-panel\""));
        Assert.Equal(child.Id, host.Page.SelectedTaskId);
        Assert.Contains("aria-expanded=\"true\"", ExtractGoalToggle(progressHtml, goalId));
        Assert.Contains("Progress step", WebUtility.HtmlDecode(ExtractBoardSection(progressHtml)));
        Assert.Contains(
            host.Js.Module.CallsFor("scrollToTask"),
            call => call.Args?[0]?.ToString() == child.Id.ToString());

        // Selecting a Failed (Blocked) result opens the Failed tab and keeps the row selected.
        await host.InvokeAsync(() => host.Page.SelectTaskFromSearchAsync(failed));
        var failedHtml = host.Html;
        Assert.Contains("data-board-tab=\"failed\"", ExtractTag(failedHtml, "data-testid=\"board-panel\""));
        Assert.Contains("aria-selected=\"true\"", ExtractTag(failedHtml, "data-testid=\"board-tab-failed\""));
        Assert.Equal(failed.Id, host.Page.SelectedTaskId);
        Assert.Contains("Failed target", WebUtility.HtmlDecode(ExtractBoardSection(failedHtml)));
        Assert.Contains(
            host.Js.Module.CallsFor("scrollToTask"),
            call => call.Args?[0]?.ToString() == failed.Id.ToString());

        // A stale dialog result changes neither the tab nor the selection.
        await host.InvokeAsync(() => host.Page.SelectTaskFromSearchAsync(SearchTask(Guid.NewGuid(), "Stale result")));
        Assert.Contains("data-board-tab=\"failed\"", ExtractTag(host.Html, "data-testid=\"board-panel\""));
        Assert.Equal(failed.Id, host.Page.SelectedTaskId);
    }

    [Fact]
    public async Task Home_BoardTabs_NewTaskLandsOnTheCreatedGoalsTab()
    {
        var first = BuildTabSnapshot();
        var createdId = Guid.NewGuid();
        var created = new TaskCard(
            createdId,
            "Claimed new goal",
            "Orchestrator",
            WorkItemStatus.Running,
            2,
            "Aria",
            "AR",
            "#b8f36b",
            Now,
            "Created by the intake.",
            Now);
        var second = first with
        {
            Tasks = BoardOrdering.Sort(first.Tasks.Append(created).ToArray())
        };
        var intake = new FixedIntakeService(createdId);
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(first, second),
            new FakeRunQueryService(),
            TimeSpan.Zero,
            intake);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("done"); return Task.CompletedTask; });
        host.Page.IntakeText = "Create the claimed goal.";
        await host.InvokeAsync(() => host.Page.SendIntakeAsync());

        var html = host.Html;
        Assert.Contains("data-board-tab=\"progress\"", ExtractTag(html, "data-testid=\"board-panel\""));
        Assert.Contains("Claimed new goal", WebUtility.HtmlDecode(ExtractBoardSection(html)));
        Assert.Contains(
            host.Js.Module.CallsFor("scrollToTask"),
            call => call.Args?[0]?.ToString() == createdId.ToString());
    }

    [Fact]
    public async Task Home_BoardTabs_NeedsAttentionStaysIndependent()
    {
        var blocked = SearchTask(Guid.NewGuid(), "Blocked swimlane", status: WorkItemStatus.Blocked);
        var done = SearchTask(Guid.NewGuid(), "Independent done", status: WorkItemStatus.Done);
        var snapshot = BuildSearchSnapshot(blocked, done);
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        foreach (var tab in new[] { "queued", "progress", "failed", "done" })
        {
            await host.InvokeAsync(() => { host.Page.SelectBoardTab(tab); return Task.CompletedTask; });
            Assert.Contains("data-testid=\"needs-attention\"", host.Html);
            Assert.Contains("Blocked swimlane", WebUtility.HtmlDecode(host.Html));
            Assert.Contains("data-board-tab=\"" + tab + "\"", ExtractTag(host.Html, "data-testid=\"board-panel\""));
            if (tab != "failed")
            {
                Assert.DoesNotContain(
                    "Blocked swimlane",
                    WebUtility.HtmlDecode(ExtractBoardSection(host.Html)));
            }
        }
    }

    [Fact]
    public async Task Home_BoardTabs_GoalRowsExpandAndCollapseInBothTabs()
    {
        var snapshot = BuildTabSnapshot();
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        var activeGoal = snapshot.Tasks.Single(task => task.Id == ActiveGoalId);
        await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });

        Assert.Contains("aria-expanded=\"false\"", ExtractGoalToggle(host.Html, ActiveGoalId));
        await host.InvokeAsync(() => host.Page.ToggleGoal(activeGoal));
        Assert.Contains("aria-expanded=\"true\"", ExtractGoalToggle(host.Html, ActiveGoalId));
        Assert.Contains("Step one of the goal", WebUtility.HtmlDecode(host.Html));
        Assert.Contains("Step two of the goal", WebUtility.HtmlDecode(host.Html));

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("done"); return Task.CompletedTask; });
        var doneGoal = snapshot.Tasks.Single(task => task.Id == DoneGoalId);

        Assert.Contains("aria-expanded=\"false\"", ExtractGoalToggle(host.Html, DoneGoalId));
        await host.InvokeAsync(() => host.Page.ToggleGoal(doneGoal));

        var doneHtml = host.Html;
        var rendered = WebUtility.HtmlDecode(doneHtml);
        Assert.Contains("aria-expanded=\"true\"", ExtractGoalToggle(doneHtml, DoneGoalId));
        Assert.Contains("Rollout north", rendered);
        Assert.Contains("Rollout south", rendered);

        await host.InvokeAsync(() => host.Page.ToggleGoal(doneGoal));
        Assert.Contains("aria-expanded=\"false\"", ExtractGoalToggle(host.Html, DoneGoalId));
        Assert.DoesNotContain("Rollout north", WebUtility.HtmlDecode(host.Html));
    }

    [Fact]
    public async Task Home_BoardTabs_SwitchingKeepsTheSelectedRunEvidenceAndExpandedGoal()
    {
        var snapshot = BuildTabSnapshot();
        var runQuery = new FakeRunQueryService()
            .Add(BuildRunDetail(TabRunId, "Tab switch run summary."));
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            runQuery,
            TimeSpan.Zero);

        var activeTask = snapshot.Tasks.Single(task => task.Id == ActiveTaskId);
        var activeGoal = snapshot.Tasks.Single(task => task.Id == ActiveGoalId);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });
        await host.InvokeAsync(() => host.Page.SelectTaskAsync(activeTask));
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("Tab switch run summary."),
            "the selected task's run detail");
        await host.InvokeAsync(() => host.Page.ToggleGoal(activeGoal));

        Assert.Contains("data-testid=\"board-detail-sidebar\"", host.Html);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("done"); return Task.CompletedTask; });
        var doneHtml = host.Html;
        var doneRendered = WebUtility.HtmlDecode(doneHtml);
        Assert.Contains("data-testid=\"board-detail-sidebar\"", doneHtml);
        Assert.Contains("data-testid=\"task-run-panel\"", doneHtml);
        Assert.Contains($"data-run-id=\"{TabRunId}\"", doneHtml);
        Assert.Contains("Tab switch run summary.", doneRendered);
        Assert.Contains("Shipped pipeline", WebUtility.HtmlDecode(ExtractBoardSection(doneHtml)));
        Assert.DoesNotContain("Step one of the goal", WebUtility.HtmlDecode(ExtractBoardSection(doneHtml)));

        // Round trip through all four tabs: expanded goals and the selected row are component
        // state, not tab state.
        await host.InvokeAsync(() => { host.Page.SelectBoardTab("queued"); return Task.CompletedTask; });
        await host.InvokeAsync(() => { host.Page.SelectBoardTab("failed"); return Task.CompletedTask; });
        await host.InvokeAsync(() => { host.Page.SelectBoardTab("done"); return Task.CompletedTask; });
        await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });

        var backHtml = host.Html;
        var backRendered = WebUtility.HtmlDecode(backHtml);
        Assert.Contains("Tab switch run summary.", backRendered);
        Assert.Contains("Step one of the goal", backRendered);
        Assert.Contains("aria-expanded=\"true\"", ExtractGoalToggle(backHtml, ActiveGoalId));
        Assert.Contains("border-[#38bdf8]/55", ExtractRowTag(backHtml, ActiveTaskId));
        Assert.DoesNotContain("border-[#38bdf8]/55", ExtractRowTag(backHtml, ReviewTaskId));
    }

    [Fact]
    public async Task Home_BoardTabs_ClearBoardResetsToQueued()
    {
        var snapshot = BuildTabSnapshot();
        var dashboard = new SequenceDashboardService(snapshot, null, snapshot);
        await using var host = await HomeHost.StartAsync(
            dashboard,
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("done"); return Task.CompletedTask; });
        Assert.Contains("data-board-tab=\"done\"", ExtractTag(host.Html, "data-testid=\"board-panel\""));

        // The project disappears: ClearBoard empties the snapshot and resets the tab.
        await host.InvokeAsync(() => host.Page.ReloadBoardAsync());
        Assert.DoesNotContain("data-testid=\"board-panel\"", host.Html);

        // The next readable snapshot opens on Queued, never the previous Done tab.
        await host.InvokeAsync(() => host.Page.ReloadBoardAsync());
        Assert.Contains("data-board-tab=\"queued\"", ExtractTag(host.Html, "data-testid=\"board-panel\""));
        Assert.Contains("aria-selected=\"true\"", ExtractTag(host.Html, "data-testid=\"board-tab-queued\""));
    }

    [Fact]
    public async Task Home_BoardTabs_KeepTheNewTaskButtonAndTheLiveRefreshAfterASwitch()
    {
        var first = BuildTabSnapshot();
        var second = BuildTabSnapshot(
            activeTaskTitle: "Running intake, refreshed",
            doneTaskTitle: "Shipped pipeline, refreshed");
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(first, second),
            new FakeRunQueryService(),
            TimeSpan.FromMilliseconds(200));

        Assert.Contains("data-testid=\"new-task-button\"", host.Html);
        Assert.Contains("data-live=\"live\"", host.Html);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("done"); return Task.CompletedTask; });
        Assert.Contains("data-testid=\"new-task-button\"", host.Html);
        Assert.Contains("data-testid=\"board-tab-done\"", host.Html);

        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("Shipped pipeline, refreshed"),
            "the refreshed Done tab after the switch");

        var html = host.Html;
        var board = WebUtility.HtmlDecode(ExtractBoardSection(html));
        Assert.Contains("data-board-tab=\"done\"", ExtractTag(html, "data-testid=\"board-panel\""));
        Assert.Contains("data-testid=\"new-task-button\"", html);
        Assert.Contains("data-live=\"live\"", html);
        Assert.Contains("Shipped pipeline, refreshed", board);
        Assert.DoesNotContain("Running intake", board);
    }

    private static void AssertBoardOrder(string html, params string[] titles)
    {
        var board = ExtractBoardSection(html);
        var positions = titles
            .Select(title =>
            {
                var position = board.IndexOf(title, StringComparison.Ordinal);
                Assert.True(position >= 0, $"The board did not render \"{title}\". Board: {WebUtility.HtmlDecode(board)}");
                return position;
            })
            .ToArray();

        for (var index = 1; index < positions.Length; index++)
        {
            Assert.True(
                positions[index - 1] < positions[index],
                $"Expected the board order {string.Join(" → ", titles)}.");
        }
    }

    private static string ExtractGoalToggle(string html, Guid goalId)
    {
        var goal = html.IndexOf($"data-goal-id=\"{goalId}\"", StringComparison.Ordinal);
        Assert.True(goal >= 0, $"Missing the goal row {goalId}.");
        var toggle = html.IndexOf("data-testid=\"goal-toggle\"", goal, StringComparison.Ordinal);
        Assert.True(toggle > goal, $"The goal row {goalId} has no chevron.");
        var tagStart = html.LastIndexOf('<', toggle);
        var tagEnd = html.IndexOf('>', toggle);
        return html[tagStart..(tagEnd + 1)];
    }

    private static string ExtractRowTag(string html, Guid taskId)
    {
        var marker = $"data-task-id=\"{taskId}\"";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing the task row {taskId}.");
        var tagStart = html.LastIndexOf('<', start);
        var tagEnd = html.IndexOf('>', start);
        return html[tagStart..(tagEnd + 1)];
    }

    private static string ExtractTaskRowSection(string html, Guid taskId)
    {
        var marker = $"data-testid=\"task-row\" data-task-id=\"{taskId}\"";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing the task row {taskId}.");
        var next = html.IndexOf("data-testid=\"task-row\"", start + marker.Length, StringComparison.Ordinal);
        return next >= 0 ? html[start..next] : html[start..];
    }

    private static void AssertStatusPill(
        string html,
        Guid taskId,
        string expectedStatus,
        string? expectedLabel = null)
    {
        var row = ExtractTaskRowSection(html, taskId);
        var marker = $"data-display-status=\"{expectedStatus}\"";
        var statusStart = row.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(statusStart >= 0, $"The task row {taskId} has no {expectedStatus} status pill.");
        var openEnd = row.IndexOf('>', statusStart + marker.Length);
        Assert.True(openEnd > statusStart, $"The status pill on task row {taskId} has no content.");
        var close = row.IndexOf("</span>", openEnd, StringComparison.Ordinal);
        Assert.True(close > openEnd, $"The status pill on task row {taskId} is not closed.");
        Assert.Equal(expectedLabel ?? expectedStatus, WebUtility.HtmlDecode(row[(openEnd + 1)..close]).Trim());
    }

    private static string TextOf(string html, string marker)
    {
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing {marker}.");
        var openEnd = html.IndexOf('>', start);
        var close = html.IndexOf('<', openEnd + 1);
        Assert.True(openEnd > start && close > openEnd, $"The element containing {marker} has no text.");
        return html[(openEnd + 1)..close].Trim();
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    [Fact]
    public async Task Home_SelectedTask_RendersThePersistedRunDetailAndEventTimeline()
    {
        var run = new TaskRunEvidence(RunIdA, RunStatus.Failed, 2, "VerifyFailed", 1, null, "atrium/live-board", 0.84m, Now.AddMinutes(-10), Now.AddMinutes(-2));
        var snapshot = BuildSnapshot(
            "Live project",
            "Persisted board task",
            [Agent(AriaId, "Aria", AgentState.Working, "Plan the loop")],
            run);
        var dashboard = new SequenceDashboardService(snapshot);

        var runQuery = new FakeRunQueryService()
            .Add(BuildRunDetail(RunIdA, "Changed the board read model."));

        await using var host = await HomeHost.StartAsync(dashboard, runQuery, TimeSpan.FromMilliseconds(200));

        await host.InvokeAsync(() => host.Page.SelectTaskAsync(snapshot.Tasks.Single()));
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("Changed the board read model."),
            "the selected task's run detail");

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"task-run-panel\"", html);
        Assert.Contains("data-testid=\"run-detail\"", html);
        Assert.Contains($"data-run-id=\"{RunIdA}\"", html);
        Assert.Contains("Run #2", rendered);
        Assert.Contains("Failed", rendered);
        Assert.Contains("Changed the board read model.", rendered);
        Assert.Contains("2 files changed, 10 insertions(+), 3 deletions(-)", rendered);
        Assert.Contains("0123456789abcdef0123456789abcdef01234567", rendered);
        Assert.Contains("atrium/live-board", rendered);
        Assert.Contains("/tmp/atrium-worktrees/live", rendered);
        Assert.Contains("dotnet test AgentAtrium.slnx", rendered);
        Assert.Contains("Exit 1", rendered);
        Assert.Contains("passed 10, failed 1", rendered);
        Assert.Contains("error: one test failed", rendered);
        Assert.Contains("VerifyFailed", rendered);
        Assert.Contains("Fix the failing test and retry.", rendered);
        Assert.Contains("data-testid=\"run-events\"", html);
        Assert.Contains("session.created", rendered);
        Assert.Contains("verify.failed", rendered);

        var sessionCreated = rendered.IndexOf("session.created", StringComparison.Ordinal);
        var verifyFailed = rendered.IndexOf("verify.failed", StringComparison.Ordinal);
        Assert.True(sessionCreated >= 0 && verifyFailed > sessionCreated,
            "The sidebar timeline must render the persisted events in order.");

        // Nothing here is invented: no role script and no fake timeline survives.
        Assert.DoesNotContain("Editing Home.razor", rendered);
        Assert.DoesNotContain("No active run. Waiting for a ready task.", rendered);
        Assert.DoesNotContain("Will reject with file-and-line findings", rendered);
        Assert.Contains("No run events recorded.", WebUtility.HtmlDecode(await RenderEmptyTimelineAsync()));
    }

    [Fact]
    public async Task Home_SelectedTask_SeparatesAgentAttemptsInfrastructureRetriesAndTotalRuns()
    {
        var run = new TaskRunEvidence(
            RunIdA,
            RunStatus.Failed,
            15,
            "VerifyFailed",
            1,
            null,
            "atrium/live-board",
            0.84m,
            Now.AddMinutes(-10),
            Now.AddMinutes(-2));
        var baseSnapshot = BuildSnapshot(
            "Live project",
            "Infrastructure-heavy task",
            [Agent(AriaId, "Aria", AgentState.Working, "Plan the loop")],
            run);
        var task = baseSnapshot.Tasks.Single() with
        {
            Attempts = 15,
            AgentAttempts = 2,
            MaxAttempts = 5,
            InfrastructureAttempts = 3
        };
        var snapshot = baseSnapshot with { Tasks = BoardOrdering.Sort([task]) };
        var dashboard = new SequenceDashboardService(snapshot);
        var runQuery = new FakeRunQueryService()
            .Add(BuildRunDetail(RunIdA, "Infrastructure retries are not agent attempts.") with { Attempt = 15 });

        await using var host = await HomeHost.StartAsync(dashboard, runQuery, TimeSpan.FromMilliseconds(200));

        await host.InvokeAsync(() => host.Page.SelectTaskAsync(snapshot.Tasks.Single()));
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-testid=\"run-detail\""),
            "the selected task's run detail");

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"sidebar-task-attempts\"", html);
        Assert.Contains("data-testid=\"task-attempts\"", html);
        Assert.Contains("data-attempts=\"15\"", html);
        Assert.Contains("data-agent-attempts=\"2\"", html);
        Assert.Contains("data-max-attempts=\"5\"", html);
        Assert.Contains("data-infrastructure-attempts=\"3\"", html);
        Assert.Contains("Agent attempt 2/5", rendered);
        Assert.Contains("3 infra retries", rendered);
        Assert.Contains("15 total runs", rendered);
        Assert.Contains("data-testid=\"run-attempt-label\"", html);
        Assert.Contains("Run #15", rendered);
        Assert.DoesNotContain("Attempt #15", rendered);
    }

    [Fact]
    public async Task Home_NeedsAttention_HighInfrastructureRetries_SeparatesAgentInfrastructureAndTotalRuns()
    {
        var baseSnapshot = BuildBlockedSnapshot();
        var blocked = baseSnapshot.Tasks.Single() with
        {
            Attempts = 15,
            AgentAttempts = 2,
            MaxAttempts = 5,
            InfrastructureAttempts = 3
        };
        var snapshot = baseSnapshot with { Tasks = BoardOrdering.Sort([blocked]) };

        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot, snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"needs-attention-attempts\"", html);
        Assert.Contains("data-testid=\"needs-attention-infra-retries\"", html);
        Assert.Contains("data-testid=\"needs-attention-total-runs\"", html);
        Assert.Contains("data-agent-attempts=\"2\"", html);
        Assert.Contains("data-max-attempts=\"5\"", html);
        Assert.Contains("data-infrastructure-attempts=\"3\"", html);
        Assert.Contains("data-total-runs=\"15\"", html);
        Assert.Contains("agent attempts 2 / 5", rendered);
        Assert.Contains("3 infra retries", rendered);
        Assert.Contains("15 total runs", rendered);
        Assert.DoesNotContain("Attempt #15", rendered);
    }

    [Fact]
    public async Task Home_SelectedTaskWithoutARun_ShowsTheEmptyStateAndReadsNoRun()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "Never ran",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null);
        var dashboard = new SequenceDashboardService(snapshot);

        var runQuery = new FakeRunQueryService();
        await using var host = await HomeHost.StartAsync(dashboard, runQuery, TimeSpan.FromMilliseconds(200));

        await host.InvokeAsync(() => host.Page.SelectTaskAsync(snapshot.Tasks.Single()));
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-testid=\"no-run\""),
            "the empty run state");

        var rendered = WebUtility.HtmlDecode(host.Html);

        Assert.Contains("No run selected.", rendered);
        Assert.Contains("no persisted run yet", rendered);
        Assert.DoesNotContain("data-testid=\"run-detail\"", host.Html);
        Assert.Equal(0, runQuery.Calls);
    }

    [Fact]
    public async Task Home_InitialReadFailure_ShowsTheErrorScreenAndNeverAFakeLiveBoard()
    {
        var html = await RenderHtmlAsync(new AlwaysFailingDashboardService(), new FakeRunQueryService());
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("The board could not be read.", rendered);
        Assert.Contains("Postgres is unreachable", rendered);
        Assert.Contains("never substitutes demo data", rendered);
        Assert.Contains("data-live=\"paused\"", html);
        Assert.Contains("Paused · no successful read", rendered);
        Assert.DoesNotContain("data-live=\"live\"", html);
        Assert.DoesNotContain("Live · updated", rendered);
        Assert.DoesNotContain("Aria", rendered);
        Assert.DoesNotContain("Demo data", rendered);
    }

    [Fact]
    public async Task Home_OfficeInitialView_RendersTheOfficeForTheSharedOfficeRoute()
    {
        var snapshot = BuildSnapshot(
            "Office route project",
            "Office route task",
            [Agent(AriaId, "Aria", AgentState.Working, "Plan the office route")],
            latestRun: null);

        var html = await RenderHtmlAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            initialView: "office");

        Assert.Contains("data-testid=\"office\"", html);
        Assert.Contains("data-testid=\"pixel-office\"", html);
        Assert.DoesNotContain("data-testid=\"board\"", html);
        Assert.Contains("data-testid=\"nav-office\" aria-current=\"page\"", html);
        Assert.Contains("data-testid=\"nav-designs\"", html);
        Assert.Contains("data-testid=\"nav-audits\"", html);
        Assert.Contains("data-testid=\"nav-metrics\"", html);
        Assert.DoesNotContain("data-testid=\"nav-runs\"", html);
    }

    [Fact]
    public async Task Home_ViewSwitch_ReplacesTheAddressableUrlWithoutANavigation()
    {
        var snapshot = BuildSnapshot(
            "Addressable project",
            "Addressable task",
            [Agent(AriaId, "Aria", AgentState.Working, "Plan the addressable office")],
            latestRun: null);

        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.FromMilliseconds(200));

        await host.InvokeAsync(host.Page.ShowOfficeAsync);
        Assert.Contains("data-testid=\"office\"", host.Html);
        Assert.Contains(host.Js.RuntimeCalls, call =>
            call.Identifier == "history.replaceState" &&
            (call.Args?[2] as string) == "/office");

        await host.InvokeAsync(host.Page.ShowBoardAsync);
        Assert.Contains("data-testid=\"board\"", host.Html);
        Assert.Contains(host.Js.RuntimeCalls, call =>
            call.Identifier == "history.replaceState" &&
            (call.Args?[2] as string) == "/");
    }

    [Fact]
    public async Task Home_EmptyDatabase_ShowsTheEmptyStateInsteadOfADemoBoard()
    {
        var html = await RenderHtmlAsync(new NullDashboardService(), new FakeRunQueryService());
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("No project is persisted yet.", rendered);
        Assert.Contains("data-live=\"unknown\"", html);
        Assert.Contains("No snapshot yet", rendered);
        Assert.DoesNotContain("data-live=\"live\"", html);
        Assert.DoesNotContain("Live · updated", rendered);
        Assert.DoesNotContain("Demo data", rendered);
        Assert.DoesNotContain("Aria", rendered);
    }

    [Fact]
    public async Task Home_TransientRunDetailFailure_RetriesOnTheNextRefresh()
    {
        var run = new TaskRunEvidence(RunIdA, RunStatus.Failed, 2, "VerifyFailed", 1, null, "atrium/live-board", 0.84m, Now.AddMinutes(-10), Now.AddMinutes(-2));
        var snapshot = BuildSnapshot(
            "Live project",
            "Persisted board task",
            [Agent(AriaId, "Aria", AgentState.Working, "Plan the loop")],
            run);
        var dashboard = new SequenceDashboardService(snapshot);
        var runQuery = new FakeRunQueryService { FailuresRemaining = 1 }
            .Add(BuildRunDetail(RunIdA, "Recovered run summary."));

        await using var host = await HomeHost.StartAsync(dashboard, runQuery, TimeSpan.FromMilliseconds(100));
        await host.InvokeAsync(() => host.Page.SelectTaskAsync(snapshot.Tasks.Single()));

        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("Could not load the run evidence"),
            "the first run detail failure");

        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("Recovered run summary."),
            "the retried run detail");

        Assert.True(runQuery.Calls >= 2, $"Expected the run detail to be retried, saw {runQuery.Calls} read(s).");
        Assert.Contains("data-testid=\"run-detail\"", host.Html);
        Assert.DoesNotContain("Could not load the run evidence", host.Html);
    }

    [Fact]
    public async Task Home_AutoRefresh_KeepsTheAgentSelectionAndTheBoardView()
    {
        var first = BuildSnapshot(
            "Project A",
            "Board task A",
            [Agent(AriaId, "Aria", AgentState.Working, "Aria first task"), Agent(NovaId, "Nova", AgentState.Idle, null)],
            latestRun: null);

        var second = BuildSnapshot(
            "Project B",
            "Board task B",
            [Agent(NovaId, "Nova", AgentState.Working, "Nova first task"), Agent(AriaId, "Aria", AgentState.Idle, "Aria is idle now")],
            latestRun: null);

        var dashboard = new SequenceDashboardService(first, second);
        await using var host = await HomeHost.StartAsync(dashboard, new FakeRunQueryService(), TimeSpan.FromMilliseconds(200));

        Assert.Contains("Project A", host.Html);
        Assert.Contains("data-testid=\"board\"", host.Html);
        Assert.Contains("Aria first task", host.Html);

        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("Project B"),
            "the second snapshot to render");

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.True(dashboard.Calls >= 2, $"Expected at least two reads, saw {dashboard.Calls}.");
        Assert.Contains("data-testid=\"board\"", html);
        Assert.Contains("data-live=\"live\"", html);

        // Aria was selected before the refresh and stays selected even though Nova is now the
        // first working agent; a reset would show Nova's task instead.
        Assert.Contains("data-testid=\"agent-run-panel\"", html);
        Assert.Contains("Aria is idle now", rendered);
        Assert.DoesNotContain("Nova first task", rendered);
    }

    [Fact]
    public async Task Home_AutoRefresh_KeepsTheSelectedTaskAndTheOfficeView()
    {
        var firstRun = new TaskRunEvidence(RunIdA, RunStatus.Succeeded, 1, null, 0, "aaaabbbbcccc", "atrium/live-board", 0.12m, Now.AddMinutes(-20), Now.AddMinutes(-15));
        var secondRun = new TaskRunEvidence(RunIdB, RunStatus.Failed, 2, "VerifyFailed", 1, "ddddeeeeffff", "atrium/live-board", 0.55m, Now.AddMinutes(-10), Now.AddMinutes(-5));

        var first = BuildSnapshot("Project A", "Board task A", [Agent(AriaId, "Aria", AgentState.Working, "Task A")], firstRun);
        var second = BuildSnapshot("Project B", "Board task B", [Agent(AriaId, "Aria", AgentState.Working, "Task B")], secondRun);

        var runQuery = new FakeRunQueryService()
            .Add(BuildRunDetail(RunIdA, "First run summary."))
            .Add(BuildRunDetail(RunIdB, "Second run summary."));

        var dashboard = new SequenceDashboardService(first, second);
        await using var host = await HomeHost.StartAsync(dashboard, runQuery, TimeSpan.FromMilliseconds(200));

        await host.InvokeAsync(() => host.Page.SelectTaskAsync(first.Tasks.Single()));
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("First run summary."),
            "the first run detail");

        await host.InvokeAsync(host.Page.ShowOfficeAsync);
        Assert.Contains("data-testid=\"office\"", host.Html);
        Assert.Contains("data-testid=\"project-panel\"", host.Html);
        Assert.DoesNotContain("data-testid=\"board-detail-sidebar\"", host.Html);
        Assert.DoesNotContain("data-testid=\"task-run-panel\"", host.Html);

        await BoundedWait.UntilAsync(
            () => host.Js.Module.CallsFor("update").Any(call =>
            {
                var state = OfficeTestSupport.Parse(call.Args?[0]);
                return state.GetProperty("projectName").GetString() == "Project B";
            }),
            "the refreshed office snapshot");

        await host.InvokeAsync(host.Page.ShowBoardAsync);
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("Second run summary."),
            "the refreshed run detail");

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"board\"", html);
        Assert.Contains("data-testid=\"project-panel\"", html);
        Assert.Contains("data-testid=\"board-detail-sidebar\"", html);
        Assert.Contains("data-testid=\"task-run-panel\"", html);
        Assert.Contains($"data-run-id=\"{RunIdB}\"", html);
        Assert.Contains("Second run summary.", rendered);
        Assert.Contains("Board task B", rendered);
        Assert.DoesNotContain("First run summary.", rendered);
    }

    [Fact]
    public async Task Home_OfficeMode_RendersFullBleedOfficeWithTheSharedProjectPanel()
    {
        var snapshot = BuildSnapshot(
            "Office project",
            "Office task",
            [
                Agent(AriaId, "Aria", AgentState.Working, "Plan the office"),
                Agent(NovaId, "Nova", AgentState.Idle, "Nova idle task")
            ],
            latestRun: null);
        var dashboard = new SequenceDashboardService(snapshot);

        await using var host = await HomeHost.StartAsync(dashboard, new FakeRunQueryService(), TimeSpan.Zero);

        Assert.Contains("data-testid=\"board\"", host.Html);
        Assert.Contains("data-testid=\"project-panel\"", host.Html);
        Assert.Contains("data-testid=\"board-detail-sidebar\"", host.Html);

        await host.InvokeAsync(host.Page.ShowOfficeAsync);
        await BoundedWait.UntilAsync(
            () => host.Js.Module.CallsFor("init").Count > 0,
            "the office canvas init");

        var officeHtml = host.Html;

        Assert.Contains("data-testid=\"office\"", officeHtml);
        Assert.Contains("data-testid=\"live-indicator\"", officeHtml);
        Assert.Contains("data-live=\"live\"", officeHtml);
        Assert.DoesNotContain("mx-auto max-w-[1700px]", officeHtml);
        Assert.DoesNotContain("data-testid=\"board\"", officeHtml);
        Assert.Contains("data-testid=\"project-panel\"", officeHtml);
        Assert.DoesNotContain("data-testid=\"board-detail-sidebar\"", officeHtml);
        Assert.DoesNotContain("data-testid=\"board-panel\"", officeHtml);
        Assert.DoesNotContain("data-testid=\"board-tab-active\"", officeHtml);
        Assert.DoesNotContain("No run selected.", officeHtml);

        var init = Assert.Single(host.Js.Module.CallsFor("init"));
        var payload = OfficeTestSupport.Parse(init.Args?[1]);
        Assert.Equal("Office project", payload.GetProperty("projectName").GetString());
        Assert.Equal(AriaId.ToString(), payload.GetProperty("selectedAgentId").GetString());
        Assert.Equal("live", payload.GetProperty("liveState").GetString());
        Assert.Equal(2, payload.GetProperty("agents").GetArrayLength());
        Assert.Single(host.Js.Module.CallsFor("init"));
    }

    [Fact]
    public async Task Home_OfficeMode_ShowsTheActiveWorkerOpenCodeInTheSharedPanel()
    {
        var session = new OpenCodeLiveSession(
            "ses_worker_office",
            "Fix the live stream",
            @"D:\dev\AgentAtrium",
            "running",
            "bash",
            "running",
            WaitingForApproval: false,
            IsReasoning: false,
            LastEventAt: Now,
            Connected: true,
            CostUsd: 0.2m,
            InputTokens: 800,
            OutputTokens: 40,
            Tools: [new OpenCodeLiveTool("bash", "running", "call_bash", Now)],
            EventCount: 5);
        var snapshot = BuildSnapshot(
            "Office project",
            "Office task",
            [
                Agent(AriaId, "Aria", AgentState.Working, "Plan the office"),
                Agent(NovaId, "Nova", AgentState.Idle, "Nova idle task")
            ],
            latestRun: null) with
        {
            OpenCode = new OpenCodeHealth(
                true,
                "1.4.2",
                "Worker 'erik-pc' OpenCode is connected with 1 active session(s)."),
            SessionCount = 1,
            LiveSessions = [session],
            OpenCodeStreamConnected = true,
            OpenCodeWorkerId = Guid.Parse("77777777-7777-4777-8777-777777777777"),
            OpenCodeWorkerName = "erik-pc"
        };
        var dashboard = new SequenceDashboardService(snapshot);

        await using var host = await HomeHost.StartAsync(dashboard, new FakeRunQueryService(), TimeSpan.Zero);
        await host.InvokeAsync(host.Page.ShowOfficeAsync);
        await BoundedWait.UntilAsync(
            () => host.Js.Module.CallsFor("init").Count > 0,
            "the office canvas init");

        await host.ClickAsync("supervisor-modal-trigger");
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-testid=\"opencode-worker\""),
            "the supervisor modal to show the worker OpenCode card");

        var officeHtml = host.Html;
        var rendered = WebUtility.HtmlDecode(officeHtml);

        Assert.Contains("data-testid=\"office\"", officeHtml);
        Assert.Contains("data-testid=\"project-panel\"", officeHtml);
        Assert.Contains("data-testid=\"supervisor-modal\"", officeHtml);
        Assert.Contains("data-testid=\"opencode-worker\"", officeHtml);
        Assert.Contains("data-worker=\"erik-pc\"", officeHtml);
        Assert.Contains("worker erik-pc", rendered);
        Assert.Contains("data-testid=\"opencode-session\"", officeHtml);
        Assert.Contains("data-session-id=\"ses_worker_office\"", officeHtml);
        Assert.Contains("Fix the live stream", rendered);
        Assert.Contains("bash · running", rendered);
        Assert.Contains("stream live", rendered);
        Assert.DoesNotContain("stream offline", rendered);
    }

    [Fact]
    public async Task Home_OfficeMode_CanvasClickSelectsTheSharedAgentAndTheBoardKeepsIt()
    {
        var snapshot = BuildSnapshot(
            "Office project",
            "Office task",
            [
                Agent(AriaId, "Aria", AgentState.Working, "Plan the office"),
                Agent(NovaId, "Nova", AgentState.Idle, "Nova idle task")
            ],
            latestRun: null);
        var dashboard = new SequenceDashboardService(snapshot);

        await using var host = await HomeHost.StartAsync(dashboard, new FakeRunQueryService(), TimeSpan.Zero);
        await host.InvokeAsync(host.Page.ShowOfficeAsync);
        await BoundedWait.UntilAsync(
            () => host.Js.Module.CallsFor("init").Count > 0,
            "the office canvas init");

        var init = Assert.Single(host.Js.Module.CallsFor("init"));
        var reference = Assert.IsType<DotNetObjectReference<PixelOfficeView>>(init.Args?[2]);
        await host.InvokeAsync(() => reference.Value.SelectAgentAsync(NovaId.ToString()));

        await host.InvokeAsync(host.Page.ShowBoardAsync);

        var rendered = WebUtility.HtmlDecode(host.Html);
        Assert.Contains("data-testid=\"agent-run-panel\"", host.Html);
        Assert.Contains("Nova", rendered);
        Assert.Contains("Nova idle task", rendered);
        Assert.DoesNotContain("Plan the office", rendered);
    }

    [Fact]
    public async Task Home_OfficeMode_PausedRefreshReachesTheCanvasAndNeverClaimsLive()
    {
        var first = BuildSnapshot(
            "Project A",
            "Board task A",
            [Agent(AriaId, "Aria", AgentState.Working, "Aria first task")],
            latestRun: null);
        var dashboard = new FailingRefreshDashboardService(first);

        await using var host = await HomeHost.StartAsync(dashboard, new FakeRunQueryService(), TimeSpan.FromMilliseconds(100));
        await host.InvokeAsync(host.Page.ShowOfficeAsync);
        await BoundedWait.UntilAsync(
            () => host.Js.Module.CallsFor("init").Count > 0,
            "the office canvas init");

        await BoundedWait.UntilAsync(
            () => host.Js.Module.CallsFor("update").Any(call =>
            {
                var state = OfficeTestSupport.Parse(call.Args?[0]);
                return state.GetProperty("liveState").GetString() == "paused";
            }),
            "the paused office update");

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"office\"", html);
        Assert.Contains("data-testid=\"live-error\"", html);
        Assert.Contains("data-live=\"paused\"", html);
        Assert.Contains("Postgres is unreachable", rendered);
        Assert.DoesNotContain("data-live=\"live\"", html);
        Assert.Contains("data-testid=\"project-panel\"", html);
        Assert.DoesNotContain("data-testid=\"board-detail-sidebar\"", html);

        var paused = host.Js.Module.CallsFor("update").Last();
        var pausedState = OfficeTestSupport.Parse(paused.Args?[0]);
        Assert.Equal("paused", pausedState.GetProperty("liveState").GetString());
        Assert.Equal("Project A", pausedState.GetProperty("projectName").GetString());
        Assert.Equal(1, pausedState.GetProperty("agents").GetArrayLength());
    }

    [Fact]
    public async Task Home_FailedRefresh_KeepsTheLastGoodSnapshotAndShowsTheHonestHint()
    {
        var first = BuildSnapshot(
            "Project A",
            "Board task A",
            [Agent(AriaId, "Aria", AgentState.Working, "Aria first task")],
            latestRun: null);

        var dashboard = new FailingRefreshDashboardService(first);
        await using var host = await HomeHost.StartAsync(dashboard, new FakeRunQueryService(), TimeSpan.FromMilliseconds(100));

        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-live=\"paused\""),
            "the failed refresh to be reported");

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.True(dashboard.Calls >= 2, $"Expected at least two reads, saw {dashboard.Calls}.");
        Assert.Contains("data-testid=\"board\"", html);
        Assert.Contains("data-testid=\"live-error\"", html);
        Assert.Contains("Postgres is unreachable", rendered);
        Assert.Contains("Paused · last update ", rendered);

        // The last good snapshot stays on screen; no read is reported as live.
        Assert.Contains("Project A", rendered);
        Assert.Contains("Aria first task", rendered);
        Assert.DoesNotContain("Live · updated", rendered);
        Assert.DoesNotContain("data-live=\"live\"", html);
    }

    [Fact]
    public async Task Home_SlowLoad_DoesNotStartASecondRead()
    {
        var first = BuildSnapshot("Project A", "Board task A", [Agent(AriaId, "Aria", AgentState.Working, "Aria first task")], latestRun: null);
        var second = BuildSnapshot("Project B", "Board task B", [Agent(AriaId, "Aria", AgentState.Working, "Aria second task")], latestRun: null);

        var dashboard = new GatedDashboardService(first, second);
        await using var host = await HomeHost.StartAsync(dashboard, new FakeRunQueryService(), TimeSpan.FromMilliseconds(50));

        await BoundedWait.UntilAsync(() => dashboard.Calls >= 2, "the slow refresh to start");
        await BoundedWait.UntilAsync(() => dashboard.MaxActive == 1, "the slow refresh to be in flight");

        // The timer keeps ticking while the read is blocked; the guard must drop those ticks
        // instead of stacking reads that could land out of order. No fixed sleep: the loop is
        // still blocked on the gate while we assert that only one read is active.
        Assert.Equal(1, dashboard.MaxActive);

        dashboard.Release();

        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("Project B"),
            "the released snapshot to render");

        Assert.Equal(1, dashboard.MaxActive);
        Assert.Contains("Project B", host.Html);
    }

    [Fact]
    public async Task Home_TwoSameRoleActiveRuns_RenderBothTasksWithTheirAgents()
    {
        var milo = Agent(Guid.NewGuid(), "Milo", AgentState.Working, "Build the first marker");
        var sol = Agent(Guid.NewGuid(), "Sol", AgentState.Working, "Build the second marker");
        var first = new TaskCard(
            Guid.NewGuid(),
            "Build the first marker",
            "Programmer",
            WorkItemStatus.Running,
            1,
            "Milo",
            "MI",
            "#a3e635",
            Now.AddMinutes(-2),
            "The first active run.",
            Now.AddMinutes(-20),
            new TaskRunEvidence(
                Guid.NewGuid(), RunStatus.Running, 1, null, null, null, null, 0m,
                Now.AddMinutes(-2), null));
        var second = new TaskCard(
            Guid.NewGuid(),
            "Build the second marker",
            "Programmer",
            WorkItemStatus.Running,
            1,
            "Sol",
            "SO",
            "#f472b6",
            Now.AddMinutes(-1),
            "The second active run.",
            Now.AddMinutes(-19),
            new TaskRunEvidence(
                Guid.NewGuid(), RunStatus.Running, 1, null, null, null, null, 0m,
                Now.AddMinutes(-1), null));

        var snapshot = new DashboardSnapshot(
            null,
            "AgentAtrium",
            "/tmp/agentatrium",
            "dev",
            [milo, sol],
            BoardOrdering.Sort([first, second]),
            new OpenCodeHealth(false, null, "offline"),
            0,
            new SupervisorSnapshot(false, string.Empty, "running", Now, first.Id));

        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);
        await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains($"data-task-id=\"{first.Id}\"", html);
        Assert.Contains($"data-task-id=\"{second.Id}\"", html);
        Assert.Contains("Build the first marker", rendered);
        Assert.Contains("Build the second marker", rendered);
        Assert.Contains("Milo", rendered);
        Assert.Contains("Sol", rendered);
    }

    [Fact]
    public async Task Home_BlockedTask_RendersTheSummaryAndResolveActionWithoutRawDiagnostics()
    {
        var snapshot = BuildBlockedSnapshot();
        var retry = new RecordingTaskRetryService();
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot, snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero,
            retry: retry);

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("failed"); return Task.CompletedTask; });

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"needs-attention\"", html);
        Assert.Contains("data-testid=\"needs-attention-count\"", html);
        Assert.Contains("Needs attention", rendered);
        Assert.Contains("review or blocked", rendered);
        Assert.Contains("data-testid=\"needs-attention-item\"", html);
        Assert.Contains($"data-task-id=\"{BlockedTaskId}\"", html);
        Assert.Contains("data-stop-reason=\"VerifyFailed\"", html);
        Assert.Contains("Verify failed", rendered);
        Assert.Contains("data-testid=\"needs-attention-summary\"", html);
        Assert.Contains("This task stopped before it passed", rendered);
        Assert.Contains("data-testid=\"needs-attention-history\"", html);
        Assert.Contains("data-testid=\"needs-attention-attempts\"", html);
        // The panel shows the normal agent budget, never the monotonic claim sequence.
        Assert.Contains("data-agent-attempts=\"3\"", html);
        Assert.Contains("data-max-attempts=\"3\"", html);
        Assert.Contains("agent attempts 3 / 3", rendered);
        Assert.Contains("data-testid=\"needs-attention-resolve\"", html);
        Assert.Contains(">Resolve<", rendered);
        Assert.Contains("needs a decision", rendered);

        // The raw diagnostics live only in the dialog's collapsed technical section.
        Assert.DoesNotContain("data-testid=\"failure-explanation\"", html);
        Assert.DoesNotContain("data-testid=\"needs-attention-detail\"", html);
        Assert.DoesNotContain(">VerifyFailed<", rendered);

        // The blocked row also explains itself inside the board list.
        Assert.Contains("data-testid=\"task-stop-reason\"", html);

        await host.InvokeAsync(() => host.Page.RetryBlockedTaskAsync(snapshot.Tasks.Single()));

        Assert.Equal([BlockedTaskId], retry.Calls);
        Assert.Contains("Resolved \"Blocked verify\"", WebUtility.HtmlDecode(host.Html));
        Assert.DoesNotContain("data-testid=\"board-error\"", host.Html);
    }

    [Fact]
    public async Task Home_BlockedTask_ShowsThePendingGuidanceAndSendsTypedGuidanceThroughResolve()
    {
        var snapshot = BuildBlockedSnapshot(
            guidance: "Add the missing empty-state test before touching the selector.",
            pending: true);
        var retry = new RecordingTaskRetryService();
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot, snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero,
            retry: retry);

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"needs-attention-guidance\"", html);
        Assert.Contains("data-guidance-pending=\"true\"", html);
        Assert.Contains("Guidance pending", rendered);
        Assert.Contains("Add the missing empty-state test before touching the selector.", rendered);
        // The card is a summary plus Resolve; the note is edited in the dialog.
        Assert.DoesNotContain("data-testid=\"needs-attention-guidance-input\"", html);
        Assert.DoesNotContain("data-testid=\"needs-attention-retry-with-guidance\"", html);
        Assert.Contains("data-testid=\"needs-attention-resolve\"", html);

        await host.ClickAsync("needs-attention-resolve");
        await host.ChangeAsync("resolve-guidance", "Try the focused empty-state test first.");
        await host.ClickAsync("resolve-dialog-confirm");

        Assert.Equal([BlockedTaskId], retry.Calls);
        Assert.Equal(["Try the focused empty-state test first."], retry.GuidanceCalls);
        Assert.Contains("Resolved \"Blocked verify\"", WebUtility.HtmlDecode(host.Html));
        Assert.DoesNotContain("data-testid=\"board-error\"", host.Html);
    }

    [Fact]
    public async Task Home_BlockedTask_ShowsThePlainSummaryAndWhatTheOrchestratorTried()
    {
        var projectId = Guid.Parse("dddddddd-dddd-4ddd-8ddd-dddddddddddd");
        var snapshot = BuildBlockedSnapshot() with { ProjectId = projectId };
        var explanations = new FixedExplanationService();
        explanations.Items[BlockedTaskId] = BuildVerifyFailureExplanation(projectId);

        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero,
            explanations: explanations);

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"needs-attention-summary\"", html);
        Assert.Contains("The project verify command failed with exit code 1", rendered);
        Assert.Contains("data-testid=\"needs-attention-history\"", html);
        Assert.Contains("Automatic retry stopped after 3 of 3 attempts", rendered);

        // The card never renders the explanation panel, its raw verify command or the code pill.
        Assert.DoesNotContain("data-testid=\"failure-explanation\"", html);
        Assert.DoesNotContain("dotnet test AgentAtrium.slnx", rendered);
        Assert.DoesNotContain("/tmp/worktrees/blocked-verify", rendered);
        Assert.DoesNotContain(">VerifyFailed<", rendered);
        Assert.DoesNotContain("<details", html);
    }

    [Fact]
    public async Task Home_BlockedTask_ShowsAnAppliedGuidanceNoteAsApplied()
    {
        var snapshot = BuildBlockedSnapshot(
            guidance: "The previous run already received this note.",
            pending: false);

        var html = await RenderHtmlAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService());
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"needs-attention-guidance\"", html);
        Assert.Contains("data-guidance-pending=\"false\"", html);
        Assert.Contains("Guidance applied to an earlier run", rendered);
        Assert.DoesNotContain("last run", rendered);
        Assert.Contains("The previous run already received this note.", rendered);
    }

    [Fact]
    public async Task Home_ReadyTaskWithPendingGuidance_ShowsThePendingBannerOutsideTheBlockedPanel()
    {
        var snapshot = BuildGuidanceSnapshot(WorkItemStatus.Ready, pending: true);

        var html = await RenderHtmlAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService());
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"retry-guidance-pending\"", html);
        Assert.Contains($"data-task-id=\"{GuidanceTaskId}\"", html);
        Assert.Contains("data-testid=\"retry-guidance-pending-item\"", html);
        Assert.Contains("data-guidance-pending=\"true\"", html);
        Assert.Contains("Guidance pending", rendered);
        Assert.Contains("The next run must add the missing empty-state test.", rendered);
        Assert.Contains("data-testid=\"task-retry-guidance\"", html);
        // The task is no longer Blocked, so the needs-attention panel is absent; the pending
        // banner is what keeps the note visible until the next claim applies it.
        Assert.DoesNotContain("data-testid=\"needs-attention\"", html);
    }

    [Fact]
    public async Task Home_ReadyTaskWithAppliedGuidance_ShowsItOnTheRowAndDropsThePendingBanner()
    {
        var snapshot = BuildGuidanceSnapshot(WorkItemStatus.Ready, pending: false);

        var html = await RenderHtmlAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService());
        var rendered = WebUtility.HtmlDecode(html);

        Assert.DoesNotContain("data-testid=\"retry-guidance-pending\"", html);
        Assert.Contains("data-testid=\"task-retry-guidance\"", html);
        Assert.Contains("data-guidance-pending=\"false\"", html);
        Assert.Contains("Guidance applied to an earlier run", rendered);
        Assert.DoesNotContain("last run", rendered);
        Assert.Contains("The next run must add the missing empty-state test.", rendered);
    }

    [Fact]
    public async Task Home_ResolveAction_OpensTheDialogWithContextAndSendsCustomGuidance()
    {
        var projectId = Guid.Parse("eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee");
        var snapshot = BuildBlockedSnapshot() with { ProjectId = projectId };
        var explanations = new FixedExplanationService();
        explanations.Items[BlockedTaskId] = BuildVerifyFailureExplanation(projectId);
        var retry = new RecordingTaskRetryService();

        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero,
            retry: retry,
            explanations: explanations);

        await host.ClickAsync("needs-attention-resolve");

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);
        Assert.Contains("data-testid=\"resolve-dialog\"", html);
        Assert.Contains("Resolve blocked task", rendered);
        Assert.Contains("data-testid=\"resolve-context\"", html);
        Assert.Contains("data-testid=\"resolve-context-description\"", html);
        Assert.Contains("The task stopped at the verify gate.", rendered);
        Assert.Contains("data-testid=\"resolve-context-acceptance\"", html);
        Assert.Contains("The parser test passes and the null guard stays.", rendered);
        Assert.Contains("data-testid=\"resolve-context-latest-run\"", html);
        Assert.Contains("data-testid=\"resolve-context-reviewer\"", html);
        Assert.Contains("data-testid=\"resolve-what-happened\"", html);
        Assert.Contains("The run failed its verify command (exit 1)", rendered);
        Assert.Contains("Automatic retry stopped after 3 of 3 attempts", rendered);

        // The remaining actions are human decisions; automatic repair is never offered.
        Assert.Contains("data-testid=\"resolve-option-retry-with-guidance\"", html);
        Assert.Contains("data-testid=\"resolve-option-cancel\"", html);
        Assert.DoesNotContain("resolve-option-auto-repair", html);
        Assert.DoesNotContain("Let the orchestrator repair it", rendered);

        // The technical wall is present only inside a collapsed details element.
        Assert.Contains("data-testid=\"resolve-technical-details\"", html);
        Assert.Contains("data-testid=\"failure-explanation\"", html);
        Assert.Contains("<details", html);
        Assert.DoesNotContain("<details open", html);
        Assert.Contains("data-testid=\"resolve-discuss\"", html);
        Assert.True(
            html.IndexOf("resolve-technical-details", StringComparison.Ordinal) <
            html.IndexOf("resolve-discuss", StringComparison.Ordinal));

        Assert.Contains("data-testid=\"resolve-guidance\"", html);
        Assert.Contains("data-testid=\"resolve-dialog-confirm\"", html);

        await host.ChangeAsync("resolve-guidance", "Fix the parser test and keep the new null check.");
        await host.ClickAsync("resolve-dialog-confirm");

        Assert.Equal([BlockedTaskId], retry.Calls);
        Assert.Empty(retry.CancelCalls);
        Assert.Equal(["Fix the parser test and keep the new null check."], retry.GuidanceCalls);
        // A successful resolution closes the dialog and reports the persisted result.
        Assert.DoesNotContain("data-testid=\"resolve-dialog\"", host.Html);
        Assert.Contains("Resolved \"Blocked verify\"", WebUtility.HtmlDecode(host.Html));
    }

    [Fact]
    public async Task Home_ResolveCancel_CancelsTheTaskAndDoesNotRetryIt()
    {
        var projectId = Guid.Parse("ffffffff-ffff-4fff-8fff-ffffffffffff");
        var snapshot = BuildBlockedSnapshot() with { ProjectId = projectId };
        var explanations = new FixedExplanationService();
        explanations.Items[BlockedTaskId] = BuildVerifyFailureExplanation(projectId);
        var retry = new RecordingTaskRetryService();

        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero,
            retry: retry,
            explanations: explanations);

        await host.ClickAsync("needs-attention-resolve");
        await host.ClickAsync("resolve-option-cancel");
        Assert.Contains(">Cancel task<", WebUtility.HtmlDecode(host.Html));
        await host.ClickAsync("resolve-dialog-confirm");

        Assert.Equal([BlockedTaskId], retry.CancelCalls);
        Assert.Empty(retry.Calls);
        Assert.Contains("Cancelled \"Blocked verify\"", WebUtility.HtmlDecode(host.Html));
        Assert.DoesNotContain("data-testid=\"resolve-dialog\"", host.Html);
        Assert.DoesNotContain("data-testid=\"board-error\"", host.Html);
    }

    [Fact]
    public async Task Home_ResolveCancelFailure_ReportsTheRealErrorAndKeepsTheTask()
    {
        var snapshot = BuildBlockedSnapshot();
        var retry = new RecordingTaskRetryService
        {
            NextCancel = TaskRetryResult.Failed(BlockedTaskId, "The task changed while the cancellation was being applied.")
        };
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero,
            retry: retry);

        await host.ClickAsync("needs-attention-resolve");
        await host.ClickAsync("resolve-option-cancel");
        await host.ClickAsync("resolve-dialog-confirm");

        var html = host.Html;
        Assert.Contains("data-testid=\"board-error\"", html);
        Assert.Contains("The task changed while the cancellation was being applied.", WebUtility.HtmlDecode(html));
        Assert.Contains("data-testid=\"resolve-dialog\"", html);
        Assert.Empty(retry.Calls);
    }

    [Fact]
    public async Task Home_ResolveForANonManager_DoesNotRenderTheDialogOrAction()
    {
        var snapshot = BuildBlockedSnapshot() with { CanManage = false };
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero);

        var html = host.Html;
        Assert.Contains("data-testid=\"needs-attention-summary\"", html);
        Assert.DoesNotContain("data-testid=\"needs-attention-resolve\"", html);
        Assert.DoesNotContain("data-testid=\"resolve-dialog\"", html);
    }

    [Fact]
    public async Task Home_RetryThatRestartsTheGatedLoop_SaysSo()
    {
        var snapshot = BuildBlockedSnapshot();
        var retry = new RecordingTaskRetryService
        {
            Next = TaskRetryResult.Retried(BlockedTaskId, loopRestarted: true)
        };
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot, snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero,
            retry: retry);

        await host.InvokeAsync(() => host.Page.RetryBlockedTaskAsync(snapshot.Tasks.Single()));

        var rendered = WebUtility.HtmlDecode(host.Html);
        Assert.Contains("the project loop restarted", rendered);
        Assert.DoesNotContain("data-testid=\"board-error\"", host.Html);
    }

    [Fact]
    public async Task Home_BlockedTask_RetryFailureIsReportedAndThePanelStays()
    {
        var snapshot = BuildBlockedSnapshot();
        var retry = new RecordingTaskRetryService
        {
            Next = TaskRetryResult.Failed(BlockedTaskId, "The task changed while the retry was being applied.")
        };
        await using var host = await HomeHost.StartAsync(
            new SequenceDashboardService(snapshot),
            new FakeRunQueryService(),
            TimeSpan.Zero,
            retry: retry);

        await host.InvokeAsync(() => host.Page.RetryBlockedTaskAsync(snapshot.Tasks.Single()));

        var html = host.Html;
        Assert.Contains("data-testid=\"board-error\"", html);
        Assert.Contains("The task changed while the retry was being applied.", WebUtility.HtmlDecode(html));
        Assert.Contains("data-testid=\"needs-attention\"", html);
    }

    [Fact]
    public async Task Home_WithoutBlockedTasks_DoesNotRenderTheNeedsAttentionPanel()
    {
        var snapshot = BuildSnapshot(
            "Live project",
            "A healthy task",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null);

        var html = await RenderHtmlAsync(new SequenceDashboardService(snapshot), new FakeRunQueryService());

        Assert.DoesNotContain("data-testid=\"needs-attention\"", html);
        Assert.DoesNotContain("Needs attention", WebUtility.HtmlDecode(html));
    }

    private static DashboardSnapshot BuildBlockedSnapshot(
        string? guidance = null,
        bool pending = false)
    {
        var blocked = new TaskCard(
            BlockedTaskId,
            "Blocked verify",
            "Programmer",
            WorkItemStatus.Blocked,
            1,
            "Milo",
            "MI",
            "#67e8f9",
            Now.AddMinutes(-30),
            "The task stopped at the verify gate.",
            Now.AddHours(-2),
            LatestRun: null,
            StopReason: TaskStopReason.VerifyFailed,
            StopDetail: "Attempt 2 of 3 ended Failed (VerifyFailed); the task is blocked and needs a human.",
            RetryGuidance: guidance,
            RetryGuidanceActor: guidance is null ? null : TaskRetryActors.Human,
            RetryGuidancePending: pending,
            RetryGuidanceUpdatedAt: guidance is null ? null : Now.AddMinutes(-5),
            RetryGuidanceAppliedAt: guidance is null || pending ? null : Now.AddMinutes(-4),
            AgentAttempts: 3,
            MaxAttempts: 3,
            AcceptanceCriteria: "The parser test passes and the null guard stays.");

        return BuildSnapshot(
            "Live project",
            "Placeholder",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null) with
        {
            Tasks = BoardOrdering.Sort([blocked])
        };
    }

    private static DashboardSnapshot BuildGuidanceSnapshot(WorkItemStatus status, bool pending)
    {
        var task = new TaskCard(
            GuidanceTaskId,
            "Retried with guidance",
            "Programmer",
            status,
            1,
            "Milo",
            "MI",
            "#67e8f9",
            pending ? null : Now.AddMinutes(-2),
            "The task is on the board after a retry.",
            Now.AddHours(-2),
            LatestRun: null,
            RetryGuidance: "The next run must add the missing empty-state test.",
            RetryGuidanceActor: TaskRetryActors.Human,
            RetryGuidancePending: pending,
            RetryGuidanceUpdatedAt: Now.AddMinutes(-5),
            RetryGuidanceAppliedAt: pending ? null : Now.AddMinutes(-4));

        return BuildSnapshot(
            "Live project",
            "Placeholder",
            [Agent(AriaId, "Aria", AgentState.Idle, null)],
            latestRun: null) with
        {
            Tasks = BoardOrdering.Sort([task])
        };
    }

    private static TaskFailureExplanation BuildVerifyFailureExplanation(Guid projectId)
    {
        var run = new FailureLatestRunEvidence(
            RunIdA,
            RunStatus.Failed,
            nameof(RunFailureReason.VerifyFailed),
            3,
            "Milo",
            "worker-1",
            "dotnet test AgentAtrium.slnx",
            1,
            "Passed! - Failed: 0",
            "Failed! - Failed: 1, Passed: 10",
            4321,
            "atrium/blocked-verify",
            "/tmp/worktrees/blocked-verify",
            "0123456789abcdef0123456789abcdef01234567",
            0.84m,
            18400,
            Now.AddMinutes(-12),
            Now.AddMinutes(-2));
        var facts = new TaskFailureFacts(
            BlockedTaskId,
            projectId,
            "Blocked verify",
            WorkItemStatus.Blocked,
            TaskStopReason.VerifyFailed,
            "Attempt 3 of 3 ended Failed (VerifyFailed); the task is blocked and needs a human.",
            3,
            3,
            0,
            null,
            25m,
            null,
            "dev",
            null,
            null,
            1.2m,
            run,
            [],
            Now);
        var analysis = TaskFailureAnalyzer.Analyze(facts);
        var branch = TaskFailureAnalyzer.DescribeBranch(facts);

        return new TaskFailureExplanation(
            BlockedTaskId,
            projectId,
            "Blocked verify",
            WorkItemStatus.Blocked,
            TaskStopReason.VerifyFailed,
            facts.StopDetail,
            analysis.Classification,
            analysis.ClassificationLabel,
            analysis.Cause,
            analysis.Summary,
            analysis.EvidenceBullets,
            analysis.NextSteps,
            run,
            new FailureBudgetEvidence(null, 25m, null, 3, 3, 0, run.CostUsd, 1.2m, null, null),
            branch,
            [],
            Now);
    }

    private static async Task<string> RenderSupervisorModalAsync(DashboardSnapshot snapshot)
    {
        var js = new FakeJSRuntime();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddSingleton<IJSRuntime>(js);
        services.AddSingleton<NavigationManager>(new TestNavigationManager());
        AddBoardServices(services);
        services.AddRazorComponents();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<AgentAtrium.Web.Components.Dashboard.SupervisorModal>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Snapshot"] = snapshot,
                    ["ProjectId"] = snapshot.ProjectId,
                    ["InitiallyOpen"] = true
                }));
            return output.ToHtmlString();
        });
    }

    private static async Task<string> RenderHtmlAsync(
        IDashboardService dashboard,
        IRunQueryService runQuery,
        string? initialView = null)
    {
        var js = new FakeJSRuntime();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddSingleton<IJSRuntime>(js);
        services.AddSingleton<NavigationManager>(new TestNavigationManager());
        services.AddSingleton(dashboard);
        services.AddSingleton(runQuery);
        services.AddSingleton<ITaskIntakeService>(new StubTaskIntakeService());
        AddBoardServices(services);
        services.AddRazorComponents();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = initialView is null
                ? ParameterView.Empty
                : ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["InitialView"] = initialView
                });
            var output = await renderer.RenderComponentAsync<Home>(parameters);
            return output.ToHtmlString();
        });
    }

    private static async Task<string> RenderEmptyTimelineAsync()
    {
        var run = new TaskRunEvidence(RunIdA, RunStatus.Running, 1, null, null, null, null, 0m, Now, null);
        var snapshot = BuildSnapshot(
            "Live project",
            "Running task",
            [Agent(AriaId, "Aria", AgentState.Working, "Running task")],
            run);
        var dashboard = new SequenceDashboardService(snapshot);

        var runQuery = new FakeRunQueryService().Add(BuildRunDetail(RunIdA, "Still running.") with { Events = [] });

        await using var host = await HomeHost.StartAsync(dashboard, runQuery, TimeSpan.FromMilliseconds(200));
        await host.InvokeAsync(() => host.Page.SelectTaskAsync(snapshot.Tasks.Single()));
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-testid=\"run-detail\""),
            "the empty-timeline run detail");

        return host.Html;
    }

    private static Home.PastedAttachment Pasted(string fileName, string contentType, byte[] bytes) =>
        new(fileName, contentType, Convert.ToBase64String(bytes));

    private static DashboardSnapshot BuildSearchSnapshot(params TaskCard[] tasks) =>
        BuildSnapshot(
            "Search project",
            "Existing task",
            [Agent(AriaId, "Aria", AgentState.Idle, null), Agent(NovaId, "Nova", AgentState.Idle, null)],
            latestRun: null) with
        {
            Tasks = BoardOrdering.Sort(tasks)
        };

    private static TaskCard SearchTask(
        Guid id,
        string title,
        string role = "Programmer",
        WorkItemStatus status = WorkItemStatus.Ready,
        int priority = 2,
        string? agent = null,
        string? description = null,
        string? acceptance = null,
        DateTimeOffset? createdAt = null,
        Guid? parentId = null,
        string? parentTitle = null,
        int childCount = 0,
        int childDone = 0) => new(
            Id: id,
            Title: title,
            Role: role,
            Status: status,
            Priority: priority,
            AgentName: agent,
            AgentInitials: null,
            AgentColor: null,
            StartedAt: null,
            Description: description,
            CreatedAt: createdAt ?? Now,
            LatestRun: null,
            ParentTaskId: parentId,
            ParentTitle: parentTitle,
            ChildTaskCount: childCount,
            ChildTasksDone: childDone,
            ChildTasksRunning: 0,
            AcceptanceCriteria: acceptance);

    private static TaskRunEvidence TabRun(Guid id, DateTimeOffset startedAt, DateTimeOffset? endedAt) =>
        new(
            id,
            RunStatus.Succeeded,
            1,
            null,
            0,
            "aaaabbbbcccc",
            "atrium/tabs",
            0.12m,
            startedAt,
            endedAt);

    private static DashboardSnapshot BuildSnapshot(
        string projectName,
        string taskTitle,
        IReadOnlyList<AgentCard> agents,
        TaskRunEvidence? latestRun,
        Guid? projectId = null,
        IReadOnlyList<ProjectSummary>? projects = null) => new(
        projectId,
        projectName,
        "/tmp/agentatrium",
        "dev",
        agents,
        BoardOrdering.Sort(
        [
            new TaskCard(
                TaskId,
                taskTitle,
                "Orchestrator",
                WorkItemStatus.Ready,
                1,
                agents.Count > 0 ? agents[0].Name : null,
                agents.Count > 0 ? agents[0].Initials : null,
                agents.Count > 0 ? agents[0].Color : null,
                Now.AddMinutes(-5),
                "Persisted task description",
                Now.AddHours(-1),
                latestRun)
        ]),
        new OpenCodeHealth(false, null, "offline"),
        0,
        new SupervisorSnapshot(false, string.Empty, "idle", null, null),
        projects);

    private static DashboardSnapshot BuildTabSnapshot(
        string projectName = "Tab project",
        string activeTaskTitle = "Running intake",
        string doneTaskTitle = "Shipped pipeline",
        string queuedTaskTitle = "Waiting in queue",
        bool includeQueued = true,
        bool includeActive = true,
        bool includeFailed = true,
        bool includeDone = true,
        string failedTaskTitle = "Blocked pipeline")
    {
        var run = new TaskRunEvidence(
            TabRunId,
            RunStatus.Succeeded,
            1,
            null,
            0,
            "aaaabbbbcccc",
            "atrium/tabs",
            0.31m,
            Now.AddMinutes(-12),
            Now.AddMinutes(-8));
        var tasks = new List<TaskCard>();

        if (includeQueued)
        {
            tasks.Add(new TaskCard(
                QueuedTaskId,
                queuedTaskTitle,
                "Programmer",
                WorkItemStatus.Ready,
                2,
                "Milo",
                "MI",
                "#a3e635",
                null,
                "Queued task description",
                Now.AddHours(-4)));
        }

        if (includeActive)
        {
            tasks.Add(new TaskCard(
                ActiveTaskId,
                activeTaskTitle,
                "Programmer",
                WorkItemStatus.Running,
                1,
                "Aria",
                "AR",
                "#b8f36b",
                Now.AddMinutes(-5),
                "Active task description",
                Now.AddHours(-1),
                run));
            tasks.Add(new TaskCard(
                ReviewTaskId,
                "Review the gate",
                "Reviewer",
                WorkItemStatus.Review,
                2,
                "Nova",
                "NO",
                "#38bdf8",
                Now.AddMinutes(-4),
                "Review task description",
                Now.AddHours(-2)));
            tasks.Add(new TaskCard(
                ActiveGoalId,
                "Goal in flight",
                "Orchestrator",
                WorkItemStatus.Running,
                1,
                "Aria",
                "AR",
                "#b8f36b",
                Now.AddMinutes(-6),
                "Active goal description",
                Now.AddHours(-3),
                ChildTaskCount: 2,
                ChildTasksDone: 1));
            tasks.Add(new TaskCard(
                ActiveStepId,
                "Step one of the goal",
                "Programmer",
                WorkItemStatus.Ready,
                2,
                "Aria",
                "AR",
                "#b8f36b",
                null,
                "Active step description",
                Now.AddHours(-2),
                ParentTaskId: ActiveGoalId,
                ParentTitle: "Goal in flight"));
            tasks.Add(new TaskCard(
                ActiveStepDoneId,
                "Step two of the goal",
                "Programmer",
                WorkItemStatus.Done,
                3,
                "Aria",
                "AR",
                "#b8f36b",
                null,
                "Active step description",
                Now.AddHours(-2),
                ParentTaskId: ActiveGoalId,
                ParentTitle: "Goal in flight"));
        }

        if (includeFailed)
        {
            tasks.Add(new TaskCard(
                FailedTaskId,
                failedTaskTitle,
                "Programmer",
                WorkItemStatus.Blocked,
                2,
                "Milo",
                "MI",
                "#a3e635",
                null,
                "Blocked task description",
                Now.AddHours(-5)));
        }

        if (includeDone)
        {
            tasks.Add(new TaskCard(
                DoneTaskId,
                doneTaskTitle,
                "Programmer",
                WorkItemStatus.Done,
                2,
                "Nova",
                "NO",
                "#38bdf8",
                Now.AddMinutes(-20),
                "Done task description",
                Now.AddDays(-1)));
            tasks.Add(new TaskCard(
                DoneGoalId,
                "Completed rollout",
                "Orchestrator",
                WorkItemStatus.Done,
                1,
                "Aria",
                "AR",
                "#b8f36b",
                Now.AddMinutes(-30),
                "Done goal description",
                Now.AddDays(-2),
                ChildTaskCount: 2,
                ChildTasksDone: 2));
            tasks.Add(new TaskCard(
                DoneStepOneId,
                "Rollout north",
                "Programmer",
                WorkItemStatus.Done,
                1,
                "Aria",
                "AR",
                "#b8f36b",
                null,
                "Done step description",
                Now.AddDays(-2),
                ParentTaskId: DoneGoalId,
                ParentTitle: "Completed rollout"));
            tasks.Add(new TaskCard(
                DoneStepTwoId,
                "Rollout south",
                "Programmer",
                WorkItemStatus.Done,
                2,
                "Aria",
                "AR",
                "#b8f36b",
                null,
                "Done step description",
                Now.AddDays(-2),
                ParentTaskId: DoneGoalId,
                ParentTitle: "Completed rollout"));
        }

        return new DashboardSnapshot(
            Guid.Parse("cccccccc-cccc-4ccc-8ccc-cccccccccccc"),
            projectName,
            "/tmp/agentatrium",
            "dev",
            [Agent(AriaId, "Aria", AgentState.Working, activeTaskTitle), Agent(NovaId, "Nova", AgentState.Idle, null)],
            BoardOrdering.Sort(tasks),
            new OpenCodeHealth(false, null, "offline"),
            0,
            new SupervisorSnapshot(false, string.Empty, "idle", null, null));
    }

    private static AgentCard Agent(Guid id, string name, AgentState state, string? currentTask) => new(
        id,
        name,
        "Orchestrator",
        name[..2].ToUpperInvariant(),
        "#b8f36b",
        state,
        currentTask,
        0,
        Now,
        1.25m);

    private static RunDetail BuildRunDetail(Guid runId, string summary) => new(
        runId,
        "Persisted board task",
        "Persisted task description",
        "Acceptance criteria",
        "Live project",
        "Aria",
        "AR",
        "#b8f36b",
        2,
        RunStatus.Failed,
        "ses_live_01",
        "Implement the live board.",
        summary,
        "2 files changed, 10 insertions(+), 3 deletions(-)",
        "0123456789abcdef0123456789abcdef01234567",
        "/tmp/atrium-worktrees/live",
        "atrium/live-board",
        "dotnet test AgentAtrium.slnx",
        1,
        "passed 10, failed 1",
        "error: one test failed",
        4321,
        "VerifyFailed",
        "Fix the failing test and retry.",
        Now.AddMinutes(-10),
        Now.AddMinutes(-2),
        TimeSpan.FromMinutes(8),
        0.84m,
        18400,
        [
            new RunEventLine(Guid.CreateVersion7(), "session.created", "{}", Now.AddMinutes(-10)),
            new RunEventLine(Guid.CreateVersion7(), "verify.failed", "{\"exit\":1}", Now.AddMinutes(-2))
        ]);

    /// <summary>
    /// The fake board has no project id, so the loop panel never reads Postgres. The dependencies
    /// still have to resolve because the panel is rendered next to the board.
    /// </summary>
    internal static void AddBoardServices(IServiceCollection services)
    {
        var factory = new UnusedDbContextFactory();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new SupervisorState(TimeProvider.System));
        services.AddSingleton(new SupervisorSignal(TimeProvider.System));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton(new ProjectLoopStore(factory, TimeProvider.System));
        services.AddSingleton<ITaskQueue>(new DapperTaskQueue(factory));
        services.AddSingleton<LoopControlService>();
        services.AddSingleton<AgentAtrium.Web.Services.IAutonomySessionService, StubAutonomySessionService>();
        services.AddSingleton<ITaskRetryService>(new NoopTaskRetryService());
        services.AddSingleton<AgentAtrium.Web.Services.IRemediationChatService, StubRemediationChatService>();
        services.AddSingleton<AgentAtrium.Web.Services.IFailureViewerAccess, LocalAdminFailureViewerAccess>();
        services.AddSingleton<AgentAtrium.Web.Services.IReviewService, StubReviewService>();
        services.AddSingleton<AgentAtrium.Web.Services.IProjectDirectory>(new EmptyProjectDirectory());
        services.AddSingleton<AgentAtrium.Web.Services.ITaskService>(new StubTaskService());
    }

    private sealed class UnusedDbContextFactory : IDbContextFactory<AtriumDbContext>
    {
        public AtriumDbContext CreateDbContext() =>
            throw new InvalidOperationException("The fake board never reads Postgres.");

        public Task<AtriumDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The fake board never reads Postgres.");
    }

    private sealed class HomeCultureScope : IDisposable
    {
        private readonly CultureInfo _previousCulture;
        private readonly CultureInfo _previousUiCulture;

        public HomeCultureScope(string culture)
        {
            _previousCulture = CultureInfo.CurrentCulture;
            _previousUiCulture = CultureInfo.CurrentUICulture;
            var next = CultureInfo.GetCultureInfo(culture);
            CultureInfo.CurrentCulture = next;
            CultureInfo.CurrentUICulture = next;
        }

        public void Dispose()
        {
            CultureInfo.CurrentCulture = _previousCulture;
            CultureInfo.CurrentUICulture = _previousUiCulture;
        }
    }

    private sealed class SequenceDashboardService(params DashboardSnapshot?[] snapshots) : IDashboardService
    {
        private readonly object _gate = new();
        private int _calls;

        public int Calls
        {
            get
            {
                lock (_gate)
                {
                    return _calls;
                }
            }
        }

        public Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                var index = Math.Min(_calls, snapshots.Length - 1);
                _calls++;
                return Task.FromResult<DashboardSnapshot?>(snapshots[index]);
            }
        }
    }

    private sealed class RecordingIntakeService : ITaskIntakeService
    {
        public Guid? LastProjectId { get; private set; }
        public string? LastMessage { get; private set; }
        public IReadOnlyList<IntakeAttachment> LastAttachments { get; private set; } = [];
        public decimal? LastBudgetUsd { get; private set; }

        public Task<IntakeResult> CreateAsync(
            Guid projectId,
            string message,
            IReadOnlyList<IntakeAttachment> attachments,
            decimal? budgetUsd = null,
            bool visualChange = false,
            CancellationToken cancellationToken = default)
        {
            LastProjectId = projectId;
            LastMessage = message;
            LastAttachments = attachments;
            LastBudgetUsd = budgetUsd;
            return Task.FromResult(IntakeResult.Created(Guid.NewGuid()));
        }
    }

    private sealed class FixedIntakeService(Guid taskId) : ITaskIntakeService
    {
        public Task<IntakeResult> CreateAsync(
            Guid projectId,
            string message,
            IReadOnlyList<IntakeAttachment> attachments,
            decimal? budgetUsd = null,
            bool visualChange = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(IntakeResult.Created(taskId));
    }

    private sealed class RecordingTaskRetryService : ITaskRetryService
    {
        public List<Guid> Calls { get; } = [];

        public List<Guid> CancelCalls { get; } = [];

        public List<string?> GuidanceCalls { get; } = [];

        public TaskRetryResult Next { get; set; } = TaskRetryResult.Retried(Guid.Empty);

        public TaskRetryResult NextCancel { get; set; } = TaskRetryResult.Cancelled(Guid.Empty);

        public Task<TaskRetryResult> RetryBlockedAsync(
            Guid taskId,
            string? guidance = null,
            string actor = TaskRetryActors.Human,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(taskId);
            GuidanceCalls.Add(guidance);
            return Task.FromResult(Next.Succeeded ? Next with { TaskId = taskId } : Next);
        }

        public Task<TaskRetryResult> CancelBlockedAsync(
            Guid taskId,
            string actor = TaskRetryActors.Human,
            CancellationToken cancellationToken = default)
        {
            CancelCalls.Add(taskId);
            return Task.FromResult(NextCancel.Succeeded
                ? NextCancel with { TaskId = taskId }
                : NextCancel);
        }
    }

    private sealed class NoopTaskRetryService : ITaskRetryService
    {
        public Task<TaskRetryResult> RetryBlockedAsync(
            Guid taskId,
            string? guidance = null,
            string actor = TaskRetryActors.Human,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(TaskRetryResult.Retried(taskId));

        public Task<TaskRetryResult> CancelBlockedAsync(
            Guid taskId,
            string actor = TaskRetryActors.Human,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(TaskRetryResult.Cancelled(taskId));
    }

    private sealed class SelectingDashboardService(DashboardSnapshot first, DashboardSnapshot second) : IDashboardService
    {
        public Guid? LastProjectId { get; private set; }

        public Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            GetSnapshotAsync(null, cancellationToken);

        public Task<DashboardSnapshot?> GetSnapshotAsync(
            Guid? projectId,
            CancellationToken cancellationToken = default)
        {
            LastProjectId = projectId;
            return Task.FromResult<DashboardSnapshot?>(
                projectId == second.ProjectId ? second : first);
        }
    }

    private sealed class FailingRefreshDashboardService(DashboardSnapshot first) : IDashboardService
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _calls) == 1
                ? Task.FromResult<DashboardSnapshot?>(first)
                : Task.FromException<DashboardSnapshot?>(new InvalidOperationException("Postgres is unreachable"));
    }

    private sealed class AlwaysFailingDashboardService : IDashboardService
    {
        public int Calls { get; private set; }

        public Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromException<DashboardSnapshot?>(new InvalidOperationException("Postgres is unreachable"));
        }
    }

    private sealed class NullDashboardService : IDashboardService
    {
        public Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<DashboardSnapshot?>(null);
    }

    private sealed class GatedDashboardService(DashboardSnapshot first, DashboardSnapshot second) : IDashboardService
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        private int _active;
        private int _maxActive;

        public int Calls => Volatile.Read(ref _calls);
        public int MaxActive => Volatile.Read(ref _maxActive);

        public async Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                return first;
            }

            var active = Interlocked.Increment(ref _active);
            InterlockedMax(ref _maxActive, active);

            try
            {
                await _release.Task.WaitAsync(cancellationToken);
                return second;
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public void Release() => _release.TrySetResult();
    }

    private sealed class FixedExplanationService : ITaskFailureExplanationService
    {
        public Dictionary<Guid, TaskFailureExplanation> Items { get; } = [];

        public Task<TaskFailureExplanationLookup> GetAsync(
            Guid taskId,
            Guid projectId,
            FailureViewer viewer,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.TryGetValue(taskId, out var explanation)
                ? TaskFailureExplanationLookup.Found(explanation)
                : TaskFailureExplanationLookup.NotFound());
    }

    private sealed class FakeRunQueryService : IRunQueryService
    {
        private readonly Dictionary<Guid, RunDetail> _details = [];

        public int Calls { get; private set; }

        /// <summary>Number of upcoming reads that throw, to model a transient database blip.</summary>
        public int FailuresRemaining { get; set; }

        public FakeRunQueryService Add(RunDetail detail)
        {
            _details[detail.Id] = detail;
            return this;
        }

        public Task<RunDetail?> GetAsync(Guid runId, CancellationToken cancellationToken = default)
        {
            Calls++;

            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new InvalidOperationException("run read timed out");
            }

            return Task.FromResult(_details.TryGetValue(runId, out var detail) ? (RunDetail?)detail : null);
        }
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
            FakeJSRuntime js,
            RenderedComponent<Home> home,
            ParameterView parameters)
        {
            _provider = provider;
            _renderer = renderer;
            Js = js;
            _home = home;
            _parameters = parameters;
        }

        public Home Page => _home.Component;

        public FakeJSRuntime Js { get; }

        public string Html => _renderer.GetHtml(_home.ComponentId);

        public static async Task<HomeHost> StartAsync(
            IDashboardService dashboard,
            IRunQueryService runQuery,
            TimeSpan refreshInterval,
            ITaskIntakeService? intake = null,
            ITaskRetryService? retry = null,
            ITaskFailureExplanationService? explanations = null,
            AgentAtrium.Web.Services.IRemediationChatService? chat = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
            var js = new FakeJSRuntime();
            services.AddSingleton<IJSRuntime>(js);
            services.AddSingleton<NavigationManager>(new TestNavigationManager());
            services.AddSingleton(dashboard);
            services.AddSingleton(runQuery);
            AddBoardServices(services);
            services.AddSingleton<ITaskIntakeService>(intake ?? new StubTaskIntakeService());
            services.AddSingleton(retry ?? new NoopTaskRetryService());
            if (explanations is not null)
            {
                services.AddSingleton(explanations);
            }

            if (chat is not null)
            {
                services.AddSingleton(chat);
            }

            services.AddRazorComponents();

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["RefreshInterval"] = refreshInterval
            });

            var home = await renderer.RenderAsync<Home>(parameters);
            return new HomeHost(provider, renderer, js, home, parameters);
        }

        public Task<bool> ContainsAsync(string value) =>
            _renderer.Dispatcher.InvokeAsync(() => Html.Contains(value, StringComparison.Ordinal));

        /// <summary>Dispatches the real <c>onchange</c> handler the browser would fire for a bound input.</summary>
        public Task ChangeAsync(string testId, string value) =>
            _renderer.DispatchEventAsync(
                _home.ComponentId,
                "data-testid",
                testId,
                "onchange",
                new ChangeEventArgs { Value = value });

        /// <summary>Dispatches the real <c>oninput</c> handler the browser would fire while typing.</summary>
        public Task InputAsync(string testId, string value) =>
            _renderer.DispatchEventAsync(
                _home.ComponentId,
                "data-testid",
                testId,
                "oninput",
                new ChangeEventArgs { Value = value });

        /// <summary>Dispatches the real <c>onclick</c> handler, including a nested dialog's button.</summary>
        public async Task ClickAsync(string testId)
        {
            Task nextRender = Task.CompletedTask;

            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                nextRender = _renderer.NextRenderAsync();
                await _renderer.DispatchEventAsync(
                    _home.ComponentId,
                    "data-testid",
                    testId,
                    "onclick",
                    new MouseEventArgs());
                await Page.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task InvokeAsync(Func<Task> action)
        {
            Task nextRender = Task.CompletedTask;

            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                await action();

                // The action runs outside an event handler, so re-applying the parameters is what
                // asks the base component for the render batch after the state change.
                nextRender = _renderer.NextRenderAsync();
                await Page.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public Task InvokeAsync(Action action) => InvokeAsync(() =>
        {
            action();
            return Task.CompletedTask;
        });

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("http://localhost/", "http://localhost/");

        protected override void NavigateToCore(string uri, bool forceLoad)
        {
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var original = Interlocked.CompareExchange(ref target, value, current);
            if (original == current)
            {
                return;
            }

            current = original;
        }
    }
}
