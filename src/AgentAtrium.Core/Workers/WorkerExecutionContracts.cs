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
