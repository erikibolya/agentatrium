using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Team CRUD, team-scoped role placement and agent moves against PostgreSQL. Every assertion reads
/// the persisted rows and the service's re-read result, never an optimistic value.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class TeamSettingsServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task GetAsync_ExposesTheTeamOnTheAgentAndTeamList()
    {
        var seed = await SeedAsync();

        var view = await CreateSettings().GetAsync(seed.Project.Id);

        Assert.NotNull(view);
        var agent = Assert.Single(view!.Agents);
        Assert.Equal(seed.DefaultTeam.Id, agent.TeamId);
        Assert.Equal(Team.DefaultName, agent.TeamName);
        var team = Assert.Single(view.Teams!);
        Assert.Equal(seed.DefaultTeam.Id, team.Id);
        Assert.True(team.IsDefault);
        Assert.Equal(1, team.AgentCount);
        Assert.Equal(0, team.RoleCount);
    }

    [Fact]
    public async Task CreateTeam_ValidatesTheNameAndRefusesADuplicate()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var blank = await service.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "  " });
        Assert.Equal(TeamErrorCodes.TeamNameRequired, blank.Code);

        var tooLong = await service.CreateTeamAsync(
            seed.Project.Id,
            new TeamCreateInput { Name = new string('a', Team.MaxNameLength + 1) });
        Assert.Equal(TeamErrorCodes.TeamNameTooLong, tooLong.Code);

        var invalid = await service.CreateTeamAsync(
            seed.Project.Id,
            new TeamCreateInput { Name = "Bad*Name" });
        Assert.Equal(TeamErrorCodes.TeamNameInvalid, invalid.Code);

        var created = await service.CreateTeamAsync(
            seed.Project.Id,
            new TeamCreateInput { Name = "Marketing", Color = "#f472b6" });
        Assert.True(created.Succeeded, created.Error);
        var marketing = Assert.Single(created.Teams!, team => team.Name == "Marketing");
        Assert.False(marketing.IsDefault);
        Assert.Equal("marketing", marketing.Slug);
        Assert.Equal("#f472b6", marketing.Color);

        var duplicate = await service.CreateTeamAsync(
            seed.Project.Id,
            new TeamCreateInput { Name = "marketing" });
        Assert.Equal(TeamErrorCodes.TeamNameTaken, duplicate.Code);
    }

    [Fact]
    public async Task CreateTeam_DerivesAFreeSlugAndRefusesAnExplicitDuplicateSlug()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var first = await service.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "Marketing" });
        Assert.True(first.Succeeded, first.Error);
        var second = await service.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "Marketing Team" });
        Assert.True(second.Succeeded, second.Error);

        var secondTeam = Assert.Single(second.Teams!, team => team.Name == "Marketing Team");
        Assert.Equal("marketing-team", secondTeam.Slug);

        var explicitDuplicate = await service.CreateTeamAsync(
            seed.Project.Id,
            new TeamCreateInput { Name = "Another", Slug = "marketing" });
        Assert.Equal(TeamErrorCodes.TeamSlugTaken, explicitDuplicate.Code);

        var reserved = await service.CreateTeamAsync(
            seed.Project.Id,
            new TeamCreateInput { Name = "Another", Slug = "shared" });
        Assert.Equal(TeamErrorCodes.TeamSlugReserved, reserved.Code);
    }

    [Fact]
    public async Task CreateTeam_NeverCreatesASecondDefaultTeam()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        Assert.True((await service.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "Marketing" })).Succeeded);
        Assert.True((await service.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "HR" })).Succeeded);

        var teams = await service.GetTeamsAsync(seed.Project.Id);
        Assert.True(teams.Succeeded, teams.Error);
        var defaults = teams.Teams!.Where(team => team.IsDefault).ToArray();
        Assert.Single(defaults);
        Assert.Equal(seed.DefaultTeam.Id, defaults[0].Id);
        Assert.Equal(3, teams.Teams.Count);
    }

    [Fact]
    public async Task RenameTeam_RejectsADuplicateNameAndKeepsTheOriginal()
    {
        var seed = await SeedAsync();
        var service = CreateService();
        var created = await service.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "Marketing" });
        var marketing = Assert.Single(created.Teams!, team => team.Name == "Marketing");

        var duplicate = await service.UpdateTeamAsync(
            seed.Project.Id,
            marketing.Id,
            new TeamUpdateInput { Name = Team.DefaultName, Color = marketing.Color });
        Assert.Equal(TeamErrorCodes.TeamNameTaken, duplicate.Code);

        var renamed = await service.UpdateTeamAsync(
            seed.Project.Id,
            marketing.Id,
            new TeamUpdateInput { Name = "Growth", Color = "#a3e635", Description = "Demand generation" });
        Assert.True(renamed.Succeeded, renamed.Error);

        await using var db = Database.CreateDbContext();
        var persisted = await db.Teams.AsNoTracking().SingleAsync(team => team.Id == marketing.Id);
        Assert.Equal("Growth", persisted.Name);
        Assert.Equal("marketing", persisted.Slug);
        Assert.Equal("#a3e635", persisted.Color);
        Assert.Equal("Demand generation", persisted.Description);
    }

    [Fact]
    public async Task ArchiveTeam_RefusesTheDefaultTeamAndRestoresANonDefaultTeam()
    {
        var seed = await SeedAsync();
        var service = CreateService();
        var created = await service.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "Marketing" });
        var marketing = Assert.Single(created.Teams!, team => team.Name == "Marketing");

        var defaultArchive = await service.ArchiveTeamAsync(seed.Project.Id, seed.DefaultTeam.Id);
        Assert.Equal(TeamErrorCodes.TeamDefault, defaultArchive.Code);

        var archived = await service.ArchiveTeamAsync(seed.Project.Id, marketing.Id);
        Assert.True(archived.Succeeded, archived.Error);
        Assert.True(Assert.Single(archived.Teams!, team => team.Id == marketing.Id).Archived);

        var restored = await service.RestoreTeamAsync(seed.Project.Id, marketing.Id);
        Assert.True(restored.Succeeded, restored.Error);
        Assert.False(Assert.Single(restored.Teams!, team => team.Id == marketing.Id).Archived);

        await using var db = Database.CreateDbContext();
        var persisted = await db.Teams.AsNoTracking().SingleAsync(team => team.Id == marketing.Id);
        Assert.Null(persisted.ArchivedAt);
    }

    [Fact]
    public async Task CreateTeamRole_IsScopedToItsTeamAndTheRoleListIncludesSharedRoles()
    {
        var seed = await SeedAsync();
        var service = CreateService();
        var created = await service.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "Marketing" });
        var marketing = Assert.Single(created.Teams!, team => team.Name == "Marketing");

        var roleResult = await service.CreateTeamRoleAsync(
            seed.Project.Id,
            marketing.Id,
            new TeamRoleInput
            {
                Name = "Copywriter",
                AgentName = "copywriter",
                Model = "openai/gpt-5.4-mini",
                SystemPrompt = "Write short product copy.",
                PermissionsJson = """{"edit":"allow","shell":"deny"}"""
            });
        Assert.True(roleResult.Succeeded, roleResult.Error);
        var roleId = Assert.IsType<Guid>(roleResult.RoleId);

        await using (var db = Database.CreateDbContext())
        {
            var role = await db.Roles.AsNoTracking().SingleAsync(row => row.Id == roleId);
            Assert.Equal(marketing.Id, role.TeamId);
        }

        var marketingRoles = await service.GetRoleOptionsAsync(seed.Project.Id, marketing.Id);
        Assert.True(marketingRoles.Succeeded, marketingRoles.Error);
        Assert.Contains(marketingRoles.Roles!, role => role.Id == seed.SharedRole.Id && role.IsShared);
        Assert.Contains(marketingRoles.Roles!, role => role.Id == roleId && role.TeamId == marketing.Id);

        var defaultRoles = await service.GetRoleOptionsAsync(seed.Project.Id, seed.DefaultTeam.Id);
        Assert.DoesNotContain(defaultRoles.Roles!, role => role.Id == roleId);

        var duplicate = await service.CreateTeamRoleAsync(
            seed.Project.Id,
            marketing.Id,
            new TeamRoleInput
            {
                Name = "copywriter",
                AgentName = "copywriter2",
                SystemPrompt = "Duplicate.",
                PermissionsJson = "{}"
            });
        Assert.Equal(TeamErrorCodes.RoleNameTaken, duplicate.Code);
    }

    [Fact]
    public async Task UpdateTeamRole_ChangesOnlyThatTeamRoleAndValidatesItsFields()
    {
        var seed = await SeedAsync();
        var service = CreateService();
        var team = await CreateTeamWithRoleAsync(service, seed.Project.Id, "Marketing", "Copywriter");

        var invalidPrompt = await service.UpdateTeamRoleAsync(
            seed.Project.Id,
            team.RoleId,
            new TeamRoleInput
            {
                Name = "Copywriter",
                AgentName = "copywriter",
                SystemPrompt = " ",
                PermissionsJson = "{}"
            });
        Assert.Equal(TeamErrorCodes.RolePromptRequired, invalidPrompt.Code);

        var invalidPermissions = await service.UpdateTeamRoleAsync(
            seed.Project.Id,
            team.RoleId,
            new TeamRoleInput
            {
                Name = "Copywriter",
                AgentName = "copywriter",
                SystemPrompt = "Write copy.",
                PermissionsJson = """{"edit":"sometimes"}"""
            });
        Assert.Equal(TeamErrorCodes.RolePermissionsInvalid, invalidPermissions.Code);

        var updated = await service.UpdateTeamRoleAsync(
            seed.Project.Id,
            team.RoleId,
            new TeamRoleInput
            {
                Name = "Senior Copywriter",
                AgentName = "senior-copywriter",
                Model = "openai/gpt-5.4",
                SystemPrompt = "Write long-form copy.",
                PermissionsJson = """{"edit":"deny","shell":"deny","subagent":"deny"}"""
            });
        Assert.True(updated.Succeeded, updated.Error);

        await using var db = Database.CreateDbContext();
        var role = await db.Roles.AsNoTracking().SingleAsync(row => row.Id == team.RoleId);
        Assert.Equal("Senior Copywriter", role.Name);
        Assert.Equal("senior-copywriter", role.AgentName);
        Assert.Equal(team.TeamId, role.TeamId);

        var shared = await service.UpdateTeamRoleAsync(
            seed.Project.Id,
            seed.SharedRole.Id,
            new TeamRoleInput
            {
                Name = "Shared Renamed",
                AgentName = "shared",
                SystemPrompt = "Nope.",
                PermissionsJson = "{}"
            });
        Assert.Equal(TeamErrorCodes.RoleScopeImmutable, shared.Code);
    }

    [Fact]
    public async Task DeleteTeamRole_RefusesAStaffedRole()
    {
        var seed = await SeedAsync(withAgent: false);
        var service = CreateService();
        var team = await CreateTeamWithRoleAsync(service, seed.Project.Id, "Marketing", "Copywriter");

        await using (var db = Database.CreateDbContext())
        {
            db.Agents.Add(new AgentInstance
            {
                ProjectId = seed.Project.Id,
                TeamId = team.TeamId,
                RoleId = team.RoleId,
                DisplayName = "Cleo",
                Initials = "CL",
                Color = "#ffffff",
                DeskIndex = 1
            });
            await db.SaveChangesAsync();
        }

        var result = await service.DeleteTeamRoleAsync(seed.Project.Id, team.RoleId);

        Assert.Equal(TeamErrorCodes.RoleInUseAgents, result.Code);
        await using var verify = Database.CreateDbContext();
        Assert.True(await verify.Roles.AnyAsync(role => role.Id == team.RoleId));
    }

    [Fact]
    public async Task DeleteTeamRole_RefusesARoleWithRunHistory()
    {
        var seed = await SeedAsync(withAgent: false);
        var service = CreateService();
        var team = await CreateTeamWithRoleAsync(service, seed.Project.Id, "Marketing", "Copywriter");

        await using (var db = Database.CreateDbContext())
        {
            var task = new TaskItem
            {
                ProjectId = seed.Project.Id,
                RoleId = team.RoleId,
                Title = "Historical copy",
                Description = "copy",
                AcceptanceCriteria = "copy",
                Status = WorkItemStatus.Done
            };
            var agent = new AgentInstance
            {
                ProjectId = seed.Project.Id,
                TeamId = team.TeamId,
                RoleId = seed.SharedRole.Id,
                DisplayName = "Cleo",
                Initials = "CL",
                Color = "#ffffff",
                DeskIndex = 1
            };
            db.TaskItems.Add(task);
            db.Agents.Add(agent);
            await db.SaveChangesAsync();

            db.Runs.Add(new Run
            {
                TaskId = task.Id,
                AgentInstanceId = agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                EndedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        var result = await service.DeleteTeamRoleAsync(seed.Project.Id, team.RoleId);

        Assert.Equal(TeamErrorCodes.RoleInUseRuns, result.Code);
        await using var verify = Database.CreateDbContext();
        Assert.True(await verify.Roles.AnyAsync(role => role.Id == team.RoleId));
    }

    [Fact]
    public async Task DeleteTeamRole_DeletesAnUnusedRole()
    {
        var seed = await SeedAsync();
        var service = CreateService();
        var team = await CreateTeamWithRoleAsync(service, seed.Project.Id, "Marketing", "Copywriter");

        var result = await service.DeleteTeamRoleAsync(seed.Project.Id, team.RoleId);

        Assert.True(result.Succeeded, result.Error);
        Assert.DoesNotContain(result.Roles ?? [], role => role.Id == team.RoleId);
        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.Roles.AnyAsync(role => role.Id == team.RoleId));
    }

    [Fact]
    public async Task MoveAgent_MovesAPermanentAgentToAnotherActiveTeam()
    {
        var seed = await SeedAsync();
        var service = CreateService();
        var created = await service.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "Marketing" });
        var marketing = Assert.Single(created.Teams!, team => team.Name == "Marketing");

        var moved = await service.MoveAgentAsync(seed.Project.Id, seed.Agent.Id, marketing.Id);

        Assert.True(moved.Succeeded, moved.Error);
        await using var db = Database.CreateDbContext();
        var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seed.Agent.Id);
        Assert.Equal(marketing.Id, agent.TeamId);
        Assert.Equal(seed.SharedRole.Id, agent.RoleId);
        Assert.Equal(seed.Agent.DeskIndex, agent.DeskIndex);
    }

    [Fact]
    public async Task MoveAgent_RejectsATeamRoleAgentMovingToAnotherTeam()
    {
        var seed = await SeedAsync(withAgent: false);
        var service = CreateService();
        var source = await CreateTeamWithRoleAsync(service, seed.Project.Id, "Marketing", "Copywriter");
        var target = Assert.Single(
            (await service.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "HR" })).Teams!,
            team => team.Name == "HR");

        Guid agentId;
        await using (var db = Database.CreateDbContext())
        {
            var agent = new AgentInstance
            {
                ProjectId = seed.Project.Id,
                TeamId = source.TeamId,
                RoleId = source.RoleId,
                DisplayName = "Cleo",
                Initials = "CL",
                Color = "#ffffff",
                DeskIndex = 1
            };
            db.Agents.Add(agent);
            await db.SaveChangesAsync();
            agentId = agent.Id;
        }

        var result = await service.MoveAgentAsync(seed.Project.Id, agentId, target.Id);

        Assert.Equal(TeamErrorCodes.AgentTeamMismatch, result.Code);
        await using var verify = Database.CreateDbContext();
        Assert.Equal(source.TeamId, (await verify.Agents.AsNoTracking().SingleAsync(row => row.Id == agentId)).TeamId);
    }

    [Fact]
    public async Task MoveAgent_RefusesAnAgentWithAnActiveRun()
    {
        var seed = await SeedAsync();
        var service = CreateService();
        var created = await service.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "Marketing" });
        var marketing = Assert.Single(created.Teams!, team => team.Name == "Marketing");

        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new Run
            {
                TaskId = seed.Task.Id,
                AgentInstanceId = seed.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 1,
                StartedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var result = await service.MoveAgentAsync(seed.Project.Id, seed.Agent.Id, marketing.Id);

        Assert.Equal(TeamErrorCodes.AgentBusy, result.Code);
        await using var verify = Database.CreateDbContext();
        Assert.Equal(seed.DefaultTeam.Id, (await verify.Agents.AsNoTracking().SingleAsync(row => row.Id == seed.Agent.Id)).TeamId);
    }

    [Fact]
    public async Task HireAgent_IntoATeamAssignsItAndRejectsATeamRoleInAnotherTeam()
    {
        var seed = await SeedAsync();
        var settings = CreateSettings();
        var teams = CreateService();
        var source = await CreateTeamWithRoleAsync(teams, seed.Project.Id, "Marketing", "Copywriter");
        var target = Assert.Single(
            (await teams.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "HR" })).Teams!,
            team => team.Name == "HR");

        var hired = await settings.HireAgentAsync(
            seed.Project.Id,
            new HireAgentInput
            {
                RoleId = seed.SharedRole.Id,
                TeamId = target.Id,
                DisplayName = "Hired Writer",
                Avatar = "tide"
            });
        Assert.True(hired.Succeeded, hired.Error);
        var hiredAgent = Assert.Single(hired.Settings!.Agents, agent => agent.DisplayName == "Hired Writer");
        Assert.Equal(target.Id, hiredAgent.TeamId);
        Assert.Equal("HR", hiredAgent.TeamName);

        var mismatch = await settings.HireAgentAsync(
            seed.Project.Id,
            new HireAgentInput
            {
                RoleId = source.RoleId,
                TeamId = target.Id,
                DisplayName = "Wrong Team Writer",
                Avatar = "ember"
            });
        Assert.Equal(TeamErrorCodes.AgentTeamMismatch, mismatch.Code);

        await using var db = Database.CreateDbContext();
        Assert.False(await db.Agents.AnyAsync(agent => agent.DisplayName == "Wrong Team Writer"));
    }

    [Fact]
    public async Task UpdateAgent_RejectsATeamRoleAssignmentInAnotherTeam()
    {
        var seed = await SeedAsync();
        var settings = CreateSettings();
        var teams = CreateService();
        var source = await CreateTeamWithRoleAsync(teams, seed.Project.Id, "Marketing", "Copywriter");
        var target = Assert.Single(
            (await teams.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "HR" })).Teams!,
            team => team.Name == "HR");

        var result = await settings.UpdateAgentAsync(
            seed.Project.Id,
            seed.Agent.Id,
            new AgentSettingsInput
            {
                RoleId = source.RoleId,
                TeamId = target.Id,
                DisplayName = seed.Agent.DisplayName,
                Initials = seed.Agent.Initials,
                Color = seed.Agent.Color,
                DeskIndex = seed.Agent.DeskIndex
            });

        Assert.Equal(TeamErrorCodes.AgentTeamMismatch, result.Code);
        await using var db = Database.CreateDbContext();
        var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seed.Agent.Id);
        Assert.Equal(seed.SharedRole.Id, agent.RoleId);
        Assert.Equal(seed.DefaultTeam.Id, agent.TeamId);
    }

    [Fact]
    public async Task DeleteTeam_RefusesTheDefaultTeamWhileItHasAgents()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var result = await service.DeleteTeamAsync(seed.Project.Id, seed.DefaultTeam.Id, seed.DefaultTeam.Name);

        Assert.Equal(TeamErrorCodes.TeamInUse, result.Code);
        Assert.Equal(1, result.BlockingAgentCount);
        await using var db = Database.CreateDbContext();
        Assert.True(await db.Teams.AnyAsync(team => team.Id == seed.DefaultTeam.Id));
    }

    [Fact]
    public async Task DeleteTeam_RequiresTheExactTypedName()
    {
        var seed = await SeedAsync(withAgent: false);
        var service = CreateService();
        var created = await service.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "Marketing" });
        var marketing = Assert.Single(created.Teams!, team => team.Name == "Marketing");

        var mismatch = await service.DeleteTeamAsync(seed.Project.Id, marketing.Id, "marketing");

        Assert.Equal(TeamErrorCodes.TeamNameMismatch, mismatch.Code);
        await using var verify = Database.CreateDbContext();
        Assert.True(await verify.Teams.AnyAsync(team => team.Id == marketing.Id));
    }

    [Fact]
    public async Task DeleteTeam_DeletesAnEmptyTeamAndFreesTheSlug()
    {
        var seed = await SeedAsync();
        var service = CreateService();
        var created = await service.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "Marketing" });
        var marketing = Assert.Single(created.Teams!, team => team.Name == "Marketing");

        var deleted = await service.DeleteTeamAsync(seed.Project.Id, marketing.Id, marketing.Name);
        Assert.True(deleted.Succeeded, deleted.Error);
        Assert.DoesNotContain(deleted.Teams!, team => team.Id == marketing.Id);

        var recreated = await service.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "Marketing" });
        Assert.True(recreated.Succeeded, recreated.Error);
        var replacement = Assert.Single(recreated.Teams!, team => team.Name == "Marketing");
        Assert.Equal("marketing", replacement.Slug);
        Assert.NotEqual(marketing.Id, replacement.Id);
    }

    [Fact]
    public async Task DeleteTeam_PromotesTheOldestRemainingTeamWhenTheDefaultIsDeleted()
    {
        var seed = await SeedAsync(withAgent: false);
        var service = CreateService();
        var marketing = Assert.Single(
            (await service.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "Marketing" })).Teams!,
            team => team.Name == "Marketing");
        var hr = Assert.Single(
            (await service.CreateTeamAsync(seed.Project.Id, new TeamCreateInput { Name = "HR" })).Teams!,
            team => team.Name == "HR");

        var deleted = await service.DeleteTeamAsync(seed.Project.Id, seed.DefaultTeam.Id, seed.DefaultTeam.Name);

        Assert.True(deleted.Succeeded, deleted.Error);
        var defaults = deleted.Teams!.Where(team => team.IsDefault).ToArray();
        Assert.Single(defaults);
        Assert.Equal(marketing.Id, defaults[0].Id);
        Assert.Equal(hr.Id, Assert.Single(deleted.Teams, team => team.Name == "HR").Id);
    }

    private TeamSettingsService CreateService() =>
        new(Database.CreateFactory(), TimeProvider.System);

    private ProjectSettingsService CreateSettings() =>
        new(
            Database.CreateFactory(),
            new SupervisorSignal(TimeProvider.System),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            Options.Create(new SupervisorOptions { ReviewerRoleName = "Reviewer" }),
            TimeProvider.System);

    private static async Task<TeamRoleSeed> CreateTeamWithRoleAsync(
        TeamSettingsService service,
        Guid projectId,
        string teamName,
        string roleName)
    {
        var created = await service.CreateTeamAsync(projectId, new TeamCreateInput { Name = teamName });
        Assert.True(created.Succeeded, created.Error);
        var team = Assert.Single(created.Teams!, row => row.Name == teamName);
        var role = await service.CreateTeamRoleAsync(
            projectId,
            team.Id,
            new TeamRoleInput
            {
                Name = roleName,
                AgentName = roleName.ToLowerInvariant().Replace(' ', '-'),
                SystemPrompt = $"Act as {roleName}.",
                PermissionsJson = """{"edit":"allow","shell":"deny"}"""
            });
        Assert.True(role.Succeeded, role.Error);
        return new TeamRoleSeed(team.Id, Assert.IsType<Guid>(role.RoleId));
    }

    private async Task<Seed> SeedAsync(bool withAgent = true)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = $"team-project-{suffix}",
            RepoPath = "/tmp/agentatrium-tests",
            DefaultBranch = "dev",
            ReviewerRoleName = "Reviewer"
        };
        var defaultTeam = new Team
        {
            Project = project,
            Name = Team.DefaultName,
            Slug = Team.DefaultSlug,
            Color = Team.DefaultColor,
            IsDefault = true
        };
        var sharedRole = new Role
        {
            Name = $"Reviewer-{suffix}",
            AgentName = "reviewer",
            Model = "fake/fake-model",
            SystemPrompt = "Review read only.",
            PermissionsJson = """{"edit":"deny","shell":"deny","subagent":"deny"}"""
        };

        await using var db = Database.CreateDbContext();
        db.Projects.Add(project);
        db.Teams.Add(defaultTeam);
        db.Roles.Add(sharedRole);

        AgentInstance? agent = null;
        TaskItem? task = null;
        if (withAgent)
        {
            agent = new AgentInstance
            {
                Project = project,
                Team = defaultTeam,
                Role = sharedRole,
                DisplayName = "Test Agent",
                Initials = "TA",
                Color = "#ffffff",
                DeskIndex = 0
            };
            task = new TaskItem
            {
                Project = project,
                Role = sharedRole,
                Title = $"team-task-{suffix}",
                Description = "team test",
                AcceptanceCriteria = "team test",
                Status = WorkItemStatus.Running
            };
            db.Agents.Add(agent);
            db.TaskItems.Add(task);
        }

        await db.SaveChangesAsync();

        return new Seed(
            project,
            defaultTeam,
            sharedRole,
            agent ?? new AgentInstance { Id = Guid.Empty },
            task ?? new TaskItem { Id = Guid.Empty });
    }

    private sealed record Seed(
        Project Project,
        Team DefaultTeam,
        Role SharedRole,
        AgentInstance Agent,
        TaskItem Task);

    private sealed record TeamRoleSeed(Guid TeamId, Guid RoleId);
}
