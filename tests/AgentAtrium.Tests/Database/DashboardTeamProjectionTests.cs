using System.Text.RegularExpressions;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Web;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Components.Office;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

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

    [Fact]
    public async Task PersistedTeams_RenderBoardAndOfficeOnlyFromTheStoredRows()
    {
        var seed = await SeedAsync();
        var snapshot = await CreateService().GetSnapshotAsync(seed.Project.Id);
        Assert.NotNull(snapshot);

        IReadOnlyList<Guid> persistedTeamIds;
        IReadOnlyList<Guid> persistedAgentIds;
        await using (var db = Database.CreateDbContext())
        {
            persistedTeamIds = await db.Teams.AsNoTracking()
                .Where(team => team.ProjectId == seed.Project.Id)
                .Select(team => team.Id)
                .ToListAsync();
            persistedAgentIds = await db.Agents.AsNoTracking()
                .Where(agent => agent.ProjectId == seed.Project.Id)
                .Select(agent => agent.Id)
                .ToListAsync();
        }

        Assert.Equal(4, persistedTeamIds.Count);
        Assert.Equal(3, persistedAgentIds.Count);

        await using (var board = await RenderBoardAsync(snapshot!))
        {
            var groups = BoardTeamGroupBlocks(board.Html);
            Assert.Equal(
                new[] { "Zeta", "Alpha", "Beta", "Archive" },
                groups.Select(BoardBlockTeamName));
            Assert.Equal(
                snapshot!.Teams!.Select(team => team.Id),
                groups.Select(BoardBlockTeamId));
            Assert.Equal(
                persistedTeamIds.OrderBy(id => id),
                groups.Select(BoardBlockTeamId).OrderBy(id => id));
            Assert.Equal(new[] { "false", "false", "false", "true" }, groups.Select(BoardBlockArchived));

            Assert.Contains(UiText.Team.Capacity(1, 2), BoardBlockText(groups[0]));
            Assert.Contains(UiText.Team.RoleCount(0), BoardBlockText(groups[0]));
            Assert.Contains(UiText.Team.Capacity(0, 1), BoardBlockText(groups[1]));
            Assert.Contains(UiText.Team.RoleCount(1), BoardBlockText(groups[1]));
            Assert.Contains(UiText.Team.TaskCount(1), BoardBlockText(groups[1]));
            Assert.Contains("data-testid=\"project-panel-team-agents-empty\"", groups[2]);
            Assert.Contains("data-testid=\"project-panel-team-archived-badge\"", groups[3]);
            Assert.Contains("data-testid=\"project-panel-team-agents-empty\"", groups[3]);

            var renderedAgents = groups.SelectMany(BoardAgentIds).ToList();
            Assert.Equal(3, renderedAgents.Count);
            Assert.Equal(persistedAgentIds.OrderBy(id => id), renderedAgents.OrderBy(id => id));
        }

        await using (var office = await OfficeVerificationHost.StartAsync(
                         snapshot!,
                         "live",
                         OfficeTestSupport.Now))
        {
            await office.WaitForInitAsync();
            var groups = TeamGroupBlocks(office.Html);
            Assert.Equal(
                snapshot!.Teams!.Select(team => team.Id),
                groups.Select(BlockTeamId));
            Assert.Equal(
                persistedTeamIds.OrderBy(id => id),
                groups.Select(BlockTeamId).OrderBy(id => id));
            Assert.Equal(new[] { "false", "false", "false", "true" }, groups.Select(BlockArchived));
            Assert.Contains(OfficeDisplay.TeamCount(1, 2), BlockText(groups[0]));
            Assert.Contains(OfficeDisplay.TeamCount(0, 1), BlockText(groups[1]));
            Assert.Contains(OfficeDisplay.TeamCount(0, 0), BlockText(groups[2]));
            Assert.Contains("data-testid=\"office-team-agents-empty\"", groups[2]);
            Assert.Contains("data-testid=\"office-team-archived-badge\"", groups[3]);
            Assert.Contains("data-testid=\"office-team-agents-empty\"", groups[3]);

            // Every desk and canvas agent comes from the persisted rows; no invented team or
            // agent appears in the office roster or its canvas payload.
            Assert.Equal(3, OfficeDeskAgentIds(office.Html).Count);
            Assert.Equal(
                persistedAgentIds.OrderBy(id => id),
                OfficeDeskAgentIds(office.Html).OrderBy(id => id));
            var payload = office.InitPayload();
            Assert.Equal(3, payload.GetProperty("desks").GetArrayLength());
            Assert.Equal(3, payload.GetProperty("agents").GetArrayLength());
            Assert.Equal(
                persistedAgentIds.OrderBy(id => id),
                payload.GetProperty("agents").EnumerateArray()
                    .Select(agent => Guid.Parse(agent.GetProperty("id").GetString()!))
                    .OrderBy(id => id));
            var payloadTeamIds = payload.GetProperty("agents").EnumerateArray()
                .Select(agent => Guid.Parse(agent.GetProperty("teamId").GetString()!))
                .Distinct()
                .OrderBy(id => id)
                .ToList();
            Assert.Equal(
                snapshot.Agents.Select(agent => agent.TeamId!.Value).Distinct().OrderBy(id => id),
                payloadTeamIds);
            Assert.All(payloadTeamIds, id => Assert.Contains(id, persistedTeamIds));
        }
    }

    private DashboardService CreateService() =>
        new(
            Database.CreateFactory(),
            new OfflineOpenCodeClient(),
            new SupervisorState(TimeProvider.System));

    private static async Task<RenderedBoard> RenderBoardAsync(DashboardSnapshot snapshot)
    {
        var services = new ServiceCollection();
        OfficeTestSupport.AddLoopServices(services);
        var js = new FakeJSRuntime();
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(js);
        var provider = services.BuildServiceProvider();
        var renderer = new ComponentTestRenderer(provider);
        var view = await renderer.RenderAsync<ProjectPanel>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Snapshot"] = snapshot,
                ["ProjectId"] = snapshot.ProjectId,
                ["LiveState"] = "live",
                ["LiveText"] = "Live"
            }));
        return new RenderedBoard(renderer, provider, view.ComponentId);
    }

    private static IReadOnlyList<string> BoardTeamGroupBlocks(string html)
    {
        const string marker = "data-testid=\"project-panel-team-group\"";
        var blocks = new List<string>();
        var index = 0;
        while ((index = html.IndexOf(marker, index, StringComparison.Ordinal)) >= 0)
        {
            var start = html.LastIndexOf("<div", index, StringComparison.Ordinal);
            if (start < 0)
            {
                break;
            }

            var end = FindElementEnd(html, start, "div");
            blocks.Add(html[start..end]);
            index = end;
        }

        return blocks;
    }

    private static Guid BoardBlockTeamId(string block) =>
        Guid.Parse(Regex.Match(block, "data-team-id=\"([^\"]+)\"").Groups[1].Value);

    private static string BoardBlockTeamName(string block) =>
        Regex.Match(
                block,
                "data-testid=\"project-panel-team-title\"[^>]*>([^<]*)</span>")
            .Groups[1].Value.Trim();

    private static string BoardBlockArchived(string block) =>
        Regex.Match(block, "data-archived=\"([^\"]+)\"").Groups[1].Value;

    private static IReadOnlyList<Guid> BoardAgentIds(string block) =>
        Regex.Matches(block, "data-testid=\"project-panel-agent\"[^>]*data-agent-id=\"([^\"]+)\"")
            .Select(match => Guid.Parse(match.Groups[1].Value))
            .ToList();

    private static string BoardBlockText(string block) => Normalize(StripTags(block));

    private static IReadOnlyList<string> TeamGroupBlocks(string html)
    {
        var blocks = new List<string>();
        var index = 0;
        while ((index = html.IndexOf("<li data-testid=\"office-team-group\"", index, StringComparison.Ordinal)) >= 0)
        {
            var end = FindElementEnd(html, index, "li");
            blocks.Add(html[index..end]);
            index = end;
        }

        return blocks;
    }

    private static int FindElementEnd(string html, int start, string tag)
    {
        var depth = 0;
        var index = start;
        while (index < html.Length)
        {
            var nextOpen = html.IndexOf("<" + tag, index, StringComparison.Ordinal);
            var nextClose = html.IndexOf("</" + tag + ">", index, StringComparison.Ordinal);
            if (nextClose < 0)
            {
                return html.Length;
            }

            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                depth++;
                index = nextOpen + tag.Length + 1;
                continue;
            }

            depth--;
            index = nextClose + tag.Length + 3;
            if (depth == 0)
            {
                return index;
            }
        }

        return html.Length;
    }

    private static Guid BlockTeamId(string block) =>
        Guid.Parse(Regex.Match(block, "data-team-id=\"([^\"]+)\"").Groups[1].Value);

    private static string BlockArchived(string block) =>
        Regex.Match(block, "data-archived=\"([^\"]+)\"").Groups[1].Value;

    private static IReadOnlyList<Guid> OfficeDeskAgentIds(string html) =>
        Regex.Matches(html, "data-testid=\"office-desk\"[\\s\\S]*?data-agent-id=\"([^\"]+)\"")
            .Select(match => Guid.Parse(match.Groups[1].Value))
            .ToList();

    private static string BlockText(string block) => Normalize(StripTags(block));

    private static string StripTags(string value) => Regex.Replace(value, "<[^>]+>", " ");

    private static string Normalize(string value) => Regex.Replace(value, @"\s+", " ").Trim();

    private sealed class RenderedBoard(
        ComponentTestRenderer renderer,
        ServiceProvider provider,
        int componentId) : IAsyncDisposable
    {
        public string Html => renderer.GetHtml(componentId);

        public async ValueTask DisposeAsync()
        {
            await renderer.DisposeAsync();
            await provider.DisposeAsync();
        }
    }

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
