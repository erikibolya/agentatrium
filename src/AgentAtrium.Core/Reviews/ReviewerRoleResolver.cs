using AgentAtrium.Core.Domain;

namespace AgentAtrium.Core.Reviews;

/// <summary>
/// Resolves the reviewer role for one reviewed task. A team role in the task's team wins over the
/// shared role with the same name; a role scoped to another team is never considered, so a team
/// without its own reviewer falls back to the shared library instead of borrowing another team's
/// role.
/// </summary>
public static class ReviewerRoleResolver
{
    /// <summary>
    /// Resolves in this order: the project reviewer name as a team role of
    /// <paramref name="taskTeamId"/>, then the shared role with that name, then the supervisor
    /// fallback name in the same two scopes. A null team only resolves shared roles.
    /// </summary>
    public static Role? Resolve(
        IEnumerable<Role> roles,
        Guid? taskTeamId,
        string? projectReviewerName,
        string supervisorReviewerName)
    {
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(supervisorReviewerName);

        var list = roles as IReadOnlyList<Role> ?? roles.ToList();
        var supervisorName = supervisorReviewerName.Trim();
        var projectName = projectReviewerName?.Trim() ?? string.Empty;
        var name = projectName.Length > 0 ? projectName : supervisorName;

        if (name.Length == 0)
        {
            return null;
        }

        var resolved = Find(list, taskTeamId, name);
        if (resolved is null &&
            supervisorName.Length > 0 &&
            !string.Equals(name, supervisorName, StringComparison.OrdinalIgnoreCase))
        {
            resolved = Find(list, taskTeamId, supervisorName);
        }

        return resolved;
    }

    private static Role? Find(
        IReadOnlyList<Role> roles,
        Guid? taskTeamId,
        string name)
    {
        if (taskTeamId is { } teamId)
        {
            var teamRole = roles.FirstOrDefault(role =>
                role.TeamId == teamId && NamesMatch(role.Name, name));
            if (teamRole is not null)
            {
                return teamRole;
            }
        }

        return roles.FirstOrDefault(role =>
            role.TeamId is null && NamesMatch(role.Name, name));
    }

    private static bool NamesMatch(string stored, string requested) =>
        string.Equals(stored.Trim(), requested, StringComparison.OrdinalIgnoreCase);
}
