using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Workers;

namespace AgentAtrium.Infrastructure.Design;

/// <summary>The result of reading the run's allowed-path diff on the machine that owns the worktree.</summary>
public sealed record DesignChangedPathsResult(
    IReadOnlyList<string> Paths,
    string? Failure,
    bool Infrastructure)
{
    public static DesignChangedPathsResult Ok(IReadOnlyList<string> paths) => new(paths, null, false);

    public static DesignChangedPathsResult Failed(string failure, bool infrastructure = false) =>
        new([], failure, infrastructure);
}

/// <summary>
/// Reads the changed paths of a design run with the same command on the server and on a worker.
/// The caller passes the worktree as that machine sees it; a worker maps the server path first.
/// </summary>
public static class DesignChangedPathsReader
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public static async Task<DesignChangedPathsResult> ReadAsync(
        ICommandRunner commands,
        string worktreePath,
        string? baseRef,
        string? commitSha,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commands);

        if (string.IsNullOrWhiteSpace(baseRef))
        {
            return DesignChangedPathsResult.Failed(
                "The worktree has no base ref, so the allowed-path contract cannot be checked.");
        }

        if (string.IsNullOrWhiteSpace(commitSha))
        {
            return DesignChangedPathsResult.Failed(
                "The design run has no commit, so the allowed-path contract cannot be checked.");
        }

        // --no-renames makes a move show its old and new path, so a production file cannot leave
        // the allowlist inside a rename record.
        var commandLine = $"git diff --name-only --no-renames \"{baseRef}...{commitSha}\"";
        CommandResult result;
        try
        {
            result = await commands.RunAsync(
                commandLine,
                worktreePath,
                Timeout,
                environment: null,
                cancellationToken);
        }
        catch (CommandExecutionException ex)
        {
            return DesignChangedPathsResult.Failed($"The changed paths could not be read: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }

        if (result.InfrastructureFailure)
        {
            return DesignChangedPathsResult.Failed(
                "The changed paths could not be read through the worker lane: " + result.Stderr,
                infrastructure: true);
        }

        if (result.TimedOut)
        {
            return DesignChangedPathsResult.Failed("Reading the changed paths timed out.", infrastructure: true);
        }

        if (!result.Succeeded)
        {
            return DesignChangedPathsResult.Failed(
                $"git diff failed with code {result.ExitCode}: {result.Stderr}");
        }

        var paths = result.Stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(path => path.Length > 0)
            .ToArray();

        return DesignChangedPathsResult.Ok(paths);
    }
}
