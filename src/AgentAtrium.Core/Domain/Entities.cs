namespace AgentAtrium.Core.Domain;

public sealed class Project
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string RepoPath { get; set; } = string.Empty;
    public string DefaultBranch { get; set; } = "main";
    public string? SetupCommand { get; set; }
    public string? VerifyCommand { get; set; }
    public decimal BudgetUsd { get; set; } = 25m;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<AgentInstance> Agents { get; set; } = [];
    public List<TaskItem> Tasks { get; set; } = [];
}

public sealed class Role
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string AgentName { get; set; } = string.Empty;
    public string? Model { get; set; }
    public string SystemPrompt { get; set; } = string.Empty;
    public string PermissionsJson { get; set; } = "{}";
    public List<AgentInstance> Agents { get; set; } = [];
}

public sealed class AgentInstance
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;
    public Guid RoleId { get; set; }
    public Role Role { get; set; } = null!;
    public string DisplayName { get; set; } = string.Empty;
    public string Initials { get; set; } = string.Empty;
    public string Color { get; set; } = "#b8f36b";
    public int DeskIndex { get; set; }
    public AgentState State { get; set; } = AgentState.Idle;
    public string? CurrentTask { get; set; }
    public DateTimeOffset? StateChangedAt { get; set; }
    public decimal CostToday { get; set; }
    public List<Run> Runs { get; set; } = [];
}

public sealed class TaskItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;
    public Guid? RoleId { get; set; }
    public Role? Role { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string AcceptanceCriteria { get; set; } = string.Empty;
    public WorkItemStatus Status { get; set; } = WorkItemStatus.Backlog;
    public int Priority { get; set; } = 3;
    public int Attempts { get; set; }
    public int MaxAttempts { get; set; } = 3;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public List<Run> Runs { get; set; } = [];
}

public sealed class Run
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TaskId { get; set; }
    public TaskItem Task { get; set; } = null!;
    public Guid AgentInstanceId { get; set; }
    public AgentInstance Agent { get; set; } = null!;
    public string? OpenCodeSessionId { get; set; }
    public RunStatus Status { get; set; } = RunStatus.Starting;
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAt { get; set; }
    public decimal CostUsd { get; set; }
    public long Tokens { get; set; }
    public string? Summary { get; set; }
    public List<RunEvent> Events { get; set; } = [];
    public List<Approval> Approvals { get; set; } = [];
}

public sealed class RunEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RunId { get; set; }
    public Run Run { get; set; } = null!;
    public string Type { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class Approval
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RunId { get; set; }
    public Run Run { get; set; } = null!;
    public string Kind { get; set; } = "permission";
    public string PayloadJson { get; set; } = "{}";
    public ApprovalStatus Status { get; set; } = ApprovalStatus.Pending;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DecidedAt { get; set; }
}
