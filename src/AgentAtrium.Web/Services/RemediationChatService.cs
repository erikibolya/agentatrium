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
/// The conversation is authorized by project membership/admin exactly like the failure
/// explanation. It is read-only by construction: this service never calls the task queue, the
/// retry service, git or a shell. Its only agent seam is <see cref="IRemediationChatAgent"/>, which
/// can create a session, prompt, wait and interrupt. The human stays the decision maker; handing a
/// conclusion to Retry is a separate, explicit action in the dialog.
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
            var open = await db.RemediationChats
                .Where(chat =>
                    chat.TaskId == taskId &&
                    chat.ProjectId == projectId &&
                    chat.Status != RemediationChatStatus.Closed)
                .ToListAsync(cancellationToken);

            foreach (var chat in open)
            {
                chat.Status = RemediationChatStatus.Closed;
                chat.ClosedAt = now;
                chat.UpdatedAt = now;
                if (!string.IsNullOrWhiteSpace(chat.OpenCodeSessionId))
                {
                    sessions.Add(chat.OpenCodeSessionId);
                }
            }

            await db.SaveChangesAsync(cancellationToken);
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

        var task = await ReadTaskAsync(chat.TaskId, projectId, cancellationToken);
        if (task is null)
        {
            return RemediationChatResult.Failed(UiText.RemediationChat.NotFound);
        }

        var now = time.GetUtcNow();
        var text = McpRedaction.Text(
            message.Trim(),
            Math.Clamp(_options.MaxMessageChars, 200, 20000)) ?? string.Empty;

        // Claim the single in-flight slot. A second send from another tab or a double click loses
        // this conditional update and reports that the agent is still answering.
        var claimed = await TryClaimForSendAsync(chatId, projectId, now, cancellationToken);
        if (!claimed)
        {
            var current = await ReadChatAsync(chatId, projectId, cancellationToken);
            return RemediationChatResult.Failed(
                UiText.RemediationChat.Busy,
                current is null ? null : Map(current));
        }

        await AppendMessageAsync(
            chatId,
            projectId,
            chat.TaskId,
            chat.RunId,
            RemediationChatAuthor.Human,
            RemediationChatMessageKind.Message,
            text,
            now,
            cancellationToken);

        var seed = await ReadContextSeedAsync(chatId, cancellationToken);
        var sessionId = chat.OpenCodeSessionId;
        string? prompt = null;
        var createdSession = false;
        string? worktreeBefore = null;

        try
        {
            // The chat is read-only by role, but the claim is checked against the real checkout. A
            // changed HEAD or dirty state after the agent answered means the answer is not trusted.
            worktreeBefore = await worktreeGuard.CaptureStateAsync(task.LatestWorktree, cancellationToken);

            if (string.IsNullOrWhiteSpace(sessionId))
            {
                var directory = task.LatestWorktree ?? task.ProjectRepoPath;
                sessionId = await agent.CreateSessionAsync(
                    directory,
                    BuildSessionTitle(task.Title),
                    string.IsNullOrWhiteSpace(task.ReviewerAgentName)
                        ? _options.AgentName
                        : task.ReviewerAgentName,
                    cancellationToken);
                createdSession = true;
                await PersistSessionAsync(chatId, sessionId, time.GetUtcNow(), cancellationToken);
            }

            prompt = createdSession && !string.IsNullOrWhiteSpace(seed)
                ? seed + "\n\n## Human message\n" + text
                : text;

            var answer = await agent.AskAsync(sessionId, prompt, cancellationToken);
            var answeredAt = time.GetUtcNow();
            var worktreeAfter = await worktreeGuard.CaptureStateAsync(task.LatestWorktree, cancellationToken);
            var readOnlyViolated =
                worktreeBefore is not null &&
                worktreeAfter is not null &&
                !string.Equals(worktreeBefore, worktreeAfter, StringComparison.Ordinal);

            if (readOnlyViolated)
            {
                // The checkout changed during a read-only exchange. Discard the answer so it can
                // never become retry guidance, and report the violation as its own state.
                await RecordFailureAsync(
                    chatId,
                    projectId,
                    chat.TaskId,
                    chat.RunId,
                    "read_only_violation",
                    UiText.RemediationChat.ReadOnlyViolation,
                    cancellationToken);
            }
            else if (!string.IsNullOrWhiteSpace(answer))
            {
                await AppendMessageAsync(
                    chatId,
                    projectId,
                    chat.TaskId,
                    chat.RunId,
                    RemediationChatAuthor.Agent,
                    RemediationChatMessageKind.Message,
                    McpRedaction.Text(answer, Math.Clamp(_options.MaxMessageChars, 200, 20000))!,
                    answeredAt,
                    cancellationToken);
                await CompleteAsync(chatId, RemediationChatStatus.Active, null, null, answeredAt, cancellationToken);
            }
            else
            {
                await AppendMessageAsync(
                    chatId,
                    projectId,
                    chat.TaskId,
                    chat.RunId,
                    RemediationChatAuthor.System,
                    RemediationChatMessageKind.Notice,
                    UiText.RemediationChat.NoReply,
                    answeredAt,
                    cancellationToken);
                await CompleteAsync(
                    chatId,
                    RemediationChatStatus.Active,
                    "no_reply",
                    UiText.RemediationChat.NoReply,
                    answeredAt,
                    cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The circuit or caller went away. Leave a durable, honest state rather than Waiting.
            await CompleteAsync(
                chatId,
                RemediationChatStatus.Active,
                "cancelled",
                UiText.RemediationChat.Cancelled,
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
        if (chat.Status != RemediationChatStatus.Closed)
        {
            await using (var db = await factory.CreateDbContextAsync(cancellationToken))
            {
                var row = await db.RemediationChats
                    .SingleAsync(candidate => candidate.Id == chatId, cancellationToken);
                row.Status = RemediationChatStatus.Closed;
                row.ClosedAt = now;
                row.UpdatedAt = now;
                await db.SaveChangesAsync(cancellationToken);
            }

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

            if (!string.IsNullOrWhiteSpace(chat.OpenCodeSessionId))
            {
                await StopSessionsAsync([chat.OpenCodeSessionId], cancellationToken);
            }
        }

        var refreshed = await ReadChatAsync(chatId, projectId, cancellationToken);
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
        await AppendMessageAsync(
            chatId,
            projectId,
            taskId,
            runId,
            RemediationChatAuthor.System,
            RemediationChatMessageKind.Notice,
            message,
            now,
            cancellationToken);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var chat = await db.RemediationChats.SingleAsync(candidate => candidate.Id == chatId, cancellationToken);
        chat.Status = RemediationChatStatus.Unavailable;
        chat.LastErrorCode = code;
        chat.LastError = message;
        chat.UpdatedAt = now;
        if (clearSession)
        {
            // The next message starts a fresh session with the same seeded context instead of
            // replaying a session OpenCode no longer knows.
            chat.OpenCodeSessionId = null;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<bool> TryClaimForSendAsync(
        Guid chatId,
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var waiting = RemediationChatStatus.Waiting.ToString();
        var active = RemediationChatStatus.Active.ToString();
        var unavailable = RemediationChatStatus.Unavailable.ToString();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "RemediationChats"
            SET "Status" = {waiting},
                "UpdatedAt" = {now},
                "LastErrorCode" = NULL,
                "LastError" = NULL
            WHERE "Id" = {chatId}
              AND "ProjectId" = {projectId}
              AND "Status" IN ({active}, {unavailable})
            """,
            cancellationToken);

        return rows == 1;
    }

    private async Task CompleteAsync(
        Guid chatId,
        RemediationChatStatus status,
        string? errorCode,
        string? error,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var chat = await db.RemediationChats.SingleAsync(candidate => candidate.Id == chatId, cancellationToken);
        chat.Status = status;
        chat.LastErrorCode = errorCode;
        chat.LastError = error is null ? null : McpRedaction.Text(error, 1000);
        chat.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task PersistSessionAsync(
        Guid chatId,
        string sessionId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var chat = await db.RemediationChats.SingleAsync(candidate => candidate.Id == chatId, cancellationToken);
        chat.OpenCodeSessionId = sessionId;
        chat.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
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
                    .Where(role => role.Name == task.Project.ReviewerRoleName)
                    .Select(role => role.AgentName)
                    .FirstOrDefault(),
                task.Runs
                    .OrderByDescending(run => run.StartedAt)
                    .ThenByDescending(run => run.Id)
                    .Select(run => run.WorktreePath)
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
        string? LatestWorktree);
}
