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
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy,
    DateTimeOffset? LastHeartbeatAt,
    int ReadyCount,
    int ActiveRunCount,
    LoopActiveTaskResponse? ActiveTask,
    int Capacity,
    int ProjectCapacity,
    IReadOnlyList<RoleCapacityResponse> Roles,
    LoopWorkerResponse Worker,
    LoopPlatformHealthResponse? PlatformHealth = null,
    LoopSupervisorLeaseResponse? SupervisorLease = null)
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
        status.Worker.Capacity,
        status.ProjectCapacity,
        status.RoleCapacities
            .Select(role => new RoleCapacityResponse(role.Role, role.Agents, role.Busy, role.Available))
            .ToArray(),
        new LoopWorkerResponse(
            status.Worker.IsAlive,
            status.Worker.WorkerId,
            status.Worker.Status,
            status.Worker.LastTick,
            status.Worker.ActiveTaskId,
            status.Worker.ActiveTasks,
            status.Worker.ActiveCount,
            status.Worker.Capacity,
            status.Shares.Count > 0
                ? status.Shares
                    .Select(share => new LoopProjectShareResponse(
                        share.ProjectId,
                        share.Slots,
                        share.Active,
                        share.Waiting,
                        share.Eligible,
                        share.ProjectName))
                    .ToArray()
                : status.Worker.Loads
                    .Select(load => new LoopProjectShareResponse(
                        load.ProjectId,
                        load.Slots,
                        load.Active,
                        load.Waiting,
                        load.Eligible))
                    .ToArray()),
            status.PlatformHealth is { } health
                ? new LoopPlatformHealthResponse(
                    health.State,
                    // A paused or idle loop may carry a typed reason internally; it is not an
                    // attention reason and must not read as one in the payload.
                    health.EffectiveAttentionReason,
                    health.Detail,
                    health.Workers
                        .Select(worker => new LoopWorkerHealthResponse(
                            worker.WorkerId,
                            worker.Name,
                            worker.Health,
                            worker.Assignment,
                            worker.BuildCommit,
                            worker.LastSeenAt,
                            worker.HeartbeatAge,
                            worker.ExpectedBuildCommit,
                            worker.BuildState,
                            worker.BuildDriftReason,
                            worker.IsStaleWorker))
                        .ToArray(),
                    health.NeedsAttention,
                    health.ClaimsBlocked)
                : null,
            status.Worker.Lease is { } lease
                ? new LoopSupervisorLeaseResponse(
                    lease.IsOwner,
                    lease.InstanceId,
                    lease.OwnerId,
                    lease.WorkerId,
                    lease.LeaseExpiresAt,
                    lease.AcquiredAt,
                    lease.ReleasedAt,
                    lease.UpdatedAt,
                    lease.State,
                    lease.LastError)
                : null);
}

/// <summary>
/// Durable supervisor lease evidence on the loop status: only <see cref="IsOwner"/> may schedule work
/// or mutate the shared checkout, and <see cref="LeaseExpiresAt"/> says when a passive process may
/// take over.
/// </summary>
public sealed record LoopSupervisorLeaseResponse(
    bool IsOwner,
    string InstanceId,
    string? OwnerId,
    string? WorkerId,
    DateTimeOffset? LeaseExpiresAt,
    DateTimeOffset? AcquiredAt,
    DateTimeOffset? ReleasedAt,
    DateTimeOffset? UpdatedAt,
    string State,
    string? LastError = null);

public sealed record LoopPlatformHealthResponse(
    string State,
    string? AttentionReason,
    string? Detail,
    IReadOnlyList<LoopWorkerHealthResponse> Workers,
    bool NeedsAttention = false,
    bool ClaimsBlocked = false);

/// <summary>One project worker's reported build commit and heartbeat age.</summary>
public sealed record LoopWorkerHealthResponse(
    Guid WorkerId,
    string Name,
    string Health,
    string Assignment,
    string? BuildCommit,
    DateTimeOffset? LastSeenAt,
    TimeSpan? HeartbeatAge,
    string? ExpectedBuildCommit = null,
    string BuildState = nameof(AgentAtrium.Core.Workers.WorkerBuildState.Unknown),
    string? BuildDriftReason = null,
    bool IsStaleWorker = false);

public sealed record LoopActiveTaskResponse(
    Guid TaskId,
    string Title,
    string RunStatus,
    DateTimeOffset StartedAt);

/// <summary>Read-only per-role capacity derived from the persisted roster.</summary>
public sealed record RoleCapacityResponse(string Role, int Agents, int Busy, int Available);

public sealed record LoopWorkerResponse(
    bool IsAlive,
    string WorkerId,
    string Status,
    DateTimeOffset? LastTick,
    Guid? ActiveTaskId,
    IReadOnlyList<Guid> ActiveTaskIds,
    int ActiveCount,
    int Capacity,
    IReadOnlyList<LoopProjectShareResponse> ProjectShares);

/// <summary>
/// The builder-slot share one project holds in the current scheduling decision. An eligible project
/// with fewer active pipelines than slots (or with zero slots because there are more ready projects
/// than free slots) is waiting for the next free slot. An ineligible project still holding a
/// draining run is reported with <see cref="Eligible"/> false and no slots, which explains where a
/// reserved slot went. <see cref="ProjectName"/> is the resolved label the loop panel shows; it is
/// null when the payload was built from a snapshot without the web-layer project lookup.
/// </summary>
public sealed record LoopProjectShareResponse(
    Guid ProjectId,
    int Slots,
    int Active,
    bool Waiting,
    bool Eligible = true,
    string? ProjectName = null)
{
    /// <summary>
    /// True when the project is still finishing more runs than its current share. It cannot start
    /// another one; the next freed slot belongs to the project waiting behind it.
    /// </summary>
    public bool OverShare => Eligible && Active > Slots;
}

public sealed record LoopErrorResponse(string Error, string? Message);

/// <summary>
/// Request body for the project review-mode switch. <see cref="Mode"/> is the desired mode.
/// <see cref="ExpectedMode"/> is optional: when present the switch only applies if the persisted
/// project mode still matches it, so a stale client cannot overwrite another admin's change.
/// </summary>
public sealed record ReviewModeRequest(string? Mode, string? ExpectedMode = null);
