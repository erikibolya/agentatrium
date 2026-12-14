namespace AgentAtrium.Core.Domain;

/// <summary>
/// The one rule that derives a goal's persisted status from its child tasks. It is deliberately
/// separate from <see cref="TaskStateMachine"/>: the state machine owns manual task transitions,
/// while a goal's status is a derived projection of its children.
/// </summary>
/// <remarks>
/// <para>
/// A child is closed when it is <see cref="WorkItemStatus.Done"/> or
/// <see cref="WorkItemStatus.Cancelled"/>; cancelled children do not keep a goal open. Every other
/// status is open. A goal with at least one open child must never be
/// <see cref="WorkItemStatus.Done"/>; when every child is closed the goal is Done.
/// </para>
/// <para>
/// A task with no children is not a goal: the rule returns <see langword="null"/> and leaves it
/// untouched. A goal that contradicts its children is corrected with a direct row write; no manual
/// transition is invented and no other manual state is rewritten.
/// </para>
/// </remarks>
public static class ParentGoalStatusRule
{
    /// <summary>Whether a child in this status counts as closed for its goal.</summary>
    public static bool IsClosed(WorkItemStatus status) =>
        status is WorkItemStatus.Done or WorkItemStatus.Cancelled;

    /// <summary>Whether a child in this status keeps its goal open.</summary>
    public static bool IsOpen(WorkItemStatus status) => !IsClosed(status);

    /// <summary>
    /// The status a goal must persist for <paramref name="childStatuses"/>: Done when every child is
    /// closed, Backlog when any child is still open. Returns <see langword="null"/> when the task has
    /// no children, because then it is not a goal.
    /// </summary>
    public static WorkItemStatus? Derive(IReadOnlyCollection<WorkItemStatus> childStatuses)
    {
        ArgumentNullException.ThrowIfNull(childStatuses);

        if (childStatuses.Count == 0)
        {
            return null;
        }

        return childStatuses.All(IsClosed) ? WorkItemStatus.Done : WorkItemStatus.Backlog;
    }

    /// <summary>
    /// The next persisted status for a goal, or <see langword="null"/> when the row already agrees
    /// with its children. Only two contradictions are corrected: a Done goal with an open child is
    /// reopened to Backlog, and a non-Done goal whose children are all closed is completed. A
    /// manually Cancelled goal is left alone, and a task without children is never changed.
    /// </summary>
    public static WorkItemStatus? Next(
        WorkItemStatus? currentStatus,
        IReadOnlyCollection<WorkItemStatus> childStatuses)
    {
        var derived = Derive(childStatuses);
        if (derived is null)
        {
            return null;
        }

        if (derived == WorkItemStatus.Done)
        {
            return currentStatus is WorkItemStatus.Done or WorkItemStatus.Cancelled
                ? null
                : WorkItemStatus.Done;
        }

        return currentStatus == WorkItemStatus.Done ? WorkItemStatus.Backlog : null;
    }
}
