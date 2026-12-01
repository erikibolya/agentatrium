using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Runs;

namespace AgentAtrium.Tests;

public sealed class RunOutcomeTests
{
    [Theory]
    [InlineData("LeaseLost", RunFailureReason.LeaseLost)]
    [InlineData("LeaseExpired", RunFailureReason.LeaseExpired)]
    [InlineData("SupersededByMigration", RunFailureReason.SupersededByMigration)]
    [InlineData("VerifyFailed", RunFailureReason.VerifyFailed)]
    public void FromRun_MapsPersistedQueueAndMigrationReasons(
        string persisted,
        RunFailureReason expected)
    {
        var outcome = RunOutcome.FromRun(new Run
        {
            Status = RunStatus.Failed,
            FailureReason = persisted
        });

        Assert.Equal(expected, outcome.FailureReason);
    }

    [Fact]
    public void FromRun_MapsAnUnknownPersistedReasonToUnexpected()
    {
        var outcome = RunOutcome.FromRun(new Run
        {
            Status = RunStatus.Failed,
            FailureReason = "FutureReasonFromALaterRelease"
        });

        Assert.Equal(RunFailureReason.Unexpected, outcome.FailureReason);
    }

    [Fact]
    public void FromRun_MapsAFailedRunWithoutAReasonToUnexpected()
    {
        var outcome = RunOutcome.FromRun(new Run
        {
            Status = RunStatus.Failed,
            FailureReason = null
        });

        Assert.Equal(RunFailureReason.Unexpected, outcome.FailureReason);
    }

    [Fact]
    public void FromRun_MapsASucceededRunWithoutAReasonToNone()
    {
        var outcome = RunOutcome.FromRun(new Run
        {
            Status = RunStatus.Succeeded,
            FailureReason = null
        });

        Assert.Equal(RunFailureReason.None, outcome.FailureReason);
    }
}
