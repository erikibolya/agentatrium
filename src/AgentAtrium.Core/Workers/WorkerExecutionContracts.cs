using System.Text.Json;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Worktrees;

namespace AgentAtrium.Core.Workers;

/// <summary>The project fields a worker needs to open the local repository.</summary>
public sealed record WorkerProjectRef(
    string Name,
    string RepoPath,
    string DefaultBranch,
    string? SetupCommand,
    string? VerifyCommand,
    string? WorktreeRoot);

/// <summary>The task fields a worker's git worktree service needs.</summary>
public sealed record WorkerTaskRef(
    Guid Id,
    string Title,
    string Description,
    string AcceptanceCriteria,
    int Attempts,
    int MaxAttempts);

/// <summary>Project/task pair for resolve/ensure.</summary>
public sealed record WorkerWorktreeRequest(
    WorkerProjectRef Project,
    WorkerTaskRef Task);

/// <summary>Result of ensure, including how the worktree was obtained.</summary>
public sealed record WorkerWorktreeEnsure(
    WorktreeHandle Handle,
    WorktreeEnsureKind Kind);

/// <summary>Commit request for a worker worktree.</summary>
public sealed record WorkerCommitRequest(
    WorktreeHandle Handle,
    string Message);

/// <summary>Merge request for a worker-owned repository.</summary>
public sealed record WorkerMergeRequest(
    WorkerProjectRef Project,
    string SourceBranch,
    string ExpectedCommitSha,
    string? Message);

/// <summary>Branch deletion request for a worker-owned repository.</summary>
public sealed record WorkerDeleteBranchRequest(
    WorkerProjectRef Project,
    string Branch,
    bool Force);

/// <summary>Verify/setup command request executed by the worker.</summary>
public sealed record WorkerProcessRequest(
    string CommandLine,
    string WorkingDirectory,
    int TimeoutMilliseconds,
    IReadOnlyDictionary<string, string>? Environment);

/// <summary>Write one attachment into a worker-local path.</summary>
public sealed record WorkerFileWriteRequest(string Path, string Base64, bool Overwrite);

/// <summary>Result of a worker file write.</summary>
public sealed record WorkerFileWriteResult(string Path, int Bytes);

/// <summary>Result of a worker process command.</summary>
public sealed record WorkerProcessResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    TimeSpan Duration,
    bool TimedOut,
    bool Truncated)
{
    public CommandResult ToCommandResult() =>
        new(ExitCode, Stdout, Stderr, Duration, TimedOut, Truncated);
}

/// <summary>
/// Structured error carried in the command result's text field. A typed worktree failure must stay
/// typed across the worker boundary, otherwise the supervisor cannot distinguish "nothing to
/// commit" from a real git failure or a merge conflict.
/// </summary>
public sealed record WorkerCommandError(string Message, string? WorktreeFailureReason = null);

/// <summary>Encodes and decodes <see cref="WorkerCommandError"/> without changing the API shape.</summary>
public static class WorkerCommandErrors
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string Encode(Exception exception) =>
        exception is WorktreeException worktree
            ? JsonSerializer.Serialize(
                new WorkerCommandError(worktree.Message, worktree.Reason.ToString()),
                JsonOptions)
            : exception.Message;

    public static bool TryDecode(string? error, out WorkerCommandError decoded)
    {
        decoded = null!;
        if (string.IsNullOrWhiteSpace(error) || !error.StartsWith('{'))
        {
            return false;
        }

        try
        {
            var value = JsonSerializer.Deserialize<WorkerCommandError>(error, JsonOptions);
            if (value is null || string.IsNullOrWhiteSpace(value.Message))
            {
                return false;
            }

            decoded = value;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Rebuilds the typed exception on the server side, or falls back to a plain failure.</summary>
    public static WorktreeException ToWorktreeException(string error) =>
        TryDecode(error, out var decoded) &&
        Enum.TryParse<WorktreeFailureReason>(decoded.WorktreeFailureReason, ignoreCase: false, out var reason)
            ? new WorktreeException(reason, decoded.Message)
            : new WorktreeException(WorktreeFailureReason.CommandFailed, error);
}
