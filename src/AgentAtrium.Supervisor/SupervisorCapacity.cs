using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Supervisor;

/// <summary>
/// The supervisor's pool width. Capacity is not a setting: it is the persisted roster. A role with
/// N agents may run at most N tasks at once, and each agent runs at most one task.
/// </summary>
/// <remarks>
/// Capacity is exposed per project because an agent is scoped to the project that owns it. The
/// worker sums only the projects eligible in the current pass; a stopped, paused or archived
/// project therefore contributes no slots to another project's share. <see cref="GetCapacityAsync"/>
/// remains the whole non-archived roster total for callers that need it, but the pool itself uses
/// <see cref="GetProjectCapacitiesAsync"/>.
/// </remarks>
public interface ISupervisorCapacity
{
    /// <summary>
    /// Usable agents per non-archived project: one run per agent, expired temporary agents
    /// excluded. The worker sums only the projects it schedules, so a project that is not running
    /// contributes zero slots even though its roster still exists.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, int>> GetProjectCapacitiesAsync(
        CancellationToken cancellationToken = default);

    /// <summary>Total usable agents across every non-archived project.</summary>
    Task<int> GetCapacityAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Reads the per-project roster at the start of a pool pass and again before every refill. A newly
/// hired agent, an expiring temporary boost, a project pause or a resume is therefore usable inside
/// the running pass, without a process restart or a global maximum.
/// </summary>
public sealed class RosterSupervisorCapacity(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider? time = null) : ISupervisorCapacity
{
    private TimeProvider Clock => time ?? TimeProvider.System;

    /// <summary>
    /// One run per agent. Every non-archived project is reported, including a project with zero
    /// usable agents, so the caller can distinguish "this project has no agents" from "there is no
    /// roster evidence at all". A missing roster still reports one safe slot through
    /// <see cref="GetCapacityAsync"/> so the loop can observe and stop an empty queue honestly.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, int>> GetProjectCapacitiesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = Clock.GetUtcNow();
        var rows = await db.Projects
            .AsNoTracking()
            .Where(project => project.ArchivedAt == null)
            .Select(project => new
            {
                project.Id,
                Count = project.Agents.Count(
                    agent => agent.TemporaryUntil == null || agent.TemporaryUntil > now)
            })
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(row => row.Id, row => row.Count);
    }

    /// <summary>
    /// The whole non-archived roster total. The pool no longer uses this number as its width,
    /// because an agent of a stopped project cannot execute an eligible project's task. It remains
    /// for the live-hire checks and for a caller that wants the overall roster size.
    /// </summary>
    public async Task<int> GetCapacityAsync(CancellationToken cancellationToken = default)
    {
        var capacities = await GetProjectCapacitiesAsync(cancellationToken);
        return Math.Max(1, capacities.Values.Sum());
    }
}

/// <summary>
/// Per-role capacity as the board shows it: how many agents of a role exist and how many of them
/// are currently busy with a queued task. It is a read model, not a limit a human can edit.
/// </summary>
public sealed record RoleCapacityView(string Role, int Agents, int Busy)
{
    public int Available => Math.Max(0, Agents - Busy);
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
                && (agent.TemporaryUntil == null || agent.TemporaryUntil > activeAt))
            .Select(agent => new { agent.Id, Role = agent.Role.Name })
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
                group.Count(agent => busy.Contains(agent.Id))))
            .ToArray();
    }
}
