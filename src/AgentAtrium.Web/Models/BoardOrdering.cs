namespace AgentAtrium.Web.Models;

/// <summary>
/// The one board order used by the dashboard read model and the Home page: priority 1 first, then
/// the oldest task. The queue claims in the same order, so the next task to run is listed first.
/// <see cref="TaskCard.StartedAt"/> deliberately does not participate: a released or recovered
/// task is back in the queue with no start time and must neither float nor sink on the board.
/// </summary>
public static class BoardOrdering
{
    public static IReadOnlyList<TaskCard> Sort(IEnumerable<TaskCard> tasks)
    {
        ArgumentNullException.ThrowIfNull(tasks);

        return tasks
            .OrderBy(task => task.Priority)
            .ThenBy(task => task.CreatedAt)
            .ToList();
    }
}
