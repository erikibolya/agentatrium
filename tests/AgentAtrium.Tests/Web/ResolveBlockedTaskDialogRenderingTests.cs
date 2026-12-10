#pragma warning disable BL0006 // The renderer test utility walks the render tree directly.
using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The resolve dialog is a human decision surface. It shows the task context, what the supervisor
/// already tried, only the remaining human actions, and keeps the raw diagnostics collapsed.
/// Automatic repair is deliberately not an option.
/// </summary>
public sealed class ResolveBlockedTaskDialogRenderingTests
{
    private static readonly Guid ProjectId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid TaskId = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private static readonly Guid RunId = Guid.Parse("cccccccc-cccc-4ccc-8ccc-cccccccccccc");
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Dialog_MergeFailure_ShowsContextTheAutomaticHistoryAndRemainingHumanActions()
    {
        var description = "Keep the parser fix and the new null guard. " + new string('d', 300);
        var acceptance = "The parser test passes and the null guard stays. " + new string('a', 220);
        var task = BuildTask(description, acceptance);
        var explanation = Explanation(
            FailureClassification.Branch,
            "merge_failed",
            "The approved branch could not be merged into dev.",
            TaskStopReason.ReviewMergeFailed,
            ReviewVerdict.Approve);
        await using var host = await DialogHost.StartAsync(task, explanation);

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"resolve-dialog\"", html);
        Assert.Contains("Resolve blocked task", rendered);
        Assert.Contains("Merge the parser fix", rendered);

        // Context is enough for a senior developer who does not remember the task.
        Assert.Contains("data-testid=\"resolve-context\"", html);
        Assert.Contains("Programmer", rendered);
        Assert.Contains("Milo", rendered);
        Assert.Contains("agent attempts 3 / 3", rendered);
        // The full technical instructions are available, but collapsed; the plain goal is visible.
        Assert.Contains(description, rendered);
        Assert.Contains(acceptance, rendered);
        Assert.Contains("data-testid=\"resolve-task-instructions\"", html);
        Assert.Contains("data-testid=\"resolve-task-goal\"", html);
        Assert.Contains("Merge the parser fix", rendered);
        Assert.Contains("Failed · attempt 3", rendered);
        Assert.Contains("reviewer approved", rendered);
        Assert.Contains("dev", rendered);
        Assert.Contains("atrium/blocked-verify", rendered);

        // The dialog explains what the supervisor tried and why it stopped, without paths.
        Assert.Contains("data-testid=\"resolve-what-happened\"", html);
        Assert.Contains("The task was: Merge the parser fix.", rendered);
        Assert.Contains("tried 3 of 3 times", rendered);
        Assert.Contains("merging into 'dev' did not produce a passing build", rendered);
        // A worktree path may exist only inside the collapsed technical details.
        var technicalIndex = html.IndexOf("resolve-technical-details", StringComparison.Ordinal);
        Assert.True(technicalIndex > 0);
        Assert.DoesNotContain(@"D:\worktrees\blocked", html[..technicalIndex]);

        // Only the remaining human actions: no manual automatic repair.
        Assert.Contains("data-testid=\"resolve-option-retry-with-guidance\"", html);
        Assert.Contains("Retry with my instructions", rendered);
        Assert.Contains("data-testid=\"resolve-option-cancel\"", html);
        Assert.Contains("Cancel this task", rendered);
        Assert.DoesNotContain("resolve-option-auto-repair", html);
        Assert.DoesNotContain("Let the orchestrator repair it", rendered);
        Assert.DoesNotContain("data-testid=\"resolve-option-retry\"", html);
        Assert.Contains("data-testid=\"resolve-option-recommended\"", html);

        // The raw wall is behind one collapsed technical details element.
        Assert.Contains("data-testid=\"resolve-technical-details\"", html);
        Assert.Contains("data-testid=\"failure-raw-diagnostics\"", html);
        Assert.DoesNotContain("<details open", html);
        Assert.True(
            html.IndexOf("resolve-technical-details", StringComparison.Ordinal) <
            html.IndexOf("failure-raw-diagnostics", StringComparison.Ordinal));

