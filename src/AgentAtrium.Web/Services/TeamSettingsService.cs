using System.Text.Json;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The read/write boundary for project teams and team-scoped roles. Every write validates,
/// persists, re-reads and returns the re-read state; no caller ever sees an optimistic value.
/// </summary>
public sealed partial class TeamSettingsService(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time,
    SupervisorSignal? signal = null,
    SupervisorEvents? events = null,
    IProjectAccess? access = null)
{
    private const int MaxRoleNameLength = 120;
    private const int MaxRoleAgentNameLength = 120;
    private const int MaxRoleModelLength = 200;
    private const int MaxRolePromptLength = 16_384;
    private const int MaxPermissionsBytes = 4_096;

    private static readonly HashSet<string> PermissionKeys =
        new(StringComparer.Ordinal) { "edit", "shell", "subagent" };

    private static readonly HashSet<string> PermissionValues =
        new(StringComparer.Ordinal) { "allow", "ask", "deny" };

    [GeneratedRegex(@"^#[0-9a-f]{6}$", RegexOptions.CultureInvariant)]
    private static partial Regex ColorPattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex AgentNamePattern();

    /// <summary>Every team of the project plus the roles a given team may assign.</summary>
    public async Task<TeamSettingsResult> GetTeamsAsync(
        Guid projectId,
        Guid? teamId = null,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.Read, cancellationToken: cancellationToken))
        {
            return Failure(TeamErrorCodes.ProjectGone, "The project does not exist or is not visible.");
        }

        return await ReadTeamsAsync(projectId, teamId, cancellationToken: cancellationToken);
    }

    /// <summary>The shared role library plus the given team's own roles.</summary>
    public async Task<TeamSettingsResult> GetRoleOptionsAsync(
        Guid projectId,
        Guid? teamId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.Read, cancellationToken: cancellationToken))
        {
            return Failure(TeamErrorCodes.ProjectGone, "The project does not exist or is not visible.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await ReadTeamsAsync(db, projectId, teamId, cancellationToken: cancellationToken);
    }

    public async Task<TeamSettingsResult> CreateTeamAsync(
        Guid projectId,
        TeamCreateInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(TeamErrorCodes.AdminOnly, "Only an administrator may create a team.");
        }

        var validation = ValidateTeamFields(input.Name, input.Color, input.Description, out var name, out var color, out var description);
        if (validation is not null)
        {
            return validation;
        }

        var now = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken: cancellationToken);
        if (project is null)
        {
            return Failure(TeamErrorCodes.ProjectGone, "The project does not exist.");
        }

        if (project.ArchivedAt is not null)
        {
            return Failure(TeamErrorCodes.ProjectArchived, "The project is archived; teams cannot be changed.");
        }

        var teams = await db.Teams
            .Where(row => row.ProjectId == projectId)
            .ToListAsync(cancellationToken);
        if (teams.Count == 0)
        {
            return Failure(
                TeamErrorCodes.TeamInvariantBroken,
                "The project has no team at all, which is a corrupt read. Nothing was created.");
        }

        if (teams.Any(row => string.Equals(row.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
        {
            return Failure(TeamErrorCodes.TeamNameTaken, $"A team named '{name}' already exists in this project.");
        }

        var slugValidation = ResolveSlug(input.Slug, name, teams, out var slug);
        if (slugValidation is not null)
        {
            return slugValidation;
        }

        var team = new Team
        {
            ProjectId = projectId,
            Name = name,
            Slug = slug,
            Color = color,
            Description = description,
            IsDefault = false,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.Teams.Add(team);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            return Failure(
                TeamErrorCodes.TeamNameTaken,
                "Another team took that name or slug before the save; nothing was created.");
        }

        return await ReloadAsync(projectId, team.Id, teamIdForRoles: team.Id, cancellationToken: cancellationToken);
    }

    public async Task<TeamSettingsResult> UpdateTeamAsync(
        Guid projectId,
        Guid teamId,
        TeamUpdateInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(TeamErrorCodes.AdminOnly, "Only an administrator may edit a team.");
        }

        var validation = ValidateTeamFields(input.Name, input.Color, input.Description, out var name, out var color, out var description);
        if (validation is not null)
        {
            return validation;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken: cancellationToken);
        if (project is null)
        {
            return Failure(TeamErrorCodes.ProjectGone, "The project does not exist.");
        }

        if (project.ArchivedAt is not null)
        {
            return Failure(TeamErrorCodes.ProjectArchived, "The project is archived; teams cannot be changed.");
        }

        var team = await db.Teams.SingleOrDefaultAsync(
            row => row.Id == teamId && row.ProjectId == projectId,
            cancellationToken);
        if (team is null)
        {
            return Failure(TeamErrorCodes.TeamGone, "The team does not exist in this project.");
        }

        if (team.ArchivedAt is not null)
        {
            return Failure(TeamErrorCodes.TeamArchived, "The team is archived; restore it before editing.");
        }

        if (await db.Teams.AnyAsync(
                row => row.ProjectId == projectId &&
                       row.Id != teamId &&
                       row.Name.ToLower().Trim() == name.ToLower(),
                cancellationToken))
        {
            return Failure(TeamErrorCodes.TeamNameTaken, $"A team named '{name}' already exists in this project.");
        }

        team.Name = name;
        team.Color = color;
        team.Description = description;
        team.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);

        return await ReloadAsync(projectId, teamId, teamIdForRoles: teamId, cancellationToken: cancellationToken);
    }

    public async Task<TeamSettingsResult> ArchiveTeamAsync(
        Guid projectId,
        Guid teamId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(TeamErrorCodes.AdminOnly, "Only an administrator may archive a team.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken: cancellationToken);
        if (project is null)
        {
            return Failure(TeamErrorCodes.ProjectGone, "The project does not exist.");
        }

        if (project.ArchivedAt is not null)
        {
            return Failure(TeamErrorCodes.ProjectArchived, "The project is archived; teams cannot be changed.");
        }

        var team = await db.Teams.SingleOrDefaultAsync(
            row => row.Id == teamId && row.ProjectId == projectId,
            cancellationToken);
        if (team is null)
        {
            return Failure(TeamErrorCodes.TeamGone, "The team does not exist in this project.");
        }

        if (team.IsDefault)
        {
            return Failure(TeamErrorCodes.TeamDefault, "The default team cannot be archived.");
        }

        if (team.ArchivedAt is not null)
        {
            return await ReloadAsync(projectId, teamId, teamIdForRoles: teamId, cancellationToken: cancellationToken);
        }

        if (await db.Teams.CountAsync(row => row.ProjectId == projectId && row.ArchivedAt == null, cancellationToken: cancellationToken) <= 1)
        {
            return Failure(TeamErrorCodes.TeamLastActive, "The last active team cannot be archived.");
        }

        team.ArchivedAt = time.GetUtcNow();
        team.UpdatedAt = team.ArchivedAt.Value;
        await db.SaveChangesAsync(cancellationToken);

        return await ReloadAsync(projectId, teamId, teamIdForRoles: teamId, cancellationToken: cancellationToken);
    }

    public async Task<TeamSettingsResult> RestoreTeamAsync(
        Guid projectId,
        Guid teamId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(TeamErrorCodes.AdminOnly, "Only an administrator may restore a team.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken: cancellationToken);
        if (project is null)
        {
            return Failure(TeamErrorCodes.ProjectGone, "The project does not exist.");
        }

        if (project.ArchivedAt is not null)
        {
            return Failure(TeamErrorCodes.ProjectArchived, "The project is archived; teams cannot be changed.");
        }

        var team = await db.Teams.SingleOrDefaultAsync(
            row => row.Id == teamId && row.ProjectId == projectId,
            cancellationToken);
        if (team is null)
        {
            return Failure(TeamErrorCodes.TeamGone, "The team does not exist in this project.");
        }

        if (team.ArchivedAt is not null)
        {
            team.ArchivedAt = null;
            team.UpdatedAt = time.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
        }

        return await ReloadAsync(projectId, teamId, teamIdForRoles: teamId, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Moves a permanent roster agent to another active team of the same project. The role decides
    /// whether the move is legal: a team role may only stay in its own team, and a busy or
    /// temporary agent never moves.
    /// </summary>
    public async Task<TeamSettingsResult> MoveAgentAsync(
        Guid projectId,
        Guid agentId,
        Guid targetTeamId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(TeamErrorCodes.AdminOnly, "Only an administrator may move an agent.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken: cancellationToken);
        if (project is null)
        {
            return Failure(TeamErrorCodes.ProjectGone, "The project does not exist.");
        }

        if (project.ArchivedAt is not null)
        {
            return Failure(TeamErrorCodes.ProjectArchived, "The project is archived; agents cannot move.");
        }

        var agent = await db.Agents
            .Include(row => row.Role)
            .SingleOrDefaultAsync(row => row.Id == agentId && row.ProjectId == projectId, cancellationToken: cancellationToken);
        if (agent is null)
        {
            return Failure(TeamErrorCodes.AgentGone, "The agent does not exist in this project.");
        }

        var team = await db.Teams.SingleOrDefaultAsync(
            row => row.Id == targetTeamId && row.ProjectId == projectId,
            cancellationToken);
        if (team is null)
        {
            return Failure(TeamErrorCodes.TeamGone, "The target team does not exist in this project.");
        }

        if (team.ArchivedAt is not null)
        {
            return Failure(TeamErrorCodes.TeamArchived, "The target team is archived; agents cannot move into it.");
        }

        if (agent.TemporaryBoostId is not null || agent.TemporaryUntil is not null)
        {
            return Failure(TeamErrorCodes.AgentBusy, "A temporary agent belongs to its boost and cannot be moved.");
        }

        if (agent.Role.TeamId is { } roleTeamId && roleTeamId != targetTeamId)
        {
            return Failure(
                TeamErrorCodes.AgentTeamMismatch,
                $"The agent's role belongs to another team; change the role before moving the agent.");
        }

        if (agent.TeamId == targetTeamId)
        {
            return await ReloadAsync(projectId, teamId: targetTeamId, teamIdForRoles: targetTeamId, cancellationToken: cancellationToken);
        }

        if (await IsAgentBusyAsync(db, agentId, cancellationToken: cancellationToken))
        {
            return Failure(TeamErrorCodes.AgentBusy, "The agent is running or reserved for a task and cannot move.");
        }

        agent.TeamId = targetTeamId;
        await db.SaveChangesAsync(cancellationToken);

        return await ReloadAsync(projectId, teamId: targetTeamId, teamIdForRoles: targetTeamId, cancellationToken: cancellationToken);
    }

    public async Task<TeamSettingsResult> CreateTeamRoleAsync(
        Guid projectId,
        Guid teamId,
        TeamRoleInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(TeamErrorCodes.AdminOnly, "Only an administrator may create a role.");
        }

        var validation = ValidateRoleFields(input, out var name, out var agentName, out var model, out var prompt, out var permissions);
        if (validation is not null)
        {
            return validation;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var team = await LoadActiveTeamAsync(db, projectId, teamId, cancellationToken: cancellationToken);
        if (team.Error is not null)
        {
            return team.Error;
        }

        if (await db.Roles.AnyAsync(
                row => row.TeamId == teamId && row.Name.ToLower().Trim() == name.ToLower(),
                cancellationToken))
        {
            return Failure(TeamErrorCodes.RoleNameTaken, $"This team already has a role named '{name}'.");
        }

        var role = new Role
        {
            Name = name,
            AgentName = agentName,
            Model = model,
            SystemPrompt = prompt,
            PermissionsJson = permissions,
            TeamId = teamId
        };
        db.Roles.Add(role);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            return Failure(TeamErrorCodes.RoleNameTaken, "Another role took that name before the save; nothing was created.");
        }

        return await ReloadAsync(projectId, teamId: teamId, teamIdForRoles: teamId, roleId: role.Id, cancellationToken: cancellationToken);
    }

    public async Task<TeamSettingsResult> UpdateTeamRoleAsync(
        Guid projectId,
        Guid roleId,
        TeamRoleInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(TeamErrorCodes.AdminOnly, "Only an administrator may edit a role.");
        }

        var validation = ValidateRoleFields(input, out var name, out var agentName, out var model, out var prompt, out var permissions);
        if (validation is not null)
        {
            return validation;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var role = await db.Roles.SingleOrDefaultAsync(row => row.Id == roleId, cancellationToken: cancellationToken);
        if (role is null)
        {
            return Failure(TeamErrorCodes.RoleGone, "The role does not exist.");
        }

        if (role.TeamId is not { } teamId)
        {
            return Failure(TeamErrorCodes.RoleScopeImmutable, "A shared role cannot be edited as a team role.");
        }

        var team = await LoadActiveTeamAsync(db, projectId, teamId, cancellationToken: cancellationToken);
        if (team.Error is not null)
        {
            return team.Error;
        }

        if (await db.Roles.AnyAsync(
                row => row.TeamId == teamId &&
                       row.Id != roleId &&
                       row.Name.ToLower().Trim() == name.ToLower(),
                cancellationToken))
        {
            return Failure(TeamErrorCodes.RoleNameTaken, $"This team already has a role named '{name}'.");
        }

        role.Name = name;
        role.AgentName = agentName;
        role.Model = model;
        role.SystemPrompt = prompt;
        role.PermissionsJson = permissions;
        await db.SaveChangesAsync(cancellationToken);

        return await ReloadAsync(projectId, teamId: teamId, teamIdForRoles: teamId, roleId: roleId, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Deletes a team role only when no agent staffs it and no task of it has run history or is
    /// still non-terminal. Terminal tasks survive through the existing <c>ON DELETE SET NULL</c>
    /// behavior and lose only their role reference.
    /// </summary>
    public async Task<TeamSettingsResult> DeleteTeamRoleAsync(
        Guid projectId,
        Guid roleId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(TeamErrorCodes.AdminOnly, "Only an administrator may delete a role.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var role = await db.Roles.SingleOrDefaultAsync(row => row.Id == roleId, cancellationToken: cancellationToken);
        if (role is null)
        {
            return Failure(TeamErrorCodes.RoleGone, "The role does not exist.");
        }

        if (role.TeamId is not { } teamId)
        {
            return Failure(TeamErrorCodes.RoleScopeImmutable, "A shared role cannot be deleted as a team role.");
        }

        var team = await LoadActiveTeamAsync(db, projectId, teamId, cancellationToken: cancellationToken);
        if (team.Error is not null)
        {
            return team.Error;
        }

        if (await db.Agents.AnyAsync(row => row.RoleId == roleId, cancellationToken: cancellationToken))
        {
            return Failure(TeamErrorCodes.RoleInUseAgents, $"The role '{role.Name}' is staffed and cannot be deleted.");
        }

        if (await db.TaskItems.AnyAsync(
                row => row.RoleId == roleId && row.Runs.Any(),
                cancellationToken))
        {
            return Failure(TeamErrorCodes.RoleInUseRuns, $"The role '{role.Name}' has run history and cannot be deleted.");
        }

        if (await db.TaskItems.AnyAsync(
                row => row.RoleId == roleId &&
                       (row.Status == WorkItemStatus.Backlog ||
                        row.Status == WorkItemStatus.Ready ||
                        row.Status == WorkItemStatus.Running ||
                        row.Status == WorkItemStatus.Review ||
                        row.Status == WorkItemStatus.Blocked),
                cancellationToken))
        {
            return Failure(TeamErrorCodes.RoleInUseTasks, $"The role '{role.Name}' still owns unfinished tasks and cannot be deleted.");
        }

        db.Roles.Remove(role);
        await db.SaveChangesAsync(cancellationToken);

        return await ReloadAsync(projectId, teamId: teamId, teamIdForRoles: teamId, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Deletes an empty team. The default team may only go when another active team exists and the
    /// oldest remaining active team becomes the new default in the same transaction. The caller
    /// must type the exact team name.
    /// </summary>
    public async Task<TeamSettingsResult> DeleteTeamAsync(
        Guid projectId,
        Guid teamId,
        string? confirmation,
        CancellationToken cancellationToken = default)
    {
        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(TeamErrorCodes.AdminOnly, "Only an administrator may delete a team.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken: cancellationToken);
        if (project is null)
        {
            return Failure(TeamErrorCodes.ProjectGone, "The project does not exist.");
        }

        if (project.ArchivedAt is not null)
        {
            return Failure(TeamErrorCodes.ProjectArchived, "The project is archived; teams cannot be changed.");
        }

        var team = await db.Teams.SingleOrDefaultAsync(
            row => row.Id == teamId && row.ProjectId == projectId,
            cancellationToken);
        if (team is null)
        {
            return Failure(TeamErrorCodes.TeamGone, "The team does not exist in this project.");
        }

        if (!string.Equals(confirmation?.Trim(), team.Name, StringComparison.Ordinal))
        {
            return Failure(TeamErrorCodes.TeamNameMismatch, "The typed name does not match the team name. Nothing was deleted.");
        }

        var agentCount = await db.Agents.CountAsync(row => row.TeamId == teamId, cancellationToken: cancellationToken);
        var roleCount = await db.Roles.CountAsync(row => row.TeamId == teamId, cancellationToken: cancellationToken);
        if (agentCount > 0 || roleCount > 0)
        {
            return new TeamSettingsResult(
                false,
                TeamErrorCodes.TeamInUse,
                $"The team still has {agentCount} agent(s) and {roleCount} team role(s). Nothing was deleted.",
                BlockingAgentCount: agentCount,
                BlockingRoleCount: roleCount);
        }

        if (team.IsDefault &&
            await db.Teams.CountAsync(
                row => row.ProjectId == projectId && row.ArchivedAt == null,
                cancellationToken) <= 1)
        {
            return Failure(TeamErrorCodes.TeamLastActive, "The last active team cannot be deleted.");
        }

        var replacement = team.IsDefault
            ? await db.Teams
                .Where(row => row.ProjectId == projectId &&
                              row.Id != teamId &&
                              row.ArchivedAt == null)
                .OrderBy(row => row.CreatedAt)
                .ThenBy(row => row.Id)
                .FirstOrDefaultAsync(cancellationToken)
            : null;

        if (team.IsDefault && replacement is null)
        {
            return Failure(TeamErrorCodes.TeamLastActive, "The last active team cannot be deleted.");
        }

        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            if (team.IsDefault)
            {
                // Clear the old default before the replacement claims the partial unique index.
                team.IsDefault = false;
                await db.SaveChangesAsync(cancellationToken);
            }

            db.Teams.Remove(team);
            await db.SaveChangesAsync(cancellationToken);

            if (replacement is not null)
            {
                replacement.IsDefault = true;
                replacement.UpdatedAt = time.GetUtcNow();
                await db.SaveChangesAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        });

        return await ReloadAsync(projectId, cancellationToken: cancellationToken);
    }

    private async Task<(Team? Team, TeamSettingsResult? Error)> LoadActiveTeamAsync(
        AtriumDbContext db,
        Guid projectId,
        Guid teamId,
        CancellationToken cancellationToken)
    {
        var project = await db.Projects.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken: cancellationToken);
        if (project is null)
        {
            return (null, Failure(TeamErrorCodes.ProjectGone, "The project does not exist."));
        }

        if (project.ArchivedAt is not null)
        {
            return (null, Failure(TeamErrorCodes.ProjectArchived, "The project is archived; roles cannot be changed."));
        }

        var team = await db.Teams.SingleOrDefaultAsync(
            row => row.Id == teamId && row.ProjectId == projectId,
            cancellationToken);
        if (team is null)
        {
            return (null, Failure(TeamErrorCodes.TeamGone, "The team does not exist in this project."));
        }

        if (team.ArchivedAt is not null)
        {
            return (null, Failure(TeamErrorCodes.TeamArchived, "The team is archived; restore it before changing roles."));
        }

        return (team, null);
    }

    private static async Task<bool> IsAgentBusyAsync(
        AtriumDbContext db,
        Guid agentId,
        CancellationToken cancellationToken)
    {
        if (await db.TaskItems.AnyAsync(
                row => row.ClaimedAgentId == agentId && row.Status == WorkItemStatus.Running,
                cancellationToken))
        {
            return true;
        }

        return await db.Runs.AnyAsync(
            row => row.AgentInstanceId == agentId &&
                   (row.Status == RunStatus.Starting ||
                    row.Status == RunStatus.Running ||
                    row.Status == RunStatus.WaitingForApproval),
            cancellationToken);
    }

    private async Task<TeamSettingsResult> ReloadAsync(
        Guid projectId,
        Guid? teamId = null,
        Guid? teamIdForRoles = null,
        Guid? roleId = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var result = await ReadTeamsAsync(db, projectId, teamIdForRoles, cancellationToken: cancellationToken);
        if (!result.Succeeded)
        {
            return result;
        }

        signal?.Signal();
        events?.NotifyChanged();
        return result with { TeamId = teamId, RoleId = roleId };
    }

    private async Task<TeamSettingsResult> ReadTeamsAsync(
        Guid projectId,
        Guid? teamId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await ReadTeamsAsync(db, projectId, teamId, cancellationToken: cancellationToken);
    }

    private async Task<TeamSettingsResult> ReadTeamsAsync(
        AtriumDbContext db,
        Guid projectId,
        Guid? teamId,
        CancellationToken cancellationToken)
    {
        var projectExists = await db.Projects.AsNoTracking()
            .AnyAsync(row => row.Id == projectId, cancellationToken: cancellationToken);
        if (!projectExists)
        {
            return Failure(TeamErrorCodes.ProjectGone, "The project does not exist.");
        }

        var teams = await db.Teams.AsNoTracking()
            .Where(row => row.ProjectId == projectId)
            .ToListAsync(cancellationToken);
        if (teams.Count == 0)
        {
            return Failure(
                TeamErrorCodes.TeamInvariantBroken,
                "The project has no team at all, which is a corrupt read.");
        }

        var teamsById = teams.ToDictionary(team => team.Id);
        var now = time.GetUtcNow();
        // The active roster predicate shared with the dashboard: a permanent agent plus a live
        // temporary externalist whose owning boost is still active. A retained externalist (expired
        // boundary or inactive boost) is history, and never inflates the team capacity badge.
        var agentCounts = await db.Agents.AsNoTracking()
            .Where(row => row.ProjectId == projectId
                && row.TeamId != null
                && (row.TemporaryUntil == null || row.TemporaryUntil > now)
                && (row.TemporaryBoostId == null
                    || row.TemporaryBoost!.Status == TemporaryBoostStatus.Active))
            .GroupBy(row => row.TeamId!.Value)
            .Select(group => new { TeamId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.TeamId, row => row.Count, cancellationToken: cancellationToken);

        var teamRoles = await db.Roles.AsNoTracking()
            .Where(row => row.TeamId != null && row.Team!.ProjectId == projectId)
            .Select(row => new { row.Id, row.Name, row.AgentName, row.Model, row.TeamId })
            .ToListAsync(cancellationToken);
        var roleCounts = teamRoles
            .GroupBy(role => role.TeamId!.Value)
            .ToDictionary(group => group.Key, group => group.Count());

        // A team task is a task whose role is a team role of that team. Tasks of shared roles stay
        // project-wide and are not attributed to one team.
        var roleTeams = teamRoles.ToDictionary(role => role.Id, role => role.TeamId!.Value);
        var openTasks = await db.TaskItems.AsNoTracking()
            .Where(row => row.ProjectId == projectId &&
                          row.RoleId != null &&
                          row.Status != WorkItemStatus.Done &&
                          row.Status != WorkItemStatus.Cancelled)
            .Select(row => row.RoleId!.Value)
            .ToListAsync(cancellationToken);
        var taskCounts = new Dictionary<Guid, int>();
        foreach (var roleId in openTasks)
        {
            if (roleTeams.TryGetValue(roleId, out var teamOfRole))
            {
                taskCounts[teamOfRole] = taskCounts.GetValueOrDefault(teamOfRole) + 1;
            }
        }

        var orderedTeams = teams
            .OrderByDescending(team => team.IsDefault)
            .ThenBy(team => team.ArchivedAt is not null)
            .ThenBy(team => team.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(team => team.Id)
            .Select(team => new TeamSettingsView(
                team.Id,
                team.ProjectId,
                team.Name,
                team.Slug,
                team.Color,
                team.Description,
                team.IsDefault,
                team.ArchivedAt is not null,
                agentCounts.GetValueOrDefault(team.Id),
                roleCounts.GetValueOrDefault(team.Id),
                taskCounts.GetValueOrDefault(team.Id),
                team.CreatedAt))
            .ToArray();

        IReadOnlyList<TeamRoleOption>? roleOptions = null;
        if (teamId is { } scopeTeamId)
        {
            if (!teamsById.ContainsKey(scopeTeamId))
            {
                return Failure(TeamErrorCodes.TeamGone, "The team does not exist in this project.");
            }

            var sharedRoles = await db.Roles.AsNoTracking()
                .Where(row => row.TeamId == null)
                .OrderBy(row => row.Name)
                .ToListAsync(cancellationToken);

            roleOptions = sharedRoles
                .Select(role => new TeamRoleOption(role.Id, role.Name, role.AgentName, role.Model, null, null))
                .Concat(teamRoles
                    .Where(role => role.TeamId == scopeTeamId)
                    .OrderBy(role => role.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(role => new TeamRoleOption(
                        role.Id,
                        role.Name,
                        role.AgentName,
                        role.Model,
                        role.TeamId,
                        teamsById[scopeTeamId].Name)))
                .ToArray();
        }

        return TeamSettingsResult.Ok(orderedTeams, roleOptions);
    }

    private static TeamSettingsResult? ValidateTeamFields(
        string? rawName,
        string? rawColor,
        string? rawDescription,
        out string name,
        out string color,
        out string? description)
    {
        name = rawName?.Trim() ?? string.Empty;
        color = rawColor?.Trim() ?? string.Empty;
        description = string.IsNullOrWhiteSpace(rawDescription) ? null : rawDescription.Trim();

        if (name.Length == 0)
        {
            return Failure(TeamErrorCodes.TeamNameRequired, "A team name is required.");
        }

        if (name.Length > Team.MaxNameLength)
        {
            return Failure(TeamErrorCodes.TeamNameTooLong, $"A team name must be at most {Team.MaxNameLength} characters.");
        }

        if (!TeamNaming.IsValidName(name))
        {
            return Failure(
                TeamErrorCodes.TeamNameInvalid,
                "A team name may contain letters, digits, spaces and . , ' & + / - only.");
        }

        if (!ColorPattern().IsMatch(color))
        {
            return Failure(TeamErrorCodes.TeamColorInvalid, "A team colour must be a lower-case #rrggbb value.");
        }

        if (description is not null && description.Length > Team.MaxDescriptionLength)
        {
            return Failure(
                TeamErrorCodes.TeamDescriptionTooLong,
                $"A team description must be at most {Team.MaxDescriptionLength} characters.");
        }

        return null;
    }

    private static TeamSettingsResult? ResolveSlug(
        string? rawSlug,
        string name,
        IReadOnlyList<Team> existingTeams,
        out string slug)
    {
        slug = string.Empty;
        var provided = rawSlug?.Trim();
        var candidate = string.IsNullOrEmpty(provided)
            ? TeamNaming.DeriveSlug(name)
            : provided;

        if (!string.IsNullOrEmpty(provided) && TeamNaming.ReservedSlugs.Contains(candidate))
        {
            return Failure(TeamErrorCodes.TeamSlugReserved, $"The slug '{candidate}' is reserved.");
        }

        if (!TeamNaming.IsValidSlug(candidate))
        {
            return Failure(
                TeamErrorCodes.TeamSlugInvalid,
                "A team slug must be lower-case letters, digits and single hyphens, at most 60 characters.");
        }

        var used = existingTeams
            .Select(team => team.Slug)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (used.Contains(candidate))
        {
            if (!string.IsNullOrEmpty(provided))
            {
                return Failure(TeamErrorCodes.TeamSlugTaken, $"The slug '{candidate}' is already used in this project.");
            }

            var suffix = 2;
            var suffixed = TeamNaming.WithSuffix(candidate, suffix);
            while (used.Contains(suffixed))
            {
                suffix++;
                suffixed = TeamNaming.WithSuffix(candidate, suffix);
            }

            candidate = suffixed;
        }

        slug = candidate;
        return null;
    }

    private static TeamSettingsResult? ValidateRoleFields(
        TeamRoleInput input,
        out string name,
        out string agentName,
        out string? model,
        out string prompt,
        out string permissions)
    {
        name = input.Name?.Trim() ?? string.Empty;
        agentName = input.AgentName?.Trim() ?? string.Empty;
        var rawModel = input.Model?.Trim() ?? string.Empty;
        model = rawModel.Length == 0 ? null : rawModel;
        prompt = input.SystemPrompt?.Trim() ?? string.Empty;
        permissions = input.PermissionsJson?.Trim() ?? string.Empty;

        if (name.Length == 0)
        {
            return Failure(TeamErrorCodes.RoleNameRequired, "A role name is required.");
        }

        if (name.Length > MaxRoleNameLength)
        {
            return Failure(TeamErrorCodes.RoleNameTooLong, $"A role name must be at most {MaxRoleNameLength} characters.");
        }

        if (name.Any(char.IsControl))
        {
            return Failure(TeamErrorCodes.RoleNameInvalid, "A role name must not contain control characters.");
        }

        if (agentName.Length is 0 or > MaxRoleAgentNameLength || !AgentNamePattern().IsMatch(agentName))
        {
            return Failure(TeamErrorCodes.RoleAgentNameInvalid, "The OpenCode agent name is invalid.");
        }

        if (model is not null &&
            (model.Length > MaxRoleModelLength || !OpenCodeModelRefParser.TryParse(model, out _, out _)))
        {
            return Failure(TeamErrorCodes.RoleModelInvalid, "The role model must be provider/model with an optional #variant.");
        }

        if (prompt.Length == 0)
        {
            return Failure(TeamErrorCodes.RolePromptRequired, "A system prompt is required.");
        }

        if (prompt.Length > MaxRolePromptLength)
        {
            return Failure(TeamErrorCodes.RolePromptTooLong, $"A system prompt must be at most {MaxRolePromptLength} characters.");
        }

        if (!IsValidPermissions(permissions))
        {
            return Failure(
                TeamErrorCodes.RolePermissionsInvalid,
                "Permissions must be a JSON object with optional edit, shell and subagent keys set to allow, ask or deny.");
        }

        return null;
    }

    private static bool IsValidPermissions(string json)
    {
        if (json.Length == 0)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!PermissionKeys.Contains(property.Name) || !seen.Add(property.Name))
                {
                    return false;
                }

                if (property.Value.ValueKind != JsonValueKind.String ||
                    !PermissionValues.Contains(property.Value.GetString() ?? string.Empty))
                {
                    return false;
                }
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(document.RootElement);
            return bytes.Length is >= 2 and <= MaxPermissionsBytes;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static TeamSettingsResult Failure(string code, string message) =>
        new(false, code, message);
}
