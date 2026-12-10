using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The compact temporary-capacity badge board and office share. The tests drive the rendered
/// buttons, not the component methods, and assert the visible countdown, task-set progress and the
/// destructive confirmation.
/// </summary>
public sealed class TemporaryBoostBadgeRenderingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Badge_RendersDurationCountdownAndRoleAndRequiresStopConfirmation()
    {
        var stopped = 0;
        var summary = new TemporaryBoostSummary(
            Guid.NewGuid(),
            TemporaryBoostMode.Duration,
            GrantedAgents: 2,
            ExpiresAt: Now.AddMinutes(30),
            RemainingTaskSetTasks: null,
            Warning: null);

        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var view = await renderer.RenderAsync<ActiveBoostBadge>(Parameters(
            summary,
            canManage: true,
            onStop: () => stopped++));

        var html = renderer.GetHtml(view.ComponentId);
        Assert.Contains("data-testid=\"board-active-boost-badge\"", html);
        Assert.Contains("data-active-boost-count=\"1\"", html);
        Assert.Contains("data-active-boost-agents=\"2\"", html);
        Assert.Contains("Temporary", html);
        Assert.Contains("2 externalist(s) active", html);
        Assert.Contains("Duration", html);
        Assert.Contains("data-remaining-minutes=\"30\"", html);
        Assert.Contains("Ends in 30 min", html);
        Assert.Contains("2 externalist(s)", html);
        Assert.Contains("data-testid=\"board-active-boost-manage\"", html);
        Assert.Contains("data-testid=\"board-active-boost-stop\"", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            view.ComponentId,
            "data-testid",
            "board-active-boost-stop",
            "onclick",
            new MouseEventArgs()));

        var confirmHtml = renderer.GetHtml(view.ComponentId);
        Assert.Contains("data-testid=\"board-active-boost-stop-prompt\"", confirmHtml);
        Assert.Contains("permanent roster stays unchanged", confirmHtml);
        Assert.Equal(0, stopped);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            view.ComponentId,
            "data-testid",
            "board-active-boost-confirm-stop",
            "onclick",
            new MouseEventArgs()));

        Assert.Equal(1, stopped);
        Assert.DoesNotContain("data-testid=\"board-active-boost-stop-prompt\"", renderer.GetHtml(view.ComponentId));
    }

    [Fact]
    public async Task Badge_TaskSetShowsCompletedProgressAndRemainingCount()
    {
        var summary = new TemporaryBoostSummary(
            Guid.NewGuid(),
            TemporaryBoostMode.TaskSet,
            GrantedAgents: 2,
            ExpiresAt: null,
            RemainingTaskSetTasks: 1,
            Warning: null,
            TaskSetSize: 4);

        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var view = await renderer.RenderAsync<ActiveBoostBadge>(Parameters(summary, canManage: true));

        var html = renderer.GetHtml(view.ComponentId);
        Assert.Contains("data-boost-mode=\"TaskSet\"", html);
        Assert.Contains("data-task-set-size=\"4\"", html);
        Assert.Contains("data-task-set-remaining=\"1\"", html);
        Assert.Contains("3 of 4 task(s) done · 1 left", html);
        Assert.Contains("data-testid=\"board-active-boost-progress\"", html);
        Assert.Contains("aria-valuenow=\"3\"", html);
        Assert.Contains("aria-valuemax=\"4\"", html);
        Assert.Contains("width: 75%", html);
        Assert.Contains("Ends when the task set is terminal", html);
    }

    [Fact]
    public async Task Badge_NonManager_SeesNoManageOrStopControls()
    {
        var summary = new TemporaryBoostSummary(
            Guid.NewGuid(),
            TemporaryBoostMode.Duration,
            GrantedAgents: 1,
            ExpiresAt: Now.AddMinutes(15),
            RemainingTaskSetTasks: null,
            Warning: null);

        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var view = await renderer.RenderAsync<ActiveBoostBadge>(Parameters(summary, canManage: false));

        var html = renderer.GetHtml(view.ComponentId);
        Assert.Contains("data-testid=\"board-active-boost-badge\"", html);
        Assert.DoesNotContain("board-active-boost-manage", html);
        Assert.DoesNotContain("board-active-boost-stop", html);
        Assert.DoesNotContain("Confirm stop", html);
    }

    [Fact]
    public async Task Badge_KeepRunningCancelsTheConfirmationWithoutStopping()
    {
        var stopped = 0;
        var summary = new TemporaryBoostSummary(
            Guid.NewGuid(),
            TemporaryBoostMode.Duration,
            GrantedAgents: 1,
            ExpiresAt: Now.AddMinutes(15),
            RemainingTaskSetTasks: null,
            Warning: null);

        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var view = await renderer.RenderAsync<ActiveBoostBadge>(Parameters(
            summary,
            canManage: true,
            onStop: () => stopped++));

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            view.ComponentId,
            "data-testid",
            "board-active-boost-stop",
            "onclick",
            new MouseEventArgs()));
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            view.ComponentId,
            "data-testid",
            "board-active-boost-keep-running",
            "onclick",
            new MouseEventArgs()));

        Assert.Equal(0, stopped);
        Assert.Contains("data-testid=\"board-active-boost-stop\"", renderer.GetHtml(view.ComponentId));
        Assert.DoesNotContain("data-testid=\"board-active-boost-stop-prompt\"", renderer.GetHtml(view.ComponentId));
    }

    [Fact]
    public async Task ProjectPanel_MarksTemporaryAgentsAndKeepsHireVisuallyDistinct()
    {
        var permanent = new AgentCard(
            Guid.NewGuid(), "Aria", "Orchestrator", "AR", "#b8f36b", AgentState.Working,
            "Plan the loop", 0, Now.AddMinutes(-5), 1.2m, "sprout");
        var temporary = new AgentCard(
            Guid.NewGuid(), "Externist 3", "Programmer", "EX3", "#fbbf24", AgentState.Idle,
            null, 7, Now.AddMinutes(-1), 0m, "sprout", IsTemporary: true, TemporaryBoostId: Guid.NewGuid());
        var snapshot = new DashboardSnapshot(
            Guid.NewGuid(),
            "AgentAtrium",
            "/srv/dev/agentatrium",
            "dev",
            [permanent, temporary],
            [],
            new AgentAtrium.Core.OpenCode.OpenCodeHealth(true, "1.4.2", "reachable"),
            1,
            new AgentAtrium.Supervisor.SupervisorSnapshot(true, "worker-1", "running", Now, null),
            TemporaryBoosts:
            [
                new TemporaryBoostSummary(
                    Guid.NewGuid(),
                    TemporaryBoostMode.Duration,
                    GrantedAgents: 1,
                    ExpiresAt: Now.AddMinutes(20),
                    RemainingTaskSetTasks: null,
                    Warning: null)
            ],
            CanManage: true);

        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var view = await renderer.RenderAsync<ProjectPanel>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["ProjectId"] = snapshot.ProjectId,
                ["CanManage"] = true,
                ["OnHire"] = EventCallback.Empty,
                ["OnBoost"] = EventCallback.Empty
            }));

        var html = renderer.GetHtml(view.ComponentId);
        Assert.Contains("data-testid=\"project-panel-agent\"", html);
        Assert.Contains("data-temporary=\"true\"", html);
        Assert.Contains("data-agent-temporary", html);
        Assert.Contains("TEMP", html);
        Assert.Contains("Externist 3", html);
        Assert.Contains("data-testid=\"hire-button-sidebar\"", html);
        Assert.Contains("data-testid=\"boost-button-sidebar\"", html);
        Assert.Contains("Temporary boost", html);
        Assert.Contains("Hire agent", html);
    }

    [Fact]
    public async Task Badge_ExpiredDurationShowsExpiredInsteadOfANegativeCountdown()
    {
        var summary = new TemporaryBoostSummary(
            Guid.NewGuid(),
            TemporaryBoostMode.Duration,
            GrantedAgents: 1,
            ExpiresAt: Now.AddMinutes(-5),
            RemainingTaskSetTasks: null,
            Warning: null);

        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var view = await renderer.RenderAsync<ActiveBoostBadge>(Parameters(summary, canManage: true));

        var html = renderer.GetHtml(view.ComponentId);
        Assert.Contains("data-remaining-minutes=\"0\"", html);
        Assert.Contains("Expired", html);
        Assert.DoesNotContain("Ends in -", html);
    }

    [Fact]
    public async Task Badge_EmptyBoostListRendersNoCapacityCard()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var view = await renderer.RenderAsync<ActiveBoostBadge>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                ["Boosts"] = Array.Empty<TemporaryBoostSummary>(),
                ["CanManage"] = true
            }));

        var html = renderer.GetHtml(view.ComponentId);
        Assert.DoesNotContain("active-boost-badge", html);
        Assert.DoesNotContain("externalist(s) active", html);
    }

    private static ParameterView Parameters(
        TemporaryBoostSummary summary,
        bool canManage,
        Action? onStop = null)
    {
        var values = new Dictionary<string, object?>
        {
            ["Boosts"] = new[] { summary },
            ["CanManage"] = canManage,
            ["Now"] = Now
        };

        if (onStop is not null)
        {
            values["OnStop"] = EventCallback.Factory.Create(new object(), onStop);
        }

        if (canManage)
        {
            values["OnManage"] = EventCallback.Empty;
        }

        return ParameterView.FromDictionary(values);
    }
}
