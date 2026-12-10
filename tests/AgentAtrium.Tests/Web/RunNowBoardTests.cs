#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The Run now action on the real board over PostgreSQL. Selecting a task opens the task side
/// panel, Run now offers the paths the backend supports, and the chosen action persists the task
/// state and reports the typed result. The Draft design path goes through the real brief approval
/// before it queues the task.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class RunNowBoardTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task ReadyTask_RunNowOffersFreeCapacityAndPersistsTheQueuedResult()
    {
        var seed = await SeedReadyTaskAsync();
        await using var host = await BoardHost.StartAsync(Database, seed.ProjectId);

        await host.ClickAsync("task-row-select");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-run-now\"", StringComparison.Ordinal),
            "the Run now action on the task side panel");

        await host.ClickAsync("task-run-now");
        Assert.Contains("data-testid=\"run-now-dialog\"", host.Html);
        Assert.Contains("data-testid=\"run-now-free\"", host.Html);
        Assert.Contains("data-testid=\"run-now-boost\"", host.Html);
        Assert.Contains("data-testid=\"run-now-recommended\"", host.Html);
        Assert.Contains(seed.Role, System.Net.WebUtility.HtmlDecode(host.Html));

        await host.ClickAsync("run-now-free");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-message\"", StringComparison.Ordinal),
            "the queued Run now result");

        Assert.DoesNotContain("data-testid=\"run-now-dialog\"", host.Html);
        var task = await ReadTaskAsync(seed.TaskId);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(TaskRunNowService.RunNowPriority, task.Priority);
        Assert.True(task.AvailableAt <= DateTimeOffset.UtcNow.AddSeconds(5));
    }

    [Fact]
    public async Task DraftDesignTask_RunNowOffersTheBriefApprovalThenQueuesIt()
    {
        var seed = await SeedDraftDesignAsync();
        await using var host = await BoardHost.StartAsync(Database, seed.ProjectId);

        await host.ClickAsync("task-row-select");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-run-now\"", StringComparison.Ordinal),
            "the Run now action on the task side panel");

        await host.ClickAsync("task-run-now");
        Assert.Contains("data-testid=\"run-now-brief-required\"", host.Html);
        Assert.Contains("data-testid=\"run-now-approve\"", host.Html);
        Assert.DoesNotContain("data-testid=\"run-now-free\"", host.Html);
        Assert.DoesNotContain("data-testid=\"run-now-boost\"", host.Html);

        await host.ClickAsync("run-now-approve");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-message\"", StringComparison.Ordinal),
            "the approved-and-queued result");

        var task = await ReadTaskAsync(seed.TaskId);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(TaskRunNowService.RunNowPriority, task.Priority);
        await using var db = Database.CreateDbContext();
        var study = await db.DesignStudies.AsNoTracking().SingleAsync(row => row.Id == seed.StudyId);
        Assert.Equal(DesignStudyStatus.BriefApproved, study.Status);
        Assert.NotNull(study.BriefApprovedAt);
    }

    [Fact]
    public async Task BlockedTask_RunNowOffersResolveInsteadOfARun()
    {
        var seed = await SeedBlockedTaskAsync();
        await using var host = await BoardHost.StartAsync(Database, seed.ProjectId);

        // A blocked task lives in the Needs Attention panel rather than the queued rows, so open
        // its Run now surface directly with the same card the board renders.
        await host.InvokeAsync(() =>
        {
            host.Page.OpenRunNow(new TaskCard(
                seed.TaskId,
                "blocked task",
                seed.Role,
                WorkItemStatus.Blocked,
                3,
                null,
                null,
                null,
                null,
                "blocked",
                DateTimeOffset.UtcNow));
            return Task.CompletedTask;
        });

        Assert.Contains("data-testid=\"run-now-resolve-required\"", host.Html);
        Assert.Contains("data-testid=\"run-now-resolve\"", host.Html);
        Assert.DoesNotContain("data-testid=\"run-now-free\"", host.Html);

        await host.ClickAsync("run-now-resolve");
        Assert.Contains("data-testid=\"resolve-dialog\"", host.Html);
        Assert.DoesNotContain("data-testid=\"run-now-dialog\"", host.Html);

        var task = await ReadTaskAsync(seed.TaskId);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
    }

    private async Task<SeededTask> SeedReadyTaskAsync()
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Task.Status = WorkItemStatus.Ready;
        graph.Task.Priority = 3;
        graph.Task.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        graph.Task.AvailableAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        await db.SaveChangesAsync();
        return new SeededTask(graph.Project.Id, graph.Task.Id, Guid.Empty, graph.Role.Name);
    }

    private async Task<SeededTask> SeedBlockedTaskAsync()
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        graph.Task.Status = WorkItemStatus.Blocked;
        graph.Task.StopReason = TaskStopReason.VerifyFailed;
        graph.Task.StopDetail = "Attempt 1 of 3 ended Failed (VerifyFailed); the task is blocked.";
        graph.Task.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        graph.Task.AvailableAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        await db.SaveChangesAsync();
        return new SeededTask(graph.Project.Id, graph.Task.Id, Guid.Empty, graph.Role.Name);
    }

    private async Task<SeededTask> SeedDraftDesignAsync()
    {
        await using var db = Database.CreateDbContext();
        var project = TestData.NewProject($"run-now-board-design-{Guid.NewGuid():N}");
        var role = new Role
        {
            Name = "Designer",
            AgentName = "nova",
            SystemPrompt = "design",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            ProjectId = project.Id,
            RoleId = role.Id,
            DisplayName = "Nova",
            Initials = "NV",
            Color = "#c084fc",
            DeskIndex = 0
        };
        var task = new TaskItem
        {
            ProjectId = project.Id,
            RoleId = role.Id,
            Kind = TaskKind.DesignStudy,
            Title = "compact board study",
            Description = "a denser board",
            AcceptanceCriteria = "three variants",
            Status = WorkItemStatus.Backlog,
            Priority = 3,
            Attempts = 0,
            MaxAttempts = 5,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            AvailableAt = DateTimeOffset.UtcNow.AddMinutes(-5)
        };
        var study = new DesignStudy
        {
            ProjectId = project.Id,
            TaskId = task.Id,
            Title = task.Title,
            Brief = task.Description,
            Status = DesignStudyStatus.Draft,
            Round = 1,
            MaxRounds = 3,
            VariantCount = 3,
            AdapterKey = "blazor-static",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5)
        };

        db.Projects.Add(project);
        db.Roles.Add(role);
        db.Agents.Add(agent);
        db.TaskItems.Add(task);
        db.DesignStudies.Add(study);
        await db.SaveChangesAsync();
        return new SeededTask(project.Id, task.Id, study.Id, role.Name);
    }

    private async Task<TaskItem> ReadTaskAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == taskId);
    }

    private sealed record SeededTask(Guid ProjectId, Guid TaskId, Guid StudyId, string Role);

    private sealed class OfflineOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(false, null, "offline"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeSessionTranscript>(new OpenCodeSessionNotFoundException(sessionId));
    }

    private sealed class StubRunQueryService : IRunQueryService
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

    /// <summary>Renders the real board over PostgreSQL with the real Run now and Design services.</summary>
    private sealed class BoardHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly RenderedComponent<Home> _home;
        private readonly ParameterView _parameters;

        private BoardHost(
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

        public static async Task<BoardHost> StartAsync(DatabaseHarness database, Guid projectId)
        {
            var factory = database.CreateFactory();
            var time = TimeProvider.System;
            var signal = new SupervisorSignal(time);
            var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
            var queue = new DapperTaskQueue(factory);

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
            services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
            services.AddSingleton<NavigationManager>(new TestNavigationManager());

            HomeLiveRenderingTests.AddBoardServices(services);

            services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
            services.AddSingleton(time);
            services.AddSingleton(new SupervisorState(time));
            services.AddSingleton(signal);
            services.AddSingleton(events);
            services.AddSingleton(new ProjectLoopStore(factory, time));
            services.AddSingleton(queue);
            services.AddSingleton<ITaskQueue>(queue);
            services.AddSingleton<IDashboardService>(
                new DashboardService(factory, new OfflineOpenCodeClient(), new SupervisorState(time)));
            services.AddSingleton<ITaskService>(new TaskService(factory, time));
            services.AddSingleton<ITaskRetryService>(
                new TaskRetryService(
                    factory,
                    new RunEventStore(factory, time),
                    signal,
                    events,
                    new ProjectLoopStore(factory, time),
                    time,
                    NullLogger<TaskRetryService>.Instance));
            services.AddSingleton<ITaskRunNowService>(
                new TaskRunNowService(factory, queue, signal, events, time));
            services.AddSingleton<IDesignService>(
                new DesignService(factory, time, signal: signal, supervisorEvents: events));
            services.AddSingleton<IRunQueryService>(new StubRunQueryService());
            services.AddSingleton<ITaskIntakeService>(new StubTaskIntakeService());
            services.AddRazorComponents();

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["RefreshInterval"] = TimeSpan.Zero,
                ["ProjectId"] = projectId
            });

            var home = await renderer.RenderAsync<Home>(parameters);
            return new BoardHost(provider, renderer, home, parameters);
        }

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
                nextRender = _renderer.NextRenderAsync();
                await Page.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public Task WaitForAsync(Func<bool> condition, string description) =>
            BoundedWait.UntilAsync(
                () => _renderer.Dispatcher.InvokeAsync(condition),
                description);

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }
}
