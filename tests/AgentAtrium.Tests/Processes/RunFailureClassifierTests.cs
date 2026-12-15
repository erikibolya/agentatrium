using AgentAtrium.Core.Domain;

namespace AgentAtrium.Tests.Processes;

/// <summary>
/// The shared failure classifier is the single source for the lifecycle/platform in-memory checks
/// and the supervisor/autonomy EF streak predicate, including worktree repair failures and
/// case-insensitive legacy MSB3026/MSB3027 markers.
/// </summary>
public sealed class RunFailureClassifierTests
{
    [Theory]
    [InlineData(RunFailureReason.Infrastructure)]
    [InlineData(RunFailureReason.Timeout)]
    [InlineData(RunFailureReason.LeaseExpired)]
    [InlineData(RunFailureReason.LeaseLost)]
    [InlineData(RunFailureReason.WorktreeFailed)]
    public void InfrastructureReason_IsExcludedFromTheTaskAttributablePredicate(RunFailureReason reason)
    {
        var run = new Run { FailureReason = reason.ToString(), Feedback = null };

        Assert.True(RunFailureClassifier.IsInfrastructure(reason));
        Assert.True(RunFailureClassifier.IsInfrastructure(run.FailureReason, run.Feedback));
        Assert.False(RunFailureClassifier.IsTaskAttributableRun.Compile()(run));
    }

    [Theory]
    [InlineData(RunFailureReason.OpenCodeFailed)]
    [InlineData(RunFailureReason.VerifyFailed)]
    public void TaskAttributableReason_CountsTowardTheFailureStreak(RunFailureReason reason)
    {
        var run = new Run { FailureReason = reason.ToString(), Feedback = "real task failure" };

        Assert.False(RunFailureClassifier.IsInfrastructure(reason));
        Assert.False(RunFailureClassifier.IsInfrastructure(run.FailureReason, run.Feedback));
        Assert.True(RunFailureClassifier.IsTaskAttributableRun.Compile()(run));
    }

    [Theory]
    [InlineData("error MSB3026: Could not copy the DLL; the file is being used by another process.")]
    [InlineData("error msb3027: Could not copy the file because another process is using it.")]
    public void LegacyLockedWorktreeDllVerifyFailure_IsInfrastructureInMemoryAndInThePredicate(string feedback)
    {
        var run = new Run
        {
            FailureReason = nameof(RunFailureReason.VerifyFailed),
            Feedback = feedback
        };

        Assert.True(RunFailureClassifier.IsInfrastructure(run.FailureReason, run.Feedback));
        Assert.False(RunFailureClassifier.IsTaskAttributableRun.Compile()(run));
    }

    [Fact]
    public void GenuineVerifyFailure_WithoutLockedMarker_IsStillTaskAttributable()
    {
        var run = new Run
        {
            FailureReason = nameof(RunFailureReason.VerifyFailed),
            Feedback = "src/Parser.cs(12,5): error CS1002: ; expected"
        };

        Assert.False(RunFailureClassifier.IsInfrastructure(run.FailureReason, run.Feedback));
        Assert.True(RunFailureClassifier.IsTaskAttributableRun.Compile()(run));
    }
}
