using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Worktrees;

namespace AgentAtrium.Web.Models;

/// <summary>The editable project configuration and its agent roster.</summary>
public sealed record ProjectSettingsView(
    Guid ProjectId,
    string Name,
    string RepoPath,
    string DefaultBranch,
    string? SetupCommand,
    string? VerifyCommand,
    string? WorktreeRoot,
    decimal BudgetUsd,
    decimal? DailyBudgetUsd,
    ReviewMode ReviewMode,
    string ReviewerRoleName,
    IReadOnlyList<AgentSettingsView> Agents,
    IReadOnlyList<RoleSettingsView> Roles,
    Guid? DefaultWorkerId = null,
    IReadOnlyList<WorkerOption>? Workers = null,
    DateTimeOffset? ArchivedAt = null,
    /// <summary>
    /// Active temporary externalists shown read-only beside the permanent roster. They are never
    /// part of <see cref="Agents"/>, so hiring projections, role counts and the permanent roster
    /// administration cannot be affected by a running boost.
    /// </summary>
    IReadOnlyList<AgentSettingsView>? TemporaryAgents = null,
    /// <summary>Every team of the project, default first, then active by name, then archived.</summary>
    IReadOnlyList<TeamSettingsView>? Teams = null,
    /// <summary>The project working-hours schedule, or an empty default when none is configured.</summary>
    SupervisorScheduleView? SupervisorSchedule = null,
    /// <summary>The persisted auto-sync publish policy for this project.</summary>
    PublishPolicy PublishPolicy = PublishPolicy.Stable,
    /// <summary>Rapid mode: minimum unpublished commits before a batch publishes.</summary>
    int PublishBatchMinCommits = PublishPolicyRules.DefaultBatchMinCommits,
    /// <summary>Rapid mode: maximum age of the oldest unpublished commit.</summary>
    int PublishBatchMaxAgeMinutes = PublishPolicyRules.DefaultBatchMaxAgeMinutes,
    /// <summary>The durable last sync report/batch state for this project, if any.</summary>
    ProjectSyncReport? PublishBatchState = null)
{
    public bool IsArchived => ArchivedAt is not null;
}

/// <summary>One agent attached to the project.</summary>
public sealed record AgentSettingsView(
    Guid Id,
    string DisplayName,
    string Initials,
    string Color,
    string Avatar,
    int DeskIndex,
    Guid RoleId,
    string RoleName,
    string? Model,
    string EffectiveModel,
    int RunCount,
    Guid? WorkerId = null,
    string? WorkerName = null,
    bool IsTemporary = false,
    Guid? TemporaryBoostId = null,
    Guid? TeamId = null,
    string? TeamName = null)
{
    public bool CanDelete => RunCount == 0;
}

/// <summary>One worker choice on the project settings page.</summary>
public sealed record WorkerOption(Guid Id, string Name, bool Online);

/// <summary>One reusable role. A role is global; the agent's Model is the per-project override.</summary>
public sealed record RoleSettingsView(
    Guid Id,
    string Name,
    string AgentName,
    string? Model,
    string SystemPrompt,
    string PermissionsJson,
    int AgentsInProject,
    Guid? TeamId = null,
    string? TeamName = null,
    int KnowledgeApprovedCount = 0,
    int KnowledgePendingCount = 0);

/// <summary>
/// Persisted roles and roster placement. A team write refreshes only this slice so the editable
/// project, agent, role and metrics drafts are never overwritten.
/// </summary>
public sealed record TeamRefreshView(
    IReadOnlyList<RoleSettingsView> Roles,
    IReadOnlyList<AgentSettingsView> Agents);

/// <summary>Mutable form model for the project section.</summary>
public sealed class ProjectSettingsUpdate
{
    public string Name { get; set; } = string.Empty;
    public string RepoPath { get; set; } = string.Empty;
    public string DefaultBranch { get; set; } = "main";
    public string? SetupCommand { get; set; }
    public string? VerifyCommand { get; set; }
    public string? WorktreeRoot { get; set; }
    public decimal BudgetUsd { get; set; } = 25m;
    public decimal? DailyBudgetUsd { get; set; }
    public ReviewMode ReviewMode { get; set; } = ReviewMode.Human;
    public string ReviewerRoleName { get; set; } = "Reviewer";
    public Guid? DefaultWorkerId { get; set; }
    public PublishPolicy PublishPolicy { get; set; } = PublishPolicy.Stable;
    public int PublishBatchMinCommits { get; set; } = PublishPolicyRules.DefaultBatchMinCommits;
    public int PublishBatchMaxAgeMinutes { get; set; } = PublishPolicyRules.DefaultBatchMaxAgeMinutes;
}

/// <summary>Mutable form model for adding or editing one agent.</summary>
public sealed class AgentSettingsInput
{
    public Guid RoleId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string Initials { get; set; } = string.Empty;
    public string Color { get; set; } = "#b8f36b";
    public string Avatar { get; set; } = AgentAvatars.Default.Id;
    public int DeskIndex { get; set; }
    public string? Model { get; set; }
    public Guid? WorkerId { get; set; }

    /// <summary>
    /// The target team. A null value keeps the current team on an edit and resolves the project's
    /// default team on an add. A team role always forces its own team.
    /// </summary>
    public Guid? TeamId { get; set; }
}

/// <summary>
/// The Hire flow's input. Desk, initials and accent colour are derived by the service so the human
/// only makes the game choices: role, name, look and model.
/// </summary>
public sealed class HireAgentInput
{
    public Guid RoleId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string Avatar { get; set; } = AgentAvatars.Default.Id;
    public string? Model { get; set; }

    /// <summary>The team to hire into. Null resolves the role's team or the project's default team.</summary>
    public Guid? TeamId { get; set; }
}

/// <summary>Mutable form model for the reusable role library.</summary>
public sealed class RoleSettingsInput
{
    public string Name { get; set; } = string.Empty;
    public string AgentName { get; set; } = string.Empty;
    public string? Model { get; set; }
    public string SystemPrompt { get; set; } = string.Empty;
    public string PermissionsJson { get; set; } = "{}";
}

/// <summary>Typed result of a settings write; the returned view is always re-read from the database.</summary>
public sealed record ProjectSettingsResult(
    ProjectSettingsView? Settings,
    string? Error,
    string? Code = null)
{
    public bool Succeeded => Settings is not null && string.IsNullOrWhiteSpace(Error);
}
