using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Supervisor;

/// <summary>
/// The supervisor's pool width. Capacity is not a setting: it is the persisted roster. A role with
/// N agents may run at most N tasks at once, and each agent runs at most one task.
/// </summary>
/// <remarks>
/// Capacity is exposed per project because an agent is scoped to the project that owns it. The
/// worker passes the projects it is scheduling in the current pass, so the cluster session room is
/// split only across those projects; a stopped, paused or archived project contributes no slots to
/// another project's share. <see cref="GetCapacityAsync"/> remains the whole non-archived roster
/// total for callers that need it, but the pool itself uses <see cref="GetProjectCapacitiesAsync"/>.
/// </remarks>
public interface ISupervisorCapacity
{
    /// <summary>
    /// Usable agents per non-archived project: one run per agent, applying the same temporary-agent
    /// and boost eligibility as the queue claim so a stopped, expired or out-of-snapshot boost
    /// never opens a slot the queue would refuse. When <paramref name="scheduledProjectIds"/> is
    /// supplied, only those projects share the cluster session room; every other non-archived
    /// project reports zero so a paused or stopped project can never reduce a running project's
    /// usable slots. The worker sums only the projects it schedules.
    /// </summary>
    /// <param name="scheduledProjectIds">
    /// The projects the supervisor is scheduling in this pass. Pass <c>null</c> when the caller has
    /// no scheduling evidence; the provider then returns the untrimmed roster and the queue's
    /// per-worker claim guard remains the hard limit.
    /// </param>
    Task<IReadOnlyDictionary<Guid, int>> GetProjectCapacitiesAsync(
        IReadOnlyCollection<Guid>? scheduledProjectIds,
        CancellationToken cancellationToken = default);

    /// <summary>Total usable agents across every non-archived project.</summary>
    Task<int> GetCapacityAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// The one roster read behind every capacity surface. It applies
/// <see cref="AgentEligibility"/> to the persisted agent, boost and task-set evidence, so a
/// capacity slot always corresponds to an agent the queue could claim for its project.
/// </summary>
internal static class CapacityRosterReader
{
    /// <summary>
    /// Counts the usable agents of every non-archived project, including projects with zero
    /// usable agents. A task-set boost contributes only while its immutable snapshot still holds a
    /// non-terminal task of the agent's own project and role; a duration or auto boost has no task
    /// restriction.
    /// </summary>
    public static async Task<IReadOnlyDictionary<Guid, int>> CountByProjectAsync(
        AtriumDbContext db,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var projectIds = await db.Projects
            .AsNoTracking()
            .Where(project => project.ArchivedAt == null)
            .Select(project => project.Id)
            .ToListAsync(cancellationToken);

        var counts = projectIds.ToDictionary(projectId => projectId, _ => 0);
        foreach (var agent in await ReadEligibleAgentsAsync(db, now, cancellationToken))
        {
            // A concurrent archive between the two reads must not add a project that is no longer
            // part of the roster.
            if (counts.TryGetValue(agent.ProjectId, out var count))
            {
                counts[agent.ProjectId] = count + 1;
            }
        }

        return counts;
    }

    /// <summary>The eligible agents of every non-archived project, with the role display name.</summary>
    public static async Task<IReadOnlyList<CapacityAgent>> ReadEligibleAgentsAsync(
        AtriumDbContext db,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var agents = await db.Agents
            .AsNoTracking()
            .Where(agent => agent.Project.ArchivedAt == null)
            .Select(agent => new
            {
                agent.Id,
                agent.ProjectId,
                agent.RoleId,
                RoleName = agent.Role.Name,
                agent.TeamId,
                TeamName = agent.Team != null ? agent.Team.Name : null,
                agent.TemporaryUntil,
                agent.TemporaryBoostId
            })
            .ToListAsync(cancellationToken);

        var boostIds = agents
            .Where(agent => agent.TemporaryBoostId is not null)
            .Select(agent => agent.TemporaryBoostId!.Value)
            .Distinct()
            .ToArray();
        var boostsById = boostIds.Length == 0
            ? new Dictionary<Guid, TemporaryBoost>()
            : (await db.TemporaryBoosts
                .AsNoTracking()
                .Where(boost => boostIds.Contains(boost.Id))
                .ToListAsync(cancellationToken))
                .ToDictionary(boost => boost.Id);

        // Only a task-set boost needs task evidence. A terminal snapshot task cannot be claimed,
        // so it must not keep a phantom slot alive.
        var taskSetIds = boostsById.Values
            .Where(boost => boost.Mode == TemporaryBoostMode.TaskSet)
            .SelectMany(boost => boost.TaskSetTaskIds)
            .Distinct()
            .ToArray();
        var snapshotTasks = new Dictionary<Guid, SnapshotTask>();
        if (taskSetIds.Length > 0)
        {
            var rows = await db.TaskItems
                .AsNoTracking()
                .Where(task => taskSetIds.Contains(task.Id)
                    && task.Status != WorkItemStatus.Done
                    && task.Status != WorkItemStatus.Cancelled
                    && task.Status != WorkItemStatus.Blocked)
                .Select(task => new { task.Id, task.ProjectId, task.RoleId })
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                snapshotTasks[row.Id] = new SnapshotTask(row.ProjectId, row.RoleId);
            }
        }

