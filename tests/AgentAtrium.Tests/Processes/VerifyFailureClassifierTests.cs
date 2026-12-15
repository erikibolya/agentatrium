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
        bool infrastructure = false,
        bool timedOut = false) =>
        new(exitCode, stdout, stderr, TimeSpan.FromSeconds(1), timedOut, false, infrastructure);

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
    public void RealCzechMsBuildCopyLockShape_IsInfrastructure()
    {
        // The real output on this cs-CZ Windows host (dotnet 10 SDK): MSBuild keeps the
        // warning/error severity and code but localizes the copy-lock message.
        var output =
            "C:\\Program Files\\dotnet\\sdk\\10.0.405\\Microsoft.Common.CurrentVersion.targets(4919,5): " +
            "warning MSB3026: Soubor obj\\Debug\\net10.0\\AgentAtrium.Tests.dll nelze zkopírovat do umístění " +
            "bin\\Debug\\net10.0\\AgentAtrium.Tests.dll. Za 1000 ms bude zahájeno opakování 1. " +
            "The process cannot access the file because it is being used by another process. " +
            "Soubor uzamkl(a): testhost (12345). [C:\\repo\\tests\\AgentAtrium.Tests\\AgentAtrium.Tests.csproj]\n" +
            "C:\\Program Files\\dotnet\\sdk\\10.0.405\\Microsoft.Common.CurrentVersion.targets(4919,5): " +
            "error MSB3027: Soubor obj\\Debug\\net10.0\\AgentAtrium.Tests.dll nelze zkopírovat do umístění " +
            "bin\\Debug\\net10.0\\AgentAtrium.Tests.dll. Byl překročen počet opakování 10. Nezdařilo se. " +
            "Soubor uzamkl(a): testhost (12345). [C:\\repo\\tests\\AgentAtrium.Tests\\AgentAtrium.Tests.csproj]";

        Assert.True(VerifyFailureClassifier.IsStaleTestHostLock(output, null));
        Assert.Equal(
            VerifyFailureClass.Infrastructure,
            VerifyFailureClassifier.Classify(Result(1, stdout: output)));
        Assert.Equal(
            VerifyFailureClass.Infrastructure,
            VerifyFailureClassifier.Classify(Result(1, stderr: output)));
    }

    [Fact]
    public void RealCzechFailingTestMentioningMsb3026_StaysVerifyFailed()
    {
        // Real cs-CZ dotnet test output whose assertion prints a genuine-looking copy-lock line.
        var output =
            "[xUnit.net 00:00:13.33]     AgentAtrium.Tests.LockMentionTests.AssertionMentionsMsb3026 [FAIL]\n" +
            "  Neúspěšné AgentAtrium.Tests.LockMentionTests.AssertionMentionsMsb3026 [4 ms]\n" +
            "  Chybová zpráva:\n" +
            "   error MSB3026: Soubor obj\\Debug\\net10.0\\AgentAtrium.Tests.dll nelze zkopírovat do umístění " +
            "bin\\Debug\\net10.0\\AgentAtrium.Tests.dll. Za 1000 ms bude zahájeno opakování 1.\n" +
            "  Trasování zásobníku:\n" +
            "     at AgentAtrium.Tests.LockMentionTests.AssertionMentionsMsb3026() in C:\\repo\\LockMentionTests.cs:line 8\n" +
            "Neúspěšné!  - Neúspěšné:     1, Úspěšné:     0, Přeskočeno:     0, Celkem:     1, " +
            "Doba trvání: 26 ms - AgentAtrium.Tests.dll (net10.0)";

        var result = Result(1, stdout: output);

        Assert.False(VerifyFailureClassifier.IsStaleTestHostLock(output, null));
        Assert.Equal(VerifyFailureClass.VerifyFailed, VerifyFailureClassifier.Classify(result));
        Assert.Equal(
            RunFailureReason.VerifyFailed,
            VerifyFailureClassifier.FailureReason(VerifyFailureClassifier.Classify(result)));
    }

    [Fact]
    public void CzechLockWarningFollowedByCzechFailingTest_StaysVerifyFailed()
    {
        var output =
            "  C:\\Program Files\\dotnet\\sdk\\10.0.405\\Microsoft.Common.CurrentVersion.targets(4919,5): " +
            "warning MSB3026: Soubor obj\\Debug\\net10.0\\AgentAtrium.Tests.dll nelze zkopírovat do umístění " +
            "bin\\Debug\\net10.0\\AgentAtrium.Tests.dll. Za 1000 ms bude zahájeno opakování 1.\n" +
            "  Neúspěšné AgentAtrium.Tests.RealFailureTests.BrokenTest [7 ms]\n" +
            "  Chybová zpráva:\n" +
            "   Assert.Equal() Failure: Values differ\n" +
            "Neúspěšné!  - Neúspěšné:     1, Úspěšné:     9, Přeskočeno:     0, Celkem:    10, " +
            "Doba trvání: 41 ms - AgentAtrium.Tests.dll (net10.0)";

        Assert.False(VerifyFailureClassifier.IsStaleTestHostLock(output, null));
        Assert.Equal(
            VerifyFailureClass.VerifyFailed,
            VerifyFailureClassifier.Classify(Result(1, stdout: output)));
    }

    [Fact]
    public void CzechFailingTestAfterEnglishLockWarning_StaysVerifyFailed()
    {
        // Localized failing-test output must still count as real failure evidence next to a
        // recognized copy-lock diagnostic, so the English-only regex cannot hide it.
        var output =
            "C:\\Program Files\\dotnet\\sdk\\10.0.100\\Microsoft.Common.CurrentVersion.targets(4908,5): " +
            "warning MSB3026: Could not copy \"C:\\repo\\obj\\Debug\\net10.0\\AgentAtrium.Tests.dll\" " +
            "to \"C:\\repo\\bin\\Debug\\net10.0\\AgentAtrium.Tests.dll\". Beginning retry 1 in 1000ms.\n" +
            "  Neúspěšné AgentAtrium.Tests.RealFailureTests.BrokenTest [7 ms]\n" +
            "  Chybová zpráva:\n" +
            "   Assert.Equal() Failure: Values differ\n" +
            "Neúspěšné!  - Neúspěšné:     1, Úspěšné:     9, Přeskočeno:     0, Celkem:    10, " +
            "Doba trvání: 41 ms - AgentAtrium.Tests.dll (net10.0)";

        Assert.False(VerifyFailureClassifier.IsStaleTestHostLock(output, null));
        Assert.Equal(
            VerifyFailureClass.VerifyFailed,
            VerifyFailureClassifier.Classify(Result(1, stdout: output)));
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
    public void Classify_VerifyTimeoutAndWorkerLaneFailure_AreInfrastructure()
    {
        var timedOut = Result(-1, timedOut: true);
        var lane = Result(1, stderr: "worker offline", infrastructure: true);

        Assert.Equal(VerifyFailureClass.Infrastructure, VerifyFailureClassifier.Classify(timedOut));
        Assert.Equal(VerifyFailureClass.Infrastructure, VerifyFailureClassifier.Classify(lane));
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
    public void Classify_GenuineCompileOrTestFailure_IsATaskFailure()
    {
        var result = Result(
            1,
            "Failed! - Failed: 1, Passed: 20",
            "src/Parser.cs(12,5): error CS1002: ; expected");

        Assert.Equal(VerifyFailureClass.VerifyFailed, VerifyFailureClassifier.Classify(result));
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
