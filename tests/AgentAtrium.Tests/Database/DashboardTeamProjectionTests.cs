using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// The dashboard team projection is the only source of the board/office grouping. The tests read
/// the persisted teams, roles, agents and tasks and assert the snapshot counts, order and the
/// per-row team identity; the service never invents a team or substitutes the default one.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class DashboardTeamProjectionTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Snapshot_CarriesEveryTeamWithCountsOrderAndZeroAgentTeams()
    {
        var seed = await SeedAsync();

        var snapshot = await CreateService().GetSnapshotAsync(seed.Project.Id);
        Assert.NotNull(snapshot);

        // Default first, then active teams by name, then archived teams by name.
        Assert.Equal(
            new[] { "Zeta", "Alpha", "Beta", "Archive" },
            snapshot!.Teams!.Select(team => team.Name));
        Assert.Equal(
            new[] { seed.DefaultTeam.Id, seed.AlphaTeam.Id, seed.BetaTeam.Id, seed.ArchiveTeam.Id },
            snapshot.Teams!.Select(team => team.Id));
        Assert.True(snapshot.Teams![0].IsDefault);
        Assert.True(snapshot.Teams![3].Archived);

        var defaultTeam = snapshot.Teams![0];
        Assert.Equal(2, defaultTeam.AgentCount);
        Assert.Equal(1, defaultTeam.BusyAgentCount);
        Assert.Equal(0, defaultTeam.RoleCount);
        Assert.Equal(0, defaultTeam.TaskCount);

        var alpha = snapshot.Teams![1];
        Assert.Equal(1, alpha.AgentCount);
        Assert.Equal(0, alpha.BusyAgentCount);
        Assert.Equal(1, alpha.RoleCount);
        Assert.Equal(1, alpha.TaskCount);

        // A zero-agent team is still present, so hiring into it stays possible.
        var beta = snapshot.Teams![2];
        Assert.Equal(0, beta.AgentCount);
        Assert.Equal(0, beta.RoleCount);
        Assert.Equal(0, beta.TaskCount);

        var milo = Assert.Single(snapshot.Agents, agent => agent.Name == "Milo");
        Assert.Equal(seed.DefaultTeam.Id, milo.TeamId);
        Assert.Equal("Zeta", milo.TeamName);
        Assert.Equal("#38bdf8", milo.TeamColor);
        Assert.False(milo.TeamArchived);

        var nova = Assert.Single(snapshot.Agents, agent => agent.Name == "Nova");
        Assert.Equal(seed.AlphaTeam.Id, nova.TeamId);
        Assert.Equal("Alpha", nova.TeamName);

        var teamTask = Assert.Single(
            snapshot.Tasks,
            task => task.Title == "Design the team card");
        Assert.Equal(seed.AlphaTeam.Id, teamTask.TeamId);
        Assert.Equal("Alpha", teamTask.TeamName);
        Assert.Equal("#f472b6", teamTask.TeamColor);

        // A shared-role task stays outside every team count but is still a board row.
        var sharedTask = Assert.Single(
            snapshot.Tasks,
            task => task.Title == "Build the shared dashboard");
        Assert.Null(sharedTask.TeamId);
        Assert.Null(sharedTask.TeamName);
    }

    [Fact]
    public async Task AgentWithoutATeam_KeepsANullTeamAndIsNeverGivenTheDefaultTeam()
    {
        var seed = await SeedAsync();
        await using (var db = Database.CreateDbContext())
        {
            var unassigned = new AgentInstance
            {
                ProjectId = seed.Project.Id,
                RoleId = seed.SharedRole.Id,
                TeamId = null,
                DisplayName = "Unassigned",
                Initials = "UN",
                Color = "#94a3b8",
                DeskIndex = 9
            };
            db.Agents.Add(unassigned);
            await db.SaveChangesAsync();
        }

        var snapshot = await CreateService().GetSnapshotAsync(seed.Project.Id);
        Assert.NotNull(snapshot);

        var unassignedCard = Assert.Single(snapshot!.Agents, agent => agent.Name == "Unassigned");
        Assert.Null(unassignedCard.TeamId);
        Assert.Null(unassignedCard.TeamName);
        Assert.Null(unassignedCard.TeamColor);
        Assert.Equal(4, snapshot.Teams!.Count);
        Assert.Equal(2, snapshot.Teams!.Single(team => team.Id == seed.DefaultTeam.Id).AgentCount);
        Assert.Equal(1, snapshot.Teams!.Single(team => team.Id == seed.AlphaTeam.Id).AgentCount);
        Assert.Equal(0, snapshot.Teams!.Single(team => team.Id == seed.BetaTeam.Id).AgentCount);
    }

    private DashboardService CreateService() =>
        new(
            Database.CreateFactory(),
            new OfflineOpenCodeClient(),
            new SupervisorState(TimeProvider.System));

    private async Task<TeamProjectionSeed> SeedAsync()
    {
        await using var db = Database.CreateDbContext();
        var project = TestData.NewProject($"dashboard-teams-{Guid.NewGuid():N}");
        var now = DateTimeOffset.UtcNow;

        var defaultTeam = new Team
        {
            Project = project,
            Name = "Zeta",
            Slug = "zeta",
            Color = "#38bdf8",
            IsDefault = true,
            CreatedAt = now.AddDays(-4),
            UpdatedAt = now.AddDays(-4)
        };
        var alphaTeam = new Team
        {
            Project = project,
            Name = "Alpha",
            Slug = "alpha",
            Color = "#f472b6",
            CreatedAt = now.AddDays(-3),
            UpdatedAt = now.AddDays(-3)
        };
        var betaTeam = new Team
        {
            Project = project,
            Name = "Beta",
            Slug = "beta",
            Color = "#a3e635",
            CreatedAt = now.AddDays(-2),
            UpdatedAt = now.AddDays(-2)
        };
        var archiveTeam = new Team
        {
            Project = project,
            Name = "Archive",
            Slug = "archive",
            Color = "#94a3b8",
            ArchivedAt = now.AddDays(-1),
            CreatedAt = now.AddDays(-6),
            UpdatedAt = now.AddDays(-1)
        };

        var sharedRole = new Role
        {
            Name = "Programmer",
            AgentName = "programmer",
            SystemPrompt = "Build.",
            PermissionsJson = "{}"
        };
        var teamRole = new Role
        {
            Name = "Designer",
            AgentName = "designer",
            SystemPrompt = "Design.",
            PermissionsJson = "{}",
            Team = alphaTeam
        };

        var milo = new AgentInstance
        {
            Project = project,
            Team = defaultTeam,
            Role = sharedRole,
            DisplayName = "Milo",
            Initials = "MI",
            Color = "#67e8f9",
            DeskIndex = 0,
            State = AgentState.Working
        };
        var sol = new AgentInstance
        {
            Project = project,
            Team = defaultTeam,
            Role = sharedRole,
            DisplayName = "Sol",
            Initials = "SO",
            Color = "#f472b6",
            DeskIndex = 1,
            State = AgentState.Idle
        };
        var nova = new AgentInstance
        {
            Project = project,
            Team = alphaTeam,
            Role = teamRole,
            DisplayName = "Nova",
            Initials = "NO",
            Color = "#a78bfa",
            DeskIndex = 2,
            State = AgentState.Idle
        };

        var teamTask = TestData.NewTask(project, "Design the team card");
        teamTask.Role = teamRole;
        teamTask.Status = WorkItemStatus.Ready;

        var doneTeamTask = TestData.NewTask(project, "Finished design", status: WorkItemStatus.Done);
        doneTeamTask.Role = teamRole;

        var sharedTask = TestData.NewTask(project, "Build the shared dashboard");
        sharedTask.Role = sharedRole;
        sharedTask.Status = WorkItemStatus.Running;

        db.Projects.Add(project);
        db.Teams.AddRange(defaultTeam, alphaTeam, betaTeam, archiveTeam);
        db.Roles.AddRange(sharedRole, teamRole);
        db.Agents.AddRange(milo, sol, nova);
        db.TaskItems.AddRange(teamTask, doneTeamTask, sharedTask);
        await db.SaveChangesAsync();

        return new TeamProjectionSeed(
            project,
            defaultTeam,
            alphaTeam,
            betaTeam,
            archiveTeam,
            sharedRole,
            teamRole);
    }

    private sealed record TeamProjectionSeed(
        Project Project,
        Team DefaultTeam,
        Team AlphaTeam,
        Team BetaTeam,
        Team ArchiveTeam,
        Role SharedRole,
        Role TeamRole);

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
}
