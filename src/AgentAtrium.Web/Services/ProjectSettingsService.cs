using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Reads and writes the project configuration and its agent roster. Everything is persisted in
/// PostgreSQL; no role, model or agent name is compiled into the application or the deployment.
/// </summary>
public sealed class ProjectSettingsService(
    IDbContextFactory<AtriumDbContext> factory,
    SupervisorSignal signal,
    SupervisorEvents events,
    IOptions<SupervisorOptions> supervisorOptions,
    TimeProvider time)
{
    private const int MaxNameLength = 160;
    private const int MaxRepoPathLength = 1024;
    private const int MaxBranchLength = 120;
    private const int MaxCommandLength = 2048;
    private const int MaxWorktreeRootLength = 1024;
    private const int MaxReviewerRoleLength = 120;
    private const int MaxAgentNameLength = 120;
    private const int MaxInitialsLength = 8;
    private const int MaxColorLength = 16;
    private const int MaxAvatarLength = 32;
    private const int MaxModelLength = 200;

    public async Task<ProjectSettingsView?> GetAsync(
        Guid? projectId = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await LoadProjectAsync(db, projectId, cancellationToken);
        return project is null
            ? null
            : await BuildViewAsync(db, project, supervisorOptions.Value.ReviewerRoleName, cancellationToken);

    }

    public async Task<ProjectSettingsResult> UpdateProjectAsync(
        Guid projectId,
        ProjectSettingsUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        var name = Clean(update.Name);
        var repoPath = Clean(update.RepoPath);
        var branch = Clean(update.DefaultBranch);
        var reviewerRole = Clean(update.ReviewerRoleName);

        if (name.Length == 0 || name.Length > MaxNameLength)
        {
            return Failure($"Project name is required and must be at most {MaxNameLength} characters.");
        }

        if (repoPath.Length == 0 || repoPath.Length > MaxRepoPathLength)
        {
            return Failure($"Repository path is required and must be at most {MaxRepoPathLength} characters.");
        }

        if (branch.Length == 0 || branch.Length > MaxBranchLength)
        {
            return Failure($"Default branch is required and must be at most {MaxBranchLength} characters.");
        }

        if (Clean(update.SetupCommand).Length > MaxCommandLength ||
            Clean(update.VerifyCommand).Length > MaxCommandLength)
        {
            return Failure($"A command must be at most {MaxCommandLength} characters.");
        }

        if (Clean(update.WorktreeRoot).Length > MaxWorktreeRootLength)
        {
            return Failure($"Worktree root must be at most {MaxWorktreeRootLength} characters.");
        }

        if (update.BudgetUsd < 0 || update.DailyBudgetUsd < 0)
        {
            return Failure("Budgets must not be negative.");
        }

        if (reviewerRole.Length == 0)
        {
            reviewerRole = supervisorOptions.Value.ReviewerRoleName;
        }

        if (reviewerRole.Length == 0 || reviewerRole.Length > MaxReviewerRoleLength)
        {
            return Failure("A reviewer role is required.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken);
        if (project is null)
        {
            return Failure("The project no longer exists.");
        }

        if (await db.Projects.AnyAsync(
                row => row.Id != projectId && row.Name == name,
                cancellationToken))
        {
            return Failure($"Another project is already named '{name}'.");
        }

        var reviewer = await db.Roles
            .AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.Name.ToLower() == reviewerRole.ToLower(),
                cancellationToken);
        if (reviewer is null)
        {
            return Failure($"Reviewer role '{reviewerRole}' does not exist.");
        }

        if (string.IsNullOrWhiteSpace(reviewer.AgentName))
        {
            return Failure($"Reviewer role '{reviewerRole}' has no OpenCode agent name.");
        }

        if (update.DefaultWorkerId is { } defaultWorkerId)
        {
            var worker = await db.Workers
                .AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == defaultWorkerId, cancellationToken);
            if (worker is null || worker.RevokedAt is not null)
            {
                return Failure("The selected default worker does not exist or is revoked.");
            }
        }

        project.Name = name;
        project.RepoPath = repoPath;
        project.DefaultBranch = branch;
        project.SetupCommand = NullIfEmpty(update.SetupCommand);
        project.VerifyCommand = NullIfEmpty(update.VerifyCommand);
        project.WorktreeRoot = NullIfEmpty(update.WorktreeRoot);
        project.BudgetUsd = update.BudgetUsd;
        project.DailyBudgetUsd = update.DailyBudgetUsd;
        project.ReviewMode = update.ReviewMode;
        project.ReviewerRoleName = reviewerRole;
        project.DefaultWorkerId = update.DefaultWorkerId;

        await db.SaveChangesAsync(cancellationToken);
        return await ReloadAsync(projectId, cancellationToken);
    }

    public async Task<ProjectSettingsResult> AddAgentAsync(
        Guid projectId,
        AgentSettingsInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken);
        if (project is null)
        {
            return Failure("The project no longer exists.");
        }

        var validation = await ValidateAgentAsync(db, projectId, input, excludeAgentId: null, cancellationToken);
        if (validation is not null)
        {
            return Failure(validation);
        }

        db.Agents.Add(new AgentInstance
        {
            ProjectId = projectId,
            RoleId = input.RoleId,
            DisplayName = Clean(input.DisplayName),
            Initials = Clean(input.Initials).ToUpperInvariant(),
            Color = Clean(input.Color),
            Avatar = AgentAvatars.Resolve(input.Avatar).Id,
            DeskIndex = input.DeskIndex,
            Model = NullIfEmpty(input.Model),
            WorkerId = input.WorkerId,
            State = AgentState.Idle,
            StateChangedAt = time.GetUtcNow(),
            CostToday = 0m
        });

        await db.SaveChangesAsync(cancellationToken);
        return await ReloadAsync(projectId, cancellationToken);
    }

    /// <summary>
    /// Hires one agent through the game-like flow. The human chooses the role, a unique name, a
    /// look and an optional model; the service derives the initials, accent colour and the next
    /// free desk. The hire is persisted before the supervisor is signalled, so the next pool pass
    /// sees the extra agent and the role's capacity grows immediately.
    /// </summary>
    public async Task<ProjectSettingsResult> HireAgentAsync(
        Guid projectId,
        HireAgentInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken);
        if (project is null)
        {
            return Failure("The project no longer exists.");
        }

        var role = await db.Roles
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == input.RoleId, cancellationToken);
        if (role is null)
        {
            return Failure("Choose an existing role for the new agent.");
        }

        if (string.IsNullOrWhiteSpace(role.AgentName))
        {
            return Failure($"Role '{role.Name}' has no OpenCode agent name. Set one in the role library first.");
        }

        var name = Clean(input.DisplayName);
        if (name.Length == 0 || name.Length > MaxAgentNameLength)
        {
            return Failure($"Agent name is required and must be at most {MaxAgentNameLength} characters.");
        }

        if (await db.Agents.AnyAsync(
                row => row.ProjectId == projectId &&
                       row.DisplayName.ToLower() == name.ToLower(),
                cancellationToken))
        {
            return Failure($"The roster already has an agent named '{name}'. Pick another name.");
        }

        if (!AgentAvatars.IsValid(input.Avatar))
        {
            return Failure("Choose one of the available agent looks.");
        }

        var model = Clean(input.Model);
        if (model.Length > MaxModelLength ||
            (model.Length > 0 && !OpenCodeModelRefParser.TryParse(model, out _, out _)))
        {
            return Failure("The agent model must be a valid OpenCode model reference, or empty to use the role model.");
        }

        var avatar = AgentAvatars.Resolve(input.Avatar);
        var deskIndex = await NextFreeDeskAsync(db, projectId, cancellationToken);

        db.Agents.Add(new AgentInstance
        {
            ProjectId = projectId,
            RoleId = role.Id,
            DisplayName = name,
            Initials = DeriveInitials(name),
            Color = avatar.Color,
            Avatar = avatar.Id,
            DeskIndex = deskIndex,
            Model = NullIfEmpty(model),
            State = AgentState.Idle,
            StateChangedAt = time.GetUtcNow(),
            CostToday = 0m
        });

        await db.SaveChangesAsync(cancellationToken);
        return await ReloadAsync(projectId, cancellationToken);
    }

    public async Task<ProjectSettingsResult> UpdateAgentAsync(
        Guid projectId,
        Guid agentId,
        AgentSettingsInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var agent = await db.Agents.SingleOrDefaultAsync(
            row => row.Id == agentId && row.ProjectId == projectId,
            cancellationToken);
        if (agent is null)
        {
            return Failure("The agent no longer exists in this project.");
        }

        var validation = await ValidateAgentAsync(db, projectId, input, excludeAgentId: agentId, cancellationToken);
        if (validation is not null)
        {
            return Failure(validation);
        }

        agent.RoleId = input.RoleId;
        agent.DisplayName = Clean(input.DisplayName);
        agent.Initials = Clean(input.Initials).ToUpperInvariant();
        agent.Color = Clean(input.Color);
        agent.Avatar = AgentAvatars.Resolve(input.Avatar).Id;
        agent.DeskIndex = input.DeskIndex;
        agent.Model = NullIfEmpty(input.Model);
        agent.WorkerId = input.WorkerId;

        await db.SaveChangesAsync(cancellationToken);
        return await ReloadAsync(projectId, cancellationToken);
    }

    public async Task<ProjectSettingsResult> RemoveAgentAsync(
        Guid projectId,
        Guid agentId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var agent = await db.Agents.SingleOrDefaultAsync(
            row => row.Id == agentId && row.ProjectId == projectId,
            cancellationToken);
        if (agent is null)
        {
            return Failure("The agent no longer exists in this project.");
        }

        if (await db.Runs.AnyAsync(row => row.AgentInstanceId == agentId, cancellationToken))
        {
            return Failure("This agent has run history and cannot be deleted. Rename it or leave it idle.");
        }

        if (await db.Agents.CountAsync(row => row.ProjectId == projectId, cancellationToken) <= 1)
        {
            return Failure("A project needs at least one agent.");
        }

        db.Agents.Remove(agent);
        await db.SaveChangesAsync(cancellationToken);
        return await ReloadAsync(projectId, cancellationToken);
    }

    public async Task<ProjectSettingsResult> UpdateRoleAsync(
        Guid projectId,
        Guid roleId,
        RoleSettingsInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        var agentName = Clean(input.AgentName);
        var model = Clean(input.Model);
        var prompt = Clean(input.SystemPrompt);
        var permissions = Clean(input.PermissionsJson);

        if (agentName.Length == 0 || agentName.Length > MaxAgentNameLength)
        {
            return Failure($"Agent name is required and must be at most {MaxAgentNameLength} characters.");
        }

        if (model.Length > MaxModelLength ||
            (model.Length > 0 && !OpenCodeModelRefParser.TryParse(model, out _, out _)))
        {
            return Failure("The role model must be a valid OpenCode model reference, for example provider/model.");
        }

        if (prompt.Length == 0)
        {
            return Failure("The role system prompt is required.");
        }

        if (!IsJsonObject(permissions))
        {
            return Failure("Role permissions must be a JSON object, for example {\"edit\":\"deny\"}.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var role = await db.Roles.SingleOrDefaultAsync(row => row.Id == roleId, cancellationToken);
        if (role is null)
        {
            return Failure("The role no longer exists.");
        }

        role.AgentName = agentName;
        role.Model = NullIfEmpty(model);
        role.SystemPrompt = prompt;
        role.PermissionsJson = permissions;
        await db.SaveChangesAsync(cancellationToken);

        return await ReloadAsync(projectId, cancellationToken);
    }

    private async Task<string?> ValidateAgentAsync(
        AtriumDbContext db,
        Guid projectId,
        AgentSettingsInput input,
        Guid? excludeAgentId,
        CancellationToken cancellationToken)
    {
        var role = await db.Roles
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == input.RoleId, cancellationToken);
        if (role is null)
        {
            return "Choose an existing role for the agent.";
        }

        if (string.IsNullOrWhiteSpace(role.AgentName))
        {
            return $"Role '{role.Name}' has no OpenCode agent name. Set one in the role library first.";
        }

        var name = Clean(input.DisplayName);
        if (name.Length == 0 || name.Length > MaxAgentNameLength)
        {
            return $"Agent display name is required and must be at most {MaxAgentNameLength} characters.";
        }

        var initials = Clean(input.Initials);
        if (initials.Length == 0 || initials.Length > MaxInitialsLength)
        {
            return $"Agent initials are required and must be at most {MaxInitialsLength} characters.";
        }

        var color = Clean(input.Color);
        if (color.Length == 0 || color.Length > MaxColorLength)
        {
            return $"Agent colour is required and must be at most {MaxColorLength} characters.";
        }

        var avatar = Clean(input.Avatar);
        if (avatar.Length == 0 || avatar.Length > MaxAvatarLength || !AgentAvatars.IsValid(avatar))
        {
            return "Choose one of the available agent looks.";
        }

        if (await db.Agents.AnyAsync(
                row => row.ProjectId == projectId &&
                       row.DisplayName.ToLower() == name.ToLower() &&
                       (!excludeAgentId.HasValue || row.Id != excludeAgentId.Value),
                cancellationToken))
        {
            return $"The roster already has an agent named '{name}'. Pick another name.";
        }

        if (input.DeskIndex < 0)
        {
            return "Desk index must not be negative.";
        }

        if (await db.Agents.AnyAsync(
                row => row.ProjectId == projectId &&
                       row.DeskIndex == input.DeskIndex &&
                       (!excludeAgentId.HasValue || row.Id != excludeAgentId.Value),
                cancellationToken))
        {
            return $"Desk {input.DeskIndex} is already occupied by another agent.";
        }

        if (input.WorkerId is { } workerId)
        {
            var worker = await db.Workers
                .AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == workerId, cancellationToken);
            if (worker is null || worker.RevokedAt is not null)
            {
                return "The selected agent worker does not exist or is revoked.";
            }
        }

        var model = Clean(input.Model);
        if (model.Length > MaxModelLength ||
            (model.Length > 0 && !OpenCodeModelRefParser.TryParse(model, out _, out _)))
        {
            return "The agent model must be a valid OpenCode model reference, or empty to use the role model.";
        }

        return null;
    }

    private static async Task<int> NextFreeDeskAsync(
        AtriumDbContext db,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        var occupied = (await db.Agents
            .AsNoTracking()
            .Where(row => row.ProjectId == projectId)
            .Select(row => row.DeskIndex)
            .ToListAsync(cancellationToken))
            .ToHashSet();

        var desk = 0;
        while (occupied.Contains(desk))
        {
            desk++;
        }

        return desk;
    }

    /// <summary>
    /// Two initials from the first two words, or the first two characters of a single-word name.
    /// A hire never asks the human to type initials; the roster stays consistent.
    /// </summary>
    private static string DeriveInitials(string name)
    {
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var initials = words.Length >= 2
            ? string.Concat(words[0][0], words[1][0])
            : name[..Math.Min(2, name.Length)];

        return initials.ToUpperInvariant();
    }

    private async Task<ProjectSettingsResult> ReloadAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var view = await GetAsync(projectId, cancellationToken);
        if (view is null)
        {
            return Failure("The change was saved but the project could not be re-read.");
        }

        signal.Signal();
        events.NotifyChanged();
        return new ProjectSettingsResult(view, null);
    }

    private static async Task<Project?> LoadProjectAsync(
        AtriumDbContext db,
        Guid? projectId,
        CancellationToken cancellationToken) =>
        projectId is { } id
            ? await db.Projects.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, cancellationToken)
            : await db.Projects
                .AsNoTracking()
                .Where(row => row.ArchivedAt == null)
                .OrderBy(row => row.CreatedAt)
                .ThenBy(row => row.Id)
                .FirstOrDefaultAsync(cancellationToken);

    private async Task<ProjectSettingsView> BuildViewAsync(
        AtriumDbContext db,
        Project project,
        string defaultReviewerRole,
        CancellationToken cancellationToken)
    {
        var agents = await db.Agents
            .AsNoTracking()
            .Include(agent => agent.Role)
            .Include(agent => agent.Worker)
            .Where(agent => agent.ProjectId == project.Id)
            .OrderBy(agent => agent.DeskIndex)
            .ThenBy(agent => agent.Id)
            .ToListAsync(cancellationToken);

        var runCounts = await db.Runs
            .AsNoTracking()
            .Where(run => run.Task.ProjectId == project.Id)
            .GroupBy(run => run.AgentInstanceId)
            .Select(group => new { AgentId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.AgentId, row => row.Count, cancellationToken);

        var roles = await db.Roles
            .AsNoTracking()
            .OrderBy(role => role.Name)
            .ToListAsync(cancellationToken);

        var now = time.GetUtcNow();
        var workers = await db.Workers
            .AsNoTracking()
            .Where(worker => worker.RevokedAt == null)
            .OrderBy(worker => worker.Name)
            .ToListAsync(cancellationToken);
        var workerOptions = workers.Select(worker => new WorkerOption(
            worker.Id,
            worker.Name,
            worker.RevokedAt is null &&
            worker.LastSeenAt is { } seen &&
            now - seen <= TimeSpan.FromSeconds(WorkerTokens.OnlineSeconds))).ToArray();

        var agentCounts = agents
            .GroupBy(agent => agent.RoleId)
            .ToDictionary(group => group.Key, group => group.Count());

        return new ProjectSettingsView(
            project.Id,
            project.Name,
            project.RepoPath,
            project.DefaultBranch,
            project.SetupCommand,
            project.VerifyCommand,
            project.WorktreeRoot,
            project.BudgetUsd,
            project.DailyBudgetUsd,
            project.ReviewMode,
            string.IsNullOrWhiteSpace(project.ReviewerRoleName)
                ? defaultReviewerRole
                : project.ReviewerRoleName,
            agents.Select(agent => new AgentSettingsView(
                agent.Id,
                agent.DisplayName,
                agent.Initials,
                agent.Color,
                agent.Avatar,
                agent.DeskIndex,
                agent.RoleId,
                agent.Role.Name,
                agent.Model,
                string.IsNullOrWhiteSpace(agent.Model) ? agent.Role.Model ?? string.Empty : agent.Model,
                runCounts.GetValueOrDefault(agent.Id),
                agent.WorkerId,
                agent.Worker?.Name)).ToArray(),
            roles.Select(role => new RoleSettingsView(
                role.Id,
                role.Name,
                role.AgentName,
                role.Model,
                role.SystemPrompt,
                role.PermissionsJson,
                agentCounts.GetValueOrDefault(role.Id))).ToArray(),
            project.DefaultWorkerId,
            workerOptions,
            project.ArchivedAt);
    }

    private static ProjectSettingsResult Failure(string message) => new(null, message);

    private static string Clean(string? value) => value?.Trim() ?? string.Empty;

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsJsonObject(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
