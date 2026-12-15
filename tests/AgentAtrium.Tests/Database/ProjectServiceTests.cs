using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentAtrium.Tests.Database;

/// <summary>A new project is persisted with its repository and a runnable default roster.</summary>
[Collection(DatabaseCollection.Name)]
public sealed class ProjectServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task CreateAsync_PersistsTheProjectAndTheMappedRoster()
    {
        await Database.SeedAsync();
        var service = new ProjectService(Database.CreateFactory(), TimeProvider.System);

        var result = await service.CreateAsync(new ProjectCreateInput
        {
            Name = "Second floor",
            RepoPath = @"D:\dev\SecondFloor",
            DefaultBranch = "dev",
            VerifyCommand = "dotnet build SecondFloor.slnx",
            ReviewMode = ReviewMode.Human,
            BudgetUsd = 40m
        });

        Assert.True(result.Succeeded, result.Error);
        Assert.NotNull(result.ProjectId);

        await using var db = Database.CreateDbContext();
        var project = await db.Projects
            .Include(row => row.Agents)
            .ThenInclude(agent => agent.Role)
            .SingleAsync(row => row.Id == result.ProjectId);

        Assert.Equal("Second floor", project.Name);
        Assert.Equal(@"D:\dev\SecondFloor", project.RepoPath);
        Assert.Equal("dev", project.DefaultBranch);
        Assert.Equal("dotnet build SecondFloor.slnx", project.VerifyCommand);
        Assert.Equal(40m, project.BudgetUsd);
        Assert.Equal("Reviewer", project.ReviewerRoleName);

        var roster = project.Agents.OrderBy(agent => agent.DeskIndex).ToArray();
        Assert.Equal(
            ["Aria", "Milo", "Nova", "Iris", "Lina"],
            roster.Select(agent => agent.DisplayName).ToArray());
        Assert.All(roster, agent => Assert.Equal(AgentState.Idle, agent.State));
        Assert.All(roster, agent => Assert.Equal(project.Id, agent.ProjectId));
        Assert.Contains(roster, agent => agent.Role.Name == "Reviewer" && agent.DisplayName == "Iris");
    }

    [Fact]
    public async Task CreateAsync_RejectsADuplicateNameAndABlankRepository()
    {
        await Database.SeedAsync();
        var service = new ProjectService(Database.CreateFactory(), TimeProvider.System);

        var duplicate = await service.CreateAsync(new ProjectCreateInput
        {
            Name = "agentatrium",
            RepoPath = @"D:\dev\duplicate"
        });
        Assert.False(duplicate.Succeeded);
        Assert.Contains("already named", duplicate.Error, StringComparison.OrdinalIgnoreCase);

        var blank = await service.CreateAsync(new ProjectCreateInput
        {
            Name = "No repository",
            RepoPath = " "
        });
        Assert.False(blank.Succeeded);
        Assert.Contains("Repository path", blank.Error, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        Assert.Equal(1, await db.Projects.CountAsync());
    }
}

/// <summary>The admin-only New project dialog is the in-app path for creating a project.</summary>
[Collection(DatabaseCollection.Name)]
public sealed class NewProjectDialogTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task NewProjectDialog_CreatesAProjectAndReportsItToTheSwitcher()
    {
        await Database.SeedAsync();
        var factory = Database.CreateFactory();
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.EntityFrameworkCore.IDbContextFactory<AgentAtrium.Infrastructure.Data.AtriumDbContext>>(factory);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<AgentAtrium.Web.Services.IProjectService, AgentAtrium.Web.Services.ProjectService>();
        services.AddSingleton<AgentAtrium.Web.Services.WorkerRegistryService>();
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new AgentAtrium.Tests.Web.FakeJSRuntime());
        services.AddSingleton<Microsoft.AspNetCore.Components.NavigationManager>(
            new AgentAtrium.Tests.Web.StubNavigationManager());

        Guid? created = null;
        var onCreated = Microsoft.AspNetCore.Components.EventCallback.Factory.Create<Guid>(
            new object(),
            projectId =>
            {
                created = projectId;
                return Task.CompletedTask;
            });

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new AgentAtrium.Tests.Web.ComponentTestRenderer(provider);
        var dialog = await renderer.RenderAsync<AgentAtrium.Web.Components.Projects.NewProjectDialog>(
            Microsoft.AspNetCore.Components.ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Open"] = true,
                ["OnCreated"] = onCreated
            }));

        var html = renderer.GetHtml(dialog.ComponentId);
        Assert.Contains("data-testid=\"new-project-name\"", html);
        Assert.Contains("data-testid=\"new-project-submit\"", html);

        dialog.Component.Input.Name = "Created in the UI";
        dialog.Component.Input.RepoPath = @"D:\dev\CreatedInUi";
        dialog.Component.Input.DefaultBranch = "dev";
        dialog.Component.Input.VerifyCommand = "dotnet build CreatedInUi.slnx";

        await renderer.Dispatcher.InvokeAsync(() => dialog.Component.CreateAsync());

        await using var db = Database.CreateDbContext();
        var project = await db.Projects.AsNoTracking().SingleAsync(row => row.Name == "Created in the UI");
        Assert.Equal(@"D:\dev\CreatedInUi", project.RepoPath);
        Assert.Equal(5, await db.Agents.CountAsync(agent => agent.ProjectId == project.Id));
        Assert.Equal(project.Id, created);
    }

    [Fact]
    public async Task ProjectService_RefusesCreateForANonAdminUser()
    {
        await Database.SeedAsync();
        var service = new ProjectService(
            Database.CreateFactory(),
            TimeProvider.System,
            new NonAdminProjectAccess());

        var result = await service.CreateAsync(new ProjectCreateInput
        {
            Name = "User cannot create this",
            RepoPath = @"D:\dev\Nope"
        });

        Assert.False(result.Succeeded);
        Assert.Equal(AgentAtrium.Web.Localization.UiText.Messages.AdminOnly, result.Error);
        await using var db = Database.CreateDbContext();
        Assert.False(await db.Projects.AnyAsync(project => project.Name == "User cannot create this"));
    }

    private sealed class NonAdminProjectAccess : IProjectAccess
    {
        public Task<ProjectAccessDecision> CheckAsync(
            Guid projectId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.Forbidden, projectId));

        public Task<ProjectAccessDecision> CheckRunAsync(
            Guid runId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.ProjectNotFound, Guid.Empty));

        public Task<ProjectAccessDecision> CheckAutonomySessionAsync(
            Guid sessionId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.ProjectNotFound, Guid.Empty));

        public Task<bool> IsAdminAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(Guid.NewGuid());

        public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<Guid>?>(new HashSet<Guid>());
    }
}
