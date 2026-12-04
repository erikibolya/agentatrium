using AgentAtrium.Supervisor;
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
    int MaxConcurrentRuns,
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
        status.MaxConcurrentRuns,
        new LoopWorkerResponse(
            status.Worker.IsAlive,
            status.Worker.WorkerId,
            status.Worker.Status,
            status.Worker.LastTick,
            status.Worker.ActiveTaskId,
            status.Worker.ActiveTasks,
            status.Worker.ActiveCount,
            status.Worker.MaxConcurrentRuns));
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
    Guid? ActiveTaskId,
    IReadOnlyList<Guid> ActiveTaskIds,
    int ActiveCount,
    int MaxConcurrentRuns);

/// <summary>Global supervisor settings exposed by the loop API.</summary>
public sealed record SupervisorSettingsResponse(
    int MaxConcurrentRuns,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy)
{
    public static SupervisorSettingsResponse From(SupervisorSettingsView settings) => new(
        settings.MaxConcurrentRuns,
        settings.UpdatedAt,
        settings.UpdatedBy);

    public static SupervisorSettingsResponse From(SupervisorSettingsResult result) =>
        From(result.Settings!);
}

/// <summary>Request body for <c>PUT /api/loop/settings</c>.</summary>
public sealed record SupervisorSettingsRequest(int MaxConcurrentRuns);

public sealed record LoopErrorResponse(string Error, string? Message);

/// <summary>Request body for the project review-mode switch.</summary>
public sealed record ReviewModeRequest(string? Mode);
