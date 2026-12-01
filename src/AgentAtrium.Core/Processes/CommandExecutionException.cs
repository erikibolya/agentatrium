namespace AgentAtrium.Core.Processes;

/// <summary>Why a command line could not be started at all.</summary>
public enum CommandFailureKind
{
    /// <summary>The requested working directory does not exist.</summary>
    InvalidWorkingDirectory,

    /// <summary>The shell process could not be started.</summary>
    StartFailed
}

/// <summary>
/// Typed failure for a command that could not be started. A command that starts and exits
/// non-zero is a normal <see cref="CommandResult"/>, not this exception.
/// </summary>
public sealed class CommandExecutionException : Exception
{
    public CommandExecutionException(
        CommandFailureKind kind,
        string commandLine,
        string workingDirectory,
        string message,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        CommandLine = commandLine;
        WorkingDirectory = workingDirectory;
    }

    /// <summary>Which precondition failed.</summary>
    public CommandFailureKind Kind { get; }

    /// <summary>The command line that could not be started.</summary>
    public string CommandLine { get; }

    /// <summary>The working directory requested for the command.</summary>
    public string WorkingDirectory { get; }
}
