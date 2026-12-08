using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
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
    TimeProvider time)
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
        if (count is < 1 or > MaxAgents)
        {
            return TemporaryBoostResult.Failed($"A boost can add 1 to {MaxAgents} externalists.");
        }

        if (durationMinutes is < MinMinutes or > MaxMinutes)
        {
            return TemporaryBoostResult.Failed(
                $"A boost lasts between {MinMinutes} and {MaxMinutes} minutes.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == projectId && row.ArchivedAt == null, cancellationToken);
        if (project is null)
        {
            return TemporaryBoostResult.Failed("The project is missing or archived.");
        }

        var role = await db.Roles
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == roleId, cancellationToken);
        if (role is null)
        {
            return TemporaryBoostResult.Failed("The selected role does not exist.");
        }

        // A boost adds logical agents, not physical sessions. When the project's worker reports an
        // effective session capacity, the boost may not push the roster past it: the extra agents
        // would only queue behind the worker lane and could produce create-session timeouts.
        var capacity = await ReadCapacityAsync(db, project, cancellationToken);
        if (capacity.EffectiveSessions is { } effective && capacity.AvailableSessions <= 0)
        {
            return TemporaryBoostResult.Failed(
                $"The project worker can serve {effective} concurrent session(s); the roster already uses {capacity.ExistingAgents}. The boost was not started.");
        }

        var requested = count;
        if (capacity.EffectiveSessions is not null)
        {
            count = Math.Min(count, capacity.AvailableSessions);
        }

        var now = time.GetUtcNow();
        var until = now.AddMinutes(durationMinutes);
        var nextDesk = await db.Agents
            .Where(agent => agent.ProjectId == projectId)
            .Select(agent => (int?)agent.DeskIndex)
            .MaxAsync(cancellationToken) ?? -1;

        var avatars = AgentAvatars.All;
        for (var index = 0; index < count; index++)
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

        await db.SaveChangesAsync(cancellationToken);
        signal.Signal();
        events.NotifyChanged();

        return new TemporaryBoostResult(
            null,
            count,
            role.Name,
            until,
            RequestedCount: requested,
            EffectiveCapacity: capacity.EffectiveSessions);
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

        var effective = await db.Workers
            .AsNoTracking()
            .Where(worker => worker.Id == workerId && worker.RevokedAt == null)
            .Select(worker => worker.EffectiveSessionCapacity)
            .SingleOrDefaultAsync(cancellationToken);

        if (effective is not > 0)
        {
            return new TemporaryBoostCapacity(null, 0, MaxAgents);
        }

        var existing = await db.Agents
            .CountAsync(
                agent => agent.ProjectId == project.Id
                    && (agent.WorkerId == null || agent.WorkerId == workerId)
                    && agent.Project.ArchivedAt == null,
                cancellationToken);

        return new TemporaryBoostCapacity(
            effective,
            existing,
            Math.Clamp(effective.Value - existing, 0, MaxAgents));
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
