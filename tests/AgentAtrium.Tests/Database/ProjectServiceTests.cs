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
    public async Task CreateAsync_WithAnotherProjectsTeamRoles_StaffsOnlySharedRoles()
    {
        await Database.SeedAsync();
        await SeedForeignTeamRolesAsync();
        var sharedRoleIds = new HashSet<Guid>();
        await using (var before = Database.CreateDbContext())
        {
            sharedRoleIds.UnionWith(await before.Roles
                .AsNoTracking()
                .Where(role => role.TeamId == null)
                .Select(role => role.Id)
                .ToListAsync());
        }

        var service = new ProjectService(Database.CreateFactory(), TimeProvider.System);
        var result = await service.CreateAsync(new ProjectCreateInput
        {
            Name = "Third floor",
            RepoPath = @"D:\dev\ThirdFloor"
        });

        Assert.True(result.Succeeded, result.Error);

        await using var db = Database.CreateDbContext();
        var project = await db.Projects
            .Include(row => row.Agents)
            .ThenInclude(agent => agent.Role)
            .Include(row => row.Agents)
            .ThenInclude(agent => agent.Team)
            .SingleAsync(row => row.Id == result.ProjectId);
        var defaultTeam = await db.Teams.AsNoTracking()
            .SingleAsync(team => team.ProjectId == project.Id && team.IsDefault);

        // The foreign team Reviewer/Programmer/Designer never staffed the new project; every agent
        // uses the shared library and the new project's own default team.
        Assert.Equal(5, project.Agents.Count);
        Assert.All(project.Agents, agent => Assert.Null(agent.Role.TeamId));
        Assert.All(project.Agents, agent => Assert.Contains(agent.RoleId, sharedRoleIds));
        Assert.All(project.Agents, agent => Assert.Equal(defaultTeam.Id, agent.TeamId));
        Assert.Equal("Reviewer", project.ReviewerRoleName);
        Assert.Contains(project.Agents, agent =>
            agent.Role.Name == "Reviewer" &&
            agent.Role.TeamId == null &&
            agent.DisplayName == "Iris");
    }

    /// <summary>
    /// Creates another project with its own team and team roles carrying the same names as the
    /// shared library. Both scopes are legal; only the team rows must stay out of the new project.
    /// </summary>
    private async Task SeedForeignTeamRolesAsync()
    {
        await using var db = Database.CreateDbContext();
        var project = new Project
        {
            Name = "Foreign floor",
            RepoPath = "/tmp/foreign-floor",
            DefaultBranch = "dev",
            CreatedAt = DateTimeOffset.UtcNow
        };
        var team = new Team
        {
            Project = project,
            Name = "Delivery",
            Slug = "delivery",
            Color = "#f472b6",
            IsDefault = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        foreach (var name in new[] { "Reviewer", "Programmer", "Designer" })
        {
            db.Roles.Add(new Role
            {
                Name = name,
                AgentName = $"foreign-{name.ToLowerInvariant()}",
                SystemPrompt = $"Foreign {name}.",
                PermissionsJson = "{}",
                Team = team
            });
        }

        db.Projects.Add(project);
        db.Teams.Add(team);
        await db.SaveChangesAsync();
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

/// <summary>The projects page is the in-app path for creating and opening a project.</summary>
[Collection(DatabaseCollection.Name)]
public sealed class ProjectsPageTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task ProjectsPage_CreatesAProjectAndOpensItsBoard()
    {
        await Database.SeedAsync();
        var factory = Database.CreateFactory();
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.EntityFrameworkCore.IDbContextFactory<AgentAtrium.Infrastructure.Data.AtriumDbContext>>(factory);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<AgentAtrium.Web.Services.IProjectDirectory, AgentAtrium.Web.Services.ProjectDirectory>();
        services.AddSingleton<AgentAtrium.Web.Services.IProjectService, AgentAtrium.Web.Services.ProjectService>();
        services.AddSingleton<AgentAtrium.Web.Services.WorkerRegistryService>();
        services.AddSingleton<AgentAtrium.Web.Services.IProjectLifecycleService>(
            new AgentAtrium.Tests.Web.UnavailableLifecycleService());
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new AgentAtrium.Tests.Web.FakeJSRuntime());
        var navigation = new AgentAtrium.Tests.Web.StubNavigationManager();
        services.AddSingleton<Microsoft.AspNetCore.Components.NavigationManager>(navigation);

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new AgentAtrium.Tests.Web.ComponentTestRenderer(provider);
        var page = await renderer.RenderAsync<AgentAtrium.Web.Components.Pages.Projects>(
            Microsoft.AspNetCore.Components.ParameterView.Empty);

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"new-project-name\"", html);
        Assert.Contains("AgentAtrium", html);

        page.Component.Input.Name = "Created in the UI";
        page.Component.Input.RepoPath = @"D:\dev\CreatedInUi";
        page.Component.Input.DefaultBranch = "dev";
        page.Component.Input.VerifyCommand = "dotnet build CreatedInUi.slnx";

        await renderer.Dispatcher.InvokeAsync(() => page.Component.CreateAsync());

        await using var db = Database.CreateDbContext();
        var project = await db.Projects.AsNoTracking().SingleAsync(row => row.Name == "Created in the UI");
        Assert.Equal(@"D:\dev\CreatedInUi", project.RepoPath);
        Assert.Equal(5, await db.Agents.CountAsync(agent => agent.ProjectId == project.Id));
        Assert.Contains(navigation.Navigations, target => target.Contains($"?project={project.Id}"));
    }
}