        var eligible = new List<CapacityAgent>(agents.Count);
        foreach (var agent in agents)
        {
            var boost = agent.TemporaryBoostId is { } boostId
                ? boostsById.GetValueOrDefault(boostId)
                : null;
            var taskId = boost is { Mode: TemporaryBoostMode.TaskSet }
                ? FirstSnapshotTask(boost, agent.ProjectId, agent.RoleId, snapshotTasks)
                : null;
            if (!AgentEligibility.IsEligible(
                    agent.TemporaryUntil,
                    agent.TemporaryBoostId,
                    boost,
                    taskId,
                    now))
            {
                continue;
            }

            eligible.Add(new CapacityAgent(
                agent.Id,
                agent.ProjectId,
                agent.RoleId,
                agent.RoleName,
                agent.TemporaryBoostId is not null,
                agent.TeamId,
                agent.TeamName));
        }

        return eligible;
    }

    private static Guid? FirstSnapshotTask(
        TemporaryBoost boost,
        Guid projectId,
        Guid roleId,
        IReadOnlyDictionary<Guid, SnapshotTask> tasks)
    {
        foreach (var taskId in boost.TaskSetTaskIds)
        {
            if (tasks.TryGetValue(taskId, out var task)
                && task.ProjectId == projectId
                && task.RoleId == roleId)
            {
                return taskId;
            }
        }

        return null;
    }

    private sealed record SnapshotTask(Guid ProjectId, Guid? RoleId);
}

