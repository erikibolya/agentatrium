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

    /// <summary>
    /// Minimum prompt-submission deadline. A prompt only submits work to the model, so a short
    /// configured server deadline must not be stretched to the old five-minute floor: the worker
    /// would then keep the command alive well past the server's waiter. The floor stays below
    /// <see cref="OpenCodeCommandGrace"/>, so even a one-second configured deadline remains inside
    /// the server's outer bound.
    /// </summary>
    public static readonly TimeSpan OpenCodePromptMinimum = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long before a command's absolute deadline the worker cancels execution. The margin is
    /// reserved for posting the terminal result; the server's waiter still expires later, so the
    /// worker gives up first and the run never fails while the worker keeps mutating the checkout.
    /// </summary>
    public static readonly TimeSpan ExpirySafetyMargin = TimeSpan.FromSeconds(5);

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

    /// <summary>
    /// A worker-owned design render builds the project and renders every variant. It is much
    /// slower than a git read or a single verify command, so it gets the long lane budget.
    /// </summary>
    public static readonly TimeSpan DesignRender = TimeSpan.FromMinutes(15);

    /// <summary>Extra time the server waits beyond the worker's design render deadline.</summary>
    public static readonly TimeSpan DesignRenderCompletionGrace = TimeSpan.FromMinutes(1);

    /// <summary>The server's waiter for a design render: the worker deadline plus the post grace.</summary>
    public static readonly TimeSpan DesignRenderWaiter = DesignRender + DesignRenderCompletionGrace;

    /// <summary>Preparing or uploading a run's visual evidence folder on the worker.</summary>
    public static readonly TimeSpan Evidence = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Extra time the server waits beyond the worker's evidence deadline. The base64 completion of
    /// a maximum capture is ~33 MiB; the worker must cancel before the server waiter, but the
    /// server still needs a window to receive and store that post.
    /// </summary>
    public static readonly TimeSpan EvidenceCompletionGrace = TimeSpan.FromMinutes(2);

    /// <summary>The server's waiter for an evidence command: the worker deadline plus the post grace.</summary>
    public static readonly TimeSpan EvidenceWaiter = Evidence + EvidenceCompletionGrace;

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
    /// A heartbeat's active list is a snapshot taken before the request is sent, so a command
    /// claimed while that request is in flight is <c>Running</c> in the database but absent from
    /// the list. A command that started inside this window is not abandoned by that beat; a later
    /// beat settles it if the worker really lost it. The window covers the heartbeat interval and
    /// the request in flight.
    /// </summary>
    public static readonly TimeSpan ClaimOwnershipGrace = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a worker stays unavailable for new bridge work after a <c>worker.update</c> was
    /// scheduled. The worker completes the command as soon as the detached applier is started, so
    /// the row alone cannot prove the process restarted: the guard lasts until the worker sends a
    /// heartbeat after that completion, and this window bounds a worker that never comes back.
    /// </summary>
    public static readonly TimeSpan UpdateGuardWindow = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The default and minimum silence before a worker's pending and running commands count as
    /// abandoned. A worker that reports a heartbeat interval gets the derived
    /// <see cref="WorkerHealthPolicy.OnlineWindowFor"/> instead; this value remains the floor and
    /// the legacy default.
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

            return kind == WorkerCommandKinds.OpenCodePrompt && command < OpenCodePromptMinimum
                ? OpenCodePromptMinimum
                : command;
        }

        return kind switch
        {
            WorkerCommandKinds.CommandRun => CommandRun(ReadTimeoutMilliseconds(payloadJson)),
            WorkerCommandKinds.FileWrite => FileWrite,
            WorkerCommandKinds.FilePrepareEvidence or WorkerCommandKinds.FileCaptureEvidence => Evidence,
            WorkerCommandKinds.DesignRender => DesignRender,
            WorkerCommandKinds.ForgePublishAutoSync or WorkerCommandKinds.ForgeSupersedeAutoSync => Forge,
            WorkerCommandKinds.WorkerUpdate => WorkerUpdate,
            _ when kind.StartsWith("git.", StringComparison.Ordinal) => Git,
            _ => Default
        };
    }

    /// <summary>
    /// The worker's effective deadline for one already-claimed command. It is the kind's own
    /// deadline capped by the command's absolute <paramref name="expiresAt"/>, with a margin kept
    /// for posting the result. The server's waiter expires at <paramref name="expiresAt"/>, so the
    /// worker always gives up first. A zero result means the remaining budget is not positive: the
    /// worker must not start the command and should post a terminal failure instead.
    /// </summary>
    public static TimeSpan ClampToExpiry(
        TimeSpan kindDeadline,
        DateTimeOffset? expiresAt,
        DateTimeOffset now,
        TimeSpan safetyMargin)
    {
        if (expiresAt is not { } expires)
        {
            return kindDeadline;
        }

        if (safetyMargin < TimeSpan.Zero)
        {
            safetyMargin = TimeSpan.Zero;
        }

        var remaining = expires - now - safetyMargin;
        if (remaining <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return remaining < kindDeadline ? remaining : kindDeadline;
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
