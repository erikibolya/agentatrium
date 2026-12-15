using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using AgentAtrium.Web.Localization;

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
    TimeProvider time,
    IProjectAccess? access = null,
    SupervisorScheduleStore? schedules = null,
    IRolePromptAssistantService? roleAssistant = null)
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

    private readonly SupervisorScheduleStore _schedules =
        schedules ?? new SupervisorScheduleStore(factory, time);

    public async Task<ProjectSettingsView?> GetAsync(
        Guid? projectId = null,
        CancellationToken cancellationToken = default)
    {
        if (projectId is { } requested &&
            !await access.AllowsAsync(requested, ProjectCapability.Read, cancellationToken))
        {
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var visibleProjectIds = await access.VisibleProjectIdsOrAllAsync(cancellationToken);
        var project = await LoadProjectAsync(db, projectId, visibleProjectIds, cancellationToken);
        return project is null
            ? null
            : await BuildViewAsync(db, project, supervisorOptions.Value.ReviewerRoleName, cancellationToken);

    }

    /// <summary>
    /// Reads only the persisted roles and roster placement. Team writes refresh the cards from this
    /// slice instead of re-reading and re-applying the whole settings form.
    /// </summary>
    public async Task<TeamRefreshView?> GetTeamRefreshAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.Read, cancellationToken))
        {
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken);
        if (project is null)
        {
            return null;
        }

        var view = await BuildViewAsync(
            db,
            project,
            supervisorOptions.Value.ReviewerRoleName,
            cancellationToken);
        return new TeamRefreshView(view.Roles, view.Agents);
    }

    public async Task<ProjectSettingsResult> UpdateProjectAsync(
        Guid projectId,
        ProjectSettingsUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(UiText.Messages.AdminOnly);
        }

        var name = Clean(update.Name);
        var repoPath = Clean(update.RepoPath);
        var branch = Clean(update.DefaultBranch);
        var reviewerRole = Clean(update.ReviewerRoleName);

        if (name.Length == 0 || name.Length > MaxNameLength)
        {
            return Failure(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.ProjectNameInvalid, MaxNameLength));
        }

        if (repoPath.Length == 0 || repoPath.Length > MaxRepoPathLength)
        {
            return Failure(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.RepositoryPathInvalid, MaxRepoPathLength));
        }

        if (branch.Length == 0 || branch.Length > MaxBranchLength)
        {
            return Failure(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.DefaultBranchInvalid, MaxBranchLength));
        }

        if (Clean(update.SetupCommand).Length > MaxCommandLength ||
            Clean(update.VerifyCommand).Length > MaxCommandLength)
        {
            return Failure(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.CommandTooLong, MaxCommandLength));
        }

        if (Clean(update.WorktreeRoot).Length > MaxWorktreeRootLength)
        {
            return Failure(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.WorktreeRootTooLong, MaxWorktreeRootLength));
        }

        if (update.BudgetUsd < 0 || update.DailyBudgetUsd < 0)
        {
            return Failure(UiText.Messages.BudgetsNegative);
        }

        if (!Enum.IsDefined(update.PublishPolicy))
        {
            return Failure("publish_policy_invalid", UiText.Settings.PublishPolicyInvalid);
        }

        if (!PublishPolicyRules.IsValidMinCommits(update.PublishBatchMinCommits))
        {
            return Failure(
                "publish_min_commits_invalid",
                string.Format(
                    System.Globalization.CultureInfo.CurrentCulture,
                    UiText.Settings.PublishMinCommitsInvalid,
                    PublishPolicyRules.MinBatchMinCommits,
                    PublishPolicyRules.MaxBatchMinCommits));
        }

        if (!PublishPolicyRules.IsValidMaxAgeMinutes(update.PublishBatchMaxAgeMinutes))
        {
            return Failure(
                "publish_max_age_invalid",
                string.Format(
                    System.Globalization.CultureInfo.CurrentCulture,
                    UiText.Settings.PublishMaxAgeInvalid,
                    PublishPolicyRules.MinBatchMaxAgeMinutes,
                    PublishPolicyRules.MaxBatchMaxAgeMinutes));
        }

        if (reviewerRole.Length == 0)
        {
            reviewerRole = supervisorOptions.Value.ReviewerRoleName;
        }

        if (reviewerRole.Length == 0 || reviewerRole.Length > MaxReviewerRoleLength)
        {
            return Failure(UiText.Messages.ReviewerRoleRequired);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken);
        if (project is null)
        {
            return Failure(UiText.Messages.ProjectGone);
        }

        if (await db.Projects.AnyAsync(
                row => row.Id != projectId && row.Name == name,
                cancellationToken))
        {
            return Failure(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.ProjectNameTaken, name));
        }

        // The project reviewer is a shared role: the reviewer picker only offers the shared
        // library, and a team role of this or any project is never accepted here. A team task
        // still resolves its own team reviewer through ReviewerRoleResolver.
        var reviewer = await db.Roles
            .AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.TeamId == null &&
                       row.Name.ToLower() == reviewerRole.ToLower(),
                cancellationToken);
        if (reviewer is null)
        {
            return Failure(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.ReviewerRoleMissing, reviewerRole));
        }

        if (string.IsNullOrWhiteSpace(reviewer.AgentName))
        {
            return Failure(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.ReviewerRoleNoAgent, reviewerRole));
        }

        if (update.DefaultWorkerId is { } defaultWorkerId)
        {
            var worker = await db.Workers
                .AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == defaultWorkerId, cancellationToken);
            if (worker is null || worker.RevokedAt is not null)
            {
                return Failure(UiText.Messages.DefaultWorkerInvalid);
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
        project.PublishPolicy = update.PublishPolicy;
        project.PublishBatchMinCommits = update.PublishBatchMinCommits;
        project.PublishBatchMaxAgeMinutes = update.PublishBatchMaxAgeMinutes;

        await db.SaveChangesAsync(cancellationToken);
        return await ReloadAsync(projectId, cancellationToken);
    }

    /// <summary>
    /// Saves the project's working hours. The same admin/system gate as the rest of the project
    /// configuration applies. Validation is pure and typed; a hard-stop request is refused with
    /// <see cref="SupervisorScheduleError.HardStopNotSupported"/> because run cancellation is not
    /// implemented. The returned view is re-read from the database.
    /// </summary>
    public async Task<ProjectSettingsResult> UpdateScheduleAsync(
        Guid projectId,
        SupervisorScheduleInput input,
        string actor = SupervisorScheduleActors.Human,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(UiText.Messages.AdminOnly);
        }

        if (input.Windows is null || input.Windows.Any(window => window is null))
        {
            return Failure(UiText.WorkingHours.ValidationMsg(SupervisorScheduleError.InvalidDayMask));
        }

        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            if (!await db.Projects.AnyAsync(row => row.Id == projectId, cancellationToken))
            {
                return Failure(UiText.Messages.ProjectGone);
            }
        }

        var update = input.ToUpdate();
        var validation = SupervisorScheduleRules.Validate(update);
        if (!validation.IsValid)
        {
            return Failure(UiText.WorkingHours.ValidationMsg(validation.Error));
        }

        var now = time.GetUtcNow();
        await _schedules.SaveAsync(
            projectId,
            update,
            string.IsNullOrWhiteSpace(actor) ? SupervisorScheduleActors.Human : actor.Trim(),
            now,
            cancellationToken);

        return await ReloadAsync(projectId, cancellationToken);
    }

    public async Task<ProjectSettingsResult> AddAgentAsync(
        Guid projectId,
        AgentSettingsInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(UiText.Messages.AdminOnly);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken);
        if (project is null)
        {
            return Failure(UiText.Messages.ProjectGone);
        }

        var validation = await ValidateAgentAsync(db, projectId, input, excludeAgentId: null, cancellationToken);
        if (validation is not null)
        {
            return Failure(validation);
        }

        // A role id may only name a shared role or a team role of this project. A role scoped to
        // another project's team is never assignable here.
        var role = await ProjectRoles(db, projectId)
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == input.RoleId, cancellationToken);
        if (role is null)
        {
            return Failure(UiText.Messages.ChooseExistingRole);
        }

        var team = await ResolveAgentTeamAsync(
            db,
            projectId,
            input.TeamId,
            role,
            currentTeamId: null,
            cancellationToken);
        if (team.Error is not null)
        {
            return Failure(team.Code!, team.Error);
        }

        db.Agents.Add(new AgentInstance
        {
            ProjectId = projectId,
            TeamId = team.TeamId,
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

        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(UiText.Messages.AdminOnly);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken);
        if (project is null)
        {
            return Failure(UiText.Messages.ProjectGone);
        }

        var role = await ProjectRoles(db, projectId)
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == input.RoleId, cancellationToken);
        if (role is null)
        {
            return Failure(UiText.Messages.ChooseExistingRole);
        }

        if (string.IsNullOrWhiteSpace(role.AgentName))
        {
            return Failure(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.RoleNoOpenCodeAgent, role.Name));
        }

        var name = Clean(input.DisplayName);
        if (name.Length == 0 || name.Length > MaxAgentNameLength)
        {
            return Failure(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.AgentNameInvalid, MaxAgentNameLength));
        }

        if (await db.Agents.AnyAsync(
                row => row.ProjectId == projectId &&
                       row.TemporaryBoostId == null &&
                       row.TemporaryUntil == null &&
                       row.DisplayName.ToLower() == name.ToLower(),
                cancellationToken))
        {
            return Failure(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.AgentNameTaken, name));
        }

        if (!AgentAvatars.IsValid(input.Avatar))
        {
            return Failure(UiText.Messages.AgentLookInvalid);
        }

        var model = Clean(input.Model);
        if (model.Length > MaxModelLength ||
            (model.Length > 0 && !OpenCodeModelRefParser.TryParse(model, out _, out _)))
        {
            return Failure(UiText.Messages.AgentModelInvalid);
        }

        var avatar = AgentAvatars.Resolve(input.Avatar);
        var team = await ResolveAgentTeamAsync(
            db,
            projectId,
            input.TeamId,
            role,
            currentTeamId: null,
            cancellationToken);
        if (team.Error is not null)
        {
            return Failure(team.Code!, team.Error);
        }

        var now = time.GetUtcNow();
        var deskIndex = await NextFreeDeskAsync(db, projectId, now, cancellationToken);

        db.Agents.Add(new AgentInstance
        {
            ProjectId = projectId,
            TeamId = team.TeamId,
            RoleId = role.Id,
            DisplayName = name,
            Initials = DeriveInitials(name),
            Color = avatar.Color,
            Avatar = avatar.Id,
            DeskIndex = deskIndex,
            Model = NullIfEmpty(model),
            State = AgentState.Idle,
            StateChangedAt = now,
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

        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(UiText.Messages.AdminOnly);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var agent = await db.Agents.SingleOrDefaultAsync(
            row => row.Id == agentId && row.ProjectId == projectId,
            cancellationToken);
        if (agent is null)
        {
            return Failure(UiText.Messages.AgentGone);
        }

        var validation = await ValidateAgentAsync(db, projectId, input, excludeAgentId: agentId, cancellationToken);
        if (validation is not null)
        {
            return Failure(validation);
        }

        var role = await ProjectRoles(db, projectId)
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == input.RoleId, cancellationToken);
        if (role is null)
        {
            return Failure(UiText.Messages.ChooseExistingRole);
        }

        var team = await ResolveAgentTeamAsync(
            db,
            projectId,
            input.TeamId,
            role,
            currentTeamId: agent.TeamId,
            cancellationToken);
        if (team.Error is not null)
        {
            return Failure(team.Code!, team.Error);
        }

        if (team.TeamId is { } targetTeamId && targetTeamId != agent.TeamId)
        {
            if (agent.TemporaryBoostId is not null || agent.TemporaryUntil is not null)
            {
                return Failure(
                    TeamErrorCodes.AgentBusy,
                    "A temporary agent belongs to its boost and cannot move between teams.");
            }

            if (await IsAgentBusyAsync(db, agent.Id, cancellationToken))
            {
                return Failure(
                    TeamErrorCodes.AgentBusy,
                    "The agent is running or reserved for a task and cannot move between teams.");
            }

            agent.TeamId = targetTeamId;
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
        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(UiText.Messages.AdminOnly);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var agent = await db.Agents.SingleOrDefaultAsync(
            row => row.Id == agentId && row.ProjectId == projectId,
            cancellationToken);
        if (agent is null)
        {
            return Failure(UiText.Messages.AgentGone);
        }

        if (await db.Runs.AnyAsync(row => row.AgentInstanceId == agentId, cancellationToken))
        {
            return Failure(UiText.Messages.AgentHasHistory);
        }

        // Only a permanent roster row protects the project's long-lived capacity. A temporary
        // externalist disappears when its boost ends, so it must never satisfy this guard.
        if (await db.Agents.CountAsync(
                row => row.ProjectId == projectId
                    && row.TemporaryBoostId == null
                    && row.TemporaryUntil == null,
                cancellationToken) <= 1)
        {
            return Failure(UiText.Messages.AgentMinimum);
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

        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(UiText.Messages.AdminOnly);
        }

        var agentName = Clean(input.AgentName);
        var model = Clean(input.Model);
        var prompt = Clean(input.SystemPrompt);
        var permissions = Clean(input.PermissionsJson);

        if (!RoleValidation.IsValidAgentName(agentName))
        {
            return Failure(RoleValidation.AgentNameInvalid());
        }

        if (!RoleValidation.IsValidModel(model))
        {
            return Failure(UiText.Messages.RoleModelInvalid);
        }

        if (!RoleValidation.IsValidPrompt(prompt))
        {
            return Failure(string.IsNullOrWhiteSpace(prompt)
                ? RoleValidation.RolePromptRequired()
                : RoleValidation.RolePromptTooLong());
        }

        if (!IsJsonObject(permissions))
        {
            return Failure(UiText.Messages.RolePermissionsInvalid);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var role = await ProjectRoles(db, projectId)
            .SingleOrDefaultAsync(row => row.Id == roleId, cancellationToken);
        if (role is null)
        {
            return Failure(UiText.Messages.RoleGoneGeneric);
        }

        role.AgentName = agentName;
        role.Model = NullIfEmpty(model);
        role.SystemPrompt = prompt;
        role.PermissionsJson = permissions;
        await db.SaveChangesAsync(cancellationToken);

        return await ReloadAsync(projectId, cancellationToken);
    }

    /// <summary>
    /// Creates one role in the shared library. The AI assistant only prefills
    /// <see cref="RoleSettingsInput"/>; this ordinary create path is the only write, after the human
    /// reviews and confirms every field.
    /// </summary>
    public async Task<ProjectSettingsResult> CreateRoleAsync(
        Guid projectId,
        RoleSettingsInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return Failure(UiText.Messages.AdminOnly);
        }

        var name = Clean(input.Name);
        var agentName = Clean(input.AgentName);
        var model = Clean(input.Model);
        var prompt = Clean(input.SystemPrompt);
        var permissions = Clean(input.PermissionsJson);

        if (!RoleValidation.IsValidName(name))
        {
            return Failure(name.Length > RoleValidation.MaxNameChars
                ? RoleValidation.RoleNameTooLong()
                : RoleValidation.RoleNameRequired());
        }

        if (!RoleValidation.IsValidAgentName(agentName))
        {
            return Failure(RoleValidation.AgentNameInvalid());
        }

        if (!RoleValidation.IsValidModel(model))
        {
            return Failure(UiText.Messages.RoleModelInvalid);
        }

        if (!RoleValidation.IsValidPrompt(prompt))
        {
            return Failure(string.IsNullOrWhiteSpace(prompt)
                ? RoleValidation.RolePromptRequired()
                : RoleValidation.RolePromptTooLong());
        }

        if (!IsJsonObject(permissions))
        {
            return Failure(UiText.Messages.RolePermissionsInvalid);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var normalized = name.ToLower();
        if (await db.Roles.AnyAsync(
                row => row.Name.ToLower() == normalized,
                cancellationToken))
        {
            return Failure(RoleValidation.RoleNameTaken(name));
        }

        db.Roles.Add(new Role
        {
            Name = name,
            AgentName = agentName,
            Model = NullIfEmpty(model),
            SystemPrompt = prompt,
            PermissionsJson = permissions
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // A concurrent create won the unique role-name index. Nothing else was written.
            return Failure(RoleValidation.RoleNameTaken(name));
        }

        return await ReloadAsync(projectId, cancellationToken);
    }

    /// <summary>
    /// Runs the read-only role assistant for this project and returns a typed draft. The settings
    /// boundary owns the administrator check; the assistant itself writes nothing.
    /// </summary>
    public async Task<RolePromptAssistantResult> DraftRoleAsync(
        Guid projectId,
        string brief,
        CancellationToken cancellationToken = default)
    {
        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return RolePromptAssistantResult.Failed(
                RolePromptAssistantFailureCode.AdminOnly,
                UiText.RoleAssistant.AdminOnly);
        }

        if (roleAssistant is null)
        {
            return RolePromptAssistantResult.Failed(
                RolePromptAssistantFailureCode.Disabled,
                UiText.RoleAssistant.Disabled);
        }

        return await roleAssistant.DraftAsync(projectId, brief, cancellationToken);
    }

    private async Task<string?> ValidateAgentAsync(
        AtriumDbContext db,
        Guid projectId,
        AgentSettingsInput input,
        Guid? excludeAgentId,
        CancellationToken cancellationToken)
    {
        var role = await ProjectRoles(db, projectId)
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == input.RoleId, cancellationToken);
        if (role is null)
        {
            return UiText.Messages.ChooseExistingRole;
        }

        if (string.IsNullOrWhiteSpace(role.AgentName))
        {
            return string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.RoleNoOpenCodeAgent, role.Name);
        }

        var name = Clean(input.DisplayName);
        if (name.Length == 0 || name.Length > MaxAgentNameLength)
        {
            return string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.AgentNameInvalid, MaxAgentNameLength);
        }

        var initials = Clean(input.Initials);
        if (initials.Length == 0 || initials.Length > MaxInitialsLength)
        {
            return string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.InitialsInvalid, MaxInitialsLength);
        }

        var color = Clean(input.Color);
        if (color.Length == 0 || color.Length > MaxColorLength)
        {
            return string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Settings.AgentColourInvalid, MaxColorLength);
        }

        var avatar = Clean(input.Avatar);
        if (avatar.Length == 0 || avatar.Length > MaxAvatarLength || !AgentAvatars.IsValid(avatar))
        {
            return UiText.Messages.AgentLookInvalid;
        }

        // A temporary externalist name is not a permanent hire collision; the permanent roster is
        // the only place where a hire must be unique.
        if (await db.Agents.AnyAsync(
                row => row.ProjectId == projectId &&
                       row.TemporaryBoostId == null &&
                       row.TemporaryUntil == null &&
                       row.DisplayName.ToLower() == name.ToLower() &&
                       (!excludeAgentId.HasValue || row.Id != excludeAgentId.Value),
                cancellationToken))
        {
            return string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.AgentNameTaken, name);
        }

        if (input.DeskIndex < 0)
        {
            return UiText.Settings.AgentDeskNegative;
        }

        if (await db.Agents.AnyAsync(
                row => row.ProjectId == projectId &&
                       row.DeskIndex == input.DeskIndex &&
                       (!excludeAgentId.HasValue || row.Id != excludeAgentId.Value),
                cancellationToken))
        {
            return string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Settings.AgentDeskTaken, input.DeskIndex);
        }

        if (input.WorkerId is { } workerId)
        {
            var worker = await db.Workers
                .AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == workerId, cancellationToken);
            if (worker is null || worker.RevokedAt is not null)
            {
                return UiText.Projects.WorkerRevoked;
            }
        }

        var model = Clean(input.Model);
        if (model.Length > MaxModelLength ||
            (model.Length > 0 && !OpenCodeModelRefParser.TryParse(model, out _, out _)))
        {
            return UiText.Messages.AgentModelInvalid;
        }

        return null;
    }

    /// <summary>
    /// Resolves the team an agent may be placed in. A team role forces its own team and rejects a
    /// different explicit team; a shared role uses the requested team, then the current team, then
    /// the project's default team. A project seeded before teams existed keeps a null team.
    /// </summary>
    private async Task<(Guid? TeamId, string? Error, string? Code)> ResolveAgentTeamAsync(
        AtriumDbContext db,
        Guid projectId,
        Guid? requestedTeamId,
        Role role,
        Guid? currentTeamId,
        CancellationToken cancellationToken)
    {
        Guid? target = requestedTeamId;
        if (role.TeamId is { } roleTeamId)
        {
            if (target is { } explicitTeam && explicitTeam != roleTeamId)
            {
                return (
                    null,
                    $"The role '{role.Name}' belongs to another team; a team role can only be assigned in its own team.",
                    TeamErrorCodes.AgentTeamMismatch);
            }

            target = roleTeamId;
        }
        else if (target is null)
        {
            target = currentTeamId ?? await db.Teams
                .AsNoTracking()
                .Where(team => team.ProjectId == projectId && team.IsDefault)
                .Select(team => (Guid?)team.Id)
                .FirstOrDefaultAsync(cancellationToken);
        }

        if (target is not { } teamId)
        {
            return (null, null, null);
        }

        var team = await db.Teams
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == teamId && row.ProjectId == projectId, cancellationToken);
        if (team is null)
        {
            return (null, "The team does not exist in this project.", TeamErrorCodes.TeamGone);
        }

        if (team.ArchivedAt is not null)
        {
            return (null, "The team is archived; agents cannot be assigned to it.", TeamErrorCodes.TeamArchived);
        }

        return (team.Id, null, null);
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

    private async Task<int> NextFreeDeskAsync(
        AtriumDbContext db,
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var agents = await db.Agents
            .Include(row => row.TemporaryBoost)
            .Where(row => row.ProjectId == projectId)
            .OrderBy(row => row.DeskIndex)
            .ThenBy(row => row.Id)
            .ToListAsync(cancellationToken);

        // The unique (ProjectId, DeskIndex) index covers every persisted row, including expired,
        // stopped or already parked temporary externalists that the visible settings projection
        // filters out. Move any stale low-desk row above the reserved offset before choosing the
        // next permanent desk. The low desks the dialog previews from the visible roster are then
        // really free, and the new hire cannot collide with a hidden row.
        var staleLowDeskAgents = agents
            .Where(agent => agent.DeskIndex < AgentDeskLayout.ReservedOffset
                && !IsVisibleInHireProjection(agent, now))
            .ToArray();
        if (staleLowDeskAgents.Length > 0)
        {
            var nextParkedDesk = Math.Max(
                AgentDeskLayout.ReservedOffset,
                agents.Max(agent => agent.DeskIndex) + 1);
            foreach (var agent in staleLowDeskAgents)
            {
                agent.DeskIndex = nextParkedDesk++;
                if (agent.TemporaryUntil is null || agent.TemporaryUntil > now)
                {
                    agent.TemporaryUntil = now;
                }

                agent.State = AgentState.Idle;
                agent.CurrentTask = null;
                agent.StateChangedAt = now;
            }

            // Persist the parking UPDATEs before inserting the new hire so the unique index never
            // sees both rows on the same desk in one SaveChanges batch.
            await db.SaveChangesAsync(cancellationToken);
        }

        return AgentDeskLayout.FirstFreeDesk(agents.Select(agent => agent.DeskIndex));
    }

    private static bool IsVisibleInHireProjection(AgentInstance agent, DateTimeOffset now) =>
        (agent.TemporaryUntil is null || agent.TemporaryUntil > now)
        && (agent.TemporaryBoostId is null
            || agent.TemporaryBoost?.Status == TemporaryBoostStatus.Active);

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
            return Failure(UiText.Settings.ChangeSavedNoRead);
        }

        signal.Signal();
        events.NotifyChanged();
        return new ProjectSettingsResult(view, null);
    }

    private static async Task<Project?> LoadProjectAsync(
        AtriumDbContext db,
        Guid? projectId,
        IReadOnlySet<Guid>? visibleProjectIds,
        CancellationToken cancellationToken) =>
        projectId is { } id
            ? visibleProjectIds is not null && !visibleProjectIds.Contains(id)
                ? null
                : await db.Projects.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, cancellationToken)
            : await db.Projects
                .AsNoTracking()
                .Where(row => row.ArchivedAt == null)
                .Where(row => visibleProjectIds == null || visibleProjectIds.Contains(row.Id))
                .OrderBy(row => row.CreatedAt)
                .ThenBy(row => row.Id)
                .FirstOrDefaultAsync(cancellationToken);

    private async Task<ProjectSettingsView> BuildViewAsync(
        AtriumDbContext db,
        Project project,
        string defaultReviewerRole,
        CancellationToken cancellationToken)
    {
        var activeAt = time.GetUtcNow();
        var agents = await db.Agents
            .AsNoTracking()
            .Include(agent => agent.Role)
            .Include(agent => agent.Team)
            .Include(agent => agent.Worker)
            .Where(agent => agent.ProjectId == project.Id
                && (agent.TemporaryUntil == null || agent.TemporaryUntil > activeAt)
                && (agent.TemporaryBoostId == null
                    || agent.TemporaryBoost!.Status == TemporaryBoostStatus.Active))
            .OrderBy(agent => agent.DeskIndex)
            .ThenBy(agent => agent.Id)
            .ToListAsync(cancellationToken);

        var runCounts = await db.Runs
            .AsNoTracking()
            .Where(run => run.Task.ProjectId == project.Id)
            .GroupBy(run => run.AgentInstanceId)
            .Select(group => new { AgentId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.AgentId, row => row.Count, cancellationToken);

        // The pickers show the shared library plus this project's own team roles. A team role of
        // another project never appears, so it can neither be assigned nor edited from here.
        var roles = await ProjectRoles(db, project.Id)
            .AsNoTracking()
            .Include(role => role.Team)
            .OrderBy(role => role.Name)
            .ToListAsync(cancellationToken);

        var teams = await db.Teams
            .AsNoTracking()
            .Where(team => team.ProjectId == project.Id)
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
            now - seen <= WorkerHealthPolicy.OnlineWindowFor(worker.HeartbeatSeconds))).ToArray();

        // The permanent roster administration, the hiring projection and the role counts are not
        // inflated by a temporary boost. Temporary externalists are exposed separately and only
        // rendered read-only beside the roster.
        var permanentAgents = agents
            .Where(agent => agent.TemporaryBoostId == null)
            .ToArray();
        var temporaryAgents = agents
            .Where(agent => agent.TemporaryBoostId != null)
            .ToArray();
        var agentCounts = permanentAgents
            .GroupBy(agent => agent.RoleId)
            .ToDictionary(group => group.Key, group => group.Count());

        // One grouped read supplies every role's knowledge counts; the settings page never runs a
        // query per role card.
        var knowledgeCounts = await db.KnowledgeEntries
            .AsNoTracking()
            .Where(entry => entry.ProjectId == project.Id && entry.RoleId != null)
            .GroupBy(entry => new { entry.RoleId, entry.Status })
            .Select(group => new { group.Key.RoleId, group.Key.Status, Count = group.Count() })
            .ToListAsync(cancellationToken);

        AgentSettingsView ToSettingsAgent(AgentInstance agent) => new(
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
            agent.Worker?.Name,
            agent.TemporaryBoostId != null,
            agent.TemporaryBoostId,
            agent.TeamId,
            agent.Team?.Name);

        var agentCountsByTeam = agents
            .Where(agent => agent.TeamId is not null)
            .GroupBy(agent => agent.TeamId!.Value)
            .ToDictionary(group => group.Key, group => group.Count());
        var roleCountsByTeam = roles
            .Where(role => role.TeamId is not null)
            .GroupBy(role => role.TeamId!.Value)
            .ToDictionary(group => group.Key, group => group.Count());
        var teamViews = teams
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
                agentCountsByTeam.GetValueOrDefault(team.Id),
                roleCountsByTeam.GetValueOrDefault(team.Id),
                TaskCount: 0,
                team.CreatedAt))
            .ToArray();

        var schedule = await LoadScheduleViewAsync(db, project.Id, now, cancellationToken);
        var batchState = await db.ProjectSyncStates
            .AsNoTracking()
            .SingleOrDefaultAsync(state => state.ProjectId == project.Id, cancellationToken);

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
            permanentAgents.Select(ToSettingsAgent).ToArray(),
            roles.Select(role => new RoleSettingsView(
                role.Id,
                role.Name,
                role.AgentName,
                role.Model,
                role.SystemPrompt,
                role.PermissionsJson,
                agentCounts.GetValueOrDefault(role.Id),
                role.TeamId,
                role.Team?.Name,
                knowledgeCounts
                    .Where(row => row.RoleId == role.Id && row.Status == KnowledgeStatus.Active)
                    .Sum(row => row.Count),
                knowledgeCounts
                    .Where(row => row.RoleId == role.Id && row.Status == KnowledgeStatus.Proposed)
                    .Sum(row => row.Count))).ToArray(),
            project.DefaultWorkerId,
            workerOptions,
            project.ArchivedAt,
            temporaryAgents.Select(ToSettingsAgent).ToArray(),
            teamViews,
            schedule,
            project.PublishPolicy,
            project.PublishBatchMinCommits,
            project.PublishBatchMaxAgeMinutes,
            batchState?.ToReport());
    }

    /// <summary>
    /// Reads the schedule row and computes the display-only next start/stop. A row with an invalid
    /// timezone or window is still returned so the settings panel can show and repair it; the
    /// next boundaries are simply unknown.
    /// </summary>
    private static async Task<SupervisorScheduleView> LoadScheduleViewAsync(
        AtriumDbContext db,
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var row = await db.ProjectSupervisorSchedules
            .AsNoTracking()
            .SingleOrDefaultAsync(schedule => schedule.ProjectId == projectId, cancellationToken);
        var loopReason = await db.ProjectLoops
            .AsNoTracking()
            .Where(loop => loop.ProjectId == projectId)
            .Select(loop => loop.StopReason)
            .SingleOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return SupervisorScheduleView.Empty with
            {
                PausedBySchedule = loopReason == LoopStopReason.PausedBySchedule
            };
        }

        DateTimeOffset? nextStart = null;
        DateTimeOffset? nextStop = null;
        if (row.Enabled)
        {
            try
            {
                nextStart = SupervisorScheduleCalculator.NextStart(now, row.Windows, row.TimeZoneId);
                nextStop = SupervisorScheduleCalculator.NextStop(now, row.Windows, row.TimeZoneId);
            }
            catch (ArgumentException)
            {
                // Keep the row visible; the typed validation message is produced when it is saved.
            }
        }

        return new SupervisorScheduleView(
            HasRow: true,
            row.Enabled,
            row.TimeZoneId,
            row.Windows,
            row.FinishInProgress,
            row.ManualOverrideUntil,
            row.IsManualOverrideActive(now),
            nextStart,
            nextStop,
            loopReason == LoopStopReason.PausedBySchedule,
            row.UpdatedBy,
            row.UpdatedAt);
    }

    /// <summary>
    /// Roles a project may read, assign and edit: the shared library plus the team roles of this
    /// project. A role scoped to another project's team is never returned, so no settings write
    /// can borrow, assign or edit it.
    /// </summary>
    private static IQueryable<Role> ProjectRoles(AtriumDbContext db, Guid projectId) =>
        db.Roles.Where(role =>
            role.TeamId == null ||
            role.Team!.ProjectId == projectId);

    private static ProjectSettingsResult Failure(string message) => new(null, message);

    private static ProjectSettingsResult Failure(string code, string message) => new(null, message, code);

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
