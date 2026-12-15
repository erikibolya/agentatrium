using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Worktrees;

namespace AgentAtrium.Tests.Worktrees;

public sealed class PublishBatchPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Stable_PublishesAnyPendingWorkAsSoonAsTheProjectIsQuiet()
    {
        var decision = PublishBatchPolicy.Decide(
            PublishPolicy.Stable,
            minCommits: 5,
            maxAgeMinutes: 60,
            pendingCommitCount: 1,
            oldestPendingCommitAt: Now.AddMinutes(-1),
            projectIdle: true,
            manualRequested: false,
            Now);

        Assert.True(decision.ShouldPublish);
        Assert.Equal(PublishBatchTrigger.StableAhead, decision.Trigger);
    }

    [Fact]
    public void Rapid_BelowThresholdWithActiveWork_WaitsAndNamesTheNextTrigger()
    {
        var oldest = Now.AddMinutes(-12);
        var decision = PublishBatchPolicy.Decide(
            PublishPolicy.Rapid,
            minCommits: 5,
            maxAgeMinutes: 60,
            pendingCommitCount: 2,
            oldestPendingCommitAt: oldest,
            projectIdle: false,
            manualRequested: false,
            Now);

        Assert.False(decision.ShouldPublish);
        Assert.Equal(PublishBatchTrigger.None, decision.Trigger);
        Assert.Equal(oldest.AddMinutes(60), decision.NextTriggerAt);
        Assert.Contains("2/5", decision.Reason);
        Assert.Contains("waiting", decision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rapid_CountThreshold_PublishesEvenWhenTheProjectIsBusy()
    {
        var decision = PublishBatchPolicy.Decide(
            PublishPolicy.Rapid,
            minCommits: 5,
            maxAgeMinutes: 60,
            pendingCommitCount: 5,
            oldestPendingCommitAt: Now.AddMinutes(-1),
            projectIdle: false,
            manualRequested: false,
            Now);

        Assert.True(decision.ShouldPublish);
        Assert.Equal(PublishBatchTrigger.Count, decision.Trigger);
        Assert.Contains("5/5", decision.Reason);
    }

    [Fact]
    public void Rapid_AgeThreshold_PublishesWhenOldestCommitReachesTheLimit()
    {
        var decision = PublishBatchPolicy.Decide(
            PublishPolicy.Rapid,
            minCommits: 5,
            maxAgeMinutes: 60,
            pendingCommitCount: 1,
            oldestPendingCommitAt: Now.AddMinutes(-60),
            projectIdle: false,
            manualRequested: false,
            Now);

        Assert.True(decision.ShouldPublish);
        Assert.Equal(PublishBatchTrigger.Age, decision.Trigger);
        Assert.Contains("60", decision.Reason);
    }

    [Fact]
    public void Rapid_IdleFlush_PublishesWhenQueueAndRunsAreQuiet()
    {
        var decision = PublishBatchPolicy.Decide(
            PublishPolicy.Rapid,
            minCommits: 5,
            maxAgeMinutes: 60,
            pendingCommitCount: 1,
            oldestPendingCommitAt: Now.AddMinutes(-1),
            projectIdle: true,
            manualRequested: false,
            Now);

        Assert.True(decision.ShouldPublish);
        Assert.Equal(PublishBatchTrigger.IdleFlush, decision.Trigger);
    }

    [Fact]
    public void Rapid_ManualRequest_PublishesBelowThresholdEvenWhenProjectIsBusy()
    {
        var decision = PublishBatchPolicy.Decide(
            PublishPolicy.Rapid,
            minCommits: 5,
            maxAgeMinutes: 60,
            pendingCommitCount: 1,
            oldestPendingCommitAt: Now.AddMinutes(-1),
            projectIdle: false,
            manualRequested: true,
            Now);

        Assert.True(decision.ShouldPublish);
        Assert.Equal(PublishBatchTrigger.Manual, decision.Trigger);
    }

    [Fact]
    public void NoPendingWork_NeverPublishes()
    {
        var decision = PublishBatchPolicy.Decide(
            PublishPolicy.Rapid,
            minCommits: 5,
            maxAgeMinutes: 60,
            pendingCommitCount: 0,
            oldestPendingCommitAt: null,
            projectIdle: true,
            manualRequested: true,
            Now);

        Assert.False(decision.ShouldPublish);
        Assert.Equal(PublishBatchTrigger.None, decision.Trigger);
        Assert.Null(decision.NextTriggerAt);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public void MinCommitsBounds_AreOneToHundred(int value, bool valid)
    {
        Assert.Equal(valid, PublishPolicyRules.IsValidMinCommits(value));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-5, false)]
    [InlineData(1, true)]
    [InlineData(1440, true)]
    [InlineData(1441, false)]
    public void MaxAgeBounds_AreOneTo1440Minutes(int value, bool valid)
    {
        Assert.Equal(valid, PublishPolicyRules.IsValidMaxAgeMinutes(value));
    }
}
