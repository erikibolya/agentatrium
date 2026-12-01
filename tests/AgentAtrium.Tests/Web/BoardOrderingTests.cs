using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Models;

namespace AgentAtrium.Tests.Web;

public sealed class BoardOrderingTests
{
    [Fact]
    public void Sort_OrdersByPriorityThenCreatedAtAndIgnoresStartedAt()
    {
        var now = DateTimeOffset.UtcNow;
        var queuedLater = Card("queued-later", priority: 1, createdAt: now.AddMinutes(-5), startedAt: null);
        var startedEarlier = Card("started-earlier", priority: 1, createdAt: now.AddMinutes(-10), startedAt: now.AddMinutes(-9));
        var low = Card("low", priority: 2, createdAt: now.AddMinutes(-30), startedAt: null);

        var sorted = BoardOrdering.Sort([queuedLater, low, startedEarlier]);

        Assert.Equal(
            ["started-earlier", "queued-later", "low"],
            sorted.Select(task => task.Title).ToArray());
        Assert.Equal([1, 1, 2], sorted.Select(task => task.Priority).ToArray());
    }

    private static TaskCard Card(
        string title,
        int priority,
        DateTimeOffset createdAt,
        DateTimeOffset? startedAt) =>
        new(
            Guid.NewGuid(),
            title,
            "Programmer",
            WorkItemStatus.Ready,
            priority,
            null,
            null,
            null,
            startedAt,
            "test",
            createdAt);
}
