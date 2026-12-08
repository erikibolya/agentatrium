using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Localization;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// A small, deliberately scoped temporary boost: it hires a few extra agents for one role until a
/// deadline. The roster is not changed permanently; every capacity, claim and display read ignores
/// an agent after <see cref="AgentInstance.TemporaryUntil"/>.
/// </summary>
public sealed class TemporaryBoostService(
    IDbContextFactory<AtriumDbContext> factory,
    SupervisorSignal signal,
    SupervisorEvents events,
    TimeProvider time,
    IProjectAccess? access = null)
{
    public const int MaxAgents = 8;
    public const int MinMinutes = 5;
    public const int MaxMinutes = 240;

    public async Task<TemporaryBoostResult> StartAsync(
        Guid projectId,
        Guid roleId,
        int count,
        int durationMinutes,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.HireAgent, cancellationToken))
        {
            return TemporaryBoostResult.Failed(UiText.Messages.AdminOnly);
        }

        if (count is < 1 or > MaxAgents)
        {
            return TemporaryBoostResult.Failed($"A boost can add 1 to {MaxAgents} externalists.");
        }

        if (durationMinutes is < MinMinutes or > MaxMinutes)
        {
            return TemporaryBoostResult.Failed(
                $"A boost lasts between {MinMinutes} and {MaxMinutes} minutes.");
        }

        // A fresh context per execution-strategy attempt: a transient retry must not replay agents
        // tracked by a previous attempt.
        await using var strategyDb = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyDb.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(
            async ct =>
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                var project = await db.Projects
                    .AsNoTracking()
                    .SingleOrDefaultAsync(row => row.Id == projectId && row.ArchivedAt == null, ct);
                if (project is null)
                {
                    return TemporaryBoostResult.Failed("The project is missing or archived.");
                }

                var role = await db.Roles
                    .AsNoTracking()
                    .SingleOrDefaultAsync(row => row.Id == roleId, ct);
                if (role is null)
                {
                    return TemporaryBoostResult.Failed("The selected role does not exist.");
                }

                // Serialize boosts that share a worker. Two operators (or two projects) starting a
                // boost at the same time must not both see the same free slots and jointly exceed
                // the machine cap.
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                if (project.DefaultWorkerId is { } lockedWorkerId)
                {
                    await db.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock(hashtextextended({0}, 0));",
                        new object[] { lockedWorkerId.ToString("D") },
                        ct);
                }

                // A boost adds logical agents, not physical sessions. When the project's worker
                // reports an effective session capacity, the boost may not push the roster past
                // it: the extra agents would only queue behind the worker lane and could produce
                // create-session timeouts.
                var capacity = await ReadCapacityAsync(db, project, ct);
                if (capacity.EffectiveSessions is { } effective && capacity.AvailableSessions <= 0)
                {
                    return TemporaryBoostResult.Failed(
                        $"The project worker can serve {effective} concurrent session(s); the roster already uses {capacity.ExistingAgents}. The boost was not started.");
                }

                var requested = count;
                var effectiveCount = capacity.EffectiveSessions is not null
                    ? Math.Min(count, capacity.AvailableSessions)
                    : count;

                var now = time.GetUtcNow();
                var until = now.AddMinutes(durationMinutes);
                var nextDesk = await db.Agents
                    .Where(agent => agent.ProjectId == projectId)
                    .Select(agent => (int?)agent.DeskIndex)
                    .MaxAsync(ct) ?? -1;

                var avatars = AgentAvatars.All;
                for (var index = 0; index < effectiveCount; index++)
                {
                    nextDesk++;
                    var avatar = avatars[(nextDesk + index) % avatars.Count];
                    db.Agents.Add(new AgentInstance
                    {
                        ProjectId = projectId,
                        RoleId = roleId,
                        DisplayName = $"Externist {nextDesk + 1}",
                        Initials = $"EX{nextDesk + 1}",
                        Color = "#fbbf24",
                        Avatar = avatar.Id,
                        DeskIndex = nextDesk,
                        State = AgentState.Idle,
                        StateChangedAt = now,
                        CostToday = 0m,
                        TemporaryUntil = until
                    });
                }

                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                return new TemporaryBoostResult(
                    null,
                    effectiveCount,
                    role.Name,
                    until,
                    RequestedCount: requested,
                    EffectiveCapacity: capacity.EffectiveSessions);
            },
            cancellationToken);

        if (result.Succeeded)
        {
            signal.Signal();
            events.NotifyChanged();
        }

        return result;
    }

    /// <summary>
    /// The worker cap that applies to a temporary boost in this project. A project without a
    /// worker has no physical cap from this service: the local OpenCode lane remains the limit.
    /// </summary>
    public async Task<TemporaryBoostCapacity> GetCapacityAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == projectId && row.ArchivedAt == null, cancellationToken);
        return project is null
            ? new TemporaryBoostCapacity(null, 0, MaxAgents)
            : await ReadCapacityAsync(db, project, cancellationToken);
    }

    private async Task<TemporaryBoostCapacity> ReadCapacityAsync(
        AtriumDbContext db,
        Project project,
        CancellationToken cancellationToken)
    {
        if (project.DefaultWorkerId is not { } workerId)
        {
            return new TemporaryBoostCapacity(null, 0, MaxAgents);
        }

        var worker = await db.Workers
            .AsNoTracking()
            .Where(row => row.Id == workerId && row.RevokedAt == null)
            .Select(row => new
            {
                row.EffectiveSessionCapacity,
                row.RecommendedSessionCapacity
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (worker is null)
        {
            return new TemporaryBoostCapacity(null, 0, MaxAgents);
        }

        var effective = WorkerHardwareCapacity.EffectiveOrDefault(
            worker.EffectiveSessionCapacity,
            worker.RecommendedSessionCapacity);

        // The cap belongs to the machine, not to one project. Every active agent that resolves to
        // this worker competes for the same sessions, including agents of other projects sharing
        // the worker. Counting only the current project would let two projects each boost up to the
        // full cap and oversubscribe the machine.
        var now = time.GetUtcNow();
        var existing = await db.Agents
            .CountAsync(
                agent => agent.Project.ArchivedAt == null
                    && (agent.TemporaryUntil == null || agent.TemporaryUntil > now)
                    && (agent.WorkerId == workerId
                        || (agent.WorkerId == null && agent.Project.DefaultWorkerId == workerId)),
                cancellationToken);

        return new TemporaryBoostCapacity(
            effective,
            existing,
            Math.Clamp(effective - existing, 0, MaxAgents));
    }

    public async Task<TemporaryBoostResult> StopAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        var agents = await db.Agents
            .Where(agent => agent.ProjectId == projectId
                && agent.TemporaryUntil != null
                && agent.TemporaryUntil > now)
            .ToListAsync(cancellationToken);

        if (agents.Count == 0)
        {
            return new TemporaryBoostResult(null, 0, null, null);
        }

        foreach (var agent in agents)
        {
            agent.TemporaryUntil = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        signal.Signal();
        events.NotifyChanged();
        return new TemporaryBoostResult(null, agents.Count, null, now);
    }

    public async Task<TemporaryBoostStatus?> GetActiveAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        var agents = await db.Agents
            .AsNoTracking()
            .Include(agent => agent.Role)
            .Where(agent => agent.ProjectId == projectId
                && agent.TemporaryUntil != null
                && agent.TemporaryUntil > now)
            .ToListAsync(cancellationToken);

        if (agents.Count == 0)
        {
            return null;
        }

        return new TemporaryBoostStatus(
            agents.Count,
            agents.Max(agent => agent.TemporaryUntil!.Value),
            agents
                .GroupBy(agent => agent.Role.Name)
                .OrderBy(group => group.Key)
                .Select(group => new TemporaryBoostRole(group.Key, group.Count()))
                .ToArray());
    }
}