        // The chat is a secondary, collapsed area below the technical details.
        Assert.Contains("data-testid=\"resolve-discuss\"", html);
        Assert.Contains("Discuss this task", rendered);
        Assert.True(
            html.IndexOf("resolve-technical-details", StringComparison.Ordinal) <
            html.IndexOf("resolve-discuss", StringComparison.Ordinal));
    }

    [Fact]

    public async Task Dialog_WorktreeFailure_ExplainsTheBranchMismatchWithoutPaths()
    {
        const string stopDetail =
            "Attempt 5 of 4 ended Failed (WorktreeFailed); Worktree path 'D:\\worktrees\\blocked' " +
            "is on branch 'feat/integration-remediation-v4', not 'atrium/01a25a5f'. (DuplicatePath)";
        var explanation = Explanation(
            FailureClassification.Branch,
            "worktree_failed",
            "The run worktree could not be created or reused.",
            TaskStopReason.WorktreeFailed,
            verdict: null,
            stopDetail: stopDetail);
        await using var host = await DialogHost.StartAsync(
            BuildTask() with { StopReason = TaskStopReason.WorktreeFailed, StopDetail = stopDetail },
            explanation);

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);
        var technicalIndex = html.IndexOf("resolve-technical-details", StringComparison.Ordinal);

        Assert.Contains("data-testid=\"resolve-what-happened-narrative\"", html);
        Assert.Contains("feat/integration-remediation-v4", rendered);
        Assert.Contains("atrium/01a25a5f", rendered);
        Assert.Contains("will not reuse", rendered);
        Assert.True(technicalIndex > 0);
        // The generic classification sentence and the path may survive only inside the collapsed
        // technical details; the visible narrative must be specific and path-free.
        Assert.DoesNotContain("The run worktree could not be created or reused", html[..technicalIndex]);
        Assert.DoesNotContain(@"D:\worktrees\blocked", html[..technicalIndex]);
    }

    [Fact]
    public async Task Dialog_SplitByReviewerFeedback_ShowsTheSignatureRepeatCountAndChildren()
    {
        var split = new FailureSplitEvidence(
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            2,
            Guid.Parse("dddddddd-dddd-4ddd-8ddd-dddddddddddd"),
            "Split: Keep the parser guard",
            WorkItemStatus.Ready,
            [new FailureSplitChild(Guid.Parse("eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee"), "Add the parser null guard", WorkItemStatus.Ready)],
            ReviewFeedbackPolicy.ReasonSameSignature);
        var explanation = Explanation(
            FailureClassification.Review,
            "review_feedback_split",
            "The reviewer kept returning the same feedback, so the task was split into smaller child work.",
            TaskStopReason.ReviewFeedbackSplit,
            ReviewVerdict.Reject,
            split: split,
            feedbackSignature: split.Signature,
            feedbackRepeat: 2,
            feedbackDistinct: 1,
            reviewerFeedback: "Add the missing null guard in the parser.");
        await using var host = await DialogHost.StartAsync(BuildTask(), explanation);

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"resolve-review-feedback\"", html);
        Assert.Contains("data-testid=\"resolve-review-feedback-signature\"", html);
        Assert.Contains("0123456789ab", rendered);
        Assert.Contains("repeated 2×", rendered);
        Assert.Contains("data-testid=\"resolve-split\"", html);
        Assert.Contains("Add the missing null guard in the parser.", rendered);
        Assert.Contains("Split: Keep the parser guard", rendered);
        Assert.Contains("Add the parser null guard", rendered);
        Assert.Contains("atrium/blocked-verify", rendered);
        Assert.Contains("the reviewer repeated the same feedback", rendered);
        Assert.DoesNotContain("resolve-option-auto-repair", html);
        Assert.DoesNotContain("Let the orchestrator repair it", rendered);

    }

    [Theory]
    [InlineData(FailureClassification.Configuration, "configuration", "I fixed the configuration - retry", false)]
    [InlineData(FailureClassification.Budget, "budget", "I raised the budget - retry", false)]
    [InlineData(FailureClassification.Infrastructure, "infrastructure", "Retry", false)]
    [InlineData(FailureClassification.Review, "review_rejected", "Retry with instructions for the reviewer's findings", true)]
    [InlineData(FailureClassification.Code, "verify_failed", "Retry with my instructions", true)]
    public async Task Dialog_OptionsMatchTheFailureClassification(
        FailureClassification classification,
        string cause,
        string expectedTitle,
        bool expectsGuidanceOption)
    {
        var explanation = Explanation(
            classification,
            cause,
            "A plain summary.",
            TaskStopReason.VerifyFailed,
            classification == FailureClassification.Review ? ReviewVerdict.Reject : null);
        await using var host = await DialogHost.StartAsync(BuildTask(), explanation);

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains(expectedTitle, rendered);
        Assert.Contains("data-testid=\"resolve-option-cancel\"", html);
        Assert.DoesNotContain("resolve-option-auto-repair", html);

        if (expectsGuidanceOption)
        {
            Assert.Contains("data-testid=\"resolve-option-retry-with-guidance\"", html);
            Assert.DoesNotContain("data-testid=\"resolve-option-retry\"", html);
        }
        else
        {
            Assert.Contains("data-testid=\"resolve-option-retry\"", html);
            Assert.DoesNotContain("data-testid=\"resolve-option-retry-with-guidance\"", html);
        }
    }

    [Fact]
    public async Task Dialog_WithoutExplanation_UsesTheHonestFallbackAndGenericHumanOptions()
    {
        await using var host = await DialogHost.StartAsync(
            BuildTask(description: null, acceptance: null),
            explanation: null);

        var html = host.Html;
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"resolve-no-explanation\"", html);
        Assert.Contains("No detailed run evidence was recorded", rendered);
        Assert.Contains("No description was recorded", rendered);
        Assert.Contains("No acceptance criteria were recorded", rendered);
        Assert.Contains("data-testid=\"resolve-option-retry-with-guidance\"", html);
        Assert.Contains("data-testid=\"resolve-option-retry\"", html);
        Assert.Contains("data-testid=\"resolve-option-cancel\"", html);
        Assert.DoesNotContain("resolve-option-auto-repair", html);
        Assert.DoesNotContain("<details open", html);
    }

    [Fact]
    public async Task Dialog_SelectingAnOption_OnlyTheSelectedResolutionIsSent()
    {
        var explanation = Explanation(
            FailureClassification.Code,
            "verify_failed",
            "The run failed its verify command.",
            TaskStopReason.VerifyFailed,
            verdict: null);
        await using var host = await DialogHost.StartAsync(BuildTask(), explanation);

        // Selecting the non-default cancel option changes the confirm label and sends Cancel.
        await host.ClickAsync("resolve-option-cancel");
        Assert.Contains(">Cancel task<", WebUtility.HtmlDecode(host.Html));

        await host.ClickAsync("resolve-dialog-confirm");

        var request = Assert.Single(host.Requests);
        Assert.Equal(TaskResolutionKind.Cancel, request.Kind);
        Assert.Null(request.Guidance);
    }

    [Fact]
    public async Task Dialog_CustomGuidance_IsSentWithTheRetry()
    {
        var explanation = Explanation(
            FailureClassification.Code,
            "verify_failed",
            "The run failed its verify command.",
            TaskStopReason.VerifyFailed,
            verdict: null);
        await using var host = await DialogHost.StartAsync(BuildTask(), explanation);

        await host.ClickAsync("resolve-option-retry-with-guidance");
        Assert.Contains("data-selected=\"true\"", host.Html);
        await host.ChangeAsync("resolve-guidance", "Fix the parser test and keep the null check.");
        await host.ClickAsync("resolve-dialog-confirm");

        var request = Assert.Single(host.Requests);
        Assert.Equal(TaskResolutionKind.RetryWithGuidance, request.Kind);
        Assert.Equal("Fix the parser test and keep the null check.", request.Guidance);
    }

    private static TaskCard BuildTask(
        string? description = "Keep the parser fix and the new null guard.",
        string? acceptance = "The parser test passes and the null guard stays.") =>
        new(
            TaskId,
            "Merge the parser fix",
            "Programmer",
            WorkItemStatus.Blocked,
            1,
            "Milo",
            "MI",
            "#67e8f9",
            Now.AddMinutes(-30),
            description,
            Now.AddHours(-2),
            LatestRun: null,
            StopReason: TaskStopReason.VerifyFailed,
            StopDetail: "Attempt 3 of 3 ended Failed (VerifyFailed).",
            AgentAttempts: 3,
            MaxAttempts: 3,
            AcceptanceCriteria: acceptance);

    private static TaskFailureExplanation Explanation(
        FailureClassification classification,
        string cause,
        string summary,
        TaskStopReason stopReason,
        ReviewVerdict? verdict,
        int agentAttempts = 3,
        int maxAttempts = 3,
        int infrastructureAttempts = 0,

        string? stopDetail = null,
        FailureSplitEvidence? split = null,
        string? feedbackSignature = null,
        int? feedbackRepeat = null,
        int? feedbackDistinct = null,
        string? reviewerFeedback = "Reviewer feedback")

    {
        var review = verdict is { } value
            ? new FailureReviewEvidence(value, "Review summary", reviewerFeedback, [], "Nova", null, null)
            : null;
        var run = new FailureLatestRunEvidence(
            RunId,
            RunStatus.Failed,
            "VerifyFailed",
            3,
            "Milo",
            "worker-1",
            "dotnet test AgentAtrium.slnx",
            1,
            "Passed! - Failed: 0",
            "Failed! - Failed: 1",
            4321,
            "atrium/blocked-verify",
            @"D:\worktrees\blocked",
            "0123456789abcdef0123456789abcdef01234567",
            0.84m,
            18400,
            Now.AddMinutes(-12),
            Now.AddMinutes(-2),
            Review: review,
            DecisionFeedbackSignature: feedbackSignature,
            DecisionFeedbackRepeat: feedbackRepeat,
            DecisionFeedbackDistinct: feedbackDistinct,
            SplitGoalTaskId: split?.GoalTaskId,
            SplitReason: split?.Reason);

        return new TaskFailureExplanation(
            TaskId,
            ProjectId,
            "Merge the parser fix",
            WorkItemStatus.Blocked,
            stopReason,
            stopDetail ?? "Attempt 3 of 3 ended Failed (VerifyFailed); the task is blocked.",
            classification,
            classification.ToString(),
            cause,
            summary,
            ["Bounded evidence"],
            [],
            run,
            new FailureBudgetEvidence(
                null,
                25m,
                null,
                agentAttempts,
                maxAttempts,
                infrastructureAttempts,
                run.CostUsd,
                1.2m,
                null,
                null),
            new FailureBranchEvidence("dev", "atrium/blocked-verify", @"D:\worktrees\blocked", FailureBranchState.None, null),
            [],
            Now,
            split);
    }

    private sealed class DialogHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly RenderedComponent<ResolveBlockedTaskDialog> _dialog;

        private DialogHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            FakeJSRuntime js,
            RenderedComponent<ResolveBlockedTaskDialog> dialog,
            List<TaskResolutionRequest> requests)
        {
            _provider = provider;
            _renderer = renderer;
            Js = js;
            _dialog = dialog;
            Requests = requests;
        }

        public FakeJSRuntime Js { get; }

        public List<TaskResolutionRequest> Requests { get; }

        public string Html => _renderer.GetHtml(_dialog.ComponentId);

        public static async Task<DialogHost> StartAsync(
            TaskCard task,
            TaskFailureExplanation? explanation)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>(
                new TestWebHostEnvironment());
            var js = new FakeJSRuntime();
            services.AddSingleton<IJSRuntime>(js);
            services.AddSingleton<IRemediationChatService>(new StubRemediationChatService());
            services.AddSingleton<IFailureViewerAccess, LocalAdminFailureViewerAccess>();
            services.AddRazorComponents();

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var requests = new List<TaskResolutionRequest>();
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Task"] = task,
                ["ProjectId"] = ProjectId,
                ["DefaultBranch"] = "dev",
                ["Explanation"] = explanation,
                ["Busy"] = false,
                ["Error"] = null,
                ["OnResolve"] = EventCallback.Factory.Create<TaskResolutionRequest>(
                    new object(),
                    request => requests.Add(request)),
                ["OnClose"] = EventCallback.Factory.Create(
                    new object(),
                    () => { })
            });

            var dialog = await renderer.RenderAsync<ResolveBlockedTaskDialog>(parameters);
            return new DialogHost(provider, renderer, js, dialog, requests);
        }

        public Task ChangeAsync(string testId, string value) =>
            _renderer.DispatchEventAsync(
                _dialog.ComponentId,
                "data-testid",
                testId,
                "onchange",
                new ChangeEventArgs { Value = value });

        public async Task ClickAsync(string testId)
        {
            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                var nextRender = _renderer.NextRenderAsync();
                await _renderer.ClickAsync(_dialog.ComponentId, testId);
                await nextRender.WaitAsync(TimeSpan.FromSeconds(5));
            });
        }

        public ValueTask DisposeAsync()
        {
            _provider.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
