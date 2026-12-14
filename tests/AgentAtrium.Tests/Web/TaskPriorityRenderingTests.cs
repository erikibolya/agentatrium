#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The board's priority control: a row container with a sibling picker, a persisted write, a
/// re-read snapshot and a preserved selection. No nested buttons and no optimistic lie.
/// </summary>
public sealed class TaskPriorityRenderingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
    private static readonly Guid ProjectId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid AlphaId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid BetaId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid DoneId = Guid.Parse("33333333-3333-4333-8333-333333333333");

    [Fact]
    public async Task ActiveRow_OpensThePickerAndRequestsTheChosenPriority()
    {
        var task = Card(AlphaId, "Alpha", priority: 2, WorkItemStatus.Ready, Now.AddHours(-2));
        var requests = new List<TaskPriorityRequest>();
        await using var renderer = CreateRenderer();

        var rendered = await renderer.RenderAsync<TaskRowView>(Parameters(new Dictionary<string, object?>
        {
            ["Task"] = task,
            ["OnSelect"] = EventCallback<TaskCard>.Empty,
            ["OnPriorityRequested"] = EventCallback.Factory.Create<TaskPriorityRequest>(
                this, request => requests.Add(request))
        }));

        var initial = renderer.GetHtml(rendered.ComponentId);
        Assert.Contains("data-testid=\"task-row\"", initial);
        Assert.Contains("data-testid=\"task-row-select\"", initial);
        Assert.Contains("data-testid=\"task-priority-control\"", initial);
        Assert.Contains("data-priority=\"2\"", initial);
        Assert.DoesNotContain("data-testid=\"priority-readonly\"", initial);

        await ClickAsync(renderer, rendered.ComponentId, "task-priority-button");

        var opened = renderer.GetHtml(rendered.ComponentId);
        Assert.Contains("data-testid=\"priority-popover\"", opened);
        Assert.Contains("data-testid=\"priority-option-1\"", opened);
        Assert.Contains("data-testid=\"priority-option-5\"", opened);
        Assert.Contains("data-testid=\"priority-move-up\"", opened);
        Assert.Contains("data-testid=\"priority-move-down\"", opened);
        Assert.Contains("aria-pressed=\"true\"", opened);

        await ClickAsync(renderer, rendered.ComponentId, "priority-option-1");

        var request = Assert.Single(requests);
        Assert.Equal(AlphaId, request.TaskId);
        Assert.Equal(1, request.Priority);
        Assert.DoesNotContain("data-testid=\"priority-popover\"", renderer.GetHtml(rendered.ComponentId));
    }

    [Fact]
    public async Task MovingOneStep_RequestsExactlyTheAdjacentPriority()
    {
        var requests = new List<TaskPriorityRequest>();
        await using var renderer = CreateRenderer();
        var rendered = await RenderRowAsync(
            renderer,
            Card(AlphaId, "Alpha", priority: 3, WorkItemStatus.Ready, Now.AddHours(-2)),
            requests);

        await ClickAsync(renderer, rendered.ComponentId, "task-priority-button");
        await ClickAsync(renderer, rendered.ComponentId, "priority-move-up");

        Assert.Equal(2, Assert.Single(requests).Priority);

        requests.Clear();
        await ClickAsync(renderer, rendered.ComponentId, "task-priority-button");
        await ClickAsync(renderer, rendered.ComponentId, "priority-move-down");

        Assert.Equal(4, Assert.Single(requests).Priority);
    }

    [Fact]
    public async Task TheMoveButtonsDisableAtThePriorityBounds()
    {
        await using var renderer = CreateRenderer();
        var rendered = await RenderRowAsync(
            renderer,
            Card(AlphaId, "Alpha", priority: 1, WorkItemStatus.Ready, Now.AddHours(-2)),
            []);

        await ClickAsync(renderer, rendered.ComponentId, "task-priority-button");

        var html = renderer.GetHtml(rendered.ComponentId);
        Assert.Contains(" disabled ", TagFor(html, "priority-move-up"));
        Assert.DoesNotContain(" disabled ", TagFor(html, "priority-move-down"));
    }

    [Fact]
    public async Task TerminalRow_RendersAReadOnlyBadgeAndNoControls()
    {
        await using var renderer = CreateRenderer();
        var rendered = await renderer.RenderAsync<TaskRowView>(Parameters(new Dictionary<string, object?>
        {
            ["Task"] = Card(DoneId, "Shipped", priority: 2, WorkItemStatus.Done, Now.AddHours(-5)),
            ["PriorityEditable"] = false
        }));

        var html = renderer.GetHtml(rendered.ComponentId);
        Assert.Contains("data-testid=\"priority-readonly\"", html);
        Assert.Contains("data-priority=\"2\"", html);
        Assert.DoesNotContain("data-testid=\"task-priority-control\"", html);
        Assert.DoesNotContain("data-testid=\"task-priority-button\"", html);
    }

    [Fact]
    public async Task Home_ChangingPriorityPersistsReordersKeepsTheSelectionAndShowsTheMessage()
    {
        var dashboard = new MutableDashboardService(Snapshot(
            Card(AlphaId, "Alpha", priority: 2, WorkItemStatus.Ready, Now.AddHours(-2)),
            Card(BetaId, "Beta", priority: 3, WorkItemStatus.Ready, Now.AddHours(-1))));
        var tasks = new RecordingTaskService(dashboard);
        await using var host = await HomeHost.StartAsync(dashboard, tasks);

        var alpha = dashboard.Current.Tasks.Single(task => task.Id == AlphaId);
        await host.InvokeAsync(() => host.Page.SelectTaskAsync(alpha));

        Assert.Contains("Selected task", host.Html);
        Assert.Contains("data-testid=\"sidebar-priority\"", host.Html);
        Assert.Contains("data-testid=\"task-priority-control\"", host.Html);

        await host.ClickAsync("task-priority-button");
        await host.ClickAsync("priority-option-4");

        await BoundedWait.UntilAsync(
            () => host.Html.Contains("data-testid=\"task-message\"", StringComparison.Ordinal),
            "the priority status message");

        var html = WebUtility.HtmlDecode(host.Html);
        var call = Assert.Single(tasks.Calls);
        Assert.Equal(ProjectId, call.ProjectId);
        Assert.Equal(AlphaId, call.TaskId);
        Assert.Equal(4, call.Priority);
        Assert.True(dashboard.Calls >= 2, $"Expected a re-read, saw {dashboard.Calls}.");

        // Alpha moved below Beta after the persisted snapshot came back.
        Assert.True(
            html.IndexOf("Beta", StringComparison.Ordinal) <
            html.IndexOf("Alpha", StringComparison.Ordinal),
            "Expected the P4 task to render below the P3 task.");
        Assert.Contains("Priority set to P4", html);
        Assert.Contains("data-priority=\"4\"", html);

        // The selected task survived the refresh: the sidebar still describes Alpha.
        Assert.Contains("Selected task", html);
        Assert.Contains("data-testid=\"sidebar-priority\"", html);
        Assert.Contains("No run selected.", html);
    }

    [Fact]
    public async Task Home_MoveDownFromARowPersistsTheAdjacentPriority()
    {
        var dashboard = new MutableDashboardService(Snapshot(
            Card(AlphaId, "Alpha", priority: 2, WorkItemStatus.Ready, Now.AddHours(-2))));
        var tasks = new RecordingTaskService(dashboard);
        await using var host = await HomeHost.StartAsync(dashboard, tasks);

        await host.ClickAsync("task-priority-button");
        await host.ClickAsync("priority-move-down");

        await BoundedWait.UntilAsync(
            () => tasks.Calls.Count == 1,
            "the move-down request to persist");

        var call = Assert.Single(tasks.Calls);
        Assert.Equal(AlphaId, call.TaskId);
        Assert.Equal(3, call.Priority);
        await BoundedWait.UntilAsync(
            () => host.Html.Contains("data-priority=\"3\"", StringComparison.Ordinal),
            "the re-read row to show P3");
    }

    [Fact]
    public async Task Home_SidebarChoosesAPriorityPersistsReordersAndKeepsTheSelection()
    {
        var dashboard = new MutableDashboardService(Snapshot(
            Card(AlphaId, "Alpha", priority: 2, WorkItemStatus.Ready, Now.AddHours(-2)),
            Card(BetaId, "Beta", priority: 3, WorkItemStatus.Ready, Now.AddHours(-1))));
        var tasks = new RecordingTaskService(dashboard);
        await using var host = await HomeHost.StartAsync(dashboard, tasks);

        var alpha = dashboard.Current.Tasks.Single(task => task.Id == AlphaId);
        await host.InvokeAsync(() => host.Page.SelectTaskAsync(alpha));

        // The sidebar has its own control; it must be the one this test drives.
        await host.ClickAsync("task-priority-button-sidebar");
        await host.ClickAsync("priority-option-4-sidebar");

        await BoundedWait.UntilAsync(
            () => host.Html.Contains("data-testid=\"task-message\"", StringComparison.Ordinal),
            "the sidebar priority status message");

        var html = WebUtility.HtmlDecode(host.Html);
        var call = Assert.Single(tasks.Calls);
        Assert.Equal(ProjectId, call.ProjectId);
        Assert.Equal(AlphaId, call.TaskId);
        Assert.Equal(4, call.Priority);
        Assert.True(dashboard.Calls >= 2, $"Expected a re-read, saw {dashboard.Calls}.");

        Assert.True(
            html.IndexOf("Beta", StringComparison.Ordinal) <
            html.IndexOf("Alpha", StringComparison.Ordinal),
            "Expected the P4 task to render below the P3 task.");
        Assert.Contains("Priority set to P4", html);

        // The selected task survived: the sidebar still describes Alpha at its new priority.
        Assert.Contains("Selected task", html);
        Assert.Contains("data-testid=\"sidebar-priority\"", html);
        Assert.Contains("data-priority=\"4\"", TagFor(html, "task-priority-button-sidebar"));
    }

    [Fact]
    public async Task Home_SidebarMoveUpPersistsTheAdjacentPriorityAndKeepsTheSelection()
    {
        var dashboard = new MutableDashboardService(Snapshot(
            Card(AlphaId, "Alpha", priority: 2, WorkItemStatus.Ready, Now.AddHours(-2)),
            Card(BetaId, "Beta", priority: 3, WorkItemStatus.Ready, Now.AddHours(-1))));
        var tasks = new RecordingTaskService(dashboard);
        await using var host = await HomeHost.StartAsync(dashboard, tasks);

        var alpha = dashboard.Current.Tasks.Single(task => task.Id == AlphaId);
        await host.InvokeAsync(() => host.Page.SelectTaskAsync(alpha));

        await host.ClickAsync("task-priority-button-sidebar");
        await host.ClickAsync("priority-move-up-sidebar");

        await BoundedWait.UntilAsync(
            () => tasks.Calls.Count == 1,
            "the sidebar move-up request to persist");

        var call = Assert.Single(tasks.Calls);
        Assert.Equal(AlphaId, call.TaskId);
        Assert.Equal(1, call.Priority);

        await BoundedWait.UntilAsync(
            () => host.Html.Contains("data-priority=\"1\"", StringComparison.Ordinal),
            "the re-read sidebar to show P1");
        Assert.Contains("Selected task", WebUtility.HtmlDecode(host.Html));
    }

    [Theory]
    [InlineData(WorkItemStatus.Done)]
    [InlineData(WorkItemStatus.Cancelled)]
    public async Task Home_TerminalGoalStaysReadOnlyOnTheDoneTab(WorkItemStatus status)
    {
        var goal = Card(AlphaId, "Finished goal", priority: 2, status, Now.AddHours(-2))
            with
            {
                ChildTaskCount = 2,
                ChildTasksDone = 2,
                ChildTasksRunning = 0
            };
        var dashboard = new MutableDashboardService(Snapshot(goal));
        await using var host = await HomeHost.StartAsync(dashboard, new RecordingTaskService(dashboard));

        // The goal's persisted status already agrees with its children, so it belongs to Done and
        // its priority is read-only because UpdatePriorityAsync rejects a terminal status.
        await host.InvokeAsync(() => { host.Page.SelectBoardTab("done"); return Task.CompletedTask; });
        Assert.Contains("data-testid=\"board-tab-done\"", host.Html);
        Assert.Contains("Finished goal", host.Html);
        Assert.Contains($"data-display-status=\"{status}\"", host.Html);
        Assert.Contains("data-testid=\"priority-readonly\"", host.Html);
        Assert.DoesNotContain("data-testid=\"task-priority-control\"", host.Html);
        Assert.DoesNotContain("data-testid=\"task-priority-button\"", host.Html);

        await host.InvokeAsync(() => host.Page.SelectTaskAsync(goal));
        Assert.Contains("data-testid=\"sidebar-priority\"", host.Html);
        Assert.Contains("data-testid=\"priority-readonly-sidebar\"", host.Html);
        Assert.DoesNotContain("data-testid=\"task-priority-button-sidebar\"", host.Html);
    }

    [Fact]
    public async Task Home_DoneTabAndSidebarRenderTerminalTasksWithoutAControl()
    {
        var done = Card(DoneId, "Shipped", priority: 2, WorkItemStatus.Done, Now.AddHours(-5));
        var dashboard = new MutableDashboardService(Snapshot(
            Card(AlphaId, "Alpha", priority: 2, WorkItemStatus.Ready, Now.AddHours(-2)),
            done));
        await using var host = await HomeHost.StartAsync(dashboard, new RecordingTaskService(dashboard));

        await host.InvokeAsync(() =>
        {
            host.Page.SelectBoardTab("done");
            return Task.CompletedTask;
        });
        Assert.Contains("data-testid=\"priority-readonly\"", host.Html);
        Assert.DoesNotContain("data-testid=\"task-priority-control\"", host.Html);

        await host.InvokeAsync(() => host.Page.SelectTaskAsync(done));
        Assert.Contains("data-testid=\"sidebar-priority\"", host.Html);
        Assert.Contains("data-testid=\"priority-readonly\"", host.Html);
        Assert.DoesNotContain("data-testid=\"task-priority-button\"", host.Html);
    }

    private static TaskCard Card(
        Guid id,
        string title,
        int priority,
        WorkItemStatus status,
        DateTimeOffset createdAt) => new(
        id,
        title,
        "Programmer",
        status,
        priority,
        "Milo",
        "MI",
        "#a3e635",
        status == WorkItemStatus.Running ? Now : null,
        $"{title} description",
        createdAt);

    private static DashboardSnapshot Snapshot(params TaskCard[] tasks) => new(
        ProjectId,
        "Priority project",
        "/tmp/agentatrium",
        "dev",
        [new AgentCard(
            Guid.Parse("99999999-9999-4999-8999-999999999999"),
            "Milo",
            "Programmer",
            "MI",
            "#a3e635",
            AgentState.Idle,
            null,
            0,
            Now,
            0m)],
        BoardOrdering.Sort(tasks),
        new OpenCodeHealth(false, null, "offline"),
        0,
        new SupervisorSnapshot(false, string.Empty, "idle", null, null));

    private Task<RenderedComponent<TaskRowView>> RenderRowAsync(
        ComponentTestRenderer renderer,
        TaskCard task,
        List<TaskPriorityRequest> requests) =>
        renderer.RenderAsync<TaskRowView>(Parameters(new Dictionary<string, object?>
        {
            ["Task"] = task,
            ["OnSelect"] = EventCallback<TaskCard>.Empty,
            ["OnPriorityRequested"] = EventCallback.Factory.Create<TaskPriorityRequest>(
                this,
                request => requests.Add(request))
        }));

    private static ParameterView Parameters(Dictionary<string, object?> values) =>
        ParameterView.FromDictionary(values);

    private static async Task ClickAsync(ComponentTestRenderer renderer, int componentId, string testId)
    {
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.ClickAsync(componentId, testId);
            await Task.Yield();
        });
    }

    private static string TagFor(string html, string testId)
    {
        var start = html.IndexOf($"data-testid=\"{testId}\"", StringComparison.Ordinal);
        Assert.True(start >= 0, $"No element with data-testid=\"{testId}\".");
        var end = html.IndexOf('>', start);
        return html[start..end];
    }

    private static ComponentTestRenderer CreateRenderer()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddRazorComponents();
        return new ComponentTestRenderer(services.BuildServiceProvider());
    }

    private sealed class MutableDashboardService(DashboardSnapshot snapshot) : IDashboardService
    {
        private readonly object _gate = new();
        private DashboardSnapshot _snapshot = snapshot;
        private int _calls;

        public DashboardSnapshot Current
        {
            get
            {
                lock (_gate)
                {
                    return _snapshot;
                }
            }
        }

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
                _calls++;
                return Task.FromResult<DashboardSnapshot?>(_snapshot);
            }
        }

        public void ApplyPriority(Guid taskId, int priority)
        {
            lock (_gate)
            {
                _snapshot = _snapshot with
                {
                    Tasks = BoardOrdering.Sort(_snapshot.Tasks.Select(task =>
                        task.Id == taskId ? task with { Priority = priority } : task))
                };
            }
        }
    }

    private sealed class RecordingTaskService(MutableDashboardService dashboard) : ITaskService
    {
        public List<(Guid ProjectId, Guid TaskId, int Priority)> Calls { get; } = [];

        public Task<TaskFormOptions> GetFormAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new TaskFormOptions([]));

        public Task<TaskCreateResult> CreateAsync(
            Guid projectId,
            TaskCreateInput input,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(TaskCreateResult.Failed("Not used by the priority rendering test."));

        public Task<TaskReadResult?> GetAsync(
            Guid projectId,
            Guid taskId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<TaskReadResult?>(null);

        public Task<TaskPriorityResult> UpdatePriorityAsync(
            Guid projectId,
            Guid taskId,
            int priority,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((projectId, taskId, priority));
            dashboard.ApplyPriority(taskId, priority);
            return Task.FromResult(TaskPriorityResult.Updated(priority));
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
            RenderedComponent<Home> home,
            ParameterView parameters)
        {
            _provider = provider;
            _renderer = renderer;
            _home = home;
            _parameters = parameters;
        }

        public Home Page => _home.Component;

        public string Html => _renderer.GetHtml(_home.ComponentId);

        public static async Task<HomeHost> StartAsync(
            IDashboardService dashboard,
            ITaskService tasks)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
            services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
            services.AddSingleton<NavigationManager>(new TestNavigationManager());
            services.AddSingleton(dashboard);
            services.AddSingleton<IRunQueryService>(new StubRunQueryService());
            HomeLiveRenderingTests.AddBoardServices(services);
            services.AddSingleton(tasks);
            services.AddSingleton<ITaskIntakeService>(new StubTaskIntakeService());
            services.AddRazorComponents();

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["RefreshInterval"] = TimeSpan.Zero
            });
            var home = await renderer.RenderAsync<Home>(parameters);
            return new HomeHost(provider, renderer, home, parameters);
        }

        public async Task InvokeAsync(Func<Task> action)
        {
            Task nextRender = Task.CompletedTask;

            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                await action();
                nextRender = _renderer.NextRenderAsync();
                await Page.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task ClickAsync(string testId)
        {
            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                await _renderer.ClickAsync(_home.ComponentId, testId);
                await Task.Yield();
            });
        }

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private sealed class StubRunQueryService : AgentAtrium.Web.Services.IRunQueryService
    {
        public Task<RunDetail?> GetAsync(Guid runId, CancellationToken cancellationToken = default) =>
            Task.FromResult<RunDetail?>(null);
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("http://localhost/", "http://localhost/");

        protected override void NavigateToCore(string uri, bool forceLoad)
        {
        }
    }
}
