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
    public void RealMsBuildCopyLockShape_IsInfrastructure()
    {
        // The real MSBuild shape: a targets origin, a warning retry and an error MSB3027 naming
        // the locked worktree build output.
        var output =
            "C:\\repo\\src\\AgentAtrium.Tests\\obj\\Debug\\net10.0\\AgentAtrium.Tests.dll\n" +
            "  C:\\Program Files\\dotnet\\sdk\\10.0.100\\Microsoft.Common.CurrentVersion.targets(4908,5): " +
            "warning MSB3026: Could not copy \"C:\\repo\\src\\AgentAtrium.Tests\\obj\\Debug\\net10.0\\AgentAtrium.Tests.dll\" " +
            "to \"C:\\repo\\src\\AgentAtrium.Tests\\bin\\Debug\\net10.0\\AgentAtrium.Tests.dll\". " +
            "Beginning retry 1 in 1000ms. The process cannot access the file because it is being used by another process. " +
            "The file is locked by: \"testhost (12345)\"\n" +
            "  C:\\Program Files\\dotnet\\sdk\\10.0.100\\Microsoft.Common.CurrentVersion.targets(4908,5): " +
            "error MSB3027: Could not copy \"C:\\repo\\src\\AgentAtrium.Tests\\obj\\Debug\\net10.0\\AgentAtrium.Tests.dll\" " +
            "to \"C:\\repo\\src\\AgentAtrium.Tests\\bin\\Debug\\net10.0\\AgentAtrium.Tests.dll\". " +
            "Exceeded retry count of 10. Failed. The file is locked by: \"testhost (12345)\"\n" +
            "Build FAILED.";

        Assert.True(VerifyFailureClassifier.IsStaleTestHostLock(output, null));
        Assert.Equal(
            VerifyFailureClass.Infrastructure,
            VerifyFailureClassifier.Classify(Result(1, stdout: output)));
        Assert.Equal(
            VerifyFailureClass.Infrastructure,
            VerifyFailureClassifier.Classify(Result(1, stderr: output)));
    }

    [Fact]
    public void FailingTestThatMentionsLockCodes_StaysVerifyFailed()
    {
        var output =
            "Failed! - Failed: 1, Passed: 9\n" +
            "Failed AgentAtrium.Tests.LockMentionTests.AssertionMentionsMsb3026 [12 ms]\n" +
            "Error Message:\n" +
            " Assert.Contains() Failure: Sub-string not found\n" +
            " String:    \"error MSB3026: Could not copy \\\"obj\\\\x.dll\\\" to \\\"bin\\\\x.dll\\\"\"\n" +
            " Not found: \"MSB3027\"\n" +
            "  Failed AgentAtrium.Tests.LockMentionTests.TheoryMentionsMsb3026Msb3027(\"MSB3026\", \"MSB3027\") [3 ms]\n" +
            "Test Run Failed.";

        var result = Result(1, stdout: output);

        Assert.False(VerifyFailureClassifier.IsStaleTestHostLock(output, null));
        Assert.Equal(VerifyFailureClass.VerifyFailed, VerifyFailureClassifier.Classify(result));
        Assert.Equal(
            RunFailureReason.VerifyFailed,
            VerifyFailureClassifier.FailureReason(VerifyFailureClassifier.Classify(result)));
    }

    [Fact]
    public void LockCodeMentionWithoutADiagnostic_StaysVerifyFailed()
    {
        var output =
            "Theory data: error text MSB3026 and MSB3027 are just strings\n" +
            "Failed! - Failed: 1, Passed: 0\n" +
            "Failed AgentAtrium.Tests.LockMentionTests.DataMentionsLockCodes";

        Assert.False(VerifyFailureClassifier.IsStaleTestHostLock(output, null));
        Assert.Equal(
            VerifyFailureClass.VerifyFailed,
            VerifyFailureClassifier.Classify(Result(1, stdout: output)));
    }

    [Fact]
    public void LockWarningFollowedByFailingTest_StaysVerifyFailed()
    {
        var output =
            "C:\\Program Files\\dotnet\\sdk\\10.0.100\\Microsoft.Common.CurrentVersion.targets(4908,5): " +
            "warning MSB3026: Could not copy \"C:\\repo\\obj\\Debug\\net10.0\\AgentAtrium.Tests.dll\" " +
            "to \"C:\\repo\\bin\\Debug\\net10.0\\AgentAtrium.Tests.dll\". Beginning retry 1 in 1000ms. " +
            "The file is locked by: \"testhost (12345)\"\n" +
            "Failed! - Failed: 1, Passed: 9\n" +
            "Failed AgentAtrium.Tests.RealFailureTests.BrokenTest [7 ms]\n" +
            "Test Run Failed.";

        Assert.False(VerifyFailureClassifier.IsStaleTestHostLock(output, null));
        Assert.Equal(
            VerifyFailureClass.VerifyFailed,
            VerifyFailureClassifier.Classify(Result(1, stdout: output)));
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
