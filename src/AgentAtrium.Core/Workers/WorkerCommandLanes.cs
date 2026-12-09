using System.Text.Json;

namespace AgentAtrium.Core.Workers;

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
    FileWrite
}

/// <summary>
/// Maps every command kind to the lane that executes it. The mapping is shared by the worker's
/// lane queues and the server's claim: a worker tells the server which lanes currently have queue
/// space, and the server only claims a Pending command for one of those lanes.
/// </summary>
public static class WorkerCommandLanes
{
    /// <summary>The payload flag the server sets on every command of a reviewer session.</summary>
    public const string ReviewerPayloadFlag = "reviewer";

    /// <summary>The payload flag the server sets on every command of a remediation chat session.</summary>
    public const string ChatPayloadFlag = "chat";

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
            _ => WorkerCommandLane.Git
        };
    }

    /// <summary>True when the server marked the command as belonging to a reviewer session.</summary>
    public static bool IsReviewerPayload(string? payloadJson) =>
        HasTrueFlag(payloadJson, ReviewerPayloadFlag);

    /// <summary>True when the server marked the command as belonging to a remediation chat session.</summary>
    public static bool IsChatPayload(string? payloadJson) =>
        HasTrueFlag(payloadJson, ChatPayloadFlag);

    private static bool HasTrueFlag(string? payloadJson, string flagName)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty(flagName, out var flag) &&
                   flag.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
