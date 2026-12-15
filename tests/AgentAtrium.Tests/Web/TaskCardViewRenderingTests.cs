using System.Globalization;
using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The board card is the only place a run reaches the board. These tests pin the three verify
/// states and the failure reason to the persisted <see cref="TaskRunEvidence"/> record.
/// </summary>
public sealed class TaskCardViewRenderingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
    private static readonly Guid TaskId = Guid.Parse("9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d");
    private static readonly Guid RunId = Guid.Parse("1f2e3d4c-5b6a-4978-8a9b-0c1d2e3f4a5b");

    [Fact]
    public async Task VerifiedRun_RendersTheVerifiedBadgeRunMetaAndBranch()
    {
        var run = new TaskRunEvidence(
            RunId,
            RunStatus.Succeeded,
            2,
            null,
            0,
            "abcdef1234567890abcdef1234567890abcdef12",
            "atrium/live-board",
            0.42m,
            Now.AddMinutes(-10),
            Now.AddMinutes(-2));

        var html = await RenderAsync(BuildTask(run));
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"task-run-evidence\"", html);
        Assert.Contains($"data-run-id=\"{RunId}\"", html);
        Assert.Contains("data-verify=\"verified\"", html);
        Assert.Contains(">verified<", rendered);
        Assert.Contains("run 1f2e3d4c", rendered);
        Assert.Contains("#2", rendered);
        Assert.Contains("Succeeded", rendered);
        Assert.Contains("exit 0", rendered);
        Assert.Contains("$0.42", rendered);
        Assert.Contains("atrium/live-board", rendered);
        Assert.Contains("abcdef1", rendered);
        Assert.Contains("ended ", rendered);
        Assert.DoesNotContain("data-testid=\"no-run\"", html);
        Assert.DoesNotContain("data-testid=\"failure-reason\"", html);
    }

    [Fact]
    public async Task FailedVerify_RendersTheFailedBadgeExitCodeAndPersistedFailureReason()
    {
        var run = new TaskRunEvidence(
            RunId,
            RunStatus.Failed,
            2,
            "VerifyFailed",
            1,
            "0123456789abcdef0123456789abcdef01234567",
            "atrium/live-board",
            0.84m,
            Now.AddMinutes(-12),
            Now.AddMinutes(-1));

        var html = await RenderAsync(BuildTask(run));
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-verify=\"failed\"", html);
        Assert.Contains(">verify failed<", rendered);
        Assert.Contains("exit 1", rendered);
        Assert.Contains("data-testid=\"failure-reason\"", html);
        Assert.Contains(">VerifyFailed<", rendered);
        Assert.Contains("atrium/live-board", rendered);
        Assert.Contains("0123456", rendered);
        Assert.Contains("$0.84", rendered);
    }

    [Fact]
    public async Task ReviewCandidate_RendersThePersistedReviewerVerdictAndDecisionBadges()
    {
        var review = new ReviewEvidence(
            Guid.NewGuid(),
            AgentAtrium.Core.Reviews.ReviewVerdict.Reject,
            "The regression test is missing.",
            [
                new AgentAtrium.Core.Reviews.ReviewFinding(
                    "src/AgentAtrium.Web/Program.cs",
                    42,
                    AgentAtrium.Core.Reviews.ReviewFindingSeverity.Major,
                    "Add a test.")
            ],
            "Add the test.",
            null,
            null,
            "reviewer",
            "Reviewer",
            "ses_review",
            "abcdef1234567890abcdef1234567890abcdef12",
            "reviewed-change.txt | 1 +",
            Now);
        var run = new TaskRunEvidence(
            RunId,
            RunStatus.Succeeded,
            1,
            null,
            0,
            "abcdef1234567890abcdef1234567890abcdef12",
            "atrium/live-board",
            0.42m,
            Now.AddMinutes(-10),
            Now.AddMinutes(-2),
            review);

        var html = await RenderAsync(BuildTask(run));
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"review-badge\"", html);
        Assert.Contains("data-review=\"Reject\"", html);
        Assert.Contains("reviewer rejected", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("1 finding", rendered);
        Assert.DoesNotContain("data-testid=\"review-decision-badge\"", html);

        var decision = new ReviewDecisionEvidence(
            Guid.NewGuid(),
            AgentAtrium.Core.Reviews.ReviewDecisionKind.Approve,
            "human",
            null,
            AgentAtrium.Core.Reviews.ReviewVerdict.Approve,
            "The change meets the criteria.",
            "Ship it.",
            [],
            true,
            "fedcba9876543210fedcba9876543210fedcba98",
            "dev",
            true,
            true,
            null,
            Now);
        var decidedRun = run with { Decision = decision };
        var decidedHtml = await RenderAsync(BuildTask(decidedRun));
        var decidedRendered = WebUtility.HtmlDecode(decidedHtml);

        Assert.Contains("data-testid=\"review-decision-badge\"", decidedHtml);
        Assert.Contains("data-decision=\"Approve\"", decidedHtml);
        Assert.Contains("approved by human", decidedRendered, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("reviewer rejected", decidedRendered, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-testid=\"review-badge\"", decidedHtml);
    }

    [Fact]
    public async Task RunWithoutVerifyEvidence_RendersNoVerifyInsteadOfAPass()
    {
        var run = new TaskRunEvidence(
            RunId,
            RunStatus.Running,
            1,
            null,
            null,
            null,
            null,
            0m,
            Now.AddMinutes(-1),
            null);

        var html = await RenderAsync(BuildTask(run));
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-verify=\"none\"", html);
        Assert.Contains(">no verify<", rendered);
        Assert.Contains("exit —", rendered);
        Assert.Contains("started ", rendered);
        Assert.DoesNotContain(">verified<", rendered);
        Assert.DoesNotContain(">verify failed<", rendered);
    }

    [Fact]
    public async Task TaskWithoutARun_RendersNoRunAndNoFabricatedEvidence()
    {
        var html = await RenderAsync(BuildTask(latestRun: null));
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"no-run\"", html);
        Assert.Contains("No run yet", rendered);
        Assert.DoesNotContain("data-testid=\"task-run-evidence\"", html);
        Assert.DoesNotContain("data-verify=", html);
        Assert.DoesNotContain("data-testid=\"failure-reason\"", html);
        Assert.DoesNotContain("data-run-id=", html);
    }

    [Fact]
    public async Task Priority_RendersTheNumericValueNotTheRazorExpressionText()
    {
        var html = await RenderAsync(BuildTask(null));
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains(">P1<", rendered);
        Assert.DoesNotContain("P@Task.Priority", rendered);
    }

    [Fact]
    public async Task GoalAndChildCards_RenderTheFeatureLink()
    {
        var goal = BuildTask(null) with { ChildTaskCount = 3, ChildTasksDone = 1 };
        var goalHtml = WebUtility.HtmlDecode(await RenderAsync(goal));
        Assert.Contains("data-testid=\"task-goal-badge\"", goalHtml);
        Assert.Contains("Goal · 1/3 done", goalHtml);

        var child = BuildTask(null) with
        {
            ParentTaskId = TaskId,
            ParentTitle = "Vrchní menu"
        };
        var childHtml = WebUtility.HtmlDecode(await RenderAsync(child));
        Assert.Contains("data-testid=\"task-parent-badge\"", childHtml);
        Assert.Contains("From goal · Vrchní menu", childHtml);
    }

    [Fact]
    public async Task RowView_ShowsTheStatusAndTheFeatureLink()
    {
        var goal = BuildTask(null) with { ChildTaskCount = 2, ChildTasksDone = 1 };
        var goalHtml = WebUtility.HtmlDecode(await RenderRowAsync(goal));
        Assert.Contains("data-testid=\"row-goal-badge\"", goalHtml);
        Assert.Contains("Goal 1/2", goalHtml);
        Assert.Contains("data-task-status=\"Running\"", goalHtml);
        Assert.Contains("data-display-status=\"Running\"", goalHtml);
        Assert.Contains(">Working<", goalHtml);

        var child = BuildTask(null) with { ParentTaskId = TaskId, ParentTitle = "Vrchní menu" };
        var childHtml = WebUtility.HtmlDecode(await RenderRowAsync(child));
        Assert.Contains("data-testid=\"row-parent-badge\"", childHtml);
        Assert.Contains("From goal · Vrchní menu", childHtml);
    }

    [Fact]
    public async Task RowView_RendersThePersistedBudgetStopBadge()
    {
        var task = BuildTask(null) with
        {
            Status = WorkItemStatus.Blocked,
            StopReason = TaskStopReason.BudgetExhausted,
            StopDetail = "The task budget of $2.00 is exhausted: $2.00 spent by terminal runs."
        };

        var html = await RenderRowAsync(task);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"task-stop-badge\"", html);
        Assert.Contains("data-stop-reason=\"BudgetExhausted\"", html);
        Assert.Contains(">Budget exhausted<", rendered);
        Assert.Contains("The task budget of $2.00 is exhausted", rendered);
        Assert.Contains(">Blocked<", rendered);
    }

    [Fact]
    public async Task BlockedTask_RendersThePersistedBudgetStopReasonAndDetail()
    {
        const string detail = "The task budget of $2.00 is exhausted: $2.00 spent by terminal runs.";
        var task = BuildTask(null) with
        {
            Status = WorkItemStatus.Blocked,
            StopReason = TaskStopReason.BudgetExhausted,
            StopDetail = detail
        };

        var html = await RenderAsync(task);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"task-stop-badge\"", html);
        Assert.Contains("data-stop-reason=\"BudgetExhausted\"", html);
        Assert.Contains("blocked · budget exhausted", rendered);
        Assert.Contains("data-testid=\"task-stop-detail\"", html);
        Assert.Contains($"data-stop-detail=\"{detail}\"", html);
        // The persisted supervisor prose stays diagnostic data; the visible sentence is the
        // catalog copy so the board does not leak English into a Czech UI.
        Assert.Contains("This task is blocked for the persisted reason.", rendered);
        Assert.Contains("text-[#fca5a5]", html);
    }

    [Fact]
    public async Task BlockedTask_CzechCulture_RendersTheCatalogSummaryAndKeepsTheDiagnostic()
    {
        const string detail = "Attempt 3 of 3 ended Failed (OpenCodeFailed); the task is blocked and needs a human.";
        var task = BuildTask(null) with
        {
            Status = WorkItemStatus.Blocked,
            StopReason = TaskStopReason.InfrastructureFailed,
            StopDetail = detail
        };

        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        string html;
        try
        {
            var czech = CultureInfo.GetCultureInfo("cs");
            CultureInfo.CurrentCulture = czech;
            CultureInfo.CurrentUICulture = czech;
            html = await RenderRowAsync(task);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }

        var rendered = WebUtility.HtmlDecode(html);
        Assert.Contains("Úkol je blokován z uloženého důvodu.", rendered);
        Assert.Contains("data-testid=\"task-stop-reason\"", html);
        Assert.Contains($"data-stop-detail=\"{detail}\"", html);
    }

    [Fact]
    public async Task RowView_HighInfrastructureRetries_SeparatesAgentAttemptsInfrastructureRetriesAndTotalRuns()
    {
        var run = new TaskRunEvidence(
            RunId,
            RunStatus.Failed,
            15,
            "VerifyFailed",
            1,
            null,
            "atrium/live-board",
            0.84m,
            Now.AddMinutes(-10),
            Now.AddMinutes(-2));
        var task = BuildTask(run) with
        {
            Attempts = 15,
            AgentAttempts = 2,
            MaxAttempts = 5,
            InfrastructureAttempts = 3
        };

        var html = await RenderRowAsync(task);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"task-attempts\"", html);
        Assert.Contains("data-attempts=\"15\"", html);
        Assert.Contains("data-agent-attempts=\"2\"", html);
        Assert.Contains("data-max-attempts=\"5\"", html);
        Assert.Contains("data-infrastructure-attempts=\"3\"", html);
        Assert.Contains("data-testid=\"task-agent-attempts\"", html);
        Assert.Contains("data-testid=\"task-infra-retries\"", html);
        Assert.Contains("data-testid=\"task-total-runs\"", html);
        Assert.Contains("class=\"flex flex-wrap items-center gap-x-2 gap-y-0.5 font-mono text-[10px] text-[#94a3b8] mt-1\"", html);
        Assert.Contains("Agent attempt 2/5", rendered);
        Assert.Contains("3 infra retries", rendered);
        Assert.Contains("15 total runs", rendered);
        Assert.Contains("run #15", rendered);
        Assert.Contains("verify failed", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Attempt #15", rendered);
        // Rendering only projects the snapshot; the persisted-shaped counters stay intact.
        Assert.Equal(15, task.Attempts);
        Assert.Equal(2, task.AgentAttempts);
        Assert.Equal(5, task.MaxAttempts);
        Assert.Equal(3, task.InfrastructureAttempts);
    }

    [Fact]
    public async Task CardView_HighInfrastructureRetries_SeparatesAgentAttemptsInfrastructureRetriesAndTotalRuns()
    {
        var run = new TaskRunEvidence(
            RunId,
            RunStatus.Failed,
            15,
            "VerifyFailed",
            1,
            null,
            "atrium/live-board",
            0.84m,
            Now.AddMinutes(-10),
            Now.AddMinutes(-2));
        var task = BuildTask(run) with
        {
            Attempts = 15,
            AgentAttempts = 2,
            MaxAttempts = 5,
            InfrastructureAttempts = 3
        };

        var html = await RenderAsync(task);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"task-attempts\"", html);
        Assert.Contains("data-agent-attempts=\"2\"", html);
        Assert.Contains("data-max-attempts=\"5\"", html);
        Assert.Contains("data-infrastructure-attempts=\"3\"", html);
        Assert.Contains("data-testid=\"task-agent-attempts\"", html);
        Assert.Contains("data-testid=\"task-infra-retries\"", html);
        Assert.Contains("data-testid=\"task-total-runs\"", html);
        Assert.Contains("class=\"flex flex-wrap items-center gap-x-2 gap-y-0.5 font-mono text-[10px] text-[#94a3b8] mt-2\"", html);
        Assert.Contains("Agent attempt 2/5", rendered);
        Assert.Contains("3 infra retries", rendered);
        Assert.Contains("15 total runs", rendered);
        Assert.Contains("run #15", rendered);
        Assert.DoesNotContain("Attempt #15", rendered);
    }

    private static async Task<string> RenderRowAsync(TaskCard task)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddRazorComponents();

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Task"] = task
            });
            var output = await renderer.RenderComponentAsync<TaskRowView>(parameters);
            return output.ToHtmlString();
        });
    }

    private static TaskCard BuildTask(TaskRunEvidence? latestRun) => new(
        TaskId,
        "Wire the live board",
        "Programmer",
        WorkItemStatus.Running,
        1,
        latestRun is null ? null : "Milo",
        latestRun is null ? null : "MI",
        latestRun is null ? null : "#67e8f9",
        Now.AddMinutes(-30),
        "Persisted task description",
        Now.AddHours(-2),
        latestRun);

    private static async Task<string> RenderAsync(TaskCard task)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddRazorComponents();

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Task"] = task
            });
            var output = await renderer.RenderComponentAsync<TaskCardView>(parameters);
            return output.ToHtmlString();
        });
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
}
