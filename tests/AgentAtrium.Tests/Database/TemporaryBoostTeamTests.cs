#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Text.RegularExpressions;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Tests.Web;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Components.Office;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// A temporary boost staffs exactly one team. The boost row persists that team, every externalist
/// inherits it, and the settings, board and office counts agree on the active roster while an
/// expired retained externalist stays out of the capacity badge.
/// </summary>
[Collection(DatabaseCollectionD.Name)]
public sealed class TemporaryBoostTeamTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task ManualBoost_PersistsTheTeamOnTheBoostAndEveryExternalist()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var seed = await SeedAsync(now);
        var service = NewBoostService(clock);

        var request = TemporaryBoostStartRequest.Duration(
            seed.Role.Id,
            2,
            30,
            seed.AlphaTeam.Id);

        var preview = await service.PreviewAsync(seed.Project.Id, request);
        Assert.True(preview.CanStart, preview.Error);
        Assert.Equal(seed.AlphaTeam.Id, preview.TeamId);
        // Only the chosen team's roster is planned: the default team's permanent agent stays out.
        Assert.Equal(1, preview.PermanentAgents);
        Assert.Equal(0, preview.ActiveTemporaryAgents);

        var started = await service.StartAsync(seed.Project.Id, request);
        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(seed.AlphaTeam.Id, started.Boost!.TeamId);

        var persisted = await ReadBoostWithExternalistsAsync(started.Boost.Id);
        Assert.Equal(seed.AlphaTeam.Id, persisted.Boost.TeamId);
        Assert.Equal(2, persisted.Externalists.Count);
        Assert.All(
            persisted.Externalists,
            agent => Assert.Equal(persisted.Boost.TeamId, agent.TeamId));

        // The settings badge counts the permanent member plus the two active externalists.
        var settings = await NewTeamSettings(clock).GetTeamsAsync(seed.Project.Id);
        Assert.True(settings.Succeeded, settings.Error);
        Assert.Equal(3, settings.Teams!.Single(team => team.Id == seed.AlphaTeam.Id).AgentCount);
        Assert.Equal(1, settings.Teams!.Single(team => team.Id == seed.DefaultTeam.Id).AgentCount);

        // The board snapshot projects the same roster and the office and panel render it under the
        // chosen team heading with the same count.
        var snapshot = await NewDashboard().GetSnapshotAsync(seed.Project.Id);
        Assert.NotNull(snapshot);
        Assert.Equal(3, snapshot!.Teams!.Single(team => team.Id == seed.AlphaTeam.Id).AgentCount);
        Assert.Equal(0, snapshot.Teams!.Single(team => team.Id == seed.AlphaTeam.Id).RetainedAgentCount);
        Assert.Equal(
            2,
            snapshot.Agents.Count(agent => agent.TeamId == seed.AlphaTeam.Id
                && persisted.Externalists.Any(externalist => externalist.Id == agent.Id)));

        var externalistIds = persisted.Externalists.Select(agent => agent.Id).ToArray();
        await using (var board = await RenderBoardAsync(snapshot))
        {
            var alpha = Assert.Single(
                BoardTeamGroupBlocks(board.Html),
                block => BoardBlockTeamId(block) == seed.AlphaTeam.Id);
            Assert.Contains(UiText.Team.Capacity(0, 3), BlockText(alpha));
            var rows = BoardAgentIds(alpha);
            Assert.Equal(3, rows.Count);
            Assert.All(externalistIds, id => Assert.Contains(id, rows));
        }

        await using (var office = await OfficeVerificationHost.StartAsync(
                         snapshot,
                         "live",
                         OfficeTestSupport.Now))
        {
            await office.WaitForInitAsync();
            var alpha = Assert.Single(TeamGroupBlocks(office.Html), block => BlockTeamId(block) == seed.AlphaTeam.Id);
            Assert.Contains(OfficeDisplay.TeamCount(0, 3), BlockText(alpha));
            Assert.Equal(3, CountOccurrences(alpha, "data-testid=\"office-desk\""));
            Assert.All(
                externalistIds,
                id => Assert.Contains("data-agent-id=\"" + id + "\"", alpha));
        }

        // Retaining one externalist by its run history must not keep it in the active count.
        var retainedId = persisted.Externalists[0].Id;
        await using (var db = Database.CreateDbContext())
        {
            var task = new TaskItem
            {
                ProjectId = seed.Project.Id,
                RoleId = seed.Role.Id,
                Title = "Retain the externalist",
                Description = "Run history keeps the row after the boost stops.",
                AcceptanceCriteria = "The row is retained.",
                Status = WorkItemStatus.Running,
                Priority = 1,
                CreatedAt = now
            };
            db.TaskItems.Add(task);
            db.Runs.Add(new Run
            {
                TaskId = task.Id,
                AgentInstanceId = retainedId,
                Status = RunStatus.Succeeded,
                StartedAt = now.AddMinutes(-5),
                EndedAt = now
            });
            await db.SaveChangesAsync();
        }

        var stopped = await service.StopAsync(seed.Project.Id, started.Boost.Id);
        Assert.True(stopped.Succeeded, stopped.Error);

        await using (var db = Database.CreateDbContext())
        {
            var boost = await db.TemporaryBoosts.AsNoTracking().SingleAsync(row => row.Id == started.Boost.Id);
            Assert.Equal(seed.AlphaTeam.Id, boost.TeamId);

            var retained = Assert.Single(
                await db.Agents.AsNoTracking()
                    .Where(agent => agent.TemporaryBoostId == boost.Id)
                    .ToListAsync());
            Assert.Equal(retainedId, retained.Id);
            Assert.Equal(boost.TeamId, retained.TeamId);
            Assert.NotNull(retained.TemporaryUntil);
            Assert.True(retained.TemporaryUntil <= clock.GetUtcNow());
        }

        var afterStop = await NewTeamSettings(clock).GetTeamsAsync(seed.Project.Id);
        Assert.True(afterStop.Succeeded, afterStop.Error);
        Assert.Equal(1, afterStop.Teams!.Single(team => team.Id == seed.AlphaTeam.Id).AgentCount);

        var afterSnapshot = await NewDashboard().GetSnapshotAsync(seed.Project.Id);
        Assert.NotNull(afterSnapshot);
        Assert.Equal(1, afterSnapshot!.Teams!.Single(team => team.Id == seed.AlphaTeam.Id).AgentCount);
        Assert.Equal(1, afterSnapshot.Teams!.Single(team => team.Id == seed.AlphaTeam.Id).RetainedAgentCount);
        Assert.DoesNotContain(afterSnapshot.Agents, agent => externalistIds.Contains(agent.Id));
    }

    [Fact]
    public async Task AutoBoost_AssignsTheExternalistsToThePersistedBoostTeam()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var seed = await SeedAsync(now, withReadyTask: true, withPermanentAgents: false);
        var service = NewBoostService(clock, new DapperTaskQueue(Database.CreateFactory(), clock));

        var started = await service.StartAsync(
            seed.Project.Id,
            TemporaryBoostStartRequest.Auto(minutes: 30, ceiling: 2, teamId: seed.AlphaTeam.Id));

        Assert.True(started.Succeeded, started.Error);
        Assert.Equal(seed.AlphaTeam.Id, started.Boost!.TeamId);
        Assert.Equal(1, started.Boost.GrantedAgents);

        var persisted = await ReadBoostWithExternalistsAsync(started.Boost.Id);
        Assert.Equal(seed.AlphaTeam.Id, persisted.Boost.TeamId);
        var externalist = Assert.Single(persisted.Externalists);
        Assert.Equal(seed.AlphaTeam.Id, externalist.TeamId);

        var settings = await NewTeamSettings(clock).GetTeamsAsync(seed.Project.Id);
        Assert.True(settings.Succeeded, settings.Error);
        Assert.Equal(1, settings.Teams!.Single(team => team.Id == seed.AlphaTeam.Id).AgentCount);
    }

    [Fact]
    public async Task Migration_BackfillsAnExistingBoostAndItsExternalistsIntoTheDefaultTeam()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        var projectId = Guid.NewGuid();
        var teamId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        var boostId = Guid.NewGuid();
        var agentId = Guid.NewGuid();

        await using (var db = temp.CreateDbContext())
        {
            var previous = db.Database.GetMigrations()
                .TakeWhile(migration =>
                    !migration.EndsWith("_AddTemporaryBoostTeam", StringComparison.Ordinal))
                .Last();
            await db.GetService<IMigrator>().MigrateAsync(previous);
        }

        await using (var connection = new NpgsqlConnection(temp.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO "Projects" ("Id", "Name", "RepoPath", "DefaultBranch", "BudgetUsd", "CreatedAt")
                VALUES (@project, 'pre-boost-team', '/tmp/migration', 'dev', 25.00, now());

                INSERT INTO "Teams" ("Id", "ProjectId", "Name", "Slug", "Color", "Description", "IsDefault", "ArchivedAt", "CreatedAt", "UpdatedAt")
                VALUES (@team, @project, 'Development', 'development', '#38bdf8', NULL, TRUE, NULL, now(), now());

                INSERT INTO "Roles" ("Id", "Name", "AgentName", "Model", "SystemPrompt", "PermissionsJson")
                VALUES (@role, 'PreBoostRole', 'pre-boost-role', NULL, 'test', '{}');

                INSERT INTO "TemporaryBoosts" ("Id", "ProjectId", "Mode", "Status", "RequestedAgents", "GrantedAgents", "Ceiling", "Roles", "TaskSetTaskIds", "Warning", "CreatedBy", "CreatedAt", "ExpiresAt", "CompletedAt", "StoppedAt", "StatusChangedAt", "LastEvaluatedAt")
                VALUES (@boost, @project, 'Duration', 'Active', 1, 1, NULL, '[]'::jsonb, '[]'::jsonb, NULL, 'human', now(), NULL, NULL, NULL, now(), NULL);

                INSERT INTO "Agents" ("Id", "ProjectId", "RoleId", "TeamId", "DisplayName", "Initials", "Color", "DeskIndex", "State", "CurrentTask", "StateChangedAt", "CostToday", "TemporaryUntil", "TemporaryBoostId")
                VALUES (@agent, @project, @role, NULL, 'Legacy Externalist', 'LE', '#fbbf24', 0, 'Idle', NULL, now(), 0, NULL, @boost);
                """,
                connection);
            command.Parameters.AddWithValue("project", projectId);
            command.Parameters.AddWithValue("team", teamId);
            command.Parameters.AddWithValue("role", roleId);
            command.Parameters.AddWithValue("boost", boostId);
            command.Parameters.AddWithValue("agent", agentId);
            await command.ExecuteNonQueryAsync();
        }

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        }

        await using var verify = temp.CreateDbContext();
        var boost = await verify.TemporaryBoosts.AsNoTracking().SingleAsync(row => row.Id == boostId);
        Assert.Equal(teamId, boost.TeamId);
        var agent = await verify.Agents.AsNoTracking().SingleAsync(row => row.Id == agentId);
        Assert.Equal(boost.TeamId, agent.TeamId);
    }

    private TemporaryBoostService NewBoostService(TimeProvider clock, ITaskQueue? queue = null) =>
        new(
            Database.CreateFactory(),
            new SupervisorSignal(clock),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            clock,
            access: null,
            queue: queue);

    private TeamSettingsService NewTeamSettings(TimeProvider clock) =>
        new(Database.CreateFactory(), clock);

    private DashboardService NewDashboard() =>
        new(
            Database.CreateFactory(),
            new OfflineOpenCodeClient(),
            new SupervisorState(TimeProvider.System));

    private async Task<(TemporaryBoost Boost, IReadOnlyList<AgentInstance> Externalists)>
        ReadBoostWithExternalistsAsync(Guid boostId)
    {
        await using var db = Database.CreateDbContext();
        var boost = await db.TemporaryBoosts.AsNoTracking().SingleAsync(row => row.Id == boostId);
        var externalists = await db.Agents.AsNoTracking()
            .Where(agent => agent.TemporaryBoostId == boostId)
            .OrderBy(agent => agent.DeskIndex)
            .ToListAsync();
        return (boost, externalists);
    }

    private async Task<Seed> SeedAsync(
        DateTimeOffset now,
        bool withReadyTask = false,
        bool withPermanentAgents = true)
    {
        var suffix = Guid.NewGuid().ToString("N");
        await using var db = Database.CreateDbContext();

        var project = new Project
        {
            Name = "boost-team-" + suffix,
            RepoPath = "/tmp/boost-team-" + suffix,
            DefaultBranch = "dev",
            VerifyCommand = "true",
            CreatedAt = now
        };
        var defaultTeam = new Team
        {
            Project = project,
            Name = Team.DefaultName,
            Slug = Team.DefaultSlug,
            Color = Team.DefaultColor,
            IsDefault = true,
            CreatedAt = now.AddDays(-2),
            UpdatedAt = now.AddDays(-2)
        };
        var alphaTeam = new Team
        {
            Project = project,
            Name = "Alpha",
            Slug = "alpha",
            Color = "#f472b6",
            CreatedAt = now.AddDays(-1),
            UpdatedAt = now.AddDays(-1)
        };
        var role = new Role
        {
            Name = "boost-team-role-" + suffix,
            AgentName = "boost-team-" + suffix,
            Model = "fake/fake-model",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        var worker = new WorkerNode
        {
            Name = "boost-team-worker-" + suffix,
            TokenHash = Guid.NewGuid().ToString("N"),
            OpenCodeLaneCapacity = 8,
            LastSeenAt = now,
            CreatedAt = now
        };

        project.DefaultWorkerId = worker.Id;
        db.Projects.Add(project);
        db.Teams.AddRange(defaultTeam, alphaTeam);
        db.Roles.Add(role);
        db.Workers.Add(worker);

        if (withPermanentAgents)
        {
            db.Agents.AddRange(
                new AgentInstance
                {
                    Project = project,
                    Team = defaultTeam,
                    Role = role,
                    DisplayName = "Default " + suffix[..6],
                    Initials = "DF",
                    Color = "#b8f36b",
                    Avatar = AgentAvatars.Default.Id,
                    DeskIndex = 0,
                    State = AgentState.Idle,
                    StateChangedAt = now,
                    WorkerId = worker.Id
                },
                new AgentInstance
                {
                    Project = project,
                    Team = alphaTeam,
                    Role = role,
                    DisplayName = "Alpha " + suffix[..6],
                    Initials = "AL",
                    Color = "#fbbf24",
                    Avatar = AgentAvatars.Default.Id,
                    DeskIndex = 1,
                    State = AgentState.Idle,
                    StateChangedAt = now,
                    WorkerId = worker.Id
                });
        }

        if (withReadyTask)
        {
            db.TaskItems.Add(new TaskItem
            {
                Project = project,
                Role = role,
                Title = "Auto boost team task",
                Description = "Waiting work for the externalist.",
                AcceptanceCriteria = "It is done.",
                Status = WorkItemStatus.Ready,
                Priority = 1,
                CreatedAt = now,
                AvailableAt = now
            });
        }

        await db.SaveChangesAsync();
        return new Seed(project, defaultTeam, alphaTeam, role);
    }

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

    private static IReadOnlyList<Guid> BoardAgentIds(string block) =>
        Regex.Matches(block, "data-testid=\"project-panel-agent\"[^>]*data-agent-id=\"([^\"]+)\"")
            .Select(match => Guid.Parse(match.Groups[1].Value))
            .ToList();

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

    private static string BlockText(string block) => Normalize(StripTags(block));

    private static string StripTags(string value) => Regex.Replace(value, "<[^>]+>", " ");

    private static string Normalize(string value) => Regex.Replace(value, @"\s+", " ").Trim();

    private static int CountOccurrences(string html, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = html.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private sealed record Seed(Project Project, Team DefaultTeam, Team AlphaTeam, Role Role);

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