internal sealed record CapacityAgent(
    Guid Id,
    Guid ProjectId,
    Guid RoleId,
    string RoleName,
    bool IsTemporary,
    Guid? TeamId = null,
    string? TeamName = null);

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
        IReadOnlyCollection<Guid>? scheduledProjectIds,
        CancellationToken cancellationToken = default)
    {
        // A roster source does not trim: every scheduling project keeps all of its own agents and
        // the pool sums only the projects running in the pass. The scheduled set is accepted for
        // the shared contract; the caller's filter already excludes a paused or stopped project.
        _ = scheduledProjectIds;

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = Clock.GetUtcNow();
        return await CapacityRosterReader.CountByProjectAsync(db, now, cancellationToken);
    }

    /// <summary>
    /// The whole non-archived roster total. The pool no longer uses this number as its width,
    /// because an agent of a stopped project cannot execute an eligible project's task. It remains
    /// for the live-hire checks and for a caller that wants the overall roster size.
    /// </summary>
    public async Task<int> GetCapacityAsync(CancellationToken cancellationToken = default)
    {
        var capacities = await GetProjectCapacitiesAsync(null, cancellationToken);
        return Math.Max(1, capacities.Values.Sum());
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
/// <para>
/// The per-project split is taken only across the projects the supervisor is scheduling in the
/// pass. A paused or stopped project reports zero usable slots, so it cannot hold a share a running
/// project could use; when it resumes it enters the next split and the cluster room is divided
/// again. A caller without scheduling evidence gets the untrimmed roster, and the queue's
/// per-worker claim guard remains the hard limit.
/// </para>
/// </remarks>
public sealed class HardwareAwareSupervisorCapacity(
    IDbContextFactory<AtriumDbContext> factory) : ISupervisorCapacity
{
    /// <summary>
    /// The roster split per non-archived project, trimmed to the cluster's session room across
    /// <paramref name="scheduledProjectIds"/> only. A project outside the scheduled set reports zero
    /// usable slots, so a paused or stopped project cannot consume a running project's share. The
    /// trim is proportional (largest remainder) and deterministic for equal counts so two reads of
    /// the same roster report the same split.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, int>> GetProjectCapacitiesAsync(
        IReadOnlyCollection<Guid>? scheduledProjectIds,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var roster = await CapacityRosterReader.CountByProjectAsync(db, now, cancellationToken);
        var clusterCapacity = await ReadClusterCapacityAsync(db, now, cancellationToken);
        if (clusterCapacity is null || scheduledProjectIds is null)
        {
            // No cluster room or no scheduling evidence: the raw roster is the only honest answer.
            // The queue's per-worker claim guard is the hard limit in that case.
            return roster;
        }

        var scheduled = scheduledProjectIds.ToHashSet();
        var scheduledRoster = roster
            .Where(pair => scheduled.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value);

        // Keep every non-archived project in the result so "this project has no usable agent"
        // stays distinguishable from "there is no roster evidence at all". A project that is not
        // scheduled has no claim on the cluster room in this pass.
        var capacities = roster.ToDictionary(pair => pair.Key, _ => 0);
        if (scheduledRoster.Count == 0)
        {
            return capacities;
        }

        foreach (var (projectId, count) in TrimToClusterCapacity(scheduledRoster, clusterCapacity.Value))
        {
            capacities[projectId] = count;
        }

        return capacities;
    }

    public async Task<int> GetCapacityAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var roster = Math.Max(
            1,
            (await CapacityRosterReader.CountByProjectAsync(db, now, cancellationToken)).Values.Sum());

        var clusterCapacity = await ReadClusterCapacityAsync(db, now, cancellationToken);
        return clusterCapacity is null
            ? roster
            : (int)Math.Max(1, Math.Min(roster, clusterCapacity.Value));
    }

    /// <summary>
    /// The summed effective session capacity of every online worker, or <c>null</c> when no worker
    /// is online. A worker that has not reported hardware contributes the conservative default
    /// instead of being dropped or treated as unbounded.
    /// </summary>
    private static async Task<long?> ReadClusterCapacityAsync(
        AtriumDbContext db,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // The query takes the widest accepted window; each worker is then checked against its own
        // derived presence window so a slow heartbeat is not counted as offline.
        var oldestOnline = now - WorkerHealthPolicy.MaxOnlineWindow;
        var candidates = await db.Workers
            .AsNoTracking()
            .Where(worker => worker.RevokedAt == null
                && worker.LastSeenAt != null
                && worker.LastSeenAt >= oldestOnline)
            .Select(worker => new
            {
                worker.LastSeenAt,
                worker.HeartbeatSeconds,
                worker.EffectiveSessionCapacity,
                worker.RecommendedSessionCapacity
            })
            .ToListAsync(cancellationToken);

        var workers = candidates
            .Where(worker => worker.LastSeenAt is { } seen &&
                seen >= now - WorkerHealthPolicy.OnlineWindowFor(worker.HeartbeatSeconds))
            .ToList();

        if (workers.Count == 0)
        {
            return null;
        }

        return workers.Sum(worker =>
            (long)WorkerHardwareCapacity.EffectiveOrDefault(
                worker.EffectiveSessionCapacity,
                worker.RecommendedSessionCapacity));
    }

    /// <summary>
    /// Splits <paramref name="clusterCapacity"/> session slots across the scheduled projects in
    /// proportion to their rosters. When the roster fits, every project keeps all of its agents. The
    /// remainder is handed to the largest fractional shares, with the project id as a stable
    /// tie-break.
    /// </summary>
    internal static IReadOnlyDictionary<Guid, int> TrimToClusterCapacity(
        IReadOnlyDictionary<Guid, int> roster,
        long clusterCapacity)
    {
        var total = roster.Values.Sum(count => (long)count);
        if (total <= clusterCapacity)
        {
            return roster;
        }

        var budget = (int)Math.Clamp(clusterCapacity, 0, int.MaxValue);
        var shares = roster
            .Select(pair => new
            {
                pair.Key,
                Count = pair.Value,
                Quotient = total == 0 ? 0 : (int)((long)pair.Value * budget / total),
                Remainder = total == 0 ? 0 : (long)pair.Value * budget % total
            })
            .ToList();

        var allocated = shares.ToDictionary(share => share.Key, share => share.Quotient);
        var leftover = budget - allocated.Values.Sum();
        foreach (var share in shares
            .OrderByDescending(share => share.Remainder)
            .ThenBy(share => share.Key)
            .Take(Math.Max(0, leftover)))
        {
            if (allocated[share.Key] < share.Count)
            {
                allocated[share.Key]++;
            }
        }

        // Rounding can still leave a slot unassigned when the biggest remainder already owns its
        // whole roster; hand out the rest one per project, largest roster first, and never more
        // than the project actually has.
        foreach (var share in shares
            .OrderByDescending(share => share.Count)
            .ThenBy(share => share.Key))
        {
            if (allocated.Values.Sum() >= budget)
            {
                break;
            }

            if (allocated[share.Key] < share.Count)
            {
                allocated[share.Key]++;
            }
        }

        return allocated;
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
    int TemporaryAgents = 0,
    Guid? TeamId = null,
    string? TeamName = null)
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
        var agents = (await CapacityRosterReader.ReadEligibleAgentsAsync(db, activeAt, cancellationToken))
            .Where(agent => agent.ProjectId == projectId)
            .ToList();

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

        // Capacity is per team and role: the same shared role staffed in two teams is two rows,
        // never one merged number, because a claim requires the agent's team to match the role's
        // team scope.
        return agents
            .GroupBy(agent => new { agent.RoleId, agent.TeamId })
            .OrderBy(group => group.First().RoleName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(group => group.First().TeamName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(group => group.Key.TeamId)
            .Select(group => new RoleCapacityView(
                group.First().RoleName,
                group.Count(),
                group.Count(agent => busy.Contains(agent.Id)),
                group.Count(agent => agent.IsTemporary),
                group.Key.TeamId,
                group.First().TeamName))
            .ToArray();
    }
}