public sealed record TemporaryBoostResult(
    string? Error,
    int Count,
    string? Role,
    DateTimeOffset? Until,
    int? RequestedCount = null,
    int? EffectiveCapacity = null)
{
    public bool Succeeded => Error is null;

    /// <summary>True when the worker cap lowered the number of externalists actually hired.</summary>
    public bool WasReduced => RequestedCount is { } requested && Count < requested;

    public static TemporaryBoostResult Failed(string error) => new(error, 0, null, null);
}

/// <summary>The worker session budget that limits a temporary boost.</summary>
/// <param name="EffectiveSessions">The worker cap, or null when no worker bounds the project.</param>
/// <param name="ExistingAgents">Project agents already assigned to that worker.</param>
/// <param name="AvailableSessions">How many extra agents the cap still allows, at most the boost maximum.</param>
public sealed record TemporaryBoostCapacity(
    int? EffectiveSessions,
    int ExistingAgents,
    int AvailableSessions);

public sealed record TemporaryBoostStatus(
    int Agents,
    DateTimeOffset Until,
    IReadOnlyList<TemporaryBoostRole> Roles);

public sealed record TemporaryBoostRole(string Role, int Agents);

/// <summary>The small form payload for the board's temporary boost.</summary>
public sealed record TemporaryBoostInput(Guid RoleId, int Count, int Minutes);
