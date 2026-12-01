namespace AgentAtrium.Core.Processes;

/// <summary>Shell selection and output limits for <see cref="ICommandRunner"/>.</summary>
public sealed class CommandRunnerOptions
{
    /// <summary>Default cap per stream: 64 KB.</summary>
    public const int DefaultOutputCapBytes = 64 * 1024;

    /// <summary>Shell used on Windows. Defaults to <c>cmd.exe</c>.</summary>
    public string WindowsShell { get; set; } = "cmd.exe";

    /// <summary>Shell used on Unix. Defaults to <c>/bin/sh</c>.</summary>
    public string UnixShell { get; set; } = "/bin/sh";

    /// <summary>Maximum captured bytes per stream. Defaults to 64 KB.</summary>
    public int OutputCapBytes { get; set; } = DefaultOutputCapBytes;
}
