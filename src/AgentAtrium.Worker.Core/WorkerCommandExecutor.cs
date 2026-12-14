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

/// <summary>
/// Default executor router. OpenCode commands go to the worker's OpenCode server; git, verify and
/// file commands go to the worker's local repository executor.
/// </summary>
public sealed class WorkerCommandDispatcher : IWorkerCommandExecutor, IDisposable
{
    private readonly WorkerOpenCodeExecutor _openCode;
    private readonly WorkerGitExecutor _git;
    private readonly WorkerDesignExecutor _design;
    private readonly WorkerUpdateExecutor _update;

    public WorkerCommandDispatcher(WorkerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _openCode = new WorkerOpenCodeExecutor(config);
        _git = new WorkerGitExecutor(config);
        _design = new WorkerDesignExecutor(config);
        _update = new WorkerUpdateExecutor(config);
    }

    public Task<string> ExecuteAsync(
        string kind,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        if (kind == WorkerCommandKinds.WorkerUpdate)
        {
            return _update.ExecuteAsync(kind, payloadJson, cancellationToken);
        }

        if (kind == WorkerCommandKinds.DesignRender)
        {
            return _design.ExecuteAsync(kind, payloadJson, cancellationToken);
        }

        return WorkerCommandLanes.Resolve(kind) is WorkerCommandLane.OpenCode
            or WorkerCommandLane.OpenCodeReview
            or WorkerCommandLane.OpenCodeLive
            or WorkerCommandLane.OpenCodeChat
            ? _openCode.ExecuteAsync(kind, payloadJson, cancellationToken)
            : _git.ExecuteAsync(kind, payloadJson, cancellationToken);
    }

    public void Dispose() => _openCode.Dispose();
}
