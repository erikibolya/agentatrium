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

        return new TemporaryBoostResult(null, count, role.Name, until);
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
    DateTimeOffset? Until)
{
    public bool Succeeded => Error is null;

    public static TemporaryBoostResult Failed(string error) => new(error, 0, null, null);
}

public sealed record TemporaryBoostStatus(
    int Agents,
    DateTimeOffset Until,
    IReadOnlyList<TemporaryBoostRole> Roles);

public sealed record TemporaryBoostRole(string Role, int Agents);

/// <summary>The small form payload for the board's temporary boost.</summary>
public sealed record TemporaryBoostInput(Guid RoleId, int Count, int Minutes);
