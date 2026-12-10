using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Project and agent configuration against PostgreSQL. The settings page is rendered and its real
/// save methods are invoked; the assertions read the persisted rows, not the component state.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class ProjectSettingsServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task GetAsync_ReturnsTheProjectRolesAndAgents()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var view = await service.GetAsync(seed.Graph.Project.Id);

        Assert.NotNull(view);
        Assert.Equal(seed.Graph.Project.Id, view!.ProjectId);
        Assert.Equal(seed.Graph.Project.Name, view.Name);
        Assert.Equal(ReviewMode.Human, view.ReviewMode);
        Assert.Equal("Reviewer", view.ReviewerRoleName);
        Assert.Single(view.Agents);
        Assert.Equal("Test Agent", view.Agents[0].DisplayName);
        Assert.Contains(view.Roles, role => role.Name == "Reviewer");
    }

    [Fact]
    public async Task UpdateProjectAsync_PersistsEveryEditableField()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var result = await service.UpdateProjectAsync(
            seed.Graph.Project.Id,
            new ProjectSettingsUpdate
            {
                Name = "Renamed project",
                RepoPath = "/tmp/renamed",
                DefaultBranch = "dev",
                SetupCommand = "npm ci",
                VerifyCommand = "dotnet test",
                WorktreeRoot = "/tmp/worktrees",
                BudgetUsd = 42.50m,
                DailyBudgetUsd = 7.25m,
                ReviewMode = ReviewMode.Autonomous,
                ReviewerRoleName = "Reviewer"
            });

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("Renamed project", result.Settings!.Name);

        await using var db = Database.CreateDbContext();
        var project = await db.Projects.AsNoTracking().SingleAsync(row => row.Id == seed.Graph.Project.Id);
        Assert.Equal("Renamed project", project.Name);
        Assert.Equal("/tmp/renamed", project.RepoPath);
        Assert.Equal("dev", project.DefaultBranch);
        Assert.Equal("npm ci", project.SetupCommand);
        Assert.Equal("dotnet test", project.VerifyCommand);
        Assert.Equal("/tmp/worktrees", project.WorktreeRoot);
        Assert.Equal(42.50m, project.BudgetUsd);
        Assert.Equal(7.25m, project.DailyBudgetUsd);
        Assert.Equal(ReviewMode.Autonomous, project.ReviewMode);
    }

    [Fact]
    public async Task AddUpdateAndRemoveAgent_PersistsTheProjectRosterAndModelOverride()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var added = await service.AddAgentAsync(
            seed.Graph.Project.Id,
            new AgentSettingsInput
            {
                RoleId = seed.Graph.Role.Id,
                DisplayName = "Nova",
                Initials = "no",
                Color = "#a78bfa",
                DeskIndex = 1,
                Model = "deepseek/deepseek-flash"
            });

        Assert.True(added.Succeeded, added.Error);
        Assert.Equal(2, added.Settings!.Agents.Count);
        var nova = Assert.Single(added.Settings.Agents, agent => agent.DisplayName == "Nova");
        Assert.Equal("NO", nova.Initials);
        Assert.Equal("deepseek/deepseek-flash", nova.Model);
        Assert.Equal("deepseek/deepseek-flash", nova.EffectiveModel);

        var updated = await service.UpdateAgentAsync(
            seed.Graph.Project.Id,
            nova.Id,
            new AgentSettingsInput
            {
                RoleId = seed.Reviewer.Id,
                DisplayName = "Nova Review",
                Initials = "NR",
                Color = "#fbbf24",
                DeskIndex = 2,
                Model = null
            });

        Assert.True(updated.Succeeded, updated.Error);
        var renamed = Assert.Single(updated.Settings!.Agents, agent => agent.Id == nova.Id);
        Assert.Equal("Nova Review", renamed.DisplayName);
        Assert.Equal("Reviewer", renamed.RoleName);
        Assert.Null(renamed.Model);
        Assert.Equal(renamed.EffectiveModel, updated.Settings.Roles.Single(role => role.Id == seed.Reviewer.Id).Model);

        var removed = await service.RemoveAgentAsync(seed.Graph.Project.Id, nova.Id);
        Assert.True(removed.Succeeded, removed.Error);
        Assert.Single(removed.Settings!.Agents);
    }

    [Fact]
    public async Task HireAgent_PersistsLookModelAndNextDeskAndRaisesTheRoleCapacity()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var hired = await service.HireAgentAsync(
            seed.Graph.Project.Id,
            new HireAgentInput
            {
                RoleId = seed.Graph.Role.Id,
                DisplayName = "Nova Reed",
                Avatar = "tide",
                Model = "deepseek/deepseek-flash"
            });

        Assert.True(hired.Succeeded, hired.Error);
        Assert.Equal(2, hired.Settings!.Agents.Count);
        var nova = Assert.Single(hired.Settings.Agents, agent => agent.DisplayName == "Nova Reed");
        Assert.Equal("NR", nova.Initials);
        Assert.Equal(1, nova.DeskIndex);
        Assert.Equal("tide", nova.Avatar);
        Assert.Equal("#67e8f9", nova.Color);
        Assert.Equal("deepseek/deepseek-flash", nova.Model);
        Assert.Equal(
            2,
            hired.Settings.Roles.Single(role => role.Id == seed.Graph.Role.Id).AgentsInProject);

        await using (var db = Database.CreateDbContext())
        {
            var persisted = await db.Agents.AsNoTracking().SingleAsync(agent => agent.Id == nova.Id);
            Assert.Equal("Nova Reed", persisted.DisplayName);
            Assert.Equal(1, persisted.DeskIndex);
            Assert.Equal("tide", persisted.Avatar);
            Assert.Equal(AgentState.Idle, persisted.State);
        }

        var duplicate = await service.HireAgentAsync(
            seed.Graph.Project.Id,
            new HireAgentInput
            {
                RoleId = seed.Graph.Role.Id,
                DisplayName = "nova reed",
                Avatar = "ember"
            });

        Assert.False(duplicate.Succeeded);
        Assert.Contains("already has an agent named", duplicate.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HiringASecondSameRoleAgent_RaisesTheLiveCapacityAndClaimsTwoTasksWithDistinctAgents()
    {
        var seed = await SeedAsync();
        var service = CreateService();
        var capacity = new RosterSupervisorCapacity(Database.CreateFactory());

        Assert.Equal(1, await capacity.GetCapacityAsync());

        var hired = await service.HireAgentAsync(
            seed.Graph.Project.Id,
            new HireAgentInput
            {
                RoleId = seed.Graph.Role.Id,
                DisplayName = "Second " + seed.Graph.Role.Name,
                Avatar = "ember"
            });
        Assert.True(hired.Succeeded, hired.Error);

        // The same provider instance is the live supervisor: the persisted hire raises the pool
        // on the next read, with no restart and no global concurrency row or appsettings value.
        Assert.Equal(2, await capacity.GetCapacityAsync());

        await using (var db = Database.CreateDbContext())
        {
            var now = DateTimeOffset.UtcNow;
            db.TaskItems.Add(new TaskItem
            {
                ProjectId = seed.Graph.Project.Id,
                RoleId = seed.Graph.Role.Id,
                Title = $"second-{Guid.NewGuid():N}",
                Description = "hire capacity test",
                AcceptanceCriteria = "hire capacity test",
                Status = WorkItemStatus.Ready,
                Priority = 3,
                CreatedAt = now.AddMinutes(-1),
                AvailableAt = now.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        var queue = new DapperTaskQueue(Database.CreateFactory());
        var first = Assert.IsType<TaskClaim>(
            await queue.TryClaimAsync(seed.Graph.Project.Id, "worker-a", TimeSpan.FromMinutes(10)));
        var secondClaim = Assert.IsType<TaskClaim>(
            await queue.TryClaimAsync(seed.Graph.Project.Id, "worker-b", TimeSpan.FromMinutes(10)));

        Assert.NotEqual(first.TaskId, secondClaim.TaskId);
        Assert.NotEqual(first.ClaimedAgentId, secondClaim.ClaimedAgentId);
        Assert.Null(await queue.TryClaimAsync(
            seed.Graph.Project.Id,
            "worker-c",
            TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public async Task Validation_RejectsDuplicateDeskInvalidModelAndAnUnknownReviewerRole()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var duplicate = await service.AddAgentAsync(
            seed.Graph.Project.Id,
            new AgentSettingsInput
            {
                RoleId = seed.Graph.Role.Id,
                DisplayName = "Duplicate",
                Initials = "DU",
                Color = "#ffffff",
                DeskIndex = 0
            });
        Assert.False(duplicate.Succeeded);
        Assert.Contains("already occupied", duplicate.Error, StringComparison.OrdinalIgnoreCase);

        var invalidModel = await service.AddAgentAsync(
            seed.Graph.Project.Id,
            new AgentSettingsInput
            {
                RoleId = seed.Graph.Role.Id,
                DisplayName = "Bad Model",
                Initials = "BM",
                Color = "#ffffff",
                DeskIndex = 1,
                Model = "not-a-model"
            });
        Assert.False(invalidModel.Succeeded);
        Assert.Contains("model", invalidModel.Error, StringComparison.OrdinalIgnoreCase);

        var update = await service.UpdateProjectAsync(
            seed.Graph.Project.Id,
            new ProjectSettingsUpdate
            {
                Name = seed.Graph.Project.Name,
                RepoPath = seed.Graph.Project.RepoPath,
                DefaultBranch = seed.Graph.Project.DefaultBranch,
                BudgetUsd = 10m,
                ReviewerRoleName = "Does-not-exist"
            });
        Assert.False(update.Succeeded);
        Assert.Contains("does not exist", update.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UpdateRoleAsync_ChangesTheFallbackModelAndValidatesThePermissionsJson()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var updated = await service.UpdateRoleAsync(
            seed.Graph.Project.Id,
            seed.Graph.Role.Id,
            new RoleSettingsInput
            {
                AgentName = "build",
                Model = "openai/gpt-5.4-mini",
                SystemPrompt = "Build the task.",
                PermissionsJson = """{"edit":"allow","shell":"ask"}"""
            });

        Assert.True(updated.Succeeded, updated.Error);
        var agent = Assert.Single(updated.Settings!.Agents);
        Assert.Equal("openai/gpt-5.4-mini", agent.EffectiveModel);

        var invalid = await service.UpdateRoleAsync(
            seed.Graph.Project.Id,
            seed.Graph.Role.Id,
            new RoleSettingsInput
            {
                AgentName = "build",
                Model = "openai/gpt-5.4-mini",
                SystemPrompt = "Build the task.",
                PermissionsJson = "not-json"
            });
        Assert.False(invalid.Succeeded);
        Assert.Contains("JSON", invalid.Error);
    }

    [Fact]
    public async Task RemoveAgentAsync_RefusesAnAgentWithRunHistory()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new Run
            {
                TaskId = seed.Graph.Task.Id,
                AgentInstanceId = seed.Graph.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                EndedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        var result = await service.RemoveAgentAsync(seed.Graph.Project.Id, seed.Graph.Agent.Id);

        Assert.False(result.Succeeded);
        Assert.Contains("run history", result.Error, StringComparison.OrdinalIgnoreCase);

        await using var verify = Database.CreateDbContext();
        Assert.True(await verify.Agents.AnyAsync(row => row.Id == seed.Graph.Agent.Id));
    }

    [Fact]
    public async Task ProjectSettings_ReportsASlowHeartbeatWorkerAsOnline()
    {
        var seed = await SeedAsync();
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var created = await registry.CreateAsync("slow-pc");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [], HeartbeatSeconds: 300)));

        // 200 seconds would be past the old fixed 180-second window.
        await using (var db = Database.CreateDbContext())
        {
            var worker = await db.Workers.SingleAsync(row => row.Id == created.Worker!.Id);
            worker.LastSeenAt = DateTimeOffset.UtcNow.AddSeconds(-200);
            await db.SaveChangesAsync();
        }

        var settings = await CreateService().GetAsync(seed.Graph.Project.Id);

        Assert.NotNull(settings);
        Assert.Contains(
            settings!.Workers!,
            worker => worker.Id == created.Worker!.Id && worker.Online);
    }

    [Fact]
    public async Task WorkerAssignments_PersistOnTheProjectAndAgent()
    {
        var seed = await SeedAsync();
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var created = await registry.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));
        var service = CreateService();

        var project = await service.UpdateProjectAsync(
            seed.Graph.Project.Id,
            new ProjectSettingsUpdate
            {
                Name = seed.Graph.Project.Name,
                RepoPath = seed.Graph.Project.RepoPath,
                DefaultBranch = seed.Graph.Project.DefaultBranch,
                BudgetUsd = 25m,
                ReviewerRoleName = "Reviewer",
                DefaultWorkerId = created.Worker!.Id
            });
        Assert.True(project.Succeeded, project.Error);
        Assert.Equal(created.Worker.Id, project.Settings!.DefaultWorkerId);
        Assert.Contains(project.Settings.Workers!, worker => worker.Id == created.Worker.Id && worker.Online);

        var agent = await service.UpdateAgentAsync(
            seed.Graph.Project.Id,
            seed.Graph.Agent.Id,
            new AgentSettingsInput
            {
                RoleId = seed.Graph.Role.Id,
                DisplayName = seed.Graph.Agent.DisplayName,
                Initials = seed.Graph.Agent.Initials,
                Color = seed.Graph.Agent.Color,
                DeskIndex = seed.Graph.Agent.DeskIndex,
                WorkerId = created.Worker.Id
            });
        Assert.True(agent.Succeeded, agent.Error);
        var assigned = Assert.Single(agent.Settings!.Agents);
        Assert.Equal(created.Worker.Id, assigned.WorkerId);
        Assert.Equal("erik-pc", assigned.WorkerName);
    }

    [Fact]
    public async Task SettingsPage_RendersThePersistedProjectAndSavesThroughTheRealFormMethod()
    {
        var seed = await SeedAsync();

        await using var provider = CreateSettingsPageProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["ProjectId"] = seed.Graph.Project.Id
        });
        var component = await renderer.RenderAsync<ProjectSettings>(parameters);
        var html = renderer.GetHtml(component.ComponentId);

        Assert.Contains("Project settings", html);
        Assert.Contains("data-testid=\"settings-project-name\"", html);
        Assert.Contains(seed.Graph.Project.Name, html);
        Assert.Contains("data-testid=\"settings-review-mode\"", html);
        Assert.Contains("data-testid=\"settings-agent\"", html);
        Assert.Contains("Test Agent", html);
        Assert.Contains("Role library", html);
        Assert.Contains("data-testid=\"settings-metrics-save\"", html);
        Assert.Contains("Evidence thresholds", html);
        Assert.Contains("No hire needed", html);

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            component.Component.ProjectDraft.Name = "UI-renamed project";
            component.Component.ProjectDraft.ReviewMode = ReviewMode.Autonomous;
            component.Component.MetricsDraft.MinCompletedTasks = 3;
            component.Component.MetricsDraft.LookbackDays = 10;
            component.Component.MetricsDraft.SustainedWindowDays = 2;
            component.Component.MetricsDraft.UtilizationThresholdPercent = 88;
            component.Component.MetricsDraft.QueueWaitThresholdMinutes = 12;
            component.Component.MetricsDraft.ExtraAgents = 2;
            component.Component.MetricsDraft.AgentCostPerPeriodUsd = 9.5m;
            component.Component.MetricsDraft.ValuePerCompletedTaskUsd = 3.25m;
            await component.Component.SaveProjectAsync();
            await component.Component.SaveMetricsAsync();
        });

        await using var db = Database.CreateDbContext();
        var project = await db.Projects.AsNoTracking().SingleAsync(row => row.Id == seed.Graph.Project.Id);
        Assert.Equal("UI-renamed project", project.Name);
        Assert.Equal(ReviewMode.Autonomous, project.ReviewMode);

        var metrics = await db.MetricsSettings.AsNoTracking().SingleAsync();
        Assert.Equal(3, metrics.MinCompletedTasks);
        Assert.Equal(10, metrics.LookbackDays);
        Assert.Equal(2, metrics.SustainedWindowDays);
        Assert.Equal(88, metrics.UtilizationThresholdPercent);
        Assert.Equal(12, metrics.QueueWaitThresholdMinutes);
        Assert.Equal(2, metrics.ExtraAgents);
        Assert.Equal(9.5m, metrics.AgentCostPerPeriodUsd);
        Assert.Equal(3.25m, metrics.ValuePerCompletedTaskUsd);
    }

    [Fact]
    public async Task SettingsPage_WithHireRole_PreselectsTheRoleOnTheAddAgentForm()
    {
        var seed = await SeedAsync();
        var factory = Database.CreateFactory();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton(new SupervisorSignal(TimeProvider.System));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton<IOptions<SupervisorOptions>>(Options.Create(new SupervisorOptions
        {
            ReviewerRoleName = "Reviewer"
        }));
        services.AddSingleton<ProjectSettingsService>();
        services.AddSingleton(new MetricsSettingsStore(factory, TimeProvider.System));
        services.AddSingleton<AgentAtrium.Web.Services.IMetricsService>(provider =>
            new MetricsService(
                factory,
                provider.GetRequiredService<MetricsSettingsStore>(),
                TimeProvider.System));
        services.AddSingleton<AgentAtrium.Web.Services.IProjectDirectory>(new EmptyProjectDirectory());
        services.AddSingleton<AgentAtrium.Web.Services.IProjectLifecycleService>(new UnavailableLifecycleService());
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new FakeJSRuntime());
        services.AddSingleton<NavigationManager>(new StubNavigationManager());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<ProjectSettings>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.Project.Id,
                ["HireRole"] = seed.Graph.Role.Id
            }));

        Assert.Equal(seed.Graph.Role.Id, component.Component.NewAgentDraft.RoleId);
        var html = WebUtility.HtmlDecode(renderer.GetHtml(component.ComponentId));
        Assert.Contains(seed.Graph.Role.Name, html);
        // The hire link opens the add-agent form instead of only preselecting the role.
        Assert.Contains("data-testid=\"settings-add-agent-panel\" open", html);
    }

    [Fact]
    public async Task SettingsPage_RendersCzechChromeAndKeepsTheTestIds()
    {
        var seed = await SeedAsync();
        await SeedRoleLibraryAsync();
        await using var provider = CreateSettingsPageProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["ProjectId"] = seed.Graph.Project.Id
        });

        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        var previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        string html;
        try
        {
            var czech = System.Globalization.CultureInfo.GetCultureInfo("cs");
            System.Globalization.CultureInfo.CurrentCulture = czech;
            System.Globalization.CultureInfo.CurrentUICulture = czech;

            var component = await renderer.RenderAsync<ProjectSettings>(parameters);
            html = renderer.GetHtml(component.ComponentId);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
            System.Globalization.CultureInfo.CurrentUICulture = previousUiCulture;
        }

        // The page copy is Czech; the automation hooks keep their English data-testid names.
        Assert.Contains("Nastavení projektu", html);
        Assert.Contains("Uložit projekt", html);
        Assert.Contains("Knihovna rolí", html);
        Assert.Contains("data-testid=\"project-settings-page\"", html);
        Assert.Contains("data-testid=\"settings-project-name\"", html);
        Assert.Contains("data-testid=\"settings-save-project\"", html);
        Assert.Contains("data-testid=\"settings-agent\"", html);
        Assert.DoesNotContain("Project settings", html);
        Assert.DoesNotContain("Save project", html);

        // The role library cards use the same Czech display helper as the reviewer picker, so the
        // persisted English identifiers never leak into the Czech page text.
        Assert.Contains("data-testid=\"settings-role\"", html);
        Assert.Contains(">Designér<", html);
        Assert.Contains(">Programátor<", html);
        Assert.Contains(">Recenzent<", html);
        Assert.Contains(">Orchestrátor<", html);
        Assert.DoesNotContain(">Designer<", html);
        Assert.DoesNotContain(">Programmer<", html);
        Assert.DoesNotContain(">Reviewer<", html);
        Assert.DoesNotContain(">Orchestrator<", html);
    }

    [Fact]
    public async Task SettingsPage_CzechCulture_RendersTheLifecycleLoadFailureInCzech()
    {
        var seed = await SeedAsync();
        await using var provider = CreateSettingsPageProvider(new ThrowingArchivedDirectory());
        await using var renderer = new ComponentTestRenderer(provider);
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["ProjectId"] = seed.Graph.Project.Id
        });

        string html;
        using (new CultureScope("cs"))
        {
            var component = await renderer.RenderAsync<ProjectSettings>(parameters);
            await renderer.Dispatcher.InvokeAsync(component.Component.OpenDeleteAsync);
            await renderer.Dispatcher.InvokeAsync(component.Component.RefreshUiAsync);
            html = renderer.GetHtml(component.ComponentId);
        }

        // The lifecycle load failure renders the catalog sentence under the English test id.
        Assert.Contains("data-testid=\"settings-error\"", html);
        Assert.Contains("Možnosti životního cyklu projektu se nepodařilo načíst z databáze.", html);
        Assert.DoesNotContain("The project lifecycle options could not be read from the database.", html);
    }

    [Fact]
    public async Task UpdateProjectAsync_WithSharedAndTeamReviewerRoles_PersistsTheSharedReviewer()
    {
        var seed = await SeedAsync();
        var roles = await SeedTeamRolesAsync(seed.Graph.Project.Id);
        var service = CreateService();

        var result = await service.UpdateProjectAsync(
            seed.Graph.Project.Id,
            new ProjectSettingsUpdate
            {
                Name = seed.Graph.Project.Name,
                RepoPath = seed.Graph.Project.RepoPath,
                DefaultBranch = "dev",
                BudgetUsd = 25m,
                DailyBudgetUsd = null,
                ReviewMode = ReviewMode.Human,
                ReviewerRoleName = "Reviewer"
            });

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("Reviewer", result.Settings!.ReviewerRoleName);

        await using var db = Database.CreateDbContext();
        var project = await db.Projects.AsNoTracking().SingleAsync(row => row.Id == seed.Graph.Project.Id);
        Assert.Equal("Reviewer", project.ReviewerRoleName);

        // The shared Reviewer won; neither the project's own team Reviewer nor the foreign team
        // Reviewer was borrowed.
        var shared = await db.Roles.AsNoTracking().SingleAsync(row => row.Id == seed.Reviewer.Id);
        Assert.Null(shared.TeamId);
        Assert.Equal("reviewer", shared.AgentName);
        var ownTeam = await db.Roles.AsNoTracking().SingleAsync(row => row.Id == roles.OwnReviewerRoleId);
        Assert.Equal(roles.OwnTeamId, ownTeam.TeamId);
        var foreign = await db.Roles.AsNoTracking().SingleAsync(row => row.Id == roles.ForeignReviewerRoleId);
        Assert.Equal(roles.ForeignTeamId, foreign.TeamId);
    }

    [Fact]
    public async Task GetAsync_ListsSharedAndOwnTeamRoles_ButNoForeignTeamRole()
    {
        var seed = await SeedAsync();
        var roles = await SeedTeamRolesAsync(seed.Graph.Project.Id);

        var view = await CreateService().GetAsync(seed.Graph.Project.Id);

        Assert.NotNull(view);
        var roleIds = view!.Roles.Select(role => role.Id).ToHashSet();
        Assert.Contains(seed.Reviewer.Id, roleIds);
        Assert.Contains(seed.Graph.Role.Id, roleIds);
        Assert.Contains(roles.OwnReviewerRoleId, roleIds);
        Assert.Contains(roles.CopywriterRoleId, roleIds);
        Assert.DoesNotContain(roles.ForeignReviewerRoleId, roleIds);
        Assert.DoesNotContain(roles.ForeignProgrammerRoleId, roleIds);
        Assert.DoesNotContain(roles.ForeignDesignerRoleId, roleIds);

        Assert.Null(view.Roles.Single(role => role.Id == seed.Reviewer.Id).TeamId);
        Assert.Equal(roles.OwnTeamId, view.Roles.Single(role => role.Id == roles.OwnReviewerRoleId).TeamId);
    }

    [Fact]
    public async Task SettingsPage_OffersOwnTeamRolesOnly_AndDefaultsTheNewAgentRoleToShared()
    {
        var seed = await SeedAsync();
        var roles = await SeedTeamRolesAsync(seed.Graph.Project.Id);
        await using var provider = CreateSettingsPageProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<ProjectSettings>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.Project.Id
            }));

        // The add-agent default is a shared role, never a team role of this or another project.
        var defaultRoleId = component.Component.NewAgentDraft.RoleId;
        Assert.NotEqual(Guid.Empty, defaultRoleId);
        Assert.NotEqual(roles.OwnReviewerRoleId, defaultRoleId);
        Assert.NotEqual(roles.ForeignReviewerRoleId, defaultRoleId);
        await using (var db = Database.CreateDbContext())
        {
            var defaultRole = await db.Roles.AsNoTracking().SingleAsync(role => role.Id == defaultRoleId);
            Assert.Null(defaultRole.TeamId);
        }

        var html = renderer.GetHtml(component.ComponentId);

        // The agent role pickers offer the own team role and never a foreign team role.
        Assert.Contains($"value=\"{roles.CopywriterRoleId}\"", html);
        Assert.DoesNotContain(roles.ForeignReviewerRoleId.ToString(), html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(roles.ForeignProgrammerRoleId.ToString(), html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(roles.ForeignDesignerRoleId.ToString(), html, StringComparison.OrdinalIgnoreCase);

        // The reviewer picker is shared-only: one Reviewer option, no team-scoped role.
        var reviewerSelect = SliceBetween(html, "data-testid=\"settings-reviewer-role\"", "</select>");
        Assert.Equal(1, CountOccurrences(reviewerSelect, "<option value=\"Reviewer\""));
        Assert.Contains($">{UiText.Roles.Display("Reviewer")}<", reviewerSelect);
        Assert.DoesNotContain("Copywriter", reviewerSelect);
        Assert.DoesNotContain("foreign", reviewerSelect, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AddUpdateAgentAndSaveRole_CannotUseAnotherProjectsTeamRole()
    {
        var seed = await SeedAsync();
        var roles = await SeedTeamRolesAsync(seed.Graph.Project.Id);
        var service = CreateService();

        var added = await service.AddAgentAsync(
            seed.Graph.Project.Id,
            new AgentSettingsInput
            {
                RoleId = roles.ForeignProgrammerRoleId,
                DisplayName = "Stolen Programmer",
                Initials = "SP",
                Color = "#94a3b8",
                DeskIndex = 5,
                Avatar = AgentAvatars.Default.Id
            });
        Assert.False(added.Succeeded);
        Assert.Equal(UiText.Messages.ChooseExistingRole, added.Error);

        var updated = await service.UpdateAgentAsync(
            seed.Graph.Project.Id,
            seed.Graph.Agent.Id,
            new AgentSettingsInput
            {
                RoleId = roles.ForeignReviewerRoleId,
                DisplayName = seed.Graph.Agent.DisplayName,
                Initials = seed.Graph.Agent.Initials,
                Color = seed.Graph.Agent.Color,
                DeskIndex = seed.Graph.Agent.DeskIndex,
                Avatar = AgentAvatars.Default.Id
            });
        Assert.False(updated.Succeeded);
        Assert.Equal(UiText.Messages.ChooseExistingRole, updated.Error);

        var saved = await service.UpdateRoleAsync(
            seed.Graph.Project.Id,
            roles.ForeignReviewerRoleId,
            new RoleSettingsInput
            {
                AgentName = "hijacked-reviewer",
                SystemPrompt = "Hijacked.",
                PermissionsJson = "{}"
            });
        Assert.False(saved.Succeeded);
        Assert.Equal(UiText.Messages.RoleGoneGeneric, saved.Error);

        // The hire flow is a settings write path too, so it refuses the same foreign role id.
        var hired = await service.HireAgentAsync(
            seed.Graph.Project.Id,
            new HireAgentInput
            {
                RoleId = roles.ForeignProgrammerRoleId,
                DisplayName = "Stolen Hire",
                Avatar = AgentAvatars.Default.Id
            });
        Assert.False(hired.Succeeded);
        Assert.Equal(UiText.Messages.ChooseExistingRole, hired.Error);

        await using var db = Database.CreateDbContext();
        Assert.False(await db.Agents.AnyAsync(agent => agent.DisplayName == "Stolen Programmer"));
        Assert.False(await db.Agents.AnyAsync(agent => agent.DisplayName == "Stolen Hire"));
        var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seed.Graph.Agent.Id);
        Assert.Equal(seed.Graph.Role.Id, agent.RoleId);
        var foreign = await db.Roles.AsNoTracking().SingleAsync(row => row.Id == roles.ForeignReviewerRoleId);
        Assert.Equal("foreign-reviewer", foreign.AgentName);
        Assert.Equal(roles.ForeignTeamId, foreign.TeamId);
    }

    private ServiceProvider CreateSettingsPageProvider(IProjectDirectory? directory = null)
    {
        var factory = Database.CreateFactory();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton(new SupervisorSignal(TimeProvider.System));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton<IOptions<SupervisorOptions>>(Options.Create(new SupervisorOptions
        {
            ReviewerRoleName = "Reviewer"
        }));
        services.AddSingleton<ProjectSettingsService>();
        services.AddSingleton(new MetricsSettingsStore(factory, TimeProvider.System));
        services.AddSingleton<AgentAtrium.Web.Services.IMetricsService>(provider =>
            new MetricsService(
                factory,
                provider.GetRequiredService<MetricsSettingsStore>(),
                TimeProvider.System));
        services.AddSingleton(ProjectLifecycleTestSupport.CreateService(factory, TimeProvider.System));
        services.AddSingleton<AgentAtrium.Web.Services.IProjectDirectory>(directory ?? new EmptyProjectDirectory());
        services.AddSingleton<AgentAtrium.Web.Services.IProjectLifecycleService>(new UnavailableLifecycleService());
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new FakeJSRuntime());
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        return services.BuildServiceProvider();
    }

    private ProjectSettingsService CreateService() =>
        new(
            Database.CreateFactory(),
            new SupervisorSignal(TimeProvider.System),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            Options.Create(new SupervisorOptions { ReviewerRoleName = "Reviewer" }),
            TimeProvider.System);

    private async Task<SettingsSeed> SeedAsync()
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        var reviewer = new Role
        {
            Name = "Reviewer",
            AgentName = "reviewer",
            Model = "fake/fake-model",
            SystemPrompt = "Review read only.",
            PermissionsJson = """{"edit":"deny","shell":"deny"}"""
        };
        db.Roles.Add(reviewer);
        var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
        project.ReviewerRoleName = "Reviewer";
        graph.Role.Model = "fake/role-model";
        await db.SaveChangesAsync();
        return new SettingsSeed(graph, reviewer);
    }

    private sealed record SettingsSeed(TaskGraph Graph, Role Reviewer);

    /// <summary>
    /// Adds a default team with a Reviewer and a Copywriter role to the seeded project, and a
    /// second project whose team owns Reviewer, Programmer and Designer roles. Role names may
    /// repeat across the shared and the team scopes; only the scope separates them.
    /// </summary>
    private async Task<TeamRoleSeed> SeedTeamRolesAsync(Guid projectId)
    {
        await using var db = Database.CreateDbContext();
        var project = await db.Projects.SingleAsync(row => row.Id == projectId);
        var now = DateTimeOffset.UtcNow;

        var ownTeam = new Team
        {
            Project = project,
            Name = Team.DefaultName,
            Slug = Team.DefaultSlug,
            Color = Team.DefaultColor,
            IsDefault = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        var ownReviewer = TeamRole(ownTeam, "Reviewer", "team-reviewer", "An own team Reviewer role.");
        var copywriter = TeamRole(ownTeam, "Copywriter", "copywriter", "An own team Copywriter role.");

        var foreignProject = new Project
        {
            Name = $"foreign-project-{Guid.NewGuid():N}",
            RepoPath = "/tmp/foreign-project",
            DefaultBranch = "dev",
            CreatedAt = now
        };
        var foreignTeam = new Team
        {
            Project = foreignProject,
            Name = "Delivery",
            Slug = "delivery",
            Color = "#f472b6",
            IsDefault = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        var foreignReviewer = TeamRole(foreignTeam, "Reviewer", "foreign-reviewer", "A foreign Reviewer role.");
        var foreignProgrammer = TeamRole(foreignTeam, "Programmer", "foreign-programmer", "A foreign Programmer role.");
        var foreignDesigner = TeamRole(foreignTeam, "Designer", "foreign-designer", "A foreign Designer role.");

        db.Teams.Add(ownTeam);
        db.Projects.Add(foreignProject);
        db.Teams.Add(foreignTeam);
        db.Roles.AddRange(ownReviewer, copywriter, foreignReviewer, foreignProgrammer, foreignDesigner);
        await db.SaveChangesAsync();

        return new TeamRoleSeed(
            ownTeam.Id,
            ownReviewer.Id,
            copywriter.Id,
            foreignProject.Id,
            foreignTeam.Id,
            foreignReviewer.Id,
            foreignProgrammer.Id,
            foreignDesigner.Id);

        static Role TeamRole(Team team, string name, string agentName, string prompt) => new()
        {
            Name = name,
            AgentName = agentName,
            SystemPrompt = prompt,
            PermissionsJson = "{}",
            Team = team
        };
    }

    private sealed record TeamRoleSeed(
        Guid OwnTeamId,
        Guid OwnReviewerRoleId,
        Guid CopywriterRoleId,
        Guid ForeignProjectId,
        Guid ForeignTeamId,
        Guid ForeignReviewerRoleId,
        Guid ForeignProgrammerRoleId,
        Guid ForeignDesignerRoleId);

    private static string SliceBetween(string html, string startMarker, string endMarker)
    {
        var start = html.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"The marker '{startMarker}' was not rendered.");
        var end = html.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"The marker '{endMarker}' was not rendered after '{startMarker}'.");
        return html[start..end];
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    /// <summary>Adds the seeded role library names the production seed installs on first start.</summary>
    private async Task SeedRoleLibraryAsync()
    {
        await using var db = Database.CreateDbContext();
        var existing = await db.Roles.Select(role => role.Name).ToListAsync();
        foreach (var name in new[] { "Orchestrator", "Designer", "Programmer" })
        {
            if (existing.Contains(name, StringComparer.Ordinal))
            {
                continue;
            }

            db.Roles.Add(new Role
            {
                Name = name,
                AgentName = name.ToLowerInvariant(),
                SystemPrompt = $"{name} test role.",
                PermissionsJson = "{}"
            });
        }

        await db.SaveChangesAsync();
    }

    /// <summary>Active projects load; the archived half of the lifecycle options fails.</summary>
    private sealed class ThrowingArchivedDirectory : IProjectDirectory
    {
        public Task<IReadOnlyList<ProjectOption>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProjectOption>>(
            [
                new ProjectOption(Guid.NewGuid(), "Alpha", "D:/repos/Alpha", "dev", "D:/worktrees")
            ]);

        public Task<IReadOnlyList<ProjectOption>> ListArchivedAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<IReadOnlyList<ProjectOption>>(
                new InvalidOperationException("archived projects are unavailable"));
    }

    /// <summary>Applies one UI culture for the duration of the call and restores the previous one.</summary>
    private sealed class CultureScope : IDisposable
    {
        private readonly System.Globalization.CultureInfo _previousCulture;
        private readonly System.Globalization.CultureInfo _previousUiCulture;

        public CultureScope(string culture)
        {
            var resolved = System.Globalization.CultureInfo.GetCultureInfo(culture);
            _previousCulture = System.Globalization.CultureInfo.CurrentCulture;
            _previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
            System.Globalization.CultureInfo.CurrentCulture = resolved;
            System.Globalization.CultureInfo.CurrentUICulture = resolved;
        }

        public void Dispose()
        {
            System.Globalization.CultureInfo.CurrentCulture = _previousCulture;
            System.Globalization.CultureInfo.CurrentUICulture = _previousUiCulture;
        }
    }
}
