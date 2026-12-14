namespace AgentAtrium.Core.Domain;

public static class TaskStateMachine
{
    private static readonly IReadOnlyDictionary<WorkItemStatus, WorkItemStatus[]> Allowed =
        new Dictionary<WorkItemStatus, WorkItemStatus[]>
        {
            [WorkItemStatus.Backlog] = [WorkItemStatus.Ready, WorkItemStatus.Cancelled],
            [WorkItemStatus.Ready] = [WorkItemStatus.Running, WorkItemStatus.Backlog, WorkItemStatus.Cancelled],
            [WorkItemStatus.Running] =
            [
                WorkItemStatus.Review,
                WorkItemStatus.Ready,
                WorkItemStatus.Blocked,
                WorkItemStatus.Cancelled
            ],
            [WorkItemStatus.Review] =
            [
                WorkItemStatus.Done,
                WorkItemStatus.Ready,
                WorkItemStatus.Blocked,
                WorkItemStatus.Cancelled
            ],
            [WorkItemStatus.Blocked] = [WorkItemStatus.Ready, WorkItemStatus.Cancelled],
            [WorkItemStatus.Done] = [],
            [WorkItemStatus.Cancelled] = []
        };

    public static IReadOnlyList<WorkItemStatus> Next(WorkItemStatus from) => Allowed[from];

    public static bool CanTransition(WorkItemStatus from, WorkItemStatus to) => Allowed[from].Contains(to);

    public static bool IsTerminal(WorkItemStatus status) =>
        status is WorkItemStatus.Done or WorkItemStatus.Cancelled;

    public static WorkItemStatus Transition(WorkItemStatus from, WorkItemStatus to)
    {
        if (!CanTransition(from, to))
        {
            throw new InvalidOperationException($"Cannot transition a task from {from} to {to}.");
        }

        return to;
    }

    /// <summary>
    /// The dedicated read-only audit completion: Running -> Done without Review. It is not in the
    /// normal transition table, so a builder or implementation task can never take this path.
    /// </summary>
    public static WorkItemStatus CompleteAudit(WorkItemStatus from)
    {
        if (from != WorkItemStatus.Running)
        {
            throw new InvalidOperationException(
                $"An audit task can complete only from Running, not {from}.");
        }

        return WorkItemStatus.Done;
    }
}
