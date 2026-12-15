using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// The AddProjectTeams migration must upgrade a real pre-teams database: one default team per
/// existing project, every existing role still shared and every existing agent moved into its own
/// project's default team.
/// </summary>
[Collection(DatabaseCollectionA.Name)]
public sealed class TeamSchemaMigrationTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Migration_OnAPreTeamsDatabase_CreatesOneDefaultTeamPerProjectAndMovesAgentsIntoIt()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        var olderProjectId = Guid.NewGuid();
        var newerProjectId = Guid.NewGuid();
        var sharedRoleId = Guid.NewGuid();
        var firstAgentId = Guid.NewGuid();
        var secondAgentId = Guid.NewGuid();

        await using (var db = temp.CreateDbContext())
        {
            var previous = db.Database.GetMigrations()
                .Single(migration => migration.EndsWith("_AddSupervisorLease", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(previous);
        }

        await using (var connection = new NpgsqlConnection(temp.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO "Projects" ("Id", "Name", "RepoPath", "DefaultBranch", "BudgetUsd", "CreatedAt")
                VALUES (@older, 'pre-teams-older', '/tmp/migration', 'dev', 25.00, now() - interval '2 days'),
                       (@newer, 'pre-teams-newer', '/tmp/migration', 'dev', 10.00, now() - interval '1 day');

                INSERT INTO "Roles" ("Id", "Name", "AgentName", "Model", "SystemPrompt", "PermissionsJson")
                VALUES (@role, 'MigrationRole', 'migration-role', NULL, 'test', '{}');

                INSERT INTO "Agents" ("Id", "ProjectId", "RoleId", "DisplayName", "Initials", "Color", "DeskIndex", "State", "CurrentTask", "StateChangedAt", "CostToday")
                VALUES (@a1, @older, @role, 'Older Agent', 'OA', '#111111', 0, 'Idle', NULL, NULL, 0),
                       (@a2, @newer, @role, 'Newer Agent', 'NA', '#222222', 0, 'Idle', NULL, NULL, 0);
                """,
                connection);
            command.Parameters.AddWithValue("older", olderProjectId);
            command.Parameters.AddWithValue("newer", newerProjectId);
            command.Parameters.AddWithValue("role", sharedRoleId);
            command.Parameters.AddWithValue("a1", firstAgentId);
            command.Parameters.AddWithValue("a2", secondAgentId);
            await command.ExecuteNonQueryAsync();
        }

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        }

        await using var verify = temp.CreateDbContext();
        var teams = await verify.Teams.AsNoTracking().OrderBy(team => team.CreatedAt).ToListAsync();
        Assert.Equal(2, teams.Count);
        Assert.All(teams, team =>
        {
            Assert.True(team.IsDefault);
            Assert.Equal(Team.DefaultName, team.Name);
            Assert.Equal(Team.DefaultSlug, team.Slug);
            Assert.Equal(Team.DefaultColor, team.Color);
            Assert.Null(team.ArchivedAt);
            Assert.Null(team.Description);
        });

        var olderTeam = Assert.Single(teams, team => team.ProjectId == olderProjectId);
        var newerTeam = Assert.Single(teams, team => team.ProjectId == newerProjectId);
        Assert.NotEqual(olderTeam.Id, newerTeam.Id);

        var agents = await verify.Agents.AsNoTracking().ToListAsync();
        Assert.Equal(olderTeam.Id, Assert.Single(agents, agent => agent.Id == firstAgentId).TeamId);
        Assert.Equal(newerTeam.Id, Assert.Single(agents, agent => agent.Id == secondAgentId).TeamId);

        var role = await verify.Roles.AsNoTracking().SingleAsync(row => row.Id == sharedRoleId);
        Assert.Null(role.TeamId);

        // Every agent survives with its identity and placement; only TeamId was added.
        Assert.Equal(
            new[] { "Newer Agent", "Older Agent" },
            agents.OrderBy(agent => agent.DisplayName).Select(agent => agent.DisplayName));
        Assert.All(agents, agent => Assert.Equal(0, agent.DeskIndex));
    }

    [Fact]
    public async Task Migration_ReplacesTheGlobalRoleNameIndexWithScopedIndexes()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
        }

        var teamIndexes = await SchemaCatalog.IndexesAsync(temp.ConnectionString, "Teams");
        Assert.Contains("ux_teams_project_slug", teamIndexes.Keys);
        Assert.Contains("ux_teams_id_project", teamIndexes.Keys);
        Assert.Contains("ix_teams_project_active", teamIndexes.Keys);
        Assert.Contains("ux_teams_project_name_key", teamIndexes.Keys);
        Assert.Contains("ux_teams_project_default", teamIndexes.Keys);
        Assert.Contains("lower", teamIndexes["ux_teams_project_name_key"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WHERE", teamIndexes["ux_teams_project_default"], StringComparison.OrdinalIgnoreCase);

        var roleIndexes = await SchemaCatalog.IndexesAsync(temp.ConnectionString, "Roles");
        Assert.DoesNotContain("IX_Roles_Name", roleIndexes.Keys);
        Assert.Contains("ux_roles_shared_name", roleIndexes.Keys);
        Assert.Contains("ux_roles_team_name", roleIndexes.Keys);
        Assert.Contains("WHERE", roleIndexes["ux_roles_shared_name"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WHERE", roleIndexes["ux_roles_team_name"], StringComparison.OrdinalIgnoreCase);

        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "Agents", "TeamId"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "Roles", "TeamId"));
        Assert.True(await SchemaCatalog.ForeignKeyExistsAsync(temp.ConnectionString, "Agents", "Teams"));
        Assert.True(await SchemaCatalog.ForeignKeyExistsAsync(temp.ConnectionString, "Roles", "Teams"));
    }

    [Fact]
    public async Task DefaultTeamIndex_RejectsASecondDefaultTeamForTheSameProject()
    {
        var project = TestData.NewProject($"second-default-{Guid.NewGuid():N}");
        var firstTeam = new Team
        {
            Project = project,
            Name = Team.DefaultName,
            Slug = Team.DefaultSlug,
            IsDefault = true
        };
        var secondTeam = new Team
        {
            ProjectId = project.Id,
            Name = "Marketing",
            Slug = "marketing",
            IsDefault = true
        };

        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            db.Teams.Add(firstTeam);
            await db.SaveChangesAsync();
        }

        await using var verify = Database.CreateDbContext();
        verify.Teams.Add(secondTeam);
        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => verify.SaveChangesAsync());
        var postgres = Assert.IsType<PostgresException>(exception.InnerException);
        Assert.Equal("ux_teams_project_default", postgres.ConstraintName);

        Assert.Equal(
            1,
            await verify.Teams.CountAsync(team => team.ProjectId == project.Id && team.IsDefault));
    }
}
