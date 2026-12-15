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

        Assert.EndsWith("STDERR-TAIL-MARKER", feedback);
        Assert.DoesNotContain("FINAL-TAIL-MARKER", feedback);
        Assert.True(Encoding.UTF8.GetByteCount(feedback) <= 2048);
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
