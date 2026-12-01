namespace AgentAtrium.Tests.Fixtures;

/// <summary>
/// Result of a process started by a test fixture. Fixtures do not throw on a non-zero exit code;
/// tests assert on it so a failure stays observable.
/// </summary>
public sealed record CommandResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Succeeded => ExitCode == 0;

    public string CombinedOutput =>
        string.Join(Environment.NewLine, new[] { StandardOutput, StandardError }.Where(text => !string.IsNullOrWhiteSpace(text)));

    public override string ToString() => $"exit {ExitCode}: {CombinedOutput}";
}
