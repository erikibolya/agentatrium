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
    /// A reserved lane for reviewer/QA sessions. Run commands can never occupy it, so a reviewer
    /// create-session cannot starve behind an active run and hit its command deadline.
    /// </summary>
    OpenCodeReview,

    /// <summary>
    /// Live state reads. They run in their own lane so a run's long <c>opencode.wait</c> cannot
    /// starve the board's live probe until the session becomes idle.
    /// </summary>
    OpenCodeLive,

    /// <summary>
    /// A bounded lane for task-scoped remediation chats. A chat waits for its own slot instead of
    /// occupying a builder's run lane or the reserved reviewer lane.
    /// </summary>
    OpenCodeChat,

    Git,
    CommandRun,
    FileWrite,

    /// <summary>
    /// The self-update lane. A publish can take minutes, so it never occupies the git or verify lane
    /// and cannot serialize project work behind a rebuild.
    /// </summary>
    WorkerUpdate
}

/// <summary>Maps every command kind to the lane that executes it.</summary>
public static class WorkerCommandLanes
{
    /// <summary>The payload flag the server sets on every command of a reviewer session.</summary>
    public const string ReviewerPayloadFlag = WorkerCommandPayloadFlags.Reviewer;

    /// <summary>The payload flag the server sets on every command of a remediation chat session.</summary>
    public const string ChatPayloadFlag = WorkerCommandPayloadFlags.Chat;

    public static WorkerCommandLane Resolve(string kind, string? payloadJson = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);

        if (kind == WorkerCommandKinds.OpenCodeLive)
        {
            return WorkerCommandLane.OpenCodeLive;
        }

        if (kind.StartsWith("opencode.", StringComparison.Ordinal))
        {
            if (IsChatPayload(payloadJson))
            {
                return WorkerCommandLane.OpenCodeChat;
            }

            return IsReviewerPayload(payloadJson)
                ? WorkerCommandLane.OpenCodeReview
                : WorkerCommandLane.OpenCode;
        }

        return kind switch
        {
            WorkerCommandKinds.CommandRun => WorkerCommandLane.CommandRun,
            WorkerCommandKinds.FileWrite => WorkerCommandLane.FileWrite,
            WorkerCommandKinds.FilePrepareEvidence => WorkerCommandLane.FileWrite,
            WorkerCommandKinds.FileCaptureEvidence => WorkerCommandLane.FileWrite,
            WorkerCommandKinds.WorkerUpdate => WorkerCommandLane.WorkerUpdate,
            _ => WorkerCommandLane.Git
        };
    }

    /// <summary>True when the server marked the command as belonging to a reviewer session.</summary>
    public static bool IsReviewerPayload(string? payloadJson) =>
        WorkerCommandPayloadFlags.HasTrueFlag(payloadJson, ReviewerPayloadFlag);

    /// <summary>True when the server marked the command as belonging to a remediation chat session.</summary>
    public static bool IsChatPayload(string? payloadJson) =>
        WorkerCommandPayloadFlags.HasTrueFlag(payloadJson, ChatPayloadFlag);
}

/// <summary>
/// Default executor router. OpenCode commands go to the worker's OpenCode server; git, verify and
/// file commands go to the worker's local repository executor.
/// </summary>
public sealed class WorkerCommandDispatcher : IWorkerCommandExecutor, IDisposable
{
    private readonly WorkerOpenCodeExecutor _openCode;
    private readonly WorkerGitExecutor _git;
    private readonly WorkerUpdateExecutor _update;

    public WorkerCommandDispatcher(WorkerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _openCode = new WorkerOpenCodeExecutor(config);
        _git = new WorkerGitExecutor(config);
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

        return WorkerCommandLanes.Resolve(kind) is WorkerCommandLane.OpenCode
            or WorkerCommandLane.OpenCodeReview
            or WorkerCommandLane.OpenCodeLive
            or WorkerCommandLane.OpenCodeChat
            ? _openCode.ExecuteAsync(kind, payloadJson, cancellationToken)
            : _git.ExecuteAsync(kind, payloadJson, cancellationToken);
    }

    public void Dispose() => _openCode.Dispose();
}
