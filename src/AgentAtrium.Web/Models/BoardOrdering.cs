namespace AgentAtrium.Web.Models;

/// <summary>
/// The board order used by the dashboard read model and the Home page: an optional leading band,
/// then priority 1 first, the oldest task and finally the id. The queue claims in the same order,
/// so the next task to run is listed first. <see cref="TaskCard.StartedAt"/> deliberately does not
/// participate: a released or recovered task is back in the queue with no start time and must
/// neither float nor sink on the board.
/// </summary>
public static class BoardOrdering
{
    public static IReadOnlyList<TaskCard> Sort(IEnumerable<TaskCard> tasks) => Sort(tasks, _ => 0);

    /// <summary>
    /// Orders by <paramref name="leadingRank"/> first, then priority, creation time and id. The
    /// In progress tab uses rank 0 for Review/Blocked/terminal incomplete goals and rank 1 for
    /// Running work; the Queued tab uses a constant rank so priority leads.
    /// </summary>
    public static IReadOnlyList<TaskCard> Sort(
        IEnumerable<TaskCard> tasks,
        Func<TaskCard, int> leadingRank)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(leadingRank);

        return tasks
            .OrderBy(leadingRank)
            .ThenBy(task => task.Priority)
            .ThenBy(task => task.CreatedAt)
            .ThenBy(task => task.Id)
            .ToList();
    }
}
