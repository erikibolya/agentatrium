#pragma warning disable BL0006 // Test-only renderer walks the render tree directly.
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Components.Office;
using AgentAtrium.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The approval desk is a shared review landmark, not an agent desk. These tests pin the persisted
/// count, the exact copy, the paused honesty and the click that only selects or opens the board.
/// </summary>
public sealed class ApprovalDeskRenderingTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(6)]
    [InlineData(12)]
    public async Task ApprovalDesk_IsNotAnAgentDesk_ForZeroOneSixAndTwelveAgents(int count)
    {
        var agents = OfficeTestSupport.CreateAgents(count, AgentState.Working);
        var snapshot = OfficeTestSupport.CreateSnapshot(agents: agents);

        var desks = OfficeFloor.BuildDesks(agents);
        Assert.Equal(count, desks.Count);
        Assert.DoesNotContain(desks, desk => desk.AgentId == Guid.Empty);
        Assert.Equal(count, desks.Select(desk => desk.AgentId).Distinct().Count());

        await using var host = await ApprovalHost.StartAsync(snapshot, "live", OfficeTestSupport.Now);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));
        var html = host.Html;

        Assert.Equal(count, CountOccurrences(html, "data-testid=\"office-desk\""));
        Assert.Equal(1, CountOccurrences(html, "data-testid=\"office-approval-desk\""));
        Assert.Contains("data-kind=\"approval\"", html);
        Assert.Contains("data-testid=\"office-meeting-decoration\"", html);

        var approvalRow = RowFor(html, "data-testid=\"office-approval-desk\"");
        Assert.DoesNotContain("data-state=", approvalRow);
        Assert.DoesNotContain("data-desk-index=", approvalRow);
        Assert.DoesNotContain("data-pose=", approvalRow);
        Assert.DoesNotContain("data-agent-id=", approvalRow);
    }

    [Fact]
    public async Task SixAgents_RenderSixDesksPlusOneApprovalDeskAndMeetingRecord()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();

        await using var host = await ApprovalHost.StartAsync(snapshot, "live", OfficeTestSupport.Now);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        var payload = OfficeTestSupport.Parse(Assert.Single(host.Js.Module.CallsFor("init")).Args?[1]);
        Assert.Equal(6, payload.GetProperty("desks").GetArrayLength());

        var approval = payload.GetProperty("approval");
        Assert.Equal("approval", approval.GetProperty("id").GetString());
        Assert.Equal("APPROVAL", approval.GetProperty("label").GetString());
        Assert.Equal("HUMAN REVIEW GATE", approval.GetProperty("subtitle").GetString());
        Assert.Equal(1, approval.GetProperty("count").GetInt32());
        Assert.Equal("1 in review", approval.GetProperty("copy").GetString());
        Assert.False(approval.GetProperty("paused").GetBoolean());

        var meeting = payload.GetProperty("meeting");
        Assert.Equal("MEETING", meeting.GetProperty("label").GetString());
        Assert.True(meeting.GetProperty("decoration").GetBoolean());

        Assert.Equal(6, CountOccurrences(host.Html, "data-testid=\"office-desk\""));
        Assert.Equal(1, CountOccurrences(host.Html, "data-testid=\"office-approval-desk\""));
        Assert.Contains("data-testid=\"office-meeting-decoration\"", host.Html);
        Assert.Contains("Meeting room", host.Html);
    }

    [Fact]
    public void ReviewCount_EqualsTasksInReviewOnly()
    {
        var tasks = OfficeTestSupport.CreateTasks()
            .Select(task => task with { Status = WorkItemStatus.Running })
            .ToList();

        tasks.Add(OfficeTestSupport.CreateTasks()[0] with { Status = WorkItemStatus.Review, Title = "Review one" });
        tasks.Add(OfficeTestSupport.CreateTasks()[0] with { Status = WorkItemStatus.Review, Title = "Review two" });
        tasks.Add(OfficeTestSupport.CreateTasks()[0] with { Status = WorkItemStatus.Review, Title = "Review three" });

        var approval = OfficeFloor.BuildApprovalDesk(tasks, "live", OfficeTestSupport.Now);
        Assert.Equal(3, approval.Count);
        Assert.Equal("3 in review", approval.Copy);

        var noReview = tasks.Select(task => task with { Status = WorkItemStatus.Ready }).ToList();
        var empty = OfficeFloor.BuildApprovalDesk(noReview, "live", OfficeTestSupport.Now);
        Assert.Equal(0, empty.Count);
        Assert.Equal("No tasks in review.", empty.Copy);

        // An agent waiting for approval is not a task in review.
        var waiting = OfficeTestSupport.CreateAgents(1, AgentState.WaitingForApproval);
        var waitingApproval = OfficeFloor.BuildApprovalDesk(
            OfficeTestSupport.CreateSnapshot(agents: waiting, tasks: []).Tasks,
            "live",
            OfficeTestSupport.Now);
        Assert.Equal(0, waitingApproval.Count);
        Assert.Equal("No tasks in review.", waitingApproval.Copy);
    }

    [Fact]
    public void ApprovalDesk_EmptyAndLiveCopy_AreExact()
    {
        var at = OfficeTestSupport.Now;
        var time = at.ToLocalTime().ToString("HH:mm:ss");

        Assert.Equal("No tasks in review.", OfficeDisplay.ApprovalCopy(0, "live", at));
        Assert.Equal("1 in review", OfficeDisplay.ApprovalCopy(1, "live", at));
        Assert.Equal("3 in review", OfficeDisplay.ApprovalCopy(3, "live", at));
        Assert.Equal(
            $"Paused — no tasks in review from the last good snapshot at {time}.",
            OfficeDisplay.ApprovalCopy(0, "paused", at));
        Assert.Equal(
            $"Paused — 1 in review from the last good snapshot at {time}.",
            OfficeDisplay.ApprovalCopy(1, "paused", at));
        Assert.Equal(
            $"Desk offline — last read had no tasks in review at {time}.",
            OfficeDisplay.ApprovalCopy(0, "offline", at));
        Assert.Equal(
            $"Desk offline — last read 3 in review at {time}.",
            OfficeDisplay.ApprovalCopy(3, "offline", at));
        Assert.Equal("Review gate — no read yet.", OfficeDisplay.ApprovalCopy(3, "unknown", at));

        foreach (var copy in new[]
                 {
                     OfficeDisplay.ApprovalCopy(0, "live", at),
                     OfficeDisplay.ApprovalCopy(0, "paused", at),
                     OfficeDisplay.ApprovalCopy(0, "offline", at),
                     OfficeDisplay.ApprovalCopy(0, "unknown", at)
                 })
        {
            Assert.DoesNotContain("0 in review", copy, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task BeforeTheFirstRead_TheApprovalDeskCarriesTheNoReadCopyAndNoCountClaim()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();

        await using var host = await ApprovalHost.StartAsync(snapshot, "unknown", null);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        var approval = OfficeTestSupport.Parse(Assert.Single(host.Js.Module.CallsFor("init")).Args?[1])
            .GetProperty("approval");
        Assert.False(approval.GetProperty("hasRead").GetBoolean());
        Assert.Equal("unknown", approval.GetProperty("liveState").GetString());
        Assert.Equal("Review gate — no read yet.", approval.GetProperty("copy").GetString());

        Assert.Contains("Review gate — no read yet.", host.Html);
        Assert.DoesNotContain("0 in review", host.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-live=\"live\"", host.Html);
    }

    [Fact]
    public async Task PausedSnapshot_KeepsTheLastGoodCountAndNeverClaimsLive()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        var at = OfficeTestSupport.Now;

        await using var host = await ApprovalHost.StartAsync(snapshot, "live", at);
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        await host.UpdateAsync(snapshot, "paused", at);
        await host.WaitForAsync(calls => calls.Count(call => call.Identifier == "update") == 1);

        var update = Assert.Single(host.Js.Module.CallsFor("update"));
        var approval = OfficeTestSupport.Parse(update.Args?[0]).GetProperty("approval");
        Assert.Equal(1, approval.GetProperty("count").GetInt32());
        Assert.True(approval.GetProperty("paused").GetBoolean());
        Assert.Equal("paused", approval.GetProperty("liveState").GetString());
        Assert.StartsWith("Paused — 1 in review from the last good snapshot at ", approval.GetProperty("copy").GetString());

        Assert.Contains("data-live=\"paused\"", host.Html);
        Assert.Contains("data-paused=\"true\"", host.Html);
        Assert.DoesNotContain("data-live=\"live\"", host.Html);
        Assert.Contains("Paused — 1 in review", host.Html);
    }

    [Fact]
    public async Task ApprovalDesk_Click_SelectsAndOpensTheBoardWithoutWriting()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();
        Guid? selectedAgent = null;
        var openedBoard = false;

        await using var host = await ApprovalHost.StartAsync(
            snapshot,
            "live",
            OfficeTestSupport.Now,
            onSelectAgent: EventCallback.Factory.Create<Guid>(this, id => selectedAgent = id),
            onOpenBoardReview: EventCallback.Factory.Create(this, () => openedBoard = true));
        await host.WaitForAsync(calls => calls.Any(call => call.Identifier == "init"));

        var init = Assert.Single(host.Js.Module.CallsFor("init"));
        var reference = Assert.IsType<DotNetObjectReference<PixelOfficeView>>(init.Args?[2]);

        await host.Dispatcher.InvokeAsync(() => reference.Value.SelectApprovalDeskAsync());
        await host.WaitForAsync(calls =>
            calls.Any(call => call.Identifier == "setSelection" && Equals(call.Args?[0], "approval")));

        Assert.Null(selectedAgent);
        Assert.Contains("data-testid=\"office-approval-selection\"", host.Html);
        Assert.Contains("data-kind=\"approval\"", host.Html);
        Assert.Contains("data-office-action=\"open-board-review\"", host.Html);
        Assert.Contains("Open board review", host.Html);
        Assert.DoesNotContain("Approve", host.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Reject", host.Html, StringComparison.OrdinalIgnoreCase);

        await host.View.Component.OpenBoardReviewAsync();
        Assert.True(openedBoard);
    }

    private static string RowFor(string html, string marker)
    {
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Expected {marker} in the rendered office.");
        var end = html.IndexOf("</li>", start, StringComparison.Ordinal);
        Assert.True(end > start, $"Expected a closing li for {marker}.");
        return html[start..end];
    }

    private static int CountOccurrences(string value, string token)
    {
        var count = 0;
        var index = 0;
        while ((index = value.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += token.Length;
        }

        return count;
    }

    private sealed class ApprovalHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly EventCallback<Guid> _onSelectAgent;
        private readonly EventCallback _onOpenBoardReview;
        private ParameterView _parameters;

        private ApprovalHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            FakeJSRuntime js,
            ParameterView parameters,
            EventCallback<Guid> onSelectAgent,
            EventCallback onOpenBoardReview,
            RenderedComponent<PixelOfficeView> view)
        {
            _provider = provider;
            _renderer = renderer;
            Js = js;
            _parameters = parameters;
            _onSelectAgent = onSelectAgent;
            _onOpenBoardReview = onOpenBoardReview;
            View = view;
        }

        public FakeJSRuntime Js { get; }

        public RenderedComponent<PixelOfficeView> View { get; }

        public string Html => _renderer.GetHtml(View.ComponentId);

        public Dispatcher Dispatcher => _renderer.Dispatcher;

        public static async Task<ApprovalHost> StartAsync(
            DashboardSnapshot snapshot,
            string liveState,
            DateTimeOffset? snapshotAt,
            EventCallback<Guid> onSelectAgent = default,
            EventCallback onOpenBoardReview = default)
        {
            var services = new ServiceCollection();
            OfficeTestSupport.AddLoopServices(services);
            var js = new FakeJSRuntime();
            services.AddSingleton<IJSRuntime>(js);

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = BuildParameters(
                snapshot,
                liveState,
                snapshotAt,
                onSelectAgent,
                onOpenBoardReview);

            var view = await renderer.RenderAsync<PixelOfficeView>(parameters);
            return new ApprovalHost(
                provider,
                renderer,
                js,
                parameters,
                onSelectAgent,
                onOpenBoardReview,
                view);
        }

        public async Task UpdateAsync(
            DashboardSnapshot snapshot,
            string liveState,
            DateTimeOffset? snapshotAt)
        {
            Task nextRender = Task.CompletedTask;

            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                _parameters = BuildParameters(
                    snapshot,
                    liveState,
                    snapshotAt,
                    _onSelectAgent,
                    _onOpenBoardReview);
                nextRender = _renderer.NextRenderAsync();
                await View.Component.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task WaitForAsync(Func<IReadOnlyList<JsCall>, bool> condition)
        {
            await BoundedWait.UntilAsync(
                () => condition(Js.Module.Calls),
                "the expected JS interop call");
        }

        private static ParameterView BuildParameters(
            DashboardSnapshot snapshot,
            string liveState,
            DateTimeOffset? snapshotAt,
            EventCallback<Guid> onSelectAgent,
            EventCallback onOpenBoardReview) =>
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["SnapshotAt"] = snapshotAt,
                ["LiveState"] = liveState,
                ["ProjectId"] = snapshot.ProjectId,
                ["SelectedAgentId"] = null,
                ["OnSelectAgent"] = onSelectAgent,
                ["OnOpenBoardReview"] = onOpenBoardReview
            });

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }
}
