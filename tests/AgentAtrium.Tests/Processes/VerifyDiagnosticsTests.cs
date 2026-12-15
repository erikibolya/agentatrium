using System.Text;
using AgentAtrium.Core.Processes;

namespace AgentAtrium.Tests.Processes;

/// <summary>
/// A warning flood must not hide the failing test. The NuGet audit warnings are dropped and the
/// retained tail carries the final error summary into the builder's next prompt.
/// </summary>
public sealed class VerifyDiagnosticsTests
{
    [Fact]
    public void Build_DropsTheNuGetAuditWarningsAndKeepsTheFailingTestSummary()
    {
        var warnings = string.Join(
            '\n',
            Enumerable.Range(0, 5000).Select(index =>
                $"src/AgentAtrium.Infrastructure/AgentAtrium.Infrastructure.csproj : warning NU1902: package {index} has a known moderate severity vulnerability"));
        var stdout = warnings + "\nFailed! - Failed: 1, Passed: 120, Total: 121\nFailed AgentAtrium.Tests.SomeTest";

        var feedback = VerifyDiagnostics.Build(
            "The verify command exited with code 1.",
            stdout,
            stderr: string.Empty,
            maxBytes: 4 * 1024);

        Assert.Contains("The verify command exited with code 1.", feedback);
        Assert.Contains("Failed! - Failed: 1, Passed: 120, Total: 121", feedback);
        Assert.Contains("Failed AgentAtrium.Tests.SomeTest", feedback);
        Assert.DoesNotContain("NU1902", feedback);
        Assert.DoesNotContain("NU1903", feedback);
        Assert.True(Encoding.UTF8.GetByteCount(feedback) <= 4 * 1024);
    }

    [Fact]
    public void Build_KeepsACompilerErrorFromStdout()
    {
        var feedback = VerifyDiagnostics.Build(
            "The verify command exited with code 1.",
            "src/Foo.cs(10,5): error CS0103: The name 'bar' does not exist in the current context",
            "already captured stderr",
            4096);

        Assert.Contains("error CS0103", feedback);
        Assert.Contains("already captured stderr", feedback);
    }

    [Fact]
    public void Build_KeepsTheTailWhenBothStreamsTogetherExceedTheCap()
    {
        var stdout = new string('a', 4000) + "\nFINAL-TAIL-MARKER";
        var stderr = new string('b', 4000) + "\nSTDERR-TAIL-MARKER";

        var feedback = VerifyDiagnostics.Build(null, stdout, stderr, 2048);

        Assert.Contains("stdout:", feedback);
        Assert.Contains("stderr:", feedback);
        Assert.Contains("FINAL-TAIL-MARKER", feedback);
        Assert.Contains("STDERR-TAIL-MARKER", feedback);
        Assert.True(Encoding.UTF8.GetByteCount(feedback) <= 2048);
    }

    [Fact]
    public void Build_LongOutputKeepsFailureSectionsAssertionsAndStackTracesFromBothStreams()
    {
        var stdoutNoise = string.Join('\n', Enumerable.Range(0, 1500)
            .Select(index => $"build warning CS8602: noisy line {index} {new string('s', 60)}"));
        var stdout = stdoutNoise
            + "\n[xUnit.net 00:00:01.20]     AgentAtrium.Tests.LongTest [FAIL]"
            + "\n  Error Message:"
            + "\n   Assert.Equal() Failure: Values differ"
            + "\nExpected: 42"
            + "\nActual:   7"
            + "\n  Stack Trace:"
            + "\n     at AgentAtrium.Tests.LongTest.ShouldEqual() in /repo/tests/LongTest.cs:line 17"
            + "\nFailed! - Failed: 1, Passed: 400, Total: 401";
        var stderrNoise = string.Join('\n', Enumerable.Range(0, 1000)
            .Select(index => $"stderr warning line {index} {new string('e', 50)}"));
        var stderr = stderrNoise
            + "\n  Error Message:\n   Assert.True() Failure\n   Expected: True\n   Actual:   False"
            + "\nSTDERR-SUMMARY-MARKER";

        var feedback = VerifyDiagnostics.Build(
            "The verify command exited with code 1 (exitCode=1, timedOut=false, durationMs=1234).",
            stdout,
            stderr,
            maxBytes: 4 * 1024);

        Assert.Contains("exitCode=1", feedback);
        Assert.Contains("durationMs=1234", feedback);
        Assert.Contains("[FAIL]", feedback);
        Assert.Contains("Assert.Equal() Failure", feedback);
        Assert.Contains("Expected: 42", feedback);
        Assert.Contains("Actual:   7", feedback);
        Assert.Contains("at AgentAtrium.Tests.LongTest.ShouldEqual()", feedback);
        Assert.Contains("Assert.True() Failure", feedback);
        Assert.Contains("STDERR-SUMMARY-MARKER", feedback);
        Assert.Contains("…[verify output truncated]", feedback);
        Assert.True(Encoding.UTF8.GetByteCount(feedback) <= 4 * 1024);
    }

