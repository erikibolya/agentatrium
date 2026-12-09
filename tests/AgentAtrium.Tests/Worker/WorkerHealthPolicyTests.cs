using AgentAtrium.Core.Workers;
using AgentAtrium.Worker.Core;

namespace AgentAtrium.Tests.Worker;

/// <summary>The shared worker presence classification and build identity parsing.</summary>
public sealed class WorkerHealthPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(30, WorkerHealthState.Online)]
    [InlineData(90, WorkerHealthState.Online)]
    [InlineData(91, WorkerHealthState.Stale)]
    [InlineData(180, WorkerHealthState.Stale)]
    [InlineData(181, WorkerHealthState.Offline)]
    public void Classify_UsesTheOnlineAndStaleWindows(int ageSeconds, WorkerHealthState expected)
    {
        var state = WorkerHealthPolicy.Classify(
            Now.AddSeconds(-ageSeconds),
            Now,
            revoked: false);

        Assert.Equal(expected, state);
    }

    [Fact]
    public void Classify_DistinguishesNeverSeenAndRevoked()
    {
        Assert.Equal(WorkerHealthState.NeverSeen, WorkerHealthPolicy.Classify(null, Now, false));
        Assert.Equal(
            WorkerHealthState.Revoked,
            WorkerHealthPolicy.Classify(Now, Now, revoked: true));
    }

    [Theory]
    [InlineData("1.2.3+abc1234", "abc1234")]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("1.2.3+", null)]
    [InlineData(null, null)]
    public void ParseCommit_ReadsTheSourceRevisionTail(string? informational, string? expected)
    {
        Assert.Equal(expected, WorkerBuildInfo.ParseCommit(informational));
    }
}
