using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Supervisor;

namespace AgentAtrium.Web.Models;

public sealed record DashboardSnapshot(
    Guid? ProjectId,
    string ProjectName,
    string ProjectPath,
    string Branch,
    IReadOnlyList<AgentCard> Agents,
    IReadOnlyList<TaskCard> Tasks,
    OpenCodeHealth OpenCode,
    int SessionCount,
    SupervisorSnapshot Supervisor,
    bool IsDemo);

public sealed record AgentCard(
    Guid Id,
    string Name,
    string Role,
    string Initials,
    string Color,
    AgentState State,
    string? CurrentTask,
    int DeskIndex,
    DateTimeOffset? StateChangedAt,
    decimal CostToday);

public sealed record TaskCard(
    Guid Id,
    string Title,
    string Role,
    WorkItemStatus Status,
    int Priority,
    string? AgentName,
    string? AgentInitials,
    string? AgentColor,
    DateTimeOffset? StartedAt,
    string? Description,
    DateTimeOffset CreatedAt);
