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
    Conflict,

    /// <summary>The caller can read the project but is not an administrator for this loop action.</summary>
    Forbidden
}

/// <summary>
/// The durable loop row together with the runtime evidence the board shows. <see cref="UpdatedAt"/>
/// and <see cref="UpdatedBy"/> are null when the project has no persisted loop row yet; the board
/// says so explicitly instead of inventing a timestamp or an actor that never wrote the row.
/// </summary>
public sealed record LoopStatusView(
    Guid ProjectId,
    string ProjectName,
    ReviewMode ReviewMode,
    LoopStatus Status,
    LoopStopReason? StopReason,
    string? StopDetail,
    DateTimeOffset? StartedAt,
    DateTimeOffset? DeadlineAt,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy,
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
    decimal SpentTodayUsd = 0m,
    IReadOnlyList<ProjectShareView>? ProjectShares = null,
    ProjectPlatformHealthView? PlatformHealth = null)
{
    /// <summary>
    /// The fair-share plan from the last scheduling decision with human-readable project names. A
    /// status built without worker evidence (a direct test view or an older caller) has no shares
    /// and the panel hides the section rather than inventing one.
    /// </summary>
    public IReadOnlyList<ProjectShareView> Shares => ProjectShares ?? [];

    /// <summary>The project's assigned worker health; empty when the caller has no maintenance view.</summary>
    public IReadOnlyList<ProjectWorkerHealthView> WorkerHealth => PlatformHealth?.Workers ?? [];
}

/// <summary>
/// One project's builder share in the live pool, named so the loop panel can tell a human which
/// project holds a slot and which one is waiting. <see cref="IsCurrentProject"/> marks the project
/// the panel is rendered for.
/// </summary>
public sealed record ProjectShareView(
    Guid ProjectId,
    string ProjectName,
    int Slots,
    int Active,
    bool Waiting,
    bool Eligible,
    bool IsCurrentProject)
{
    /// <summary>
    /// True when the project is still finishing more runs than its current share, so it cannot
    /// start another run until it drains back to the share. The panel names this state instead of
    /// showing it as if the project were simply at its share.
    /// </summary>
    public bool OverShare => Eligible && Active > Slots;
}

public sealed record LoopActiveTask(
    Guid TaskId,
    string Title,
    RunStatus RunStatus,
    DateTimeOffset StartedAt);
