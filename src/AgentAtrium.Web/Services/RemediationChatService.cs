using System.Globalization;
using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Mcp;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Opens, reads, sends to, stops and replaces one task-scoped remediation conversation.
/// </summary>
/// <remarks>
/// <para>
/// The conversation is authorized by project membership/admin exactly like the failure
/// explanation. It is read-only by construction: this service never calls the task queue, the
/// retry service, git or a shell. Its only agent seam is <see cref="IRemediationChatAgent"/>, which
/// can create a session, prompt, wait and interrupt. The human stays the decision maker; handing a
/// conclusion to Retry is a separate, explicit action in the dialog.
/// </para>
/// <para>
/// Every exchange is claimed by moving the row to <see cref="RemediationChatStatus.Waiting"/>, and
/// every terminal transition is conditional on that claim. A Stop or New conversation therefore
/// wins over an in-flight exchange instead of being undone when the late answer arrives. If the
/// checkout guarded for the exchange changes, or a worker checkout cannot be inspected at all,
/// the conversation closes for good, its session is cleared and stopped, and the answer is
/// discarded; the compromised or unverifiable session is never reused.
/// </para>
/// </remarks>
public interface IRemediationChatService
{
    /// <summary>
    /// Returns the open conversation for the task or creates one seeded with the task acceptance
    /// criteria, failure explanation, latest run/verify/reviewer evidence, diff stat and events.
    /// A missing task is not found; another project's task is also not found; a viewer without the
    /// project is forbidden.
    /// </summary>
    Task<RemediationChatLookup> GetOrCreateAsync(
        Guid taskId,
        Guid projectId,
        FailureViewer viewer,
        CancellationToken cancellationToken = default);

    /// <summary>Closes the current conversation (if any) and opens a new seeded one on the task.</summary>
    Task<RemediationChatResult> StartNewAsync(
        Guid taskId,
        Guid projectId,
        FailureViewer viewer,
        CancellationToken cancellationToken = default);

    /// <summary>Persists the human message, asks the read-only agent and persists its answer.</summary>
    Task<RemediationChatResult> SendAsync(
        Guid chatId,
        Guid projectId,
        FailureViewer viewer,
        string message,
        CancellationToken cancellationToken = default);

