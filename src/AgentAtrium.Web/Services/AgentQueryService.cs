using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Mcp;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>Filters for the read-only agent roster.</summary>
public sealed record AgentListQuery(
    Guid? ProjectId = null,
    string? State = null,
    string? Search = null,
    int Limit = ReadPaging.DefaultLimit,
    int Offset = 0);

/// <summary>
/// The canonical agent roster read. It exposes persisted state and the current task label only;
/// worker tokens, role prompts and provider credentials are never loaded into the DTO.
/// </summary>
public sealed class AgentQueryService(IDbContextFactory<AtriumDbContext> factory)
{
    public async Task<PageResult<AgentRead>> ListAsync(
        AgentListQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var (limit, offset) = ReadPaging.Normalize(query.Limit, query.Offset);
        var state = ParseState(query.State);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var agents = db.Agents
            .AsNoTracking()
            .Include(agent => agent.Project)
            .Include(agent => agent.Role)
            .AsQueryable();

        if (query.ProjectId is { } projectId)
        {
            agents = agents.Where(agent => agent.ProjectId == projectId);
        }

        if (state is { } selectedState)
        {
            agents = agents.Where(agent => agent.State == selectedState);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var pattern = $"%{EscapeLike(query.Search.Trim())}%";
            agents = agents.Where(agent =>
                EF.Functions.ILike(agent.DisplayName, pattern) ||
                EF.Functions.ILike(agent.Role.Name, pattern) ||
                (agent.CurrentTask != null && EF.Functions.ILike(agent.CurrentTask, pattern)));
        }

        var total = await agents.CountAsync(cancellationToken);

        var rows = await agents
            .OrderBy(agent => agent.Project.Name)
            .ThenBy(agent => agent.DeskIndex)
            .ThenBy(agent => agent.Id)
            .Skip(offset)
            .Take(limit)
            .Select(agent => new
            {
                agent.Id,
                agent.ProjectId,
                ProjectName = agent.Project.Name,
                agent.DisplayName,
                Role = agent.Role.Name,
                agent.Initials,
                agent.Color,
                agent.State,
                agent.CurrentTask,
                agent.DeskIndex,
                agent.StateChangedAt,
                agent.CostToday
            })
            .ToListAsync(cancellationToken);

        var items = rows.Select(agent => new AgentRead(
            agent.Id,
            agent.ProjectId,
            agent.ProjectName,
            agent.DisplayName,
            agent.Role,
            agent.Initials,
            agent.Color,
            agent.State.ToString(),
            McpRedaction.Text(agent.CurrentTask),
            agent.DeskIndex,
            agent.StateChangedAt,
            agent.CostToday)).ToArray();

        return new PageResult<AgentRead>(items, total, limit, offset);
    }

    public async Task<AgentRead> GetAsync(Guid agentId, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var agent = await db.Agents
            .AsNoTracking()
            .Where(row => row.Id == agentId)
            .Select(row => new
            {
                row.Id,
                row.ProjectId,
                ProjectName = row.Project.Name,
                row.DisplayName,
                Role = row.Role.Name,
                row.Initials,
                row.Color,
                row.State,
                row.CurrentTask,
                row.DeskIndex,
                row.StateChangedAt,
                row.CostToday
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (agent is null)
        {
            throw new AtriumReadException($"Agent '{agentId}' was not found.");
        }

        return new AgentRead(
            agent.Id,
            agent.ProjectId,
            agent.ProjectName,
            agent.DisplayName,
            agent.Role,
            agent.Initials,
            agent.Color,
            agent.State.ToString(),
            McpRedaction.Text(agent.CurrentTask),
            agent.DeskIndex,
            agent.StateChangedAt,
            agent.CostToday);
    }

    private static AgentState? ParseState(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (Enum.TryParse<AgentState>(value.Trim(), ignoreCase: true, out var state) &&
            Enum.IsDefined(state))
        {
            return state;
        }

        throw new AtriumReadException(
            $"Unknown agent state '{value}'. Valid values: {string.Join(", ", Enum.GetNames<AgentState>())}.");
    }

    private static string EscapeLike(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);
}
