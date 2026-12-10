using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// A team-scoped role is only staffed by agents of its own team. The claim, count, next-ready and
/// unstaffed reads must agree, so a task can never be handed to another team's agent.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class TeamRoleQueueTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private ITaskQueue Queue => new DapperTaskQueue(Database.CreateFactory());

    [Fact]
    public async Task TryClaim_GivesATeamRoleTaskOnlyToAnAgentInItsTeam()
    {
        var seed = await SeedAsync();

        var claim = await Queue.TryClaimAsync(seed.Project.Id, "worker-a", TimeSpan.FromMinutes(10));

        Assert.NotNull(claim);
        Assert.Equal(seed.TeamAAgent.Id, claim.ClaimedAgentId);
        Assert.Equal(seed.TeamATask.Id, claim.TaskId);
    }

    [Fact]
    public async Task TryClaim_DoesNotGiveATeamRoleTaskToAnAgentInAnotherTeam()
    {
        var seed = await SeedAsync();
        var first = await Queue.TryClaimAsync(seed.Project.Id, "worker-a", TimeSpan.FromMinutes(10));
        Assert.NotNull(first);

        // The only idle agent left holds the same role but belongs to team B. The role is team
        // scoped, so that agent must not receive the task.
        Assert.Null(await Queue.TryClaimAsync(seed.Project.Id, "worker-b", TimeSpan.FromMinutes(10)));

        await using var db = Database.CreateDbContext();
        var claimed = await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == first.TaskId);
        Assert.Equal(seed.TeamAAgent.Id, claimed.ClaimedAgentId);
    }

    [Fact]
    public async Task UnstaffedReady_ReportsATeamRoleThatOnlyStaffedByAnotherTeam()
    {
        var seed = await SeedAsync(includeTeamAAgent: false);

        Assert.Null(await Queue.TryClaimAsync(seed.Project.Id, "worker-a", TimeSpan.FromMinutes(10)));
        Assert.Equal(0, await Queue.CountReadyAsync(seed.Project.Id));
        Assert.Null(await Queue.GetNextReadyAtAsync(seed.Project.Id));

        var unstaffed = await Queue.GetUnstaffedReadyAsync(seed.Project.Id);
        Assert.NotNull(unstaffed);
        Assert.Equal(seed.TeamRole.Name, unstaffed.Role);
        Assert.Equal(2, unstaffed.ReadyCount);
    }

    [Fact]
    public async Task TryClaim_ASharedRoleTaskIsClaimableByAnyTeamAgent()
    {
        var seed = await SeedAsync(includeTeamRoleTasks: false);

        var claim = await Queue.TryClaimAsync(seed.Project.Id, "worker-a", TimeSpan.FromMinutes(10));

        Assert.NotNull(claim);
        Assert.Equal(seed.SharedAgent.Id, claim.ClaimedAgentId);
        Assert.Equal(seed.SharedTask.Id, claim.TaskId);
    }

    private async Task<Seed> SeedAsync(
        bool includeTeamRoleTasks = true,
        bool includeTeamAAgent = true)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = $"team-queue-{suffix}",
            RepoPath = "/tmp/agentatrium-tests",
            DefaultBranch = "dev"
        };
        var teamA = new Team
        {
            Project = project,
            Name = Team.DefaultName,
            Slug = Team.DefaultSlug,
            IsDefault = true
        };
        var teamB = new Team
        {
            Project = project,
            Name = "Marketing",
            Slug = "marketing"
        };
        var teamRole = new Role
        {
            Name = $"Copywriter-{suffix}",
            AgentName = "copywriter",
            SystemPrompt = "Write copy.",
            PermissionsJson = "{}",
            Team = teamA
        };
        var sharedRole = new Role
        {
            Name = $"Programmer-{suffix}",
            AgentName = "programmer",
            SystemPrompt = "Build.",
            PermissionsJson = "{}"
        };
        var teamAAgent = new AgentInstance
        {
            Project = project,
            Team = teamA,
            Role = teamRole,
            DisplayName = "Team A Writer",
            Initials = "AW",
            Color = "#ffffff",
            DeskIndex = 0
        };
        var teamBAgent = new AgentInstance
        {
            Project = project,
            Team = teamB,
            Role = teamRole,
            DisplayName = "Team B Writer",
            Initials = "BW",
            Color = "#ffffff",
            DeskIndex = 1
        };
        var sharedAgent = new AgentInstance
        {
            Project = project,
            Team = teamB,
            Role = sharedRole,
            DisplayName = "Team B Builder",
            Initials = "BB",
            Color = "#ffffff",
            DeskIndex = 2
        };

        var now = DateTimeOffset.UtcNow;
        var teamTTask = new TaskItem
        {
            Project = project,
            Role = teamRole,
            Title = $"team-role-task-{suffix}",
            Description = "team role",
            AcceptanceCriteria = "team role",
            Status = WorkItemStatus.Ready,
            Priority = 1,
            CreatedAt = now.AddMinutes(-5),
            AvailableAt = now.AddMinutes(-5)
        };
        var secondTeamTask = new TaskItem
        {
            Project = project,
            Role = teamRole,
            Title = $"second-team-role-task-{suffix}",
            Description = "team role",
            AcceptanceCriteria = "team role",
            Status = WorkItemStatus.Ready,
            Priority = 2,
            CreatedAt = now.AddMinutes(-4),
            AvailableAt = now.AddMinutes(-4)
        };
        var sharedTask = new TaskItem
        {
            Project = project,
            Role = sharedRole,
            Title = $"shared-role-task-{suffix}",
            Description = "shared role",
            AcceptanceCriteria = "shared role",
            Status = WorkItemStatus.Ready,
            Priority = 1,
            CreatedAt = now.AddMinutes(-5),
            AvailableAt = now.AddMinutes(-5)
        };

        await using var db = Database.CreateDbContext();
        db.AddRange(project, teamA, teamB, teamRole, sharedRole, teamBAgent, sharedAgent);
        if (includeTeamAAgent)
        {
            db.Agents.Add(teamAAgent);
        }

        if (includeTeamRoleTasks)
        {
            db.TaskItems.AddRange(teamTTask, secondTeamTask);
        }
        else
        {
            db.TaskItems.Add(sharedTask);
        }

        await db.SaveChangesAsync();

        return new Seed(
            project,
            teamA,
            teamB,
            teamRole,
            teamAAgent,
            teamBAgent,
            sharedAgent,
            teamTTask,
            sharedTask);
    }

    private sealed record Seed(
        Project Project,
        Team TeamA,
        Team TeamB,
        Role TeamRole,
        AgentInstance TeamAAgent,
        AgentInstance TeamBAgent,
        AgentInstance SharedAgent,
        TaskItem TeamATask,
        TaskItem SharedTask);
}
