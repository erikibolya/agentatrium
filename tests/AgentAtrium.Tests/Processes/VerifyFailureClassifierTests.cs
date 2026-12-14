using AgentAtrium.Core.Processes;

namespace AgentAtrium.Tests.Processes;

/// <summary>
/// A locked worktree DLL, a verify timeout and a failed worker lane are infrastructure; a genuine
/// compile or test failure stays task-attributable so it still spends an attempt and stops the loop.
/// </summary>
public sealed class VerifyFailureClassifierTests
{
    [Theory]
    [InlineData("error MSB3026: Could not copy a DLL; the file is being used by another process.")]
    [InlineData("error MSB3027: Could not copy a DLL because it is locked.")]
    public void Classify_LockedWorktreeDll_IsInfrastructure(string output)
    {
        var result = new CommandResult(1, output, string.Empty, TimeSpan.FromSeconds(1), false, false);

        Assert.Equal(VerifyFailureClass.Infrastructure, VerifyFailureClassifier.Classify(result));
    }

    [Fact]
    public void Classify_VerifyTimeoutAndWorkerLaneFailure_AreInfrastructure()
    {
        var timedOut = new CommandResult(-1, string.Empty, string.Empty, TimeSpan.FromSeconds(30), true, false);
        var lane = new CommandResult(1, string.Empty, "worker offline", TimeSpan.Zero, false, false, InfrastructureFailure: true);

        Assert.Equal(VerifyFailureClass.Infrastructure, VerifyFailureClassifier.Classify(timedOut));
        Assert.Equal(VerifyFailureClass.Infrastructure, VerifyFailureClassifier.Classify(lane));
    }

    [Fact]
    public void Classify_GenuineCompileOrTestFailure_IsATaskFailure()
    {
        var result = new CommandResult(
            1,
            "Failed! - Failed: 1, Passed: 20",
            "src/Parser.cs(12,5): error CS1002: ; expected",
            TimeSpan.FromSeconds(5),
            false,
            false);

        Assert.Equal(VerifyFailureClass.Task, VerifyFailureClassifier.Classify(result));
    }
}
