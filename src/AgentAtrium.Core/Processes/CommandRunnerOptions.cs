using System.Text;

namespace AgentAtrium.Core.Processes;

/// <summary>Shell selection, environment filtering and output limits for <see cref="ICommandRunner"/>.</summary>
public sealed class CommandRunnerOptions
{
    /// <summary>Default cap per stream: 64 KB.</summary>
    public const int DefaultOutputCapBytes = 64 * 1024;

    private static readonly IReadOnlyList<string> WindowsEnvironmentAllowList = Array.AsReadOnly(
    [
        "SystemRoot",
        "windir",
        "PATH",
        "PATHEXT",
        "COMSPEC",
        "TEMP",
        "TMP",
        "USERPROFILE",
        "HOMEDRIVE",
        "HOMEPATH",
        "APPDATA",
        "LOCALAPPDATA",
        "ProgramData",
        "ProgramFiles",
        "CommonProgramFiles",
        "SystemDrive",
        "PSModulePath",
        "DOTNET_ROOT",
        "DOTNET_CLI_HOME",
        "NUGET_PACKAGES",
        "DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER",
        "MSBUILDDISABLENODEREUSE",
        "UseSharedCompilation"
    ]);

    private static readonly IReadOnlyList<string> UnixEnvironmentAllowList = Array.AsReadOnly(
    [
        "PATH",
        "HOME",
        "TMPDIR",
        "LANG",
        "LC_ALL",
        "TZ",
        "DOTNET_ROOT",
        "DOTNET_CLI_HOME",
        "NUGET_PACKAGES",
        "DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER",
        "MSBUILDDISABLENODEREUSE",
        "UseSharedCompilation"
    ]);

    /// <summary>
    /// Shell used on Windows. Defaults to <c>cmd.exe</c>. Must be <c>cmd.exe</c> or a full path
    /// whose file name is <c>cmd.exe</c>; the runner always passes <c>/d /c</c>.
    /// </summary>
    public string WindowsShell { get; set; } = "cmd.exe";

    /// <summary>
    /// Shell used on Unix. Defaults to <c>/bin/sh</c>. Must be a POSIX <c>sh</c>-compatible shell
    /// that accepts <c>-c</c>.
    /// </summary>
    public string UnixShell { get; set; } = "/bin/sh";

    /// <summary>
    /// Optional override for the <c>setsid</c> binary used to put the Unix shell in its own
    /// session and process group. <c>null</c> (the default) auto-detects <c>setsid</c> on
    /// <c>PATH</c> and in the usual system locations. An empty or whitespace value disables
    /// session containment on purpose; an explicit path is used only when it is executable.
    /// Without <c>setsid</c> the runner falls back to killing the live process tree and cannot
    /// contain a background child that outlives the shell (see <c>docs/TESTING.md</c>).
    /// </summary>
    public string? UnixSetSidPath { get; set; }

    /// <summary>
    /// When true (the default), a background process that outlives the shell is terminated when
    /// the run finishes normally, too: the Unix process group or the Windows job object is killed
    /// after the shell exits. Set to false only for a command that intentionally starts a
    /// long-running server; the run then returns while that child keeps running, and only the
    /// output drain bound protects the caller. Timeout and cancellation always kill the contained
    /// tree, regardless of this option.
    /// </summary>
    public bool KillBackgroundChildrenOnExit { get; set; } = true;

    /// <summary>Maximum captured bytes per stream. Defaults to 64 KB.</summary>
    public int OutputCapBytes { get; set; } = DefaultOutputCapBytes;

    /// <summary>
    /// Encoding used to decode captured stdout and stderr. Defaults to UTF-8. Windows OEM output
    /// from legacy tools needs an explicit code page; register <c>CodePagesEncodingProvider</c>
    /// before resolving that encoding on .NET Core/.NET 5+.
    /// </summary>
    public Encoding OutputEncoding { get; set; } = Encoding.UTF8;

    /// <summary>
    /// Total time budget for waiting for the output pipes to close after the shell exits (or after
    /// a timeout/cancellation kill). Defaults to five seconds. The reader is cancelled and the
    /// streams are closed when this bound expires, so a lingering child cannot block the run.
    /// </summary>
    public TimeSpan OutputDrainTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Host environment variables copied to the child before caller-provided variables are merged.
    /// Everything else in the host environment is dropped. This filters environment variables
    /// only: the child still runs as the app user with the app's filesystem and network access.
    /// It is not a sandbox.
    /// </summary>
    public IReadOnlyList<string> InheritedEnvironmentVariables { get; set; } =
        OperatingSystem.IsWindows() ? WindowsEnvironmentAllowList : UnixEnvironmentAllowList;
}
