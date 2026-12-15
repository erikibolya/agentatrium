using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Localization;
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
/// Rendered board proof for permanent task deletion: only CanManage admins see the controls on
/// rows, goal steps and the sidebar; the dialog requires the exact trimmed title; cancel performs
/// no write; success refreshes from persisted state; refusals and post-commit cleanup failures
/// keep the visible row with the real error in English and Czech.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class TaskDeleteBoardTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task AdminBoard_ShowsDeleteControls_RequiresExactTitle_CancelsWithoutWrite_ThenSuccessRefreshes()
    {
        using var repo = new ToyRepoFixture();
        SeededTaskDelete seeded;
        await using (var db = Database.CreateDbContext())
        {
            seeded = await TaskDeleteTestSupport.SeedTaskAsync(db, "board", "Delete me", repo.Path);
        }

        await using var host = await BoardHost.StartAsync(Database, seeded.Project.Id);
        var initial = host.Html;
        Assert.Contains("data-testid=\"task-delete\"", initial);
        Assert.Contains($"data-task-id=\"{seeded.Task.Id}\"", initial);
        Assert.Contains("Delete task Delete me permanently", WebUtility.HtmlDecode(initial));
        Assert.DoesNotContain("data-testid=\"task-delete-sidebar\"", initial);
        AssertNoNestedButtons(initial);

        await host.ClickAsync("task-row-select");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-delete-sidebar\"", StringComparison.Ordinal),
            "the selected-task sidebar delete control");
        await host.ClickAsync("task-delete-sidebar");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-delete-dialog\"", StringComparison.Ordinal),
            "the task delete confirmation dialog");

        var dialog = WebUtility.HtmlDecode(host.Html);
        Assert.Contains("Delete \"Delete me\" permanently?", dialog);
        Assert.Contains("This cannot be undone.", dialog);
        Assert.Contains("run history", dialog);
        Assert.Contains("atrium/<taskId>", dialog);
        Assert.Contains("Type the exact task title to confirm", dialog);
        Assert.Contains("The task title is case-sensitive.", dialog);
        Assert.Contains("task-delete-confirm", host.Html);
        Assert.True(IsDisabled(host.Html, "task-delete-confirm"));

        await host.InputAsync("task-delete-name", "delete me");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-delete-error\"", StringComparison.Ordinal),
            "the case-sensitive title mismatch error");
        Assert.Contains(
            "The task title does not match. Nothing was deleted.",
            WebUtility.HtmlDecode(host.Html));
        Assert.Contains("aria-invalid=\"true\"", host.Html);
        Assert.True(IsDisabled(host.Html, "task-delete-confirm"));

        await host.InputAsync("task-delete-name", "  Delete me  ");
        await host.WaitForAsync(
            () => !host.Html.Contains("data-testid=\"task-delete-error\"", StringComparison.Ordinal),
            "the trimmed matching title to clear the error");
        Assert.False(IsDisabled(host.Html, "task-delete-confirm"));

        await host.ClickAsync("task-delete-cancel");
        await host.WaitForAsync(
            () => !host.Html.Contains("data-testid=\"task-delete-dialog\"", StringComparison.Ordinal),
            "the dialog to close on cancel");
        Assert.Contains("data-testid=\"task-row\"", host.Html);
        Assert.Contains(seeded.Task.Id, host.Page.SnapshotTasks.Select(task => task.Id));
        await using (var verify = Database.CreateDbContext())
        {
            Assert.NotNull(await TaskDeleteTestSupport.ReadTaskAsync(verify, seeded.Task.Id));
        }

        await host.ClickAsync("task-delete");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-delete-name\"", StringComparison.Ordinal),
            "the delete dialog reopened from the row");
        await host.InputAsync("task-delete-name", "Delete me");
        await host.WaitForAsync(
            () => !IsDisabled(host.Html, "task-delete-confirm"),
            "the confirm button to enable for the exact title");
        await host.ClickAsync("task-delete-confirm");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-deleted\"", StringComparison.Ordinal),
            "the task deleted status");

        var after = WebUtility.HtmlDecode(host.Html);
        Assert.Contains("Task \"Delete me\" was permanently deleted.", after);
        Assert.DoesNotContain("data-testid=\"task-delete-dialog\"", host.Html);
        Assert.DoesNotContain("data-testid=\"task-row\"", host.Html);
        Assert.DoesNotContain("data-task-id=\"" + seeded.Task.Id + "\"", host.Html);
        Assert.DoesNotContain(seeded.Task.Id, host.Page.SnapshotTasks.Select(task => task.Id));
        Assert.Null(host.Page.SelectedTaskId);

        await using (var verify = Database.CreateDbContext())
        {
            Assert.Null(await TaskDeleteTestSupport.ReadTaskAsync(verify, seeded.Task.Id));
        }
    }

    [Fact]
    public async Task GoalSteps_ExposeDeleteControlsAsNonNestedSiblings_ForAdminOnly()
    {
        using var repo = new ToyRepoFixture();
        SeededTaskDelete goal;
        Guid childId;
        Guid secondChildId;
        await using (var db = Database.CreateDbContext())
        {
            goal = await TaskDeleteTestSupport.SeedTaskAsync(
                db,
                "goal-board",
                "Goal row",
                repo.Path,
                configureTask: task => task.Status = WorkItemStatus.Backlog);
            var child = new TaskItem
            {
                ProjectId = goal.Project.Id,
                RoleId = goal.Role.Id,
                ParentTaskId = goal.Task.Id,
                Title = "Goal step child",
                Description = "child",
                AcceptanceCriteria = "child",
                Status = WorkItemStatus.Ready
            };
            var secondChild = new TaskItem
            {
                ProjectId = goal.Project.Id,
                RoleId = goal.Role.Id,
                ParentTaskId = goal.Task.Id,
                Title = "Second goal step",
                Description = "child",
                AcceptanceCriteria = "child",
                Status = WorkItemStatus.Ready
            };
            db.TaskItems.AddRange(child, secondChild);
            await db.SaveChangesAsync();
            childId = child.Id;
            secondChildId = secondChild.Id;
        }

        await using (var adminHost = await BoardHost.StartAsync(Database, goal.Project.Id))
        {
            Assert.Contains("data-testid=\"goal-row\"", adminHost.Html);
            Assert.Contains("data-testid=\"task-delete\"", adminHost.Html);
            await adminHost.ClickAsync("goal-toggle");
            await adminHost.WaitForAsync(
                () => adminHost.Html.Contains("data-testid=\"goal-steps\"", StringComparison.Ordinal),
                "the expanded goal steps");
            var html = adminHost.Html;
            Assert.Contains("data-testid=\"goal-steps\"", html);
            Assert.Contains($"data-task-id=\"{childId}\"", html);
            Assert.Contains($"data-task-id=\"{secondChildId}\"", html);
            Assert.True(Count(html, "data-testid=\"task-delete\"") >= 3);
            AssertNoNestedButtons(html);
        }

        await using (var memberHost = await BoardHost.StartAsync(
                         Database,
                         goal.Project.Id,
                         access: new NonAdminProjectAccess()))
        {
            Assert.Contains("data-testid=\"goal-row\"", memberHost.Html);
            Assert.DoesNotContain("data-testid=\"task-delete\"", memberHost.Html);
            await memberHost.ClickAsync("goal-toggle");
            await memberHost.WaitForAsync(
                () => memberHost.Html.Contains("data-testid=\"goal-steps\"", StringComparison.Ordinal),
                "the expanded goal steps for a member");
            Assert.DoesNotContain("data-testid=\"task-delete\"", memberHost.Html);
            await memberHost.ClickAsync("task-row-select");
            await memberHost.WaitForAsync(
                () => memberHost.Html.Contains("data-testid=\"sidebar-priority\"", StringComparison.Ordinal),
                "the member-selected task sidebar");
            Assert.DoesNotContain("data-testid=\"task-delete-sidebar\"", memberHost.Html);
            Assert.DoesNotContain("data-testid=\"task-delete-dialog\"", memberHost.Html);
        }
    }

    [Fact]
    public async Task Refusal_KeepsTheTaskVisibleInTheDialogWithTheRealError()
    {
        using var repo = new ToyRepoFixture();
        SeededTaskDelete seeded;
        await using (var db = Database.CreateDbContext())
        {
            seeded = await TaskDeleteTestSupport.SeedTaskAsync(
                db,
                "refusal-board",
                "Leased task",
                repo.Path,
                configureTask: task =>
                {
                    task.LeaseOwner = "supervisor-live";
                    task.LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(15);
                });
        }

        await using var host = await BoardHost.StartAsync(Database, seeded.Project.Id);
        await host.ClickAsync("task-delete");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-delete-dialog\"", StringComparison.Ordinal),
            "the delete dialog");
        await host.InputAsync("task-delete-name", "Leased task");
        await host.WaitForAsync(
            () => !IsDisabled(host.Html, "task-delete-confirm"),
            "the confirm button to enable");
        await host.ClickAsync("task-delete-confirm");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-delete-error\"", StringComparison.Ordinal),
            "the live-lease refusal in the dialog");

        var rendered = WebUtility.HtmlDecode(host.Html);
        Assert.Contains("data-testid=\"task-delete-dialog\"", host.Html);
        Assert.Contains("The task could not be deleted.", rendered);
        Assert.Contains("live lease", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Leased task", rendered);
        Assert.Contains($"data-task-id=\"{seeded.Task.Id}\"", host.Html);
        Assert.Contains(seeded.Task.Id, host.Page.SnapshotTasks.Select(task => task.Id));
        Assert.DoesNotContain("data-testid=\"task-deleted\"", host.Html);

        await using var verify = Database.CreateDbContext();
        Assert.NotNull(await TaskDeleteTestSupport.ReadTaskAsync(verify, seeded.Task.Id));
    }

    [Fact]
    public async Task PartialCleanupFailure_KeepsTheVisibleRowAndShowsTheFailedPath()
    {
        using var repo = new ToyRepoFixture();
        SeededTaskDelete seeded;
        string worktreePath;

        await using (var db = Database.CreateDbContext())
        {
            seeded = await TaskDeleteTestSupport.SeedTaskAsync(db, "partial-board", "Sticky artifact task", repo.Path);
            worktreePath = Path.Combine(repo.Path, ".atrium", "worktrees", seeded.Task.Id.ToString("N"));
            db.Runs.Add(new Run
            {
                TaskId = seeded.Task.Id,
                AgentInstanceId = seeded.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = DateTimeOffset.UtcNow.AddHours(-2),
                EndedAt = DateTimeOffset.UtcNow.AddHours(-1),
                WorktreePath = worktreePath,
                BranchName = "atrium/" + seeded.Task.Id.ToString("N")
            });
            await db.SaveChangesAsync();
        }
        Directory.CreateDirectory(worktreePath);

        var failingWorktrees = new FailingRemoveWorktreeService(
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            "simulated worktree lock");
        await using var host = await BoardHost.StartAsync(
            Database,
            seeded.Project.Id,
            worktrees: failingWorktrees);

        await host.ClickAsync("task-delete");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-delete-dialog\"", StringComparison.Ordinal),
            "the delete dialog");
        await host.InputAsync("task-delete-name", "Sticky artifact task");
        await host.WaitForAsync(
            () => !IsDisabled(host.Html, "task-delete-confirm"),
            "the confirm button to enable");
        await host.ClickAsync("task-delete-confirm");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-delete-error\"", StringComparison.Ordinal),
            "the partial cleanup failure error");

        var rendered = WebUtility.HtmlDecode(host.Html);
        Assert.Contains("data-testid=\"task-delete-dialog\"", host.Html);
        Assert.Contains("Task could not be deleted", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(worktreePath, rendered);
        Assert.Contains("simulated worktree lock", rendered);
        Assert.Contains($"data-task-id=\"{seeded.Task.Id}\"", host.Html);
        Assert.Contains(seeded.Task.Id, host.Page.SnapshotTasks.Select(task => task.Id));
        Assert.DoesNotContain("data-testid=\"task-deleted\"", host.Html);

        // The row transaction committed before cleanup failed; the board keeps the last snapshot
        // until the human refreshes, instead of pretending full success or hiding the error.
        await using var verify = Database.CreateDbContext();
        Assert.Null(await TaskDeleteTestSupport.ReadTaskAsync(verify, seeded.Task.Id));
    }

    [Fact]
    public async Task CzechBoard_RendersTheCzechDialogWarningAndErrorCopy()
    {
        using var culture = new CultureScope("cs");
        using var repo = new ToyRepoFixture();
        SeededTaskDelete seeded;
        await using (var db = Database.CreateDbContext())
        {
            seeded = await TaskDeleteTestSupport.SeedTaskAsync(
                db,
                "czech-board",
                "Smazat mě",
                repo.Path,
                configureTask: task =>
                {
                    task.LeaseOwner = "supervisor-live";
                    task.LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(15);
                });
        }

        await using var host = await BoardHost.StartAsync(Database, seeded.Project.Id);
        var initial = WebUtility.HtmlDecode(host.Html);
        Assert.Contains(CzechText.Instance.Task.Delete, initial);

        await host.ClickAsync("task-delete");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-delete-dialog\"", StringComparison.Ordinal),
            "the Czech delete dialog");
        var dialog = WebUtility.HtmlDecode(host.Html);
        Assert.Contains(
            string.Format(CultureInfo.InvariantCulture, CzechText.Instance.Task.DeleteTitle, "Smazat mě"),
            dialog);
        Assert.Contains(CzechText.Instance.Task.DeleteWarning, dialog);
        Assert.Contains(CzechText.Instance.Task.DeleteNameLabel, dialog);
        Assert.Contains(CzechText.Instance.Task.DeleteNameCaseSensitive, dialog);

        await host.InputAsync("task-delete-name", "smazat mě");
        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-delete-error\"", StringComparison.Ordinal),
            "the Czech title mismatch error");
        Assert.Contains(CzechText.Instance.Task.DeleteNameMismatch, WebUtility.HtmlDecode(host.Html));

        await host.InputAsync("task-delete-name", "Smazat mě");
        await host.WaitForAsync(
            () => !IsDisabled(host.Html, "task-delete-confirm"),
            "the Czech confirm button to enable");
        await host.ClickAsync("task-delete-confirm");
        await host.WaitForAsync(
            () => host.Html.Contains("data-reason=\"live_lease\"", StringComparison.Ordinal),
            "the Czech server refusal error");

        var errorHtml = WebUtility.HtmlDecode(host.Html);
        Assert.Contains(CzechText.Instance.Task.DeleteError, errorHtml);
        Assert.Contains("live lease", errorHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-testid=\"task-delete-dialog\"", host.Html);

        await using var verify = Database.CreateDbContext();
        Assert.NotNull(await TaskDeleteTestSupport.ReadTaskAsync(verify, seeded.Task.Id));
    }

    private static bool IsDisabled(string html, string testId) =>
        Regex.IsMatch(TagFor(html, testId), @"\sdisabled(?=>|\s)");

    private static string TagFor(string html, string testId)
    {
        var match = Regex.Match(
            html,
            "<button[^>]*data-testid=\"" + Regex.Escape(testId) + "\"[^>]*>",
            RegexOptions.Singleline);
        Assert.True(match.Success, $"No button with data-testid=\"{testId}\".");
        return match.Value;
    }

    private static void AssertNoNestedButtons(string html)
    {
        var depth = 0;
        foreach (Match match in Regex.Matches(html, "<(/?)(button)\\b[^>]*>", RegexOptions.IgnoreCase))
        {
            if (match.Groups[1].Value == "/")
            {
                depth--;
                Assert.True(depth >= 0, "Closing a button that was never opened.");
                continue;
            }

            depth++;
            Assert.True(depth <= 1, "A button was nested inside another button.");
        }

        Assert.Equal(0, depth);
    }

    private static int Count(string html, string value) =>
        html.Split(value, StringSplitOptions.None).Length - 1;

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
            Task.FromException<OpenCodeSessionTranscript>(
                new OpenCodeSessionNotFoundException(sessionId));
    }

    private sealed class StubRunQueryService : IRunQueryService
    {
        public Task<RunDetail?> GetAsync(Guid runId, CancellationToken cancellationToken = default) =>
            Task.FromResult<RunDetail?>(null);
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

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _previousCulture;
        private readonly CultureInfo _previousUiCulture;

        public CultureScope(string culture)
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

    /// <summary>Renders the real board and delete dialog over PostgreSQL.</summary>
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

        public static async Task<BoardHost> StartAsync(
            DatabaseHarness database,
            Guid projectId,
            IProjectAccess? access = null,
            IWorktreeService? worktrees = null)
        {
            var factory = database.CreateFactory();
            var time = TimeProvider.System;
            var resolvedAccess = access ?? new AdminProjectAccess();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
            services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
            services.AddSingleton<NavigationManager>(new StubNavigationManager());

            HomeLiveRenderingTests.AddBoardServices(services);

            services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
            services.AddSingleton(time);
            services.AddSingleton(new SupervisorState(time));
            services.AddSingleton(new SupervisorSignal(time));
            services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
            services.AddSingleton(new ProjectLoopStore(factory, time));
            services.AddSingleton(new DapperTaskQueue(factory));
            services.AddSingleton<ITaskQueue>(new DapperTaskQueue(factory));
            services.AddSingleton<IDashboardService>(
                new DashboardService(
                    factory,
                    new OfflineOpenCodeClient(),
                    new SupervisorState(time),
                    access: resolvedAccess));
            services.AddSingleton<ITaskService>(new TaskService(factory, time, resolvedAccess));
            services.AddSingleton<ITaskRetryService>(new NoopTaskRetryService());
            services.AddSingleton<ITaskDeleteService>(
                new TaskDeleteService(
                    factory,
                    worktrees ?? new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
                    time,
                    NullLogger<TaskDeleteService>.Instance,
                    resolvedAccess));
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

        public async Task InputAsync(string testId, string value)
        {
            Task nextRender = Task.CompletedTask;

            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                nextRender = _renderer.NextRenderAsync();
                await _renderer.DispatchEventAsync(
                    _home.ComponentId,
                    "data-testid",
                    testId,
                    "oninput",
                    new ChangeEventArgs { Value = value });
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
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
