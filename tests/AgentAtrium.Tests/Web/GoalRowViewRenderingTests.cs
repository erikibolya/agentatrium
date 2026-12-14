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

/// <summary>A goal is one board row; its delegated steps appear only when the row is expanded.</summary>
public sealed class GoalRowViewRenderingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
    private static readonly Guid GoalId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid ChildA = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private static readonly Guid ChildB = Guid.Parse("cccccccc-cccc-4ccc-8ccc-cccccccccccc");

    [Fact]
    public async Task CollapsedGoal_HidesTheStepsAndShowsThePersistedOpenStatus()
    {
        var html = WebUtility.HtmlDecode(await RenderAsync(expanded: false));

        Assert.Contains("Vrchní menu", html);
        Assert.Contains("data-testid=\"row-goal-badge\"", html);
        Assert.Contains("Goal 1/2", html);
        Assert.Contains("data-display-status=\"Backlog\"", html);
        Assert.Contains("data-testid=\"goal-toggle\"", html);
        Assert.Contains("aria-expanded=\"false\"", html);
        Assert.DoesNotContain("data-testid=\"goal-steps\"", html);
        Assert.DoesNotContain("Unify the top menu", html);
        Assert.DoesNotContain("Prove the menu", html);
    }

    [Fact]
    public async Task ExpandedGoal_ShowsEveryStepWithItsOwnStatus()
    {
        var html = WebUtility.HtmlDecode(await RenderAsync(expanded: true));

        Assert.Contains("data-testid=\"goal-steps\"", html);
        Assert.Contains("Unify the top menu", html);
        Assert.Contains("Prove the menu", html);
        Assert.Contains("data-task-status=\"Running\"", html);
        Assert.Contains("data-task-status=\"Ready\"", html);
        Assert.Contains("aria-expanded=\"true\"", html);
    }

    [Fact]
    public async Task CollapsedGoal_WithARunningChild_ShowsTheWorkingBadgeNextToTheGoalPill()
    {
        var html = WebUtility.HtmlDecode(await RenderAsync(expanded: false));

        Assert.Contains("data-testid=\"row-goal-active-badge\"", html);
        Assert.Contains("Working · 1 step", html);
        Assert.Contains("1 of 2 steps is being worked on", html);
        Assert.Contains("animate-pulse", html);
        Assert.DoesNotContain("Working · 1 steps", html);

        // The badge sits right after the existing Goal x/y pill, the row stays collapsed and
        // the goal row shows its persisted Backlog status instead of a UI-derived label.
        Assert.True(
            html.IndexOf("data-testid=\"row-goal-badge\"", StringComparison.Ordinal) <
            html.IndexOf("data-testid=\"row-goal-active-badge\"", StringComparison.Ordinal));
        Assert.Contains("Goal 1/2", html);
        Assert.Contains("data-display-status=\"Backlog\"", html);
        Assert.DoesNotContain("data-testid=\"goal-steps\"", html);
    }

    [Fact]
    public async Task CollapsedGoal_WithoutARunningChild_HidesTheWorkingBadge()
    {
        var html = WebUtility.HtmlDecode(await RenderAsync(expanded: false, withRunningChild: false));

        Assert.Contains("data-testid=\"row-goal-badge\"", html);
        Assert.DoesNotContain("data-testid=\"row-goal-active-badge\"", html);
        Assert.DoesNotContain("Working ·", html);
    }

    [Fact]
    public async Task ExpandedGoal_WhenTheGoalIsDone_KeepsTheGoalAndDoneStepsReadOnly()
    {
        var html = WebUtility.HtmlDecode(await RenderAsync(
            expanded: true,
            editable: true,
            goalStatus: WorkItemStatus.Done,
            allDone: true));

        // A completed goal and its Done steps are terminal, so UpdatePriorityAsync would reject a
        // write and the row renders no editable priority control.
        Assert.Equal(0, Count(html, "data-testid=\"task-priority-control\""));
        Assert.Equal(3, Count(html, "data-testid=\"priority-readonly\""));
        Assert.Contains("data-testid=\"goal-toggle\"", html);
        Assert.Contains("Goal 2/2", html);
        Assert.Contains("data-display-status=\"Done\"", html);
    }

    private static int Count(string html, string value) =>
        html.Split(value, StringSplitOptions.None).Length - 1;

    private static async Task<string> RenderAsync(
        bool expanded,
        bool withRunningChild = true,
        bool editable = false,
        WorkItemStatus goalStatus = WorkItemStatus.Backlog,
        bool allDone = false)
    {
        var childStatuses = allDone
            ? new[] { WorkItemStatus.Done, WorkItemStatus.Done }
            : withRunningChild
                ? new[] { WorkItemStatus.Running, WorkItemStatus.Ready }
                : [WorkItemStatus.Ready, WorkItemStatus.Done];
        var goal = new TaskCard(
            GoalId,
            "Vrchní menu",
            "Orchestrator",
            goalStatus,
            2,
            null,
            null,
            null,
            Now.AddMinutes(-5),
            "Make the top menu stable.",
            Now.AddHours(-1),
            LatestRun: null,
            ChildTaskCount: 2,
            ChildTasksDone: allDone ? 2 : 1,
            ChildTasksRunning: allDone ? 0 : withRunningChild ? 1 : 0);
        var children = new[]
        {
            new TaskCard(
                ChildA,
                "Unify the top menu",
                "Programmer",
                childStatuses[0],
                2,
                "Milo",
                "MI",
                "#a3e635",
                Now.AddMinutes(-2),
                "Implement the header.",
                Now.AddMinutes(-4),
                LatestRun: null,
                ParentTaskId: GoalId,
                ParentTitle: "Vrchní menu"),
            new TaskCard(
                ChildB,
                "Prove the menu",
                "QA",
                childStatuses[1],
                3,
                null,
                null,
                null,
                null,
                "Verify the menu.",
                Now.AddMinutes(-3),
                LatestRun: null,
                ParentTaskId: GoalId,
                ParentTitle: "Vrchní menu")
        };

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
                ["Goal"] = goal,
                ["Children"] = children,
                ["Expanded"] = expanded,
                ["PriorityEditableFor"] = editable
                    ? (Func<TaskCard, bool>)(candidate =>
                        candidate.Status is not WorkItemStatus.Done and not WorkItemStatus.Cancelled)
                    : (Func<TaskCard, bool>)(_ => false)
            });
            var output = await renderer.RenderComponentAsync<GoalRowView>(parameters);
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
