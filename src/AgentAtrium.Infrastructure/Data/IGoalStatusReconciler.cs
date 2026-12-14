using AgentAtrium.Core.Domain;

namespace AgentAtrium.Infrastructure.Data;

/// <summary>One reconciliation write that changed a goal's persisted status.</summary>
public sealed record GoalStatusChange(
    Guid GoalId,
    WorkItemStatus From,
    WorkItemStatus To,
    DateTimeOffset? CompletedAt);

/// <summary>
/// Applies <see cref="ParentGoalStatusRule"/> to persisted task rows. The supervisor tick and the
/// task lifecycle both call this one service, so the board and the API read a status that already
/// agrees with the goal's children.
/// </summary>
public interface IGoalStatusReconciler
{
    /// <summary>Reconciles the goal that owns <paramref name="childTaskId"/>, if any.</summary>
    Task<GoalStatusChange?> ReconcileParentAsync(
        Guid childTaskId,
        CancellationToken cancellationToken = default);

    /// <summary>Reconciles one goal, whether or not it currently has children.</summary>
    Task<GoalStatusChange?> ReconcileGoalAsync(
        Guid goalId,
        CancellationToken cancellationToken = default);

    /// <summary>Reconciles the task as a goal and then the goal that owns it, if any.</summary>
    Task<IReadOnlyList<GoalStatusChange>> ReconcileForTaskAsync(
        Guid taskId,
        CancellationToken cancellationToken = default);

    /// <summary>Reconciles every goal in the project. Returns the rows that changed.</summary>
    Task<IReadOnlyList<GoalStatusChange>> ReconcileProjectAsync(
        Guid projectId,
        CancellationToken cancellationToken = default);

    /// <summary>Reconciles every goal with at least one child. Returns the rows that changed.</summary>
    Task<IReadOnlyList<GoalStatusChange>> ReconcileAllAsync(
        CancellationToken cancellationToken = default);
}
