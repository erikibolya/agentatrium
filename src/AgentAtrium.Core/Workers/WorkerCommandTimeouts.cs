using System.Text.Json;

namespace AgentAtrium.Core.Workers;

/// <summary>
/// Command deadlines shared by the server's waiters and the worker's execution loop. Keeping the
/// values here stops the two sides from drifting: the worker must give up first so it can post a
/// failed result before the server's waiter times out.
/// </summary>
public static class WorkerCommandTimeouts
{
    /// <summary>All <c>git.*</c> commands, matching the server's worktree bridge.</summary>
    public static readonly TimeSpan Git = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Fallback deadline for an OpenCode command when the payload carries no
    /// <c>timeoutMilliseconds</c>. The server sends its configured deadline so a loaded worker can
    /// create a session without hitting a fixed two-minute limit.
    /// </summary>
    public static readonly TimeSpan OpenCode = TimeSpan.FromMinutes(10);

    /// <summary>Extra time the server waits beyond an OpenCode command's deadline.</summary>
    public static readonly TimeSpan OpenCodeCommandGrace = TimeSpan.FromMinutes(1);

    /// <summary>Prompt submission; the model starts work asynchronously.</summary>
    public static readonly TimeSpan OpenCodePrompt = TimeSpan.FromMinutes(5);

    /// <summary>Extra time the worker allows beyond the payload's wait deadline.</summary>
    public static readonly TimeSpan OpenCodeWaitGrace = TimeSpan.FromMinutes(6);

    /// <summary>The worker never waits less than this for an <c>opencode.wait</c>.</summary>
    public static readonly TimeSpan OpenCodeWaitMinimum = TimeSpan.FromMinutes(1);

    /// <summary>Extra time for a verify/setup command beyond its own payload timeout.</summary>
    public static readonly TimeSpan CommandRunGrace = TimeSpan.FromMinutes(5);

    /// <summary>Deadline for an infinite verify/setup command; the worker still needs a bound.</summary>
    public static readonly TimeSpan CommandRunInfinite = TimeSpan.FromHours(6);

    /// <summary>Writing an intake attachment to the worker's checkout.</summary>
    public static readonly TimeSpan FileWrite = TimeSpan.FromMinutes(2);

    /// <summary>Preparing or uploading a run's visual evidence folder on the worker.</summary>
    public static readonly TimeSpan Evidence = TimeSpan.FromMinutes(5);

    /// <summary>Pushing an auto-sync branch and opening or closing its pull request on the worker.</summary>
    public static readonly TimeSpan Forge = TimeSpan.FromMinutes(5);

    /// <summary>
    /// A self-update publishes the worker from source. Building and publishing a clean checkout is
    /// slower than a run's verify, but it is still bounded so a hung dotnet process is reported as a
    /// failed command rather than wedging the update lane forever.
    /// </summary>
    public static readonly TimeSpan WorkerUpdate = TimeSpan.FromMinutes(20);

    /// <summary>Fallback for a command kind without a more specific deadline.</summary>
    public static readonly TimeSpan Default = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a claimed command stays leased to its worker. The worker heartbeat renews it; a
    /// running command whose lease passes this deadline is failed by platform maintenance.
    /// </summary>
    public static readonly TimeSpan CommandLease = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long a worker can be silent before its pending and running commands count as abandoned.
    /// This is the same presence window the heartbeat uses.
    /// </summary>
    public static readonly TimeSpan WorkerOfflineAfter =
        TimeSpan.FromSeconds(WorkerTokens.OnlineSeconds);

    /// <summary>
    /// The worker's deadline for one command. The wait and command-run values are derived from the
    /// payload so the worker cancels just before the server's matching waiter does.
    /// </summary>
    public static TimeSpan ForCommand(string kind, string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return Default;
        }

        if (kind.StartsWith("opencode.", StringComparison.Ordinal))
        {
            if (kind == WorkerCommandKinds.OpenCodeWait)
            {
                return OpenCodeWait(
                    ReadDeadline(payloadJson) ?? DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow);
            }

            var configured = ReadTimeoutMilliseconds(payloadJson);
            var command = configured > 0
                ? TimeSpan.FromMilliseconds(configured)
                : OpenCode;

            return kind == WorkerCommandKinds.OpenCodePrompt && command < OpenCodePrompt
                ? OpenCodePrompt
                : command;
        }

        return kind switch
        {
            WorkerCommandKinds.CommandRun => CommandRun(ReadTimeoutMilliseconds(payloadJson)),
            WorkerCommandKinds.FileWrite => FileWrite,
            WorkerCommandKinds.FilePrepareEvidence or WorkerCommandKinds.FileCaptureEvidence => Evidence,
            WorkerCommandKinds.ForgePublishAutoSync or WorkerCommandKinds.ForgeSupersedeAutoSync => Forge,
            WorkerCommandKinds.WorkerUpdate => WorkerUpdate,
            _ when kind.StartsWith("git.", StringComparison.Ordinal) => Git,
            _ => Default
        };
    }

    /// <summary>
    /// The server's wait timeout for <c>opencode.wait</c>: the caller's deadline plus six minutes,
    /// with a one-minute floor for a deadline that has already passed.
    /// </summary>
    public static TimeSpan OpenCodeWait(DateTimeOffset deadline, DateTimeOffset now)
    {
        var timeout = deadline - now + OpenCodeWaitGrace;
        return timeout < OpenCodeWaitMinimum ? OpenCodeWaitMinimum : timeout;
    }

    /// <summary>
    /// The server's wait timeout for <c>command.run</c>: the process timeout plus five minutes, or
    /// six hours when the process timeout is infinite.
    /// </summary>
    public static TimeSpan CommandRun(int timeoutMilliseconds)
    {
        if (timeoutMilliseconds < 0)
        {
            return CommandRunInfinite;
        }

        return TimeSpan.FromMilliseconds(timeoutMilliseconds) + CommandRunGrace;
    }

    private static DateTimeOffset? ReadDeadline(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return TryReadDateTimeOffset(document.RootElement, "deadline");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int ReadTimeoutMilliseconds(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var value = TryReadInt32(document.RootElement, "timeoutMilliseconds");
            return value ?? -1;
        }
        catch (JsonException)
        {
            return -1;
        }
    }

    private static DateTimeOffset? TryReadDateTimeOffset(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.String &&
                property.Value.TryGetDateTimeOffset(out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static int? TryReadInt32(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.Number &&
                property.Value.TryGetInt32(out var value))
            {
                return value;
            }
        }

        return null;
    }
}
