using AgentAtrium.Core.Domain;

namespace AgentAtrium.Web.Models;

/// <summary>One persisted team and its board-visible counts.</summary>
public sealed record TeamSettingsView(
    Guid Id,
    Guid ProjectId,
    string Name,
    string Slug,
    string Color,
    string? Description,
    bool IsDefault,
    bool Archived,
    int AgentCount,
    int RoleCount,
    int TaskCount,
    DateTimeOffset CreatedAt);

/// <summary>One role a team may assign: a shared role or a role of that team.</summary>
public sealed record TeamRoleOption(
    Guid Id,
    string Name,
    string AgentName,
    string? Model,
    Guid? TeamId,
    string? TeamName)
{
    public bool IsShared => TeamId is null;
}

/// <summary>Mutable form model for creating a team.</summary>
public sealed class TeamCreateInput
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Optional; a free slug is derived from the name when blank.</summary>
    public string? Slug { get; set; }

    public string Color { get; set; } = Team.DefaultColor;
    public string? Description { get; set; }
}

/// <summary>Mutable form model for editing a team. Slug, project and default flag are not editable.</summary>
public sealed class TeamUpdateInput
{
    public string Name { get; set; } = string.Empty;
    public string Color { get; set; } = Team.DefaultColor;
    public string? Description { get; set; }
}

/// <summary>Mutable form model for creating or editing one team-scoped role.</summary>
public sealed class TeamRoleInput
{
    public string Name { get; set; } = string.Empty;
    public string AgentName { get; set; } = string.Empty;
    public string? Model { get; set; }
    public string SystemPrompt { get; set; } = string.Empty;
    public string PermissionsJson { get; set; } = "{}";
}

/// <summary>
/// Typed result of one team or team-role write. A failed call carries a stable code and a message;
/// the returned list is always re-read from the database, never an optimistic value.
/// </summary>
public sealed record TeamSettingsResult(
    bool Succeeded,
    string? Code,
    string? Error,
    IReadOnlyList<TeamSettingsView>? Teams = null,
    IReadOnlyList<TeamRoleOption>? Roles = null,
    Guid? TeamId = null,
    Guid? RoleId = null,
    int BlockingAgentCount = 0,
    int BlockingRoleCount = 0,
    int BlockingTaskCount = 0)
{
    public static TeamSettingsResult Ok(
        IReadOnlyList<TeamSettingsView>? teams = null,
        IReadOnlyList<TeamRoleOption>? roles = null,
        Guid? teamId = null,
        Guid? roleId = null) =>
        new(true, null, null, teams, roles, teamId, roleId);
}

/// <summary>Stable machine codes for team and team-role failures.</summary>
public static class TeamErrorCodes
{
    public const string AdminOnly = "AdminOnly";
    public const string ProjectGone = "ProjectGone";
    public const string ProjectArchived = "ProjectArchived";
    public const string TeamGone = "TeamGone";
    public const string TeamArchived = "TeamArchived";
    public const string TeamDefault = "TeamDefault";
    public const string TeamLastActive = "TeamLastActive";
    public const string TeamInvariantBroken = "TeamInvariantBroken";
    public const string TeamNameRequired = "TeamNameRequired";
    public const string TeamNameTooLong = "TeamNameTooLong";
    public const string TeamNameInvalid = "TeamNameInvalid";
    public const string TeamNameTaken = "TeamNameTaken";
    public const string TeamSlugInvalid = "TeamSlugInvalid";
    public const string TeamSlugTaken = "TeamSlugTaken";
    public const string TeamSlugReserved = "TeamSlugReserved";
    public const string TeamColorInvalid = "TeamColorInvalid";
    public const string TeamDescriptionTooLong = "TeamDescriptionTooLong";
    public const string TeamInUse = "TeamInUse";
    public const string TeamNameMismatch = "TeamNameMismatch";
    public const string AgentGone = "AgentGone";
    public const string AgentBusy = "AgentBusy";
    public const string AgentTeamMismatch = "AgentTeamMismatch";
    public const string RoleGone = "RoleGone";
    public const string RoleTeamMismatch = "RoleTeamMismatch";
    public const string RoleScopeImmutable = "RoleScopeImmutable";
    public const string RoleNameRequired = "RoleNameRequired";
    public const string RoleNameTooLong = "RoleNameTooLong";
    public const string RoleNameInvalid = "RoleNameInvalid";
    public const string RoleNameTaken = "RoleNameTaken";
    public const string RoleAgentNameInvalid = "RoleAgentNameInvalid";
    public const string RoleModelInvalid = "RoleModelInvalid";
    public const string RolePromptRequired = "RolePromptRequired";
    public const string RolePromptTooLong = "RolePromptTooLong";
    public const string RolePermissionsInvalid = "RolePermissionsInvalid";
    public const string RoleInUseAgents = "RoleInUseAgents";
    public const string RoleInUseRuns = "RoleInUseRuns";
    public const string RoleInUseTasks = "RoleInUseTasks";
}
