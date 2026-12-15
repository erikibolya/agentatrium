#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The board's boost entry point is a real button that must open the dialog and create the
/// externalists. A failure used to render nothing at all, so these tests drive the rendered
/// controls and assert the visible result and the persisted rows instead of calling the service.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class TemporaryBoostFlowTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task ClickingTheHeaderBoost_OpensTheDialogWithTheProjectRoles()
    {
        var time = TimeProvider.System;
        var (project, role) = await SeedProjectAsync(time);
        await using var host = await BoostHost.StartAsync(Database.CreateFactory(), time, project.Id);

        await host.WaitForAsync(html => html.Contains("data-testid=\"boost-button-sidebar\"", StringComparison.Ordinal));

        await host.ClickAsync("boost-button-sidebar");

        await host.WaitForAsync(html => html.Contains("data-testid=\"temporary-boost-dialog\"", StringComparison.Ordinal));
        var html = host.Html;
        Assert.Contains("Temporary boost", html);
        Assert.Contains($"data-testid=\"temporary-boost-role\"", html);
        Assert.Contains(role.Name, html);
        Assert.Contains("data-testid=\"temporary-boost-start\"", html);
    }

    [Fact]
    public async Task StartingTheBoost_FromTheDialog_CreatesTemporaryAgentsAndShowsTheCountdownMessage()
    {
        var time = TimeProvider.System;
        var (project, _) = await SeedProjectAsync(time);
        await using var host = await BoostHost.StartAsync(Database.CreateFactory(), time, project.Id);

        await host.WaitForAsync(html => html.Contains("data-testid=\"boost-button-sidebar\"", StringComparison.Ordinal));
        await host.ClickAsync("boost-button-sidebar");
        await host.WaitForAsync(html => html.Contains("data-testid=\"temporary-boost-dialog\"", StringComparison.Ordinal));

        await host.ClickAsync("temporary-boost-start");

        await host.WaitForAsync(html => html.Contains("data-testid=\"boost-success\"", StringComparison.Ordinal));
        Assert.Contains("temporary externalist", host.Html);

        await using var verify = Database.CreateDbContext();
        var agents = await verify.Agents
            .AsNoTracking()
            .Where(agent => agent.ProjectId == project.Id && agent.TemporaryUntil != null)
            .ToListAsync();
        Assert.Equal(2, agents.Count);
        Assert.All(agents, agent => Assert.True(agent.TemporaryUntil > time.GetUtcNow()));
        Assert.All(agents, agent => Assert.Equal("Externist", agent.DisplayName.Split(' ')[0]));
    }

    [Fact]
    public async Task StartingTheBoostFromTheDialog_RecordsTheSignedInAccountAsTheBoostActor()
    {
        var time = TimeProvider.System;
        var (project, _) = await SeedProjectAsync(time);
        var accountId = Guid.NewGuid();
        var current = new MutableCurrentAccount(accountId);
        await using var host = await BoostHost.StartAsync(
            Database.CreateFactory(),
            time,
            project.Id,
            currentAccount: current);

        await host.WaitForAsync(html => html.Contains("data-testid=\"boost-button-sidebar\"", StringComparison.Ordinal));
        await host.ClickAsync("boost-button-sidebar");
        await host.WaitForAsync(html => html.Contains("data-testid=\"temporary-boost-dialog\"", StringComparison.Ordinal));
        await host.ClickAsync("temporary-boost-start");
        await host.WaitForAsync(html => html.Contains("data-testid=\"boost-success\"", StringComparison.Ordinal));

        var expectedActor = accountId.ToString("N");
        await using var verify = Database.CreateDbContext();
        var boost = await verify.TemporaryBoosts.AsNoTracking()
            .SingleAsync(row => row.ProjectId == project.Id);
        Assert.Equal(expectedActor, boost.CreatedBy);
        var actors = await verify.TemporaryBoostEvents.AsNoTracking()
            .Where(row => row.BoostId == boost.Id)
            .Select(row => row.Actor)
            .ToListAsync();
        Assert.NotEmpty(actors);
        Assert.All(actors, actor => Assert.Equal(expectedActor, actor));
    }

    [Fact]
    public async Task TaskSetMode_RevealsTheSnapshotControls_AndStartsASnapshotBoost()
    {
        var time = TimeProvider.System;
        var (project, role) = await SeedProjectAsync(time, readyTasks: 2);
        await using var host = await BoostHost.StartAsync(Database.CreateFactory(), time, project.Id);

        await host.WaitForAsync(html => html.Contains("data-testid=\"boost-button-sidebar\"", StringComparison.Ordinal));
        await host.ClickAsync("boost-button-sidebar");
        await host.WaitForAsync(html => html.Contains("data-testid=\"temporary-boost-dialog\"", StringComparison.Ordinal));
        await host.WaitForAsync(html => html.Contains("data-testid=\"temporary-boost-preview\"", StringComparison.Ordinal));

        Assert.Contains("data-testid=\"temporary-boost-mode-task-set\"", host.Html);
        Assert.Contains("data-testid=\"temporary-boost-worker-cap\"", host.Html);
        Assert.Contains("reserved", host.Html);

        await host.ChangeAsync("temporary-boost-mode-task-set", new ChangeEventArgs { Value = true });
        await host.WaitForAsync(html => html.Contains("data-testid=\"temporary-boost-task-set\"", StringComparison.Ordinal));

        await host.ClickAsync("temporary-boost-start");
        await host.WaitForAsync(html => html.Contains("data-testid=\"boost-success\"", StringComparison.Ordinal));

        await using var verify = Database.CreateDbContext();
        var boost = await verify.TemporaryBoosts.AsNoTracking().SingleAsync(row => row.ProjectId == project.Id);
        Assert.Equal(TemporaryBoostMode.TaskSet, boost.Mode);
        Assert.Equal(TemporaryBoostStatus.Active, boost.Status);
        Assert.Equal(2, boost.TaskSetTaskIds.Count);
        Assert.Equal(
            2,
            await verify.TaskItems.CountAsync(task =>
                boost.TaskSetTaskIds.Contains(task.Id) && task.ProjectId == project.Id));
        var agents = await verify.Agents.AsNoTracking()
            .Where(agent => agent.TemporaryBoostId == boost.Id)
            .ToListAsync();
        Assert.Equal(2, agents.Count);
    }

    [Fact]
    public async Task StoppingTheBoostFromTheDialog_RemovesTheTemporaryAgents()
    {
        var time = TimeProvider.System;
        var (project, _) = await SeedProjectAsync(time);
        await using var host = await BoostHost.StartAsync(Database.CreateFactory(), time, project.Id);

        await host.WaitForAsync(html => html.Contains("data-testid=\"boost-button-sidebar\"", StringComparison.Ordinal));
        await host.ClickAsync("boost-button-sidebar");
        await host.WaitForAsync(html => html.Contains("data-testid=\"temporary-boost-dialog\"", StringComparison.Ordinal));
        await host.ClickAsync("temporary-boost-start");
        await host.WaitForAsync(html => html.Contains("data-testid=\"temporary-boost-stop\"", StringComparison.Ordinal));

        // With a single boost the control stays the singular "Stop now" and there is no
        // multi-boost scope warning; the aggregate-only wording must not leak into this case.
        Assert.Contains("Stop now", host.Html);
        Assert.DoesNotContain("One Stop action ends all", host.Html);

        await host.ClickAsync("temporary-boost-stop");
        await host.WaitForAsync(html => html.Contains("data-testid=\"temporary-boost-stop-confirm\"", StringComparison.Ordinal));
        Assert.Contains("Stop the temporary boost?", host.Html);
        Assert.Contains("permanent roster", host.Html);

        // The first click only asks; the persisted boost must still be active until confirmation.
        await using (var beforeConfirm = Database.CreateDbContext())
        {
            Assert.Equal(
                TemporaryBoostStatus.Active,
                (await beforeConfirm.TemporaryBoosts.AsNoTracking().SingleAsync(row => row.ProjectId == project.Id)).Status);
        }

        await host.ClickAsync("temporary-boost-stop-confirm-button");
        await host.WaitForAsync(html => html.Contains("Stopped 2 temporary externalist", StringComparison.Ordinal));

        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.Agents.AnyAsync(agent =>
            agent.ProjectId == project.Id && agent.TemporaryBoostId != null));
        Assert.Equal(
            TemporaryBoostStatus.Stopped,
            (await verify.TemporaryBoosts.AsNoTracking().SingleAsync(row => row.ProjectId == project.Id)).Status);
    }

    [Fact]
    public async Task StopAllFromTheDialog_EndsEveryActiveBoost()
    {
        var time = TimeProvider.System;
        var (project, role) = await SeedProjectAsync(time);
        var boostService = new TemporaryBoostService(
            Database.CreateFactory(),
            new SupervisorSignal(time),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            time);

        // Two boosts can run at once. The dialog's status is an aggregate, so one Stop action must
        // end both instead of stopping the first and hiding the control while the other keeps
        // consuming capacity.
        var first = await boostService.StartAsync(
            project.Id,
            TemporaryBoostStartRequest.Duration(role.Id, 2, 30));
        var second = await boostService.StartAsync(
            project.Id,
            TemporaryBoostStartRequest.Duration(role.Id, 2, 30));
        Assert.True(first.Succeeded, first.Error);
        Assert.True(second.Succeeded, second.Error);
        Assert.Equal(2, second.Boost!.GrantedAgents);

        await using var host = await BoostHost.StartAsync(Database.CreateFactory(), time, project.Id);
        await host.WaitForAsync(html => html.Contains("data-testid=\"boost-button-sidebar\"", StringComparison.Ordinal));
        await host.ClickAsync("boost-button-sidebar");
        await host.WaitForAsync(html => html.Contains("data-testid=\"temporary-boost-stop\"", StringComparison.Ordinal));

        var html = host.Html;
        Assert.Contains("4 temporary externalist(s) active", html);
        Assert.Contains("2 active boosts", html);
        Assert.Contains("One Stop action ends all 2 active boosts.", html);
        Assert.Contains("Stop all", html);

        await host.ClickAsync("temporary-boost-stop");
        await host.WaitForAsync(html => html.Contains("data-testid=\"temporary-boost-stop-confirm-button\"", StringComparison.Ordinal));
        await host.ClickAsync("temporary-boost-stop-confirm-button");
        await host.WaitForAsync(html => html.Contains("Stopped 4 temporary externalist", StringComparison.Ordinal));

        await using var verify = Database.CreateDbContext();
        Assert.Equal(
            2,
            await verify.TemporaryBoosts.CountAsync(row =>
                row.ProjectId == project.Id && row.Status == TemporaryBoostStatus.Stopped));
        Assert.False(await verify.Agents.AnyAsync(agent =>
            agent.ProjectId == project.Id && agent.TemporaryBoostId != null));
    }

    [Fact]
    public async Task AutoMode_StartsWithOnlyADurationAndCeiling_AndStaffsTheWaitingRole()
    {
        var time = TimeProvider.System;
        var (project, role) = await SeedProjectAsync(time, readyTasks: 2);
        await using var host = await BoostHost.StartAsync(Database.CreateFactory(), time, project.Id);

        await host.WaitForAsync(html => html.Contains("data-testid=\"boost-button-sidebar\"", StringComparison.Ordinal));
        await host.ClickAsync("boost-button-sidebar");
        await host.WaitForAsync(html => html.Contains("data-testid=\"temporary-boost-dialog\"", StringComparison.Ordinal));

        await host.ChangeAsync("temporary-boost-mode-auto", new ChangeEventArgs { Value = true });
        await host.WaitForAsync(html => html.Contains("data-testid=\"temporary-boost-ceiling\"", StringComparison.Ordinal));

        // Auto mode asks for a bounded duration and a ceiling only: no fixed role or count.
        Assert.Contains("data-testid=\"temporary-boost-duration\"", host.Html);
        Assert.Contains("data-testid=\"temporary-boost-ceiling\"", host.Html);
        Assert.DoesNotContain("data-testid=\"temporary-boost-role\"", host.Html);
        Assert.DoesNotContain("data-testid=\"temporary-boost-count\"", host.Html);

        await host.ClickAsync("temporary-boost-start");
        await host.WaitForAsync(html => html.Contains("data-testid=\"boost-success\"", StringComparison.Ordinal));
        await host.WaitForAsync(html => html.Contains("data-testid=\"temporary-boost-active-roles\"", StringComparison.Ordinal));

        // The active card shows the composition the scheduler actually staffed and the physical
        // work lanes in use, not the request. The default worker width is 8 with one reviewer lane
        // reserved, so two externalists leave five free work lanes.
        Assert.Contains($"{role.Name} × 2", host.Html);
        await host.WaitForAsync(html => html.Contains("data-testid=\"temporary-boost-active-capacity\"", StringComparison.Ordinal));
        Assert.Contains("2 of 7 work lane(s) used", host.Html);
        Assert.Contains("5 free", host.Html);

        await using var verify = Database.CreateDbContext();
        var boost = await verify.TemporaryBoosts.AsNoTracking().SingleAsync(row => row.ProjectId == project.Id);
        Assert.Equal(TemporaryBoostMode.Auto, boost.Mode);
        Assert.Equal(TemporaryBoostStatus.Active, boost.Status);
        Assert.Equal(4, boost.Ceiling);
        Assert.Equal(2, boost.GrantedAgents);
        Assert.Equal(
            2,
            await verify.Agents.CountAsync(agent =>
                agent.ProjectId == project.Id
                && agent.TemporaryBoostId == boost.Id
                && agent.RoleId == role.Id));
    }

    [Fact]
    public async Task Board_RendersTheActiveBoostBadgeWithCountdownAndTaskSetProgress()
    {
        var time = TimeProvider.System;
        var (project, _) = await SeedProjectAsync(time);
        var boostId = Guid.NewGuid();
        var summaries = new TemporaryBoostSummary[]
        {
            new(
                boostId,
                TemporaryBoostMode.TaskSet,
                GrantedAgents: 2,
                ExpiresAt: null,
                RemainingTaskSetTasks: 1,
                Warning: null,
                TaskSetSize: 4)
        };

        await using var host = await BoostHost.StartAsync(
            Database.CreateFactory(),
            time,
            project.Id,
            canManage: true,
            boosts: summaries);
        await host.WaitForAsync(html => html.Contains("data-testid=\"board-active-boost-badge\"", StringComparison.Ordinal));

        var html = host.Html;
        Assert.Contains("data-active-boost-count=\"1\"", html);
        Assert.Contains("data-active-boost-agents=\"2\"", html);
        Assert.Contains("data-testid=\"board-active-boost-countdown\"", html);
        Assert.Contains("Ends when the task set is terminal", html);
        Assert.Contains("3 of 4 task(s) done · 1 left", html);
        Assert.Contains("aria-valuenow=\"3\"", html);
        Assert.Contains("width: 75%", html);
        Assert.Contains("data-testid=\"board-active-boost-manage\"", html);
        Assert.Contains("data-testid=\"board-active-boost-stop\"", html);
        Assert.Contains("data-testid=\"boost-button-sidebar\"", html);
    }

    [Fact]
    public async Task NonManager_SeesNoTemporaryCapacityActionOrBadge()
    {
        var time = TimeProvider.System;
        var (project, _) = await SeedProjectAsync(time);
        var summaries = new TemporaryBoostSummary[]
        {
            new(
                Guid.NewGuid(),
                TemporaryBoostMode.Duration,
                GrantedAgents: 2,
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(20),
                RemainingTaskSetTasks: null,
                Warning: null)
        };

        await using var host = await BoostHost.StartAsync(
            Database.CreateFactory(),
            time,
            project.Id,
            canManage: false,
            boosts: summaries);
        await host.WaitForAsync(html => html.Contains("data-testid=\"board\"", StringComparison.Ordinal));

        var html = host.Html;
        Assert.DoesNotContain("boost-button-header", html);
        Assert.DoesNotContain("boost-button-sidebar", html);
        Assert.DoesNotContain("board-active-boost-badge", html);
        Assert.DoesNotContain("Temporary boost", html);
    }

    [Fact]
    public async Task HiringWithStaleTemporaryExternalist_ParksTheRowAndPreviewMatchesThePersistedDesk()
    {
        var time = TimeProvider.System;
        var now = time.GetUtcNow();
        var (project, role) = await SeedProjectAsync(time);
        Guid staleAgentId;
        await using (var db = Database.CreateDbContext())
        {
            var permanent = new AgentInstance
            {
                ProjectId = project.Id,
                RoleId = role.Id,
                DisplayName = "Permanent",
                Initials = "PE",
                Color = "#b8f36b",
                Avatar = AgentAvatars.Default.Id,
                DeskIndex = 0,
                State = AgentState.Idle
            };
            var expiredBoost = new TemporaryBoost
            {
                ProjectId = project.Id,
                Mode = TemporaryBoostMode.Duration,
                Status = TemporaryBoostStatus.Expired,
                RequestedAgents = 1,
                GrantedAgents = 1,
                CreatedAt = now.AddHours(-2),
                ExpiresAt = now.AddMinutes(-30),
                CompletedAt = now.AddMinutes(-30),
                StatusChangedAt = now.AddMinutes(-30)
            };
            var staleAgent = new AgentInstance
            {
                ProjectId = project.Id,
                RoleId = role.Id,
                DisplayName = "Externist 2",
                Initials = "EX2",
                Color = "#fbbf24",
                Avatar = AgentAvatars.Default.Id,
                DeskIndex = 1,
                State = AgentState.Idle,
                TemporaryUntil = now.AddMinutes(-30),
                TemporaryBoostId = expiredBoost.Id
            };
            db.TemporaryBoosts.Add(expiredBoost);
            db.Agents.AddRange(permanent, staleAgent);
            await db.SaveChangesAsync();
            staleAgentId = staleAgent.Id;
        }

        await using var host = await BoostHost.StartAsync(Database.CreateFactory(), time, project.Id);
        await host.WaitForAsync(html => html.Contains("data-testid=\"hire-button-sidebar\"", StringComparison.Ordinal));
        await host.ClickAsync("hire-button-sidebar");
        await host.WaitForAsync(html => html.Contains("data-testid=\"hire-modal\"", StringComparison.Ordinal));

        Assert.DoesNotContain("data-testid=\"hire-error\"", host.Html);
        var deskStart = host.Html.IndexOf("data-testid=\"hire-preview-desk\"", StringComparison.Ordinal);
        Assert.True(deskStart >= 0);
        var deskMarkup = host.Html.Substring(deskStart, Math.Min(160, host.Html.Length - deskStart));
        Assert.Contains("#2", deskMarkup);

        await host.InputAsync("hire-name", "Nova Reed");
        await host.ClickAsync("hire-confirm");
        await host.WaitForAsync(html => html.Contains("data-testid=\"hire-success\"", StringComparison.Ordinal));

        Assert.DoesNotContain("data-testid=\"hire-error\"", host.Html);
        Assert.DoesNotContain(UiText.Hire.SaveFailed, host.Html);

        await using var verify = Database.CreateDbContext();
        var rows = await verify.Agents.AsNoTracking()
            .Where(agent => agent.ProjectId == project.Id)
            .ToListAsync();
        Assert.Equal(3, rows.Count);
        var hired = Assert.Single(rows, agent => agent.DisplayName == "Nova Reed");
        Assert.Equal(1, hired.DeskIndex);
        Assert.Null(hired.TemporaryBoostId);
        var parkedStale = Assert.Single(rows, agent => agent.Id == staleAgentId);
        Assert.True(parkedStale.DeskIndex >= 100_000);
        Assert.Equal(3, rows.Select(agent => agent.DeskIndex).Distinct().Count());
    }

    private async Task<(Project Project, Role Role)> SeedProjectAsync(
        TimeProvider time,
        int readyTasks = 0)
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = "board-boost-" + suffix,
            RepoPath = "/tmp/board-boost-" + suffix,
            DefaultBranch = "dev",
            CreatedAt = time.GetUtcNow()
        };
        var role = new Role
        {
            Name = "boost-role-" + suffix,
            AgentName = "build",
            Model = "fake/fake-model",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        db.Add(project);
        db.Add(role);
        await db.SaveChangesAsync();

        for (var index = 0; index < readyTasks; index++)
        {
            db.TaskItems.Add(new TaskItem
            {
                ProjectId = project.Id,
                RoleId = role.Id,
                Title = $"Board boost task {index + 1}",
                Description = "Do it.",
                AcceptanceCriteria = "Done.",
                Status = WorkItemStatus.Ready,
                Priority = 1,
                CreatedAt = time.GetUtcNow().AddSeconds(index),
                AvailableAt = time.GetUtcNow()
            });
        }

        await db.SaveChangesAsync();
        return (project, role);
    }

    private sealed class BoostHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly RenderedComponent<Home> _home;
        private readonly ParameterView _parameters;

        private BoostHost(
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
                await _home.Component.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task ChangeAsync(string testId, ChangeEventArgs args)
        {
            Task nextRender = Task.CompletedTask;

            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                nextRender = _renderer.NextRenderAsync();
                await _renderer.DispatchEventAsync(
                    _home.ComponentId,
                    "data-testid",
                    testId,
                    "onchange",
                    args);
                await _home.Component.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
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
                await _home.Component.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public Task WaitForAsync(Func<string, bool> condition) =>
            BoundedWait.UntilAsync(() => condition(Html), "the expected boost markup");

        public async Task InvokeAsync(Func<Task> action)
        {
            Task nextRender = Task.CompletedTask;

            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                await action();
                nextRender = _renderer.NextRenderAsync();
                await _home.Component.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public static async Task<BoostHost> StartAsync(
            IDbContextFactory<AtriumDbContext> factory,
            TimeProvider time,
            Guid projectId,
            bool canManage = true,
            IReadOnlyList<TemporaryBoostSummary>? boosts = null,
            ICurrentAccount? currentAccount = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
            services.AddSingleton<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>(
                new TestWebHostEnvironment());
            var js = new FakeJSRuntime();
            services.AddSingleton<IJSRuntime>(js);
            services.AddSingleton<NavigationManager>(new BoostNavigationManager());
            services.AddSingleton<IDashboardService>(new FixedDashboardService(
                OfficeTestSupport.CreateSnapshot(projectId) with
                {
                    CanManage = canManage,
                    TemporaryBoosts = boosts
                }));
            services.AddSingleton<IRunQueryService>(new NullRunQueryService());
            services.AddSingleton<ITaskIntakeService>(new StubTaskIntakeService());
            services.AddSingleton<ITaskService>(new StubTaskService());
            services.AddSingleton<ITaskRetryService>(new StubTaskRetryService());
            services.AddSingleton<IProjectDirectory>(new EmptyProjectDirectory());
            services.AddSingleton<IDeskTranscriptService>(new EmptyDeskTranscriptService());
            services.AddSingleton<IReviewService, StubReviewService>();
            services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
            services.AddSingleton(time);
            OfficeTestSupport.AddLoopServices(services);
            services.AddSingleton(Options.Create(new SupervisorOptions()));
            services.AddSingleton(new ProjectSettingsService(
                factory,
                new SupervisorSignal(time),
                new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
                Options.Create(new SupervisorOptions()),
                time));
            services.AddSingleton(new TemporaryBoostService(
                factory,
                new SupervisorSignal(time),
                new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
                time,
                access: null,
                queue: new AgentAtrium.Infrastructure.Data.Queue.DapperTaskQueue(factory, time)));
            if (currentAccount is not null)
            {
                services.AddSingleton(currentAccount);
                services.AddScoped<IProjectAccess>(
                    _ => new ProjectAccessService(factory, currentAccount));
            }

            services.AddRazorComponents();

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["RefreshInterval"] = TimeSpan.Zero
            });

            var home = await renderer.RenderAsync<Home>(parameters);
            return new BoostHost(provider, renderer, home, parameters);
        }

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private sealed class BoostNavigationManager : NavigationManager
    {
        public BoostNavigationManager() => Initialize("http://localhost/", "http://localhost/");
    }

    private sealed class FixedDashboardService(DashboardSnapshot snapshot) : IDashboardService
    {
        public Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<DashboardSnapshot?>(snapshot);
    }

    private sealed class NullRunQueryService : IRunQueryService
    {
        public Task<RunDetail?> GetAsync(Guid runId, CancellationToken cancellationToken = default) =>
            Task.FromResult<RunDetail?>(null);
    }

    private sealed class EmptyDeskTranscriptService : IDeskTranscriptService
    {
        public Task<DeskTranscript> GetAsync(
            Guid agentId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new DeskTranscript(
                agentId,
                DeskTranscriptState.NoRun,
                null,
                0,
                null,
                null,
                null,
                null,
                null,
                [],
                LoadedAt: DateTimeOffset.UnixEpoch));
    }
}
