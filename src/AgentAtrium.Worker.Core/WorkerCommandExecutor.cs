using AgentAtrium.Core.Workers;

namespace AgentAtrium.Worker.Core;

/// <summary>
/// The worker's execution seam. The runtime owns claiming, lanes, deadlines and result reporting;
/// an executor only turns one command into its JSON result (or throws).
/// </summary>
public interface IWorkerCommandExecutor
{
    Task<string> ExecuteAsync(
        string kind,
        string payloadJson,
        CancellationToken cancellationToken = default);
}

/// <summary>A kind family with its own bounded lane.</summary>
public enum WorkerCommandLane
{
    OpenCode,
    /// <summary>
    /// Live state reads. They run in their own lane so a run's long <c>opencode.wait</c> cannot
    /// starve the board's live probe until the session becomes idle.
    /// </summary>
    OpenCodeLive,
    Git,
    CommandRun,
    FileWrite
}

/// <summary>Maps every command kind to the lane that executes it.</summary>
public static class WorkerCommandLanes
{
    public static WorkerCommandLane Resolve(string kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);

        if (kind == WorkerCommandKinds.OpenCodeLive)
        {
            return WorkerCommandLane.OpenCodeLive;
        }

        if (kind.StartsWith("opencode.", StringComparison.Ordinal))
        {
            return WorkerCommandLane.OpenCode;
        }

        return kind switch
        {
            WorkerCommandKinds.CommandRun => WorkerCommandLane.CommandRun,
            WorkerCommandKinds.FileWrite => WorkerCommandLane.FileWrite,
            WorkerCommandKinds.FilePrepareEvidence => WorkerCommandLane.FileWrite,
            WorkerCommandKinds.FileCaptureEvidence => WorkerCommandLane.FileWrite,
            _ => WorkerCommandLane.Git
        };
    }
}

/// <summary>
/// Default executor router. OpenCode commands go to the worker's OpenCode server; git, verify and
/// file commands go to the worker's local repository executor.
/// </summary>
public sealed class WorkerCommandDispatcher : IWorkerCommandExecutor, IDisposable
{
    private readonly WorkerOpenCodeExecutor _openCode;
    private readonly WorkerGitExecutor _git;

    public WorkerCommandDispatcher(WorkerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _openCode = new WorkerOpenCodeExecutor(config);
        _git = new WorkerGitExecutor(config);
    }

    public Task<string> ExecuteAsync(
        string kind,
        string payloadJson,
        CancellationToken cancellationToken = default) =>
        WorkerCommandLanes.Resolve(kind) is WorkerCommandLane.OpenCode or WorkerCommandLane.OpenCodeLive
            ? _openCode.ExecuteAsync(kind, payloadJson, cancellationToken)
            : _git.ExecuteAsync(kind, payloadJson, cancellationToken);

    public void Dispose() => _openCode.Dispose();
}