    [Fact]
    public void Build_StdoutOnlyFailureReturnsCompleteActionableEvidence()
    {
        var stdout = "src/Foo.cs(10,5): error CS0103: The name 'bar' does not exist\nBuild FAILED.";
        var feedback = VerifyDiagnostics.Build("exited 1", stdout, stderr: null, 4096);

        Assert.Contains("error CS0103", feedback);
        Assert.Contains("Build FAILED", feedback);
        Assert.Contains("stdout:", feedback);
        Assert.DoesNotContain("stderr:", feedback);
    }

    [Fact]
    public void Build_StderrOnlyFailureReturnsCompleteActionableEvidence()
    {
        var stderr = "[xUnit.net 00:00:01.20]     Test [FAIL]\nAssert.Equal() Failure\nStack Trace:\n   at Test.Run()";
        var feedback = VerifyDiagnostics.Build("exited 1", stdout: "", stderr, 4096);

        Assert.Contains("[FAIL]", feedback);
        Assert.Contains("Assert.Equal() Failure", feedback);
        Assert.Contains("at Test.Run()", feedback);
        Assert.Contains("stderr:", feedback);
        Assert.DoesNotContain("stdout:", feedback);
    }

    [Fact]
    public void Build_NormalizesLineEndingsAndRedactsSecrets()
    {
        var stdout = "first line\r\npassword=super-secret-value\r\nBearer abcdefghijklmnopqrstuvwxyz\rthird line";
        var feedback = VerifyDiagnostics.Build("exited\r\n1", stdout, "stderr\r\nsecret=another-secret-value", 4096);

        Assert.DoesNotContain("\r", feedback);
        Assert.DoesNotContain("super-secret-value", feedback);
        Assert.DoesNotContain("abcdefghijklmnopqrstuvwxyz", feedback);
        Assert.DoesNotContain("another-secret-value", feedback);
        Assert.Contains("[redacted", feedback);
        Assert.Contains("first line\n[redacted", feedback);
        Assert.Contains("third line", feedback);
    }

    [Fact]
    public void Bound_NormalizesRedactsAndCapsWithTheTail()
    {
        var text = "HEAD-" + new string('x', 600) + "\r\npassword=very-secret-password\r\nTAIL-MARKER";
        var bounded = VerifyDiagnostics.Bound(text, 256);

        Assert.True(Encoding.UTF8.GetByteCount(bounded) <= 256);
        Assert.DoesNotContain("\r", bounded);
        Assert.DoesNotContain("very-secret-password", bounded);
        Assert.Contains("TAIL-MARKER", bounded);
        Assert.Contains("truncated", bounded);
    }

    [Fact]
    public void Build_KeepsTheErrorSummaryEvenWhenOtherWarningsFillTheCap()
    {
        var warnings = string.Join('\n', Enumerable.Range(0, 2000)
            .Select(index => $"warning CS8602: possible null reference {index} {new string('x', 80)}"));
        var stdout = warnings + "\nFailed! - Failed: 1, Passed: 120, Total: 121";

        var feedback = VerifyDiagnostics.Build(
            "The verify command exited with code 1.",
            stdout,
            stderr: string.Empty,
            maxBytes: 2048);

        Assert.StartsWith("The verify command exited with code 1.\n", feedback);
        Assert.Contains("Failed! - Failed: 1, Passed: 120, Total: 121", feedback);
        Assert.DoesNotContain("warning CS8602: possible null reference 0 ", feedback);
        Assert.True(Encoding.UTF8.GetByteCount(feedback) <= 2048);
    }
}
