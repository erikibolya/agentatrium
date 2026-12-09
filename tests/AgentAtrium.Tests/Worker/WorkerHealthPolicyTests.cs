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
    public void Classify_DerivesTheStaleWindowFromTheReportedHeartbeatInterval()
    {
        // A worker configured to beat every 120 seconds is healthy at 150 seconds: it has not
        // missed a beat yet, so the default 90-second warning window must not call it stale.
        Assert.Equal(
            WorkerHealthState.Online,
            WorkerHealthPolicy.Classify(Now.AddSeconds(-150), Now, revoked: false, heartbeatSeconds: 120));

        // It still goes offline once the fixed presence window passes.
        Assert.Equal(
            WorkerHealthState.Offline,
            WorkerHealthPolicy.Classify(Now.AddSeconds(-181), Now, revoked: false, heartbeatSeconds: 120));

        // The default 30-second heartbeat keeps the documented 90-second warning window.
        Assert.Equal(TimeSpan.FromSeconds(90), WorkerHealthPolicy.StaleAfterFor(30));
        Assert.Equal(TimeSpan.FromSeconds(90), WorkerHealthPolicy.StaleAfterFor(null));
        Assert.Equal(TimeSpan.FromSeconds(360), WorkerHealthPolicy.StaleAfterFor(120));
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
    [InlineData("1.2.3", null)]
    [InlineData("  1.2.3  ", null)]
    [InlineData("1.2.3+", null)]
    [InlineData(null, null)]
    public void ParseCommit_ReadsTheSourceRevisionTail(string? informational, string? expected)
    {
        Assert.Equal(expected, WorkerBuildInfo.ParseCommit(informational));
    }
}