    /// <summary>Stops the agent session and closes the conversation without touching the task.</summary>
    Task<RemediationChatResult> StopAsync(
        Guid chatId,
        Guid projectId,
        FailureViewer viewer,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class RemediationChatService(
    IDbContextFactory<AtriumDbContext> factory,
    ITaskFailureExplanationService failureExplanations,
    IRemediationChatAgent agent,
    IRemediationChatWorktreeGuard worktreeGuard,
    TimeProvider time,
    IOptions<RemediationChatOptions> options,
    ILogger<RemediationChatService> logger) : IRemediationChatService
{
    private readonly RemediationChatOptions _options = options.Value;

    public async Task<RemediationChatLookup> GetOrCreateAsync(
        Guid taskId,
        Guid projectId,
        FailureViewer viewer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewer);

        var task = await ReadTaskAsync(taskId, projectId, cancellationToken);
        if (task is null)
        {
            return RemediationChatLookup.NotFound();
        }

        if (!viewer.CanView(task.ProjectId))
        {
            return RemediationChatLookup.Forbidden();
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var existing = await LoadOpenChatAsync(db, taskId, projectId, cancellationToken);
        if (existing is not null)
        {
            return RemediationChatLookup.Found(Map(existing));
        }

        var explanationLookup = await failureExplanations.GetAsync(
            taskId,
            projectId,
            viewer,
            cancellationToken);
        var explanation = explanationLookup.Explanation;
        var seed = RemediationChatSeedBuilder.Build(ToSeedInput(task, explanation, time.GetUtcNow()));

        var chat = new RemediationChat
        {
            ProjectId = projectId,
            TaskId = taskId,
            RunId = explanation?.LatestRun?.Id,
            Status = RemediationChatStatus.Active,
            CreatedAt = time.GetUtcNow(),
            UpdatedAt = time.GetUtcNow(),
            CreatedBy = RemediationChatActors.Human,
            Messages =
            [
                new RemediationChatMessage
                {
                    ProjectId = projectId,
                    TaskId = taskId,
                    RunId = explanation?.LatestRun?.Id,
                    Author = RemediationChatAuthor.System,
                    Kind = RemediationChatMessageKind.Context,
                    Content = seed,
                    CreatedAt = time.GetUtcNow()
                }
            ]
        };

        db.RemediationChats.Add(chat);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException) when (cancellationToken.IsCancellationRequested is false)
        {
            // A concurrent open won the partial unique index. Return its row instead of a second
            // conversation; the task still has exactly one open chat.
            db.ChangeTracker.Clear();
            var concurrent = await LoadOpenChatAsync(db, taskId, projectId, cancellationToken);
            if (concurrent is null)
            {
                throw;
            }

            return RemediationChatLookup.Found(Map(concurrent));
        }

        return RemediationChatLookup.Found(Map(chat));
    }

    public async Task<RemediationChatResult> StartNewAsync(
        Guid taskId,
        Guid projectId,
        FailureViewer viewer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewer);

        var task = await ReadTaskAsync(taskId, projectId, cancellationToken);
        if (task is null)
        {
            return RemediationChatResult.Failed(UiText.RemediationChat.NotFound);
        }

        if (!viewer.CanView(task.ProjectId))
        {
            return RemediationChatResult.Failed(UiText.RemediationChat.Forbidden);
        }

        var explanationLookup = await failureExplanations.GetAsync(
            taskId,
            projectId,
            viewer,
            cancellationToken);
        var explanation = explanationLookup.Explanation;
        var now = time.GetUtcNow();
        var sessions = new List<string>();

        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            // Close first, then read the sessions of exactly these rows. Attaching a session is
            // conditional on Waiting, so once the rows are Closed no late exchange can add one;
            // reading first would leak a session persisted between the read and the close.
            await db.RemediationChats
                .Where(chat =>
                    chat.TaskId == taskId &&
                    chat.ProjectId == projectId &&
                    chat.Status != RemediationChatStatus.Closed)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(chat => chat.Status, RemediationChatStatus.Closed)
                        .SetProperty(chat => chat.ClosedAt, now)
                        .SetProperty(chat => chat.UpdatedAt, now),
                    cancellationToken);

