using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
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
                    && (agent.TemporaryUntil == null || agent.TemporaryUntil > now),
                cancellationToken);

        return Math.Max(1, count);
    }
}

/// <summary>
/// The production pool width: the roster total, capped by the sum of the effective session
/// capacities of the online workers. A hire still raises capacity, but only while the machines that
/// run the sessions have room; once every worker is at its limit the pool stops claiming and the
/// extra tasks stay Ready and wait visibly.
/// </summary>
/// <remarks>
/// Every online worker contributes its effective capacity, including a worker that has not reported
/// hardware yet: such a worker contributes the conservative
/// <see cref="WorkerHardwareCapacity.DefaultWithoutProfile"/>, never an unbounded slot. A mixed
/// fleet therefore keeps the legacy worker in the sum instead of silently dropping it the moment one
/// upgraded worker reports a cap. A deployment with no online workers at all (server-local
/// OpenCode, or every worker offline) keeps the roster-only behaviour so the local runtime is not
/// accidentally capped by an unrelated offline row. The per-worker claim guard in the queue is the
/// hard limit; this provider only keeps the pool from starting more pipelines than the cluster can
/// serve.
/// </remarks>
public sealed class HardwareAwareSupervisorCapacity(
    IDbContextFactory<AtriumDbContext> factory) : ISupervisorCapacity
{
    public async Task<int> GetCapacityAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var roster = await db.Agents
            .AsNoTracking()
            .CountAsync(
                agent => agent.Project.ArchivedAt == null
                    && (agent.TemporaryUntil == null || agent.TemporaryUntil > now),
                cancellationToken);

        roster = Math.Max(1, roster);

        var onlineSince = now.AddSeconds(-WorkerTokens.OnlineSeconds);
        var workers = await db.Workers
            .AsNoTracking()
            .Where(worker => worker.RevokedAt == null
                && worker.LastSeenAt != null
                && worker.LastSeenAt >= onlineSince)
            .Select(worker => new
            {
                worker.EffectiveSessionCapacity,
                worker.RecommendedSessionCapacity
            })
            .ToListAsync(cancellationToken);

        if (workers.Count == 0)
        {
            return roster;
        }

        var clusterCapacity = workers.Sum(worker =>
            (long)WorkerHardwareCapacity.EffectiveOrDefault(
                worker.EffectiveSessionCapacity,
                worker.RecommendedSessionCapacity));
        return (int)Math.Max(1, Math.Min(roster, clusterCapacity));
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
