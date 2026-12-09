#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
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
/// The retry-with-guidance path driven through the real board over PostgreSQL. The resolve dialog
/// is the place a human writes the note; the retry itself hides the blocked card by moving the task
/// to Ready. These tests type into the real dialog, confirm the retry, then re-read the task row and
/// the board to prove the note stays visible as pending until a real queue claim applies it.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class RetryGuidanceBoardTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string Guidance = "Add the missing empty-state test before touching the selector.";

    [Fact]
    public async Task RetryWithGuidance_ShowsPendingOnTheReadyTaskThenAppliedAfterAClaim()
    {
        var seed = await SeedBlockedTaskAsync();
        await using var host = await BoardHost.StartAsync(Database, seed.ProjectId);

        Assert.Contains("data-testid=\"needs-attention\"", host.Html);
        Assert.Contains("data-testid=\"needs-attention-resolve\"", host.Html);
        Assert.DoesNotContain("data-testid=\"needs-attention-guidance-input\"", host.Html);
        Assert.DoesNotContain("data-testid=\"retry-guidance-pending\"", host.Html);

        await host.ClickAsync("needs-attention-resolve");
        await host.ChangeAsync("resolve-guidance", Guidance);
        await host.ClickAsync("resolve-dialog-confirm");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"retry-guidance-pending\"", StringComparison.Ordinal),
            "the pending guidance banner after retry");

        var ready = await ReadTaskAsync(seed.TaskId);
        Assert.Equal(WorkItemStatus.Ready, ready.Status);
        Assert.Equal(Guidance, ready.RetryGuidance);
        Assert.Equal(TaskRetryActors.Human, ready.RetryGuidanceActor);
        Assert.True(ready.RetryGuidancePending);
        Assert.Null(ready.RetryGuidanceAppliedAt);

        var pendingHtml = host.Html;
        var pendingRendered = WebUtility.HtmlDecode(pendingHtml);
        Assert.Contains("data-testid=\"retry-guidance-pending-item\"", pendingHtml);
        Assert.Contains("data-testid=\"retry-guidance-pending-text\"", pendingHtml);
        Assert.Contains("data-guidance-pending=\"true\"", pendingHtml);
        Assert.Contains("Guidance pending", pendingRendered);
        Assert.Contains(Guidance, pendingRendered);
        // The task is Ready now, so the blocked panel is gone; the banner is the only place the
        // pending state could be visible.
        Assert.DoesNotContain("data-testid=\"needs-attention\"", pendingHtml);

        // The next real claim must carry the note. This is the same Dapper path the supervisor
        // uses, not a hand-built TaskClaim.
        var queue = new DapperTaskQueue(Database.CreateFactory());
        var claim = await queue.TryClaimAsync(seed.ProjectId, "worker-guidance", TimeSpan.FromMinutes(5));
        Assert.NotNull(claim);
        Assert.Equal(seed.TaskId, claim.TaskId);
        Assert.Equal(Guidance, claim.Task.RetryGuidance);
        Assert.True(claim.Task.RetryGuidancePending);

        // The executor clears the pending flag after it renders the prompt (the same guarded
        // update RunExecutor.MarkRetryGuidanceAppliedAsync performs).
        await using (var db = Database.CreateDbContext())
        {
            await db.TaskItems
                .Where(row => row.Id == seed.TaskId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.RetryGuidancePending, false)
                    .SetProperty(row => row.RetryGuidanceAppliedAt, DateTimeOffset.UtcNow));
        }

        await host.InvokeAsync(() => host.Page.ReloadBoardAsync());
        // The claimed task is Running now, so its row lives on the In progress tab.
        await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });
        await host.InvokeAsync(() => host.Page.ReloadBoardAsync());
        await host.WaitForAsync(
            () => WebUtility.HtmlDecode(host.Html).Contains("Guidance applied to an earlier run", StringComparison.Ordinal),
            "the applied guidance state on the task row");

        var appliedHtml = host.Html;
        var appliedRendered = WebUtility.HtmlDecode(appliedHtml);
        Assert.DoesNotContain("data-testid=\"retry-guidance-pending\"", appliedHtml);
        Assert.Contains("data-testid=\"task-retry-guidance\"", appliedHtml);
        Assert.Contains("data-guidance-pending=\"false\"", appliedHtml);
        Assert.Contains("Guidance applied to an earlier run", appliedRendered);
        Assert.DoesNotContain("last run", appliedRendered);
        Assert.Contains(Guidance, appliedRendered);
    }

    [Fact]
    public async Task RetryWithoutGuidance_AfterAnAppliedNote_RetainsItAndLabelsItAsAnEarlierRun()
    {
        var seed = await SeedBlockedTaskAsync();
        await using var host = await BoardHost.StartAsync(Database, seed.ProjectId);

        // First retry carries a note, then a claim applies it (pending false, appliedAt set).
        await host.ClickAsync("needs-attention-resolve");
        await host.ChangeAsync("resolve-guidance", Guidance);
        await host.ClickAsync("resolve-dialog-confirm");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"retry-guidance-pending\"", StringComparison.Ordinal),
            "the pending guidance banner after retry");

        var appliedAt = DateTimeOffset.FromUnixTimeSeconds(
            DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeSeconds());
        await using (var db = Database.CreateDbContext())
        {
            await db.TaskItems
                .Where(row => row.Id == seed.TaskId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.RetryGuidancePending, false)
                    .SetProperty(row => row.RetryGuidanceAppliedAt, appliedAt));
        }

        // The run that received the note fails again, so the task blocks once more. A later retry
        // without a note keeps the note as history but does not deliver it to the next run, so the
        // board must not claim it was applied to the last run.
        await using (var db = Database.CreateDbContext())
        {
            await db.TaskItems
                .Where(row => row.Id == seed.TaskId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.Status, WorkItemStatus.Blocked)
                    .SetProperty(row => row.StopReason, TaskStopReason.VerifyFailed)
                    .SetProperty(row => row.StopDetail, "A later run failed without the note."));
        }

        await host.InvokeAsync(() => host.Page.ReloadBoardAsync());
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"needs-attention-guidance\"", StringComparison.Ordinal),
            "the retained note on the blocked task");
        Assert.Contains("Guidance applied to an earlier run", WebUtility.HtmlDecode(host.Html));

        await host.ClickAsync("needs-attention-resolve");
        await host.ClickAsync("resolve-option-retry");
        await host.ClickAsync("resolve-dialog-confirm");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-message\"", StringComparison.Ordinal),
            "the retry status message");

        var retained = await ReadTaskAsync(seed.TaskId);
        Assert.Equal(WorkItemStatus.Ready, retained.Status);
        Assert.Equal(Guidance, retained.RetryGuidance);
        Assert.False(retained.RetryGuidancePending);
        Assert.Equal(appliedAt, retained.RetryGuidanceAppliedAt);

        await host.InvokeAsync(() => host.Page.ReloadBoardAsync());
        await host.WaitForAsync(
            () => WebUtility.HtmlDecode(host.Html).Contains("Guidance applied to an earlier run", StringComparison.Ordinal),
            "the retained note labelled as an earlier run");
        var rendered = WebUtility.HtmlDecode(host.Html);
        Assert.DoesNotContain("last run", rendered);
        Assert.Contains(Guidance, rendered);
    }

    [Fact]
    public async Task RetryWithoutGuidance_KeepsTheCurrentBehaviorAndShowsNoPendingBanner()
    {
        var seed = await SeedBlockedTaskAsync();
        await using var host = await BoardHost.StartAsync(Database, seed.ProjectId);

        await host.ClickAsync("needs-attention-resolve");
        await host.ClickAsync("resolve-option-retry");
        await host.ClickAsync("resolve-dialog-confirm");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-message\"", StringComparison.Ordinal),
            "the retry status message");

        var ready = await ReadTaskAsync(seed.TaskId);
        Assert.Equal(WorkItemStatus.Ready, ready.Status);
        Assert.Null(ready.RetryGuidance);
        Assert.Null(ready.RetryGuidanceActor);
        Assert.False(ready.RetryGuidancePending);
        Assert.DoesNotContain("data-testid=\"retry-guidance-pending\"", host.Html);
        Assert.DoesNotContain("data-testid=\"task-retry-guidance\"", host.Html);
    }

    [Fact]
    public async Task RetryWithAnUnreadableNote_IsRejectedAndSaysWhyInsteadOfDroppingIt()
    {
        var seed = await SeedBlockedTaskAsync();
        await using var host = await BoardHost.StartAsync(Database, seed.ProjectId);

        // A note made only of control characters is non-blank input that would normalize to
        // nothing. The human must be told the note was not used instead of a silent no-note retry.
        await host.ClickAsync("needs-attention-resolve");
        await host.ChangeAsync("resolve-guidance", "\u0000\u0001\u0002");
        await host.ClickAsync("resolve-dialog-confirm");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"board-error\"", StringComparison.Ordinal),
            "the rejected-note error");

        var rendered = WebUtility.HtmlDecode(host.Html);
        Assert.Contains("no readable text", rendered);
        var blocked = await ReadTaskAsync(seed.TaskId);
        Assert.Equal(WorkItemStatus.Blocked, blocked.Status);
        Assert.Null(blocked.RetryGuidance);
        await using var db = Database.CreateDbContext();
        Assert.False(await db.RetryGuidanceAudits.AnyAsync(row => row.TaskId == seed.TaskId));
        Assert.Contains("data-testid=\"resolve-dialog\"", host.Html);
    }

    [Fact]
    public async Task TypedNoteWithThePlainRetryOption_StillRetriesWithoutANote()
    {
        var seed = await SeedBlockedTaskAsync();
        await using var host = await BoardHost.StartAsync(Database, seed.ProjectId);

        // A note only reaches the next prompt through the explicit retry-with-instructions action.
        // Typing it and choosing the plain Retry resolution must not silently attach advice.
        await host.ClickAsync("needs-attention-resolve");
        await host.ChangeAsync("resolve-guidance", "Typed but not submitted.");
        await host.ClickAsync("resolve-option-retry");
        await host.ClickAsync("resolve-dialog-confirm");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-message\"", StringComparison.Ordinal),
            "the retry status message");

        var ready = await ReadTaskAsync(seed.TaskId);
        Assert.Equal(WorkItemStatus.Ready, ready.Status);
        Assert.Null(ready.RetryGuidance);
        Assert.False(ready.RetryGuidancePending);
    }

    private async Task<SeededRetry> SeedBlockedTaskAsync()
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);

        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Failed,
            Attempt = 1,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-20),
            EndedAt = DateTimeOffset.UtcNow.AddMinutes(-16),
            FailureReason = RunFailureReason.VerifyFailed.ToString(),
            CostUsd = 0.4m
        };
        db.Runs.Add(run);

        var task = await db.TaskItems.SingleAsync(row => row.Id == graph.Task.Id);
        task.Status = WorkItemStatus.Blocked;
        task.StopReason = TaskStopReason.VerifyFailed;
        task.StopDetail = "Attempt 1 of 3 ended Failed (VerifyFailed); the task is blocked.";
        task.LeaseOwner = null;
        task.LeaseUntil = null;
        task.StartedAt = null;
        await db.SaveChangesAsync();

        return new SeededRetry(graph.Project.Id, task.Id);
    }

    private async Task<TaskItem> ReadTaskAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == taskId);
    }

    private sealed record SeededRetry(Guid ProjectId, Guid TaskId);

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

    /// <summary>Renders the real board over PostgreSQL with the real retry service.</summary>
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
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
            services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
            services.AddSingleton<NavigationManager>(new TestNavigationManager());

            HomeLiveRenderingTests.AddBoardServices(services);

            // The board reads and writes the real PostgreSQL fixture, and the retry is the real
            // TaskRetryService rather than a recorder.
            services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
            services.AddSingleton(time);
            services.AddSingleton(new SupervisorState(time));
            services.AddSingleton(new SupervisorSignal(time));
            services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
            services.AddSingleton(new ProjectLoopStore(factory, time));
            services.AddSingleton(new DapperTaskQueue(factory));
            services.AddSingleton<ITaskQueue>(new DapperTaskQueue(factory));
            services.AddSingleton<IDashboardService>(
                new DashboardService(factory, new OfflineOpenCodeClient(), new SupervisorState(time)));
            services.AddSingleton<ITaskService>(new TaskService(factory, time));
            services.AddSingleton<ITaskRetryService>(
                new TaskRetryService(
                    factory,
                    new RunEventStore(factory, time),
                    new SupervisorSignal(time),
                    new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
                    new ProjectLoopStore(factory, time),
                    time,
                    NullLogger<TaskRetryService>.Instance));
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

        public Task ChangeAsync(string testId, string value) =>
            _renderer.DispatchEventAsync(
                _home.ComponentId,
                "data-testid",
                testId,
                "onchange",
                new ChangeEventArgs { Value = value });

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
