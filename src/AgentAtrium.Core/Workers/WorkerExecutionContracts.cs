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
    int MaxAttempts,
    string? BaseBranch = null,
    string? BaseCommit = null);

/// <summary>Project/task pair for resolve/ensure.</summary>
public sealed record WorkerWorktreeRequest(
    WorkerProjectRef Project,
    WorkerTaskRef Task,
    string? ExpectedCommitSha = null);

/// <summary>Result of ensure, including how the worktree was obtained.</summary>
public sealed record WorkerWorktreeEnsure(
    WorktreeHandle Handle,
    WorktreeEnsureKind Kind);

/// <summary>Asks the worker whether one commit is already an ancestor of its default branch.</summary>
public sealed record WorkerAncestryRequest(WorkerProjectRef Project, string CommitSha);

/// <summary>Commit request for a worker worktree.</summary>
public sealed record WorkerCommitRequest(
    WorktreeHandle Handle,
    string Message);

/// <summary>Reads one local branch tip from the worker's shared project checkout.</summary>
public sealed record WorkerBranchHeadRequest(WorkerProjectRef Project, string Branch);

/// <summary>
/// The worker checkout's branch tip. <see cref="Sha"/> is null when the branch does not exist; a
/// missing repository or a git failure is a typed worker command failure instead.
/// </summary>
public sealed record WorkerBranchHeadResult(string? Sha);

/// <summary>Merge request for a worker-owned repository.</summary>
public sealed record WorkerMergeRequest(
    WorkerProjectRef Project,
    string SourceBranch,
    string ExpectedCommitSha,
    string? Message,
    string? IntegrationCommitSha = null);

/// <summary>Asks the worker to integrate its default branch into the run worktree.</summary>
public sealed record WorkerIntegrationRequest(
    WorkerProjectRef Project,
    WorktreeHandle Handle,
    string ExpectedCommitSha,
    WorktreeIntegrationStrategy Strategy);

/// <summary>Asks the worker to reset a run branch to the reviewed commit.</summary>
public sealed record WorkerResetRequest(
    WorktreeHandle Handle,
    string CommitSha);

/// <summary>Branch deletion request for a worker-owned repository.</summary>
public sealed record WorkerDeleteBranchRequest(
    WorkerProjectRef Project,
    string Branch,
    bool Force);

/// <summary>Inspect or repair the worker-local project checkout.</summary>
public sealed record WorkerCheckoutRequest(
    WorkerProjectRef Project,
    bool ReplaceStaleAutoSyncBranches = true);

/// <summary>
/// Push one auto-sync branch from the worker and open its pull request with the worker's
/// authenticated <c>gh</c>. The body is written to a temporary file so newlines and quotes never
/// become shell syntax.
/// </summary>
public sealed record WorkerAutoSyncPublishRequest(
    WorkerProjectRef Project,
    string Branch,
    string BaseBranch,
    string CommitSha,
    string Title,
    string Body);

/// <summary>The forge accepted the branch and an open pull request exists for it.</summary>
public sealed record WorkerAutoSyncPublishResult(
    string Branch,
    string? PullRequestUrl,
    int? PullRequestNumber,
    bool CreatedPullRequest,
    bool Pushed);

/// <summary>
/// Supersede stale remote auto-sync branches. Every branch is backed up locally and pushed as an
/// <c>atrium-backup/*</c> ref before the old pull request is closed and the old remote branch is
/// deleted. No operation force-pushes.
/// </summary>
public sealed record WorkerAutoSyncSupersedeRequest(
    WorkerProjectRef Project,
    string DefaultBranch,
    IReadOnlyList<string> RemoteBranches,
    string Reason);

/// <summary>Evidence that every stale branch was backed up before it was superseded.</summary>
public sealed record WorkerAutoSyncSupersedeResult(
    IReadOnlyList<string> BackupBranches,
    IReadOnlyList<string> ClosedPullRequests,
    IReadOnlyList<string> DeletedBranches);

/// <summary>Verify/setup command request executed by the worker.</summary>
public sealed record WorkerProcessRequest(
    string CommandLine,
    string WorkingDirectory,
    int TimeoutMilliseconds,
    IReadOnlyDictionary<string, string>? Environment)
{
    /// <summary>
    /// True when the command runs in a run worktree and the worker should first terminate test
    /// hosts that a finished agent session left behind. An orphaned <c>testhost</c> keeps the
    /// worktree's <c>bin</c> DLLs locked, so the verify build fails with MSB3026/MSB3027. Older
    /// workers ignore the field; they simply keep the old behaviour.
    /// </summary>
    public bool SweepStaleTestHosts { get; init; }

    /// <summary>
    /// True when the command is a full project test/verify suite. The worker routes it through its
    /// separate <see cref="WorkerCommandLane.TestSuite"/> lane, whose width is the worker's
    /// full-suite cap (recommended 2-4), instead of sharing the ordinary command lane. A coding run
    /// is never slowed down by this limit; only the suite lane queues under it.
    /// </summary>
    public bool FullTestSuite { get; init; }
}

/// <summary>Write one attachment into a worker-local path.</summary>
public sealed record WorkerFileWriteRequest(string Path, string Base64, bool Overwrite);

/// <summary>Result of a worker file write.</summary>
public sealed record WorkerFileWriteResult(string Path, int Bytes);

/// <summary>Prepare or read a worker-local evidence folder.</summary>
public sealed record WorkerEvidencePathRequest(string Path);

/// <summary>The worker-local evidence folder that was created.</summary>
public sealed record WorkerEvidencePathResult(string Path);

/// <summary>
/// One screenshot the worker read from the builder's evidence folder. The bytes travel as base64 so
/// the server never needs to mount or reach the worker's filesystem.
/// </summary>
public sealed record WorkerEvidenceFile(string FileName, string Base64, long ByteLength);

/// <summary>
/// The complete evidence folder as captured by the worker: the optional builder manifest plus the
/// accepted image files. An absent folder is an empty snapshot, not a failure.
/// </summary>
public sealed record WorkerEvidenceSnapshot(
    string Path,
    string? ManifestJson,
    IReadOnlyList<WorkerEvidenceFile> Files)
{
    public static WorkerEvidenceSnapshot Empty(string path) => new(path, null, []);
}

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
