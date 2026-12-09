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
    public void Classify_DerivesBothWindowsFromTheReportedHeartbeatInterval()
    {
        // A worker configured to beat every 120 seconds is healthy at 150 seconds: it has not
        // missed a beat yet, so neither the default 90-second warning window nor the fixed
        // 180-second presence window may call it offline.
        Assert.Equal(
            WorkerHealthState.Online,
            WorkerHealthPolicy.Classify(Now.AddSeconds(-150), Now, revoked: false, heartbeatSeconds: 120));
        Assert.Equal(
            WorkerHealthState.Online,
            WorkerHealthPolicy.Classify(Now.AddSeconds(-181), Now, revoked: false, heartbeatSeconds: 120));

        // It goes offline only after three full intervals (360 seconds).
        Assert.Equal(
            WorkerHealthState.Online,
            WorkerHealthPolicy.Classify(Now.AddSeconds(-360), Now, revoked: false, heartbeatSeconds: 120));
        Assert.Equal(
            WorkerHealthState.Offline,
            WorkerHealthPolicy.Classify(Now.AddSeconds(-361), Now, revoked: false, heartbeatSeconds: 120));

        // The default 30-second heartbeat keeps the documented 90-second warning window.
        Assert.Equal(TimeSpan.FromSeconds(90), WorkerHealthPolicy.StaleAfterFor(30));
        Assert.Equal(TimeSpan.FromSeconds(90), WorkerHealthPolicy.StaleAfterFor(null));
        Assert.Equal(TimeSpan.FromSeconds(360), WorkerHealthPolicy.StaleAfterFor(120));
        Assert.Equal(TimeSpan.FromSeconds(360), WorkerHealthPolicy.OnlineWindowFor(120));
    }

    [Fact]
    public void Classify_SlowWorkerStaysOnlineUntilThreeIntervalsHavePassed()
    {
        // The finding's example: a healthy 300-second worker must not be called offline at 200 s.
        Assert.Equal(
            WorkerHealthState.Online,
            WorkerHealthPolicy.Classify(Now.AddSeconds(-200), Now, revoked: false, heartbeatSeconds: 300));
        Assert.Equal(
            WorkerHealthState.Online,
            WorkerHealthPolicy.Classify(Now.AddSeconds(-900), Now, revoked: false, heartbeatSeconds: 300));
        Assert.Equal(
            WorkerHealthState.Offline,
            WorkerHealthPolicy.Classify(Now.AddSeconds(-901), Now, revoked: false, heartbeatSeconds: 300));
        Assert.Equal(TimeSpan.FromSeconds(900), WorkerHealthPolicy.OnlineWindowFor(300));
    }

    [Fact]
    public void Classify_LegacyWorkerWithoutAnIntervalKeepsTheDefaultWindow()
    {
        Assert.Equal(TimeSpan.FromSeconds(180), WorkerHealthPolicy.OnlineWindowFor(null));
        Assert.Equal(TimeSpan.FromSeconds(180), WorkerHealthPolicy.OnlineWindowFor(0));
        Assert.Equal(
            WorkerHealthState.Stale,
            WorkerHealthPolicy.Classify(Now.AddSeconds(-180), Now, revoked: false));
        Assert.Equal(
            WorkerHealthState.Offline,
            WorkerHealthPolicy.Classify(Now.AddSeconds(-181), Now, revoked: false));
    }

    [Theory]
    [InlineData(5000, 3600, 10800)]
    [InlineData(int.MaxValue, 3600, 10800)]
    [InlineData(-30, null, 180)]
    public void OnlineWindow_EnforcesTheMaximumHeartbeatInterval(
        int reportedSeconds,
        int? expectedEffective,
        int expectedWindowSeconds)
    {
        Assert.Equal(expectedEffective, WorkerTokens.EffectiveHeartbeatSeconds(reportedSeconds));
        Assert.Equal(expectedWindowSeconds, WorkerTokens.OnlineSecondsFor(reportedSeconds));
        Assert.Equal(
            TimeSpan.FromSeconds(expectedWindowSeconds),
            WorkerHealthPolicy.OnlineWindowFor(reportedSeconds));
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
