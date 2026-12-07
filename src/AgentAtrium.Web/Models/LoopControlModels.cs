using AgentAtrium.Core.Domain;
using AgentAtrium.Supervisor;

namespace AgentAtrium.Web.Models;

/// <summary>
/// Typed result of reading or changing a project loop. A failed action always carries a message a
/// human can read; it never carries a fabricated or optimistic status.
/// </summary>
public sealed record LoopControlResult(
    LoopStatusView? Status,
    LoopControlError Error,
    string? Message)
{
    public bool Succeeded => Error == LoopControlError.None && Status is not null;

    public static LoopControlResult Success(LoopStatusView status) =>
        new(status, LoopControlError.None, null);

    public static LoopControlResult Failure(LoopControlError error, string message) =>
        new(null, error, message);
}

public enum LoopControlError
{
    None,
    ProjectNotFound,
    InvalidState,
    Conflict
}

/// <summary>The durable loop row together with the runtime evidence the board shows.</summary>
public sealed record LoopStatusView(
    Guid ProjectId,
    string ProjectName,
    ReviewMode ReviewMode,
    LoopStatus Status,
    LoopStopReason? StopReason,
    string? StopDetail,
    DateTimeOffset? StartedAt,
    DateTimeOffset? DeadlineAt,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    DateTimeOffset? LastHeartbeatAt,
    int ReadyCount,
    int ActiveRunCount,
    LoopActiveTask? ActiveTask,
    int ProjectCapacity,
    IReadOnlyList<RoleCapacityView> RoleCapacities,
    SupervisorSnapshot Worker,
    decimal ProjectBudgetUsd = 0m,
    decimal? DailyBudgetUsd = null,
    decimal ProjectSpentUsd = 0m,
    decimal SpentTodayUsd = 0m);

public sealed record LoopActiveTask(
    Guid TaskId,
    string Title,
    RunStatus RunStatus,
    DateTimeOffset StartedAt);