            var closedSessions = await db.RemediationChats
                .AsNoTracking()
                .Where(chat =>
                    chat.TaskId == taskId &&
                    chat.ProjectId == projectId &&
                    chat.Status == RemediationChatStatus.Closed &&
                    chat.ClosedAt == now)
                .Select(chat => chat.OpenCodeSessionId)
                .ToListAsync(cancellationToken);
            sessions.AddRange(closedSessions
                .Where(session => !string.IsNullOrWhiteSpace(session))
                .Select(session => session!));
        }

        await StopSessionsAsync(sessions, cancellationToken);

        var seed = RemediationChatSeedBuilder.Build(ToSeedInput(task, explanation, now));
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var chat = new RemediationChat
            {
                ProjectId = projectId,
                TaskId = taskId,
                RunId = explanation?.LatestRun?.Id,
                Status = RemediationChatStatus.Active,
                CreatedAt = now,
                UpdatedAt = now,
                CreatedBy = RemediationChatActors.Human,
                Messages =
                [
                    new RemediationChatMessage
                    {
                        ProjectId = projectId,
                        TaskId = taskId,
                        RunId = explanation?.LatestRun?.Id,
                        Author = RemediationChatAuthor.System,
                        Kind = RemediationChatMessageKind.Context,
                        Content = seed,
                        CreatedAt = now
                    }
                ]
            };

            db.RemediationChats.Add(chat);
            await db.SaveChangesAsync(cancellationToken);
            return RemediationChatResult.Ok(Map(chat));
        }
    }

    public async Task<RemediationChatResult> SendAsync(
        Guid chatId,
        Guid projectId,
        FailureViewer viewer,
        string message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewer);

        if (string.IsNullOrWhiteSpace(message))
        {
            return RemediationChatResult.Failed(UiText.RemediationChat.EmptyMessage);
        }

        var chat = await ReadChatAsync(chatId, projectId, cancellationToken);
        if (chat is null)
        {
            return RemediationChatResult.Failed(UiText.RemediationChat.NotFound);
        }

        if (!viewer.CanView(chat.ProjectId))
        {
            return RemediationChatResult.Failed(UiText.RemediationChat.Forbidden);
        }

        if (chat.Status == RemediationChatStatus.Closed)
        {
            return RemediationChatResult.Failed(UiText.RemediationChat.Closed);
        }

        // A conversation that ended because the agent changed the checkout, or because the worker
        // checkout could not be inspected, is finished for good. Its OpenCode session is cleared
        // and stopped on the violation; it must never be prompted again, even if a row written
        // before this rule still says Unavailable.
        if (string.Equals(chat.LastErrorCode, RemediationChatErrorCodes.ReadOnlyViolation, StringComparison.Ordinal) ||
            string.Equals(chat.LastErrorCode, RemediationChatErrorCodes.GuardUnavailable, StringComparison.Ordinal))
        {
            return RemediationChatResult.Failed(UiText.RemediationChat.Closed, Map(chat));
        }

        var task = await ReadTaskAsync(chat.TaskId, projectId, cancellationToken);
        if (task is null)
        {
            return RemediationChatResult.Failed(UiText.RemediationChat.NotFound);
        }

        var now = time.GetUtcNow();
        var text = McpRedaction.Text(
            message.Trim(),
            Math.Clamp(_options.MaxMessageChars, 200, 20000)) ?? string.Empty;

        // Claim the single in-flight slot and persist the human message in the same transaction.
        // A second send from another tab or a double click loses this conditional update and
        // reports that the agent is still answering, while a Stop that already closed the chat
        // also loses the claim so no stale human message is written.
        var claimed = await TryClaimForSendAsync(
            chatId,
            projectId,
            chat.TaskId,
            chat.RunId,
            text,
            now,
            cancellationToken);
        if (!claimed)
        {
            var current = await ReadChatAsync(chatId, projectId, cancellationToken);
            return RemediationChatResult.Failed(
                current is { Status: RemediationChatStatus.Closed }
                    ? UiText.RemediationChat.Closed
                    : UiText.RemediationChat.Busy,
                current is null ? null : Map(current));
        }

        var seed = await ReadContextSeedAsync(chatId, cancellationToken);
        var sessionId = chat.OpenCodeSessionId;
        string? prompt = null;
        var createdSession = false;

        // Guard the exact checkout the session runs in. A task without a run falls back to the
        // project checkout, so the guard must cover that path too; guarding only LatestWorktree
        // would leave the no-run conversation with no read-only check at all. The worker id is the
        // same one the router derives for this directory: the latest run's worker for a run
        // worktree, or the project default worker for a worker-backed project checkout.
        var usesLatestWorktree = !string.IsNullOrWhiteSpace(task.LatestWorktree);
        var sessionDirectory = usesLatestWorktree ? task.LatestWorktree : task.ProjectRepoPath;
        var sessionWorkerId = usesLatestWorktree ? task.LatestRunWorkerId : task.ProjectDefaultWorkerId;
        string? worktreeBefore = null;

        try
        {
            // The chat is read-only by role, but the claim is checked against the real checkout. A
            // changed HEAD or dirty state after the agent answered means the answer is not trusted.
            var before = await worktreeGuard.CaptureStateAsync(
                sessionDirectory,
                sessionWorkerId,
                cancellationToken);

            // A worker checkout the guard cannot inspect is an unverifiable write surface. Never
            // prompt it: close the conversation instead of assuming "no violation".
            if (sessionWorkerId is not null && !before.Inspected)
            {
                await CloseOnGuardFailureAsync(
                    chatId,
                    projectId,
                    chat.TaskId,
                    chat.RunId,
                    sessionId,
                    cancellationToken);
                var blocked = await ReadChatAsync(chatId, projectId, cancellationToken);
                return blocked is null
                    ? RemediationChatResult.Failed(UiText.RemediationChat.NotFound)
                    : RemediationChatResult.Ok(Map(blocked));
            }

            worktreeBefore = before.State;

            if (string.IsNullOrWhiteSpace(sessionId))
            {
                sessionId = await agent.CreateSessionAsync(
                    sessionDirectory ?? string.Empty,
                    BuildSessionTitle(task.Title),
                    string.IsNullOrWhiteSpace(task.ReviewerAgentName)
                        ? _options.AgentName
                        : task.ReviewerAgentName,
                    cancellationToken);
                createdSession = true;

                // Stop or New may have closed the chat while the session was being created. Do not
                // attach a live session to a chat that is no longer claimed; stop it instead.
                if (!await PersistSessionAsync(chatId, sessionId, time.GetUtcNow(), cancellationToken))
                {
                    await StopSessionsAsync([sessionId], CancellationToken.None);
                    var abandoned = await ReadChatAsync(chatId, projectId, cancellationToken);
                    return abandoned is null
                        ? RemediationChatResult.Failed(UiText.RemediationChat.NotFound)
                        : RemediationChatResult.Ok(Map(abandoned));
                }
            }

            prompt = createdSession && !string.IsNullOrWhiteSpace(seed)
                ? seed + "\n\n## Human message\n" + text
                : text;

            var answer = await agent.AskAsync(sessionId, prompt, cancellationToken);
            var answeredAt = time.GetUtcNow();
            var after = await worktreeGuard.CaptureStateAsync(
                sessionDirectory,
                sessionWorkerId,
                cancellationToken);
            var guardFailed = sessionWorkerId is not null && !after.Inspected;
            var readOnlyViolated =
                worktreeBefore is not null &&
                after.Inspected &&
                !string.Equals(worktreeBefore, after.State, StringComparison.Ordinal);

            if (guardFailed)
            {
                // The prompt already ran but the worker checkout cannot be read again. The exchange
                // is unverified, so discard the answer and abandon the session instead of treating
                // two unusable snapshots as "no violation".
                await CloseOnGuardFailureAsync(
                    chatId,
                    projectId,
                    chat.TaskId,
                    chat.RunId,
                    sessionId,
                    cancellationToken);
            }
            else if (readOnlyViolated)
            {
                // The checkout changed during a read-only exchange. Discard the answer so it can
                // never become retry guidance, clear the compromised session and close the
                // conversation so a second send cannot reuse it. The close is conditional on the
                // claim: if Stop/New already won, its state stays.
                var closed = await TryCompleteAsync(
                    chatId,
                    RemediationChatStatus.Closed,
                    RemediationChatErrorCodes.ReadOnlyViolation,
                    UiText.RemediationChat.ReadOnlyViolation,
                    close: true,
                    clearSession: true,
                    Notice(
                        chatId,
                        projectId,
                        chat.TaskId,
                        chat.RunId,
                        RemediationChatAuthor.System,
                        RemediationChatMessageKind.Notice,
                        UiText.RemediationChat.ReadOnlyViolation,
                        answeredAt),
                    answeredAt,
                    cancellationToken);

                if (closed && !string.IsNullOrWhiteSpace(sessionId))
                {
                    await StopSessionsAsync([sessionId], CancellationToken.None);
                }
            }
            else if (!string.IsNullOrWhiteSpace(answer))
            {
                await TryCompleteAsync(
                    chatId,
                    RemediationChatStatus.Active,
                    null,
                    null,
                    close: false,
                    clearSession: false,
                    Notice(
                        chatId,
                        projectId,
                        chat.TaskId,
                        chat.RunId,
                        RemediationChatAuthor.Agent,
                        RemediationChatMessageKind.Message,
                        McpRedaction.Text(answer, Math.Clamp(_options.MaxMessageChars, 200, 20000))!,
                        answeredAt),
                    answeredAt,
                    cancellationToken);
            }
            else
            {
                await TryCompleteAsync(
                    chatId,
                    RemediationChatStatus.Active,
                    "no_reply",
                    UiText.RemediationChat.NoReply,
                    close: false,
                    clearSession: false,
                    Notice(
                        chatId,
                        projectId,
                        chat.TaskId,
                        chat.RunId,
                        RemediationChatAuthor.System,
                        RemediationChatMessageKind.Notice,
                        UiText.RemediationChat.NoReply,
                        answeredAt),
                    answeredAt,
                    cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The circuit or caller went away. Leave a durable, honest state rather than Waiting,
            // but never reopen a chat that Stop or New already closed.
            await TryCompleteAsync(
                chatId,
                RemediationChatStatus.Active,
                "cancelled",
                UiText.RemediationChat.Cancelled,
                close: false,
                clearSession: false,
                message: null,
                time.GetUtcNow(),
                CancellationToken.None);
            throw;
        }
        catch (Exception ex) when (ex is OpenCodeTimeoutException or OpenCodeUnavailableException or OpenCodeProtocolException)
        {
            await RecordAgentFailureAsync(chatId, projectId, chat.TaskId, chat.RunId, ex, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The remediation chat {ChatId} exchange failed unexpectedly.", chatId);
            await RecordFailureAsync(
                chatId,
                projectId,
                chat.TaskId,
                chat.RunId,
                "failed",
                UiText.RemediationChat.AgentFailed,
                cancellationToken);
        }

        var refreshed = await ReadChatAsync(chatId, projectId, cancellationToken);
        return refreshed is null
            ? RemediationChatResult.Failed(UiText.RemediationChat.NotFound)
            : RemediationChatResult.Ok(Map(refreshed));
    }

    public async Task<RemediationChatResult> StopAsync(
        Guid chatId,
        Guid projectId,
        FailureViewer viewer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewer);

        var chat = await ReadChatAsync(chatId, projectId, cancellationToken);
        if (chat is null)
        {
            return RemediationChatResult.Failed(UiText.RemediationChat.NotFound);
        }

        if (!viewer.CanView(chat.ProjectId))
        {
            return RemediationChatResult.Failed(UiText.RemediationChat.Forbidden);
        }

        var now = time.GetUtcNow();
        var closedNow = false;
        if (chat.Status != RemediationChatStatus.Closed)
        {
            await using (var db = await factory.CreateDbContextAsync(cancellationToken))
            {
                // Close atomically instead of read-modify-write. A send that is creating its
                // session concurrently either attached it before this update (the fresh read
                // below stops it) or loses its conditional persist because the row is now Closed.
                var rows = await db.RemediationChats
                    .Where(candidate =>
                        candidate.Id == chatId &&
                        candidate.ProjectId == projectId &&
                        candidate.Status != RemediationChatStatus.Closed)
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(candidate => candidate.Status, RemediationChatStatus.Closed)
                            .SetProperty(candidate => candidate.ClosedAt, now)
                            .SetProperty(candidate => candidate.UpdatedAt, now),
                        cancellationToken);
                closedNow = rows == 1;
            }

            if (closedNow)
            {
                await AppendMessageAsync(
                    chatId,
                    projectId,
                    chat.TaskId,
                    chat.RunId,
                    RemediationChatAuthor.System,
                    RemediationChatMessageKind.Notice,
                    UiText.RemediationChat.Stopped,
                    now,
                    cancellationToken);
            }
        }

        var refreshed = await ReadChatAsync(chatId, projectId, cancellationToken);
        if (closedNow && !string.IsNullOrWhiteSpace(refreshed?.OpenCodeSessionId))
        {
            await StopSessionsAsync([refreshed.OpenCodeSessionId], cancellationToken);
        }

        return refreshed is null
            ? RemediationChatResult.Failed(UiText.RemediationChat.NotFound)
            : RemediationChatResult.Ok(Map(refreshed));
    }

    private async Task RecordAgentFailureAsync(
        Guid chatId,
        Guid projectId,
        Guid taskId,
        Guid? runId,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var (code, message, clearSession) = exception switch
        {
            OpenCodeTimeoutException => (
                "timeout",
                UiText.RemediationChat.Timeout,
                false),
            OpenCodeProtocolException { StatusCode: HttpStatusCode.NotFound } => (
                "session_expired",
                UiText.RemediationChat.SessionExpired,
                true),
            OpenCodeUnavailableException { StatusCode: HttpStatusCode.NotFound } => (
                "session_expired",
                UiText.RemediationChat.SessionExpired,
                true),
            OpenCodeUnavailableException => (
                "unavailable",
                UiText.RemediationChat.Unavailable,
                false),
            _ => (
                "failed",
                UiText.RemediationChat.AgentFailed,
                false)
        };

        await RecordFailureAsync(
            chatId,
            projectId,
            taskId,
            runId,
            code,
            message,
            cancellationToken,
            clearSession);
    }

    /// <summary>
    /// Closes a conversation whose worker checkout could not be inspected. No answer from the
    /// exchange is accepted and the session is cleared and stopped, so a client can never reuse a
    /// potentially unverified session. The close is conditional on the send claim, exactly like a
    /// read-only violation.
    /// </summary>
    private async Task CloseOnGuardFailureAsync(
        Guid chatId,
        Guid projectId,
        Guid taskId,
        Guid? runId,
        string? sessionId,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var closed = await TryCompleteAsync(
            chatId,
            RemediationChatStatus.Closed,
            RemediationChatErrorCodes.GuardUnavailable,
            UiText.RemediationChat.GuardUnavailable,
            close: true,
            clearSession: true,
            Notice(
                chatId,
                projectId,
                taskId,
                runId,
                RemediationChatAuthor.System,
                RemediationChatMessageKind.Notice,
                UiText.RemediationChat.GuardUnavailable,
                now),
            now,
            cancellationToken);

        if (closed && !string.IsNullOrWhiteSpace(sessionId))
        {
            await StopSessionsAsync([sessionId], CancellationToken.None);
        }
    }

    private async Task RecordFailureAsync(
        Guid chatId,
        Guid projectId,
        Guid taskId,
        Guid? runId,
        string code,
        string message,
        CancellationToken cancellationToken,
        bool clearSession = false)
    {
        var now = time.GetUtcNow();

        // The terminal transition is conditional on the send claim. If Stop or New closed the
        // conversation while the exchange was in flight, the late failure must not reopen it; in
        // that case no notice is appended either, because the human already closed the chat.
        await TryCompleteAsync(
            chatId,
            RemediationChatStatus.Unavailable,
            code,
            message,
            close: false,
            clearSession,
            Notice(
                chatId,
                projectId,
                taskId,
                runId,
                RemediationChatAuthor.System,
                RemediationChatMessageKind.Notice,
                message,
                now),
            now,
            cancellationToken);
    }

    private async Task<bool> TryClaimForSendAsync(
        Guid chatId,
        Guid projectId,
        Guid taskId,
        Guid? runId,
        string text,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var waiting = RemediationChatStatus.Waiting.ToString();
        var active = RemediationChatStatus.Active.ToString();
        var unavailable = RemediationChatStatus.Unavailable.ToString();

        var messageId = Guid.CreateVersion7();
        var human = RemediationChatAuthor.Human.ToString();
        var kind = RemediationChatMessageKind.Message.ToString();

        // One statement claims the row and stores the human message. A data-modifying CTE keeps
        // this atomic without a user-initiated transaction, which the production retry strategy
        // does not allow. The insert selects from the claimed row, so a lost claim writes nothing.
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            WITH claimed AS (
                UPDATE "RemediationChats"
                SET "Status" = {waiting},
                    "UpdatedAt" = {now},
                    "LastErrorCode" = NULL,
                    "LastError" = NULL
                WHERE "Id" = {chatId}
                  AND "ProjectId" = {projectId}
                  AND "Status" IN ({active}, {unavailable})
                  AND ("LastErrorCode" IS NULL OR "LastErrorCode" NOT IN ({RemediationChatErrorCodes.ReadOnlyViolation}, {RemediationChatErrorCodes.GuardUnavailable}))
                RETURNING "Id"
            )
            INSERT INTO "RemediationChatMessages"
                ("Id", "ChatId", "ProjectId", "TaskId", "RunId", "Author", "Kind", "Content", "CreatedAt")
            SELECT {messageId}, "Id", {projectId}, {taskId}, {runId}, {human}, {kind}, {text}, {now}
            FROM claimed
            """,
            cancellationToken);

        return rows == 1;
    }

    /// <summary>
    /// Applies the one terminal transition of an exchange, but only while the row still belongs to
    /// the send claim (status <see cref="RemediationChatStatus.Waiting"/>). The conversation message
    /// and the status change commit together, so an answer is never stored under a chat that Stop or
    /// New closed and a closed chat is never reopened by a late reply.
    /// </summary>
    private async Task<bool> TryCompleteAsync(
        Guid chatId,
        RemediationChatStatus status,
        string? errorCode,
        string? error,
        bool close,
        bool clearSession,
        RemediationChatMessage? message,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var waiting = RemediationChatStatus.Waiting.ToString();
        var statusValue = status.ToString();
        var redactedError = error is null ? null : McpRedaction.Text(error, 1000);

        // Both the terminal status and the message are written by one statement, conditional on
        // the row still being Waiting. The insert selects from the updated row, so a late answer
        // is stored only when the exchange still owns the claim.
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (message is null)
        {
            var updated = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "RemediationChats"
                SET "Status" = {statusValue},
                    "UpdatedAt" = {now},
                    "LastErrorCode" = {errorCode},
                    "LastError" = {redactedError},
                    "ClosedAt" = CASE WHEN {close} THEN {now} ELSE "ClosedAt" END,
                    "OpenCodeSessionId" = CASE WHEN {clearSession} THEN NULL ELSE "OpenCodeSessionId" END
                WHERE "Id" = {chatId}
                  AND "Status" = {waiting}
                """,
                cancellationToken);

            return updated == 1;
        }

        var author = message.Author.ToString();
        var kind = message.Kind.ToString();
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            WITH completed AS (
                UPDATE "RemediationChats"
                SET "Status" = {statusValue},
                    "UpdatedAt" = {now},
                    "LastErrorCode" = {errorCode},
                    "LastError" = {redactedError},
                    "ClosedAt" = CASE WHEN {close} THEN {now} ELSE "ClosedAt" END,
                    "OpenCodeSessionId" = CASE WHEN {clearSession} THEN NULL ELSE "OpenCodeSessionId" END
                WHERE "Id" = {chatId}
                  AND "Status" = {waiting}
                RETURNING "Id"
            )
            INSERT INTO "RemediationChatMessages"
                ("Id", "ChatId", "ProjectId", "TaskId", "RunId", "Author", "Kind", "Content", "CreatedAt")
            SELECT {message.Id}, "Id", {message.ProjectId}, {message.TaskId}, {message.RunId}, {author}, {kind}, {message.Content}, {message.CreatedAt}
            FROM completed
            """,
            cancellationToken);

        return rows == 1;
    }

    private static RemediationChatMessage Notice(
        Guid chatId,
        Guid projectId,
        Guid taskId,
        Guid? runId,
        RemediationChatAuthor author,
        RemediationChatMessageKind kind,
        string content,
        DateTimeOffset createdAt) =>
        new()
        {
            ChatId = chatId,
            ProjectId = projectId,
            TaskId = taskId,
            RunId = runId,
            Author = author,
            Kind = kind,
            Content = content,
            CreatedAt = createdAt
        };

    private async Task<bool> PersistSessionAsync(
        Guid chatId,
        string sessionId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var waiting = RemediationChatStatus.Waiting.ToString();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "RemediationChats"
            SET "OpenCodeSessionId" = {sessionId},
                "UpdatedAt" = {now}
            WHERE "Id" = {chatId}
              AND "Status" = {waiting}
            """,
            cancellationToken);

        return rows == 1;
    }

    private async Task<string?> ReadContextSeedAsync(Guid chatId, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.RemediationChatMessages
            .AsNoTracking()
            .Where(message =>
                message.ChatId == chatId &&
                message.Kind == RemediationChatMessageKind.Context)
            .OrderBy(message => message.CreatedAt)
            .ThenBy(message => message.Id)
            .Select(message => message.Content)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task AppendMessageAsync(
        Guid chatId,
        Guid projectId,
        Guid taskId,
        Guid? runId,
        RemediationChatAuthor author,
        RemediationChatMessageKind kind,
        string content,
        DateTimeOffset createdAt,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        db.RemediationChatMessages.Add(new RemediationChatMessage
        {
            ChatId = chatId,
            ProjectId = projectId,
            TaskId = taskId,
            RunId = runId,
            Author = author,
            Kind = kind,
            Content = content,
            CreatedAt = createdAt
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<TaskChatContext?> ReadTaskAsync(
        Guid taskId,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var context = await db.TaskItems
            .AsNoTracking()
            .Where(task => task.Id == taskId)
            .Select(task => new TaskChatContext(
                task.Id,
                task.ProjectId,
                task.Title,
                task.Description,
                task.AcceptanceCriteria,
                task.Status,
                task.AgentAttempts,
                task.MaxAttempts,
                task.Role != null ? task.Role.Name : UiText.RemediationChat.UnassignedRole,
                task.Project.DefaultBranch,
                task.Project.RepoPath,
                db.Roles
                    .Where(role => role.TeamId == null &&
                                   role.Name == task.Project.ReviewerRoleName)
                    .Select(role => role.AgentName)
                    .FirstOrDefault(),
                task.Runs
                    .OrderByDescending(run => run.StartedAt)
                    .ThenByDescending(run => run.Id)
                    .Select(run => run.WorktreePath)
                    .FirstOrDefault(),
                task.Project.DefaultWorkerId,
                task.Runs
                    .OrderByDescending(run => run.StartedAt)
                    .ThenByDescending(run => run.Id)
                    .Select(run => run.WorkerId)
                    .FirstOrDefault()))
            .SingleOrDefaultAsync(cancellationToken);

        return context is not null && context.ProjectId == projectId ? context : null;
    }

    private async Task<RemediationChat?> ReadChatAsync(
        Guid chatId,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.RemediationChats
            .AsNoTracking()
            .Include(chat => chat.Messages)
            .Where(chat => chat.Id == chatId && chat.ProjectId == projectId)
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static async Task<RemediationChat?> LoadOpenChatAsync(
        AtriumDbContext db,
        Guid taskId,
        Guid projectId,
        CancellationToken cancellationToken) =>
        await db.RemediationChats
            .Include(chat => chat.Messages)
            .Where(chat =>
                chat.TaskId == taskId &&
                chat.ProjectId == projectId &&
                chat.Status != RemediationChatStatus.Closed)
            .OrderByDescending(chat => chat.CreatedAt)
            .ThenByDescending(chat => chat.Id)
            .FirstOrDefaultAsync(cancellationToken);

    private async Task StopSessionsAsync(
        IReadOnlyList<string> sessionIds,
        CancellationToken cancellationToken)
    {
        foreach (var sessionId in sessionIds.Distinct(StringComparer.Ordinal))
        {
            try
            {
                await agent.StopAsync(sessionId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogInformation(ex, "Stopping the remediation chat session {SessionId} failed.", sessionId);
            }
        }
    }

    private static RemediationChatView Map(RemediationChat chat) =>
        new(
            chat.Id,
            chat.ProjectId,
            chat.TaskId,
            chat.RunId,
            chat.Status,
            chat.OpenCodeSessionId,
            chat.LastErrorCode,
            chat.LastError,
            chat.CreatedAt,
            chat.UpdatedAt,
            chat.ClosedAt,
            chat.Messages
                .OrderBy(message => message.CreatedAt)
                .ThenBy(message => message.Id)
                .Select(message => new RemediationChatMessageView(
                    message.Id,
                    message.Author,
                    message.Kind,
                    message.Content,
                    message.CreatedAt,
                    message.TaskId,
                    message.RunId))
                .ToArray(),
            chat.RunId is not null);

    private static RemediationChatSeedInput ToSeedInput(
        TaskChatContext task,
        TaskFailureExplanation? explanation,
        DateTimeOffset generatedAt) =>
        new(
            task.Id,
            explanation?.LatestRun?.Id,
            task.Title,
            task.Description,
            task.AcceptanceCriteria,
            task.Role,
            task.Status,
            task.AgentAttempts,
            task.MaxAttempts,
            task.DefaultBranch,
            explanation,
            explanation?.LatestRun?.DiffStat,
            generatedAt);

    private static string BuildSessionTitle(string taskTitle)
    {
        var title = "Remediation · " + (string.IsNullOrWhiteSpace(taskTitle) ? "task" : taskTitle.Trim());
        return title.Length <= 180 ? title : title[..180];
    }

    /// <summary>The smallest authorized task row the chat needs to seed and route a conversation.</summary>
    private sealed record TaskChatContext(
        Guid Id,
        Guid ProjectId,
        string Title,
        string Description,
        string AcceptanceCriteria,
        WorkItemStatus Status,
        int AgentAttempts,
        int MaxAttempts,
        string Role,
        string DefaultBranch,
        string ProjectRepoPath,
        string? ReviewerAgentName,
        string? LatestWorktree,
        Guid? ProjectDefaultWorkerId,
        Guid? LatestRunWorkerId);
}
