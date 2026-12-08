using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Supervisor;

/// <summary>
/// The supervisor's pool width. Capacity is not a setting: it is the persisted roster. A role with
/// N agents may run at most N tasks at once, and each agent runs at most one task.
/// </summary>
public interface ISupervisorCapacity
{
    /// <summary>Total agents the pool may run in parallel across active projects.</summary>
    Task<int> GetCapacityAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Reads the roster at the start of a pool pass and again before every refill. A newly hired agent
/// is therefore usable inside the running pass, without a process restart or a global maximum.
/// </summary>
public sealed class RosterSupervisorCapacity(
    IDbContextFactory<AtriumDbContext> factory) : ISupervisorCapacity
{
    /// <summary>
    /// One run per agent; archived projects are history and are not scheduled. A missing roster
    /// reports one slot so the loop can still observe an empty queue and stop honestly instead of
    /// silently never running.
    /// </summary>
    public async Task<int> GetCapacityAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var count = await db.Agents
            .AsNoTracking()
            .CountAsync(
                agent => agent.Project.ArchivedAt == null
                    && (agent.TemporaryUntil == null || agent.TemporaryUntil > now)
                    && (agent.TemporaryBoostId == null
                        || agent.TemporaryBoost!.Status == TemporaryBoostStatus.Active),
                cancellationToken);

        return Math.Max(1, count);
    }
}

/// <summary>
/// Per-role capacity as the board shows it: how many agents of a role exist and how many of them
/// are currently busy with a queued task. It is a read model, not a limit a human can edit.
/// </summary>
public sealed record RoleCapacityView(
    string Role,
    int Agents,
    int Busy,
    int TemporaryAgents = 0)
{
    public int Available => Math.Max(0, Agents - Busy);

    /// <summary>Permanent roster agents only; a boost never changes this number.</summary>
    public int PermanentAgents => Math.Max(0, Agents - TemporaryAgents);
}

/// <summary>
/// Read-only capacity evidence for a single project, derived from the persisted agents and the
/// active runs of their current tasks. The board renders this instead of a concurrency input.
/// </summary>
public static class ProjectRoleCapacity
{
    public static async Task<IReadOnlyList<RoleCapacityView>> ReadAsync(
        AtriumDbContext db,
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        var activeAt = DateTimeOffset.UtcNow;
        var agents = await db.Agents
            .AsNoTracking()
            .Where(agent => agent.ProjectId == projectId
                && (agent.TemporaryUntil == null || agent.TemporaryUntil > activeAt)
                && (agent.TemporaryBoostId == null
                    || agent.TemporaryBoost!.Status == TemporaryBoostStatus.Active))
            .Select(agent => new
            {
                agent.Id,
                Role = agent.Role.Name,
                IsTemporary = agent.TemporaryBoostId != null
            })
            .ToListAsync(cancellationToken);

        var busyAgentIds = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == projectId
                && task.Status == WorkItemStatus.Running
                && task.ClaimedAgentId != null)
            .Select(task => task.ClaimedAgentId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken);

        var activeRunAgentIds = await db.Runs
            .AsNoTracking()
            .Where(run => run.Task.ProjectId == projectId
                && (run.Status == RunStatus.Starting
                    || run.Status == RunStatus.Running
                    || run.Status == RunStatus.WaitingForApproval))
            .Select(run => run.AgentInstanceId)
            .Distinct()
            .ToListAsync(cancellationToken);

        var busy = busyAgentIds
            .Concat(activeRunAgentIds)
            .ToHashSet();

        return agents
            .GroupBy(agent => agent.Role)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new RoleCapacityView(
                group.Key,
                group.Count(),
                group.Count(agent => busy.Contains(agent.Id)),
                group.Count(agent => agent.IsTemporary)))
            .ToArray();
    }
}
