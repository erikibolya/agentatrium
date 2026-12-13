using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Processes;

namespace AgentAtrium.Tests.Processes;

/// <summary>
/// A stale testhost holding a worktree DLL is infrastructure: the builder never got a fair verify
/// attempt. A real compile or test failure keeps the feedback and the VerifyFailed path.
/// </summary>
public sealed class VerifyFailureClassifierTests
{
    private static CommandResult Result(
        int exitCode,
        string stdout = "",
        string stderr = "",
        bool infrastructure = false) =>
        new(exitCode, stdout, stderr, TimeSpan.FromSeconds(1), false, false, infrastructure);

    [Theory]
    [InlineData("error MSB3026: Could not copy \"obj\\x.dll\" to \"bin\\x.dll\".")]
    [InlineData("error MSB3027: Could not copy \"obj\\x.dll\". Exceeded retry count of 10. Failed.")]
    public void StaleTestHostLock_OnEitherStream_IsInfrastructure(string text)
    {
        var stderr = VerifyFailureClassifier.Classify(Result(1, stderr: text));
        var stdout = VerifyFailureClassifier.Classify(Result(1, stdout: text));

        Assert.True(VerifyFailureClassifier.IsStaleTestHostLock(text, null));
        Assert.Equal(VerifyFailureClass.Infrastructure, stderr);
        Assert.Equal(VerifyFailureClass.Infrastructure, stdout);
    }

    [Fact]
    public void DisappearedWorkerLane_IsInfrastructure()
    {
        var result = Result(-1, stderr: "The worker lane is unavailable.", infrastructure: true);

        Assert.Equal(VerifyFailureClass.Infrastructure, VerifyFailureClassifier.Classify(result));
    }

    [Fact]
    public void RealCompileOrTestFailure_StaysVerifyFailed()
    {
        var compile = Result(1, stdout: "src/Foo.cs(1,1): error CS0103: The name 'bar' does not exist.");
        var test = Result(1, stdout: "Failed! - Failed: 1, Passed: 9\nFailed MyTest");

        Assert.Equal(VerifyFailureClass.VerifyFailed, VerifyFailureClassifier.Classify(compile));
        Assert.Equal(VerifyFailureClass.VerifyFailed, VerifyFailureClassifier.Classify(test));
        Assert.Equal(RunFailureReason.VerifyFailed, VerifyFailureClassifier.FailureReason(
            VerifyFailureClassifier.Classify(compile)));
    }

    [Fact]
    public void Success_HasNoFailureReason()
    {
        var result = Result(0);

        Assert.Equal(VerifyFailureClass.Succeeded, VerifyFailureClassifier.Classify(result));
        Assert.Null(VerifyFailureClassifier.FailureReason(VerifyFailureClass.Succeeded));
        Assert.Equal(
            RunFailureReason.Infrastructure,
            VerifyFailureClassifier.FailureReason(VerifyFailureClass.Infrastructure));
    }

    [Fact]
    public void AnOrdinaryFileNotFoundError_IsNotALock()
    {
        Assert.False(VerifyFailureClassifier.IsStaleTestHostLock(
            "error CS0006: Metadata file 'bin/Foo.dll' could not be found",
            string.Empty));
    }
}
