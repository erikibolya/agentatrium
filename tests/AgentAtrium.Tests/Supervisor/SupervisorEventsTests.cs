using AgentAtrium.Supervisor;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Supervisor;

public sealed class SupervisorEventsTests
{
    [Fact]
    public void NotifyChanged_InvokesEverySubscriberEvenWhenOneThrows()
    {
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var first = 0;
        var second = 0;

        events.Changed += () =>
        {
            first++;
            throw new InvalidOperationException("subscriber failed on purpose");
        };
        events.Changed += () => second++;

        events.NotifyChanged();

        Assert.Equal(1, first);
        Assert.Equal(1, second);
    }

    [Fact]
    public void NotifyChanged_WithoutSubscribers_DoesNothing()
    {
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);

        events.NotifyChanged();
    }
}
