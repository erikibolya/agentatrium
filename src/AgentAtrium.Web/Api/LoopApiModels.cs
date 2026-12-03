using AgentAtrium.Web.Models;

namespace AgentAtrium.Web.Api;

/// <summary>JSON shape returned by the loop endpoints. Enums are strings so the payload is stable.</summary>
public sealed record LoopStatusResponse(
    Guid ProjectId,
    string ProjectName,
    string ReviewMode,
    string Status,
    string? StopReason,
    string? StopDetail,
    DateTimeOffset? StartedAt,
    DateTimeOffset? DeadlineAt,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    DateTimeOffset? LastHeartbeatAt,
    int ReadyCount,
    int ActiveRunCount,
    LoopActiveTaskResponse? ActiveTask,
    LoopWorkerResponse Worker)
{
    public static LoopStatusResponse From(LoopStatusView status) => new(
        status.ProjectId,
        status.ProjectName,
        status.ReviewMode.ToString(),
        status.Status.ToString(),
        status.StopReason?.ToString(),
        status.StopDetail,
        status.StartedAt,
        status.DeadlineAt,
        status.UpdatedAt,
        status.UpdatedBy,
        status.LastHeartbeatAt,
        status.ReadyCount,
        status.ActiveRunCount,
        status.ActiveTask is { } task
            ? new LoopActiveTaskResponse(task.TaskId, task.Title, task.RunStatus.ToString(), task.StartedAt)
            : null,
        new LoopWorkerResponse(
            status.Worker.IsAlive,
            status.Worker.WorkerId,
            status.Worker.Status,
            status.Worker.LastTick,
            status.Worker.ActiveTaskId));
}

public sealed record LoopActiveTaskResponse(
    Guid TaskId,
    string Title,
    string RunStatus,
    DateTimeOffset StartedAt);

public sealed record LoopWorkerResponse(
    bool IsAlive,
    string WorkerId,
    string Status,
    DateTimeOffset? LastTick,
    Guid? ActiveTaskId);

public sealed record LoopErrorResponse(string Error, string? Message);

/// <summary>Request body for the project review-mode switch.</summary>
public sealed record ReviewModeRequest(string? Mode);
