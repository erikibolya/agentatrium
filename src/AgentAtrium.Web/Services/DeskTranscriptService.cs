using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The desk transcript read model. It looks up the newest active run by agent, uses the exact
/// <see cref="Run.OpenCodeSessionId"/> persisted on that row and asks <see cref="IOpenCodeClient"/>
/// for the normalized transcript. No session id and unknown sessions are separate states; the
/// service never invents a session or content.
/// </summary>
public sealed class DeskTranscriptService(
    IDbContextFactory<AtriumDbContext> factory,
    IOpenCodeClient openCode,
    IProjectAccess? access = null) : IDeskTranscriptService
{
    public const int MaxTranscriptMessages = OpenCodeTranscriptLimits.DefaultMaxMessages;

    private static readonly RunStatus[] ActiveRunStatuses =
    [
        RunStatus.Starting,
        RunStatus.Running,
        RunStatus.WaitingForApproval
    ];

    public async Task<DeskTranscript> GetAsync(
        Guid agentId,
        int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
        CancellationToken cancellationToken = default)
    {
        var messageLimit = Math.Clamp(maxMessages, 1, OpenCodeTranscriptLimits.MaxMessages);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        if (access is not null)
        {
            var projectId = await db.Agents
                .AsNoTracking()
                .Where(agent => agent.Id == agentId)
                .Select(agent => (Guid?)agent.ProjectId)
                .SingleOrDefaultAsync(cancellationToken);
            if (projectId is not { } id ||
                !await access.AllowsAsync(id, ProjectCapability.Read, cancellationToken))
            {
                return DeskTranscript.NoRun(agentId, UiText.Desk.TranscriptNoRun);
            }
        }

        var run = await db.Runs
            .AsNoTracking()
            .Where(candidate => candidate.AgentInstanceId == agentId &&
                                ActiveRunStatuses.Contains(candidate.Status))
            .OrderByDescending(candidate => candidate.StartedAt)
            .ThenByDescending(candidate => candidate.Id)
            .Select(candidate => new ActiveRun(
                candidate.Id,
                candidate.Attempt,
                candidate.Status,
                candidate.OpenCodeSessionId,
                candidate.StartedAt,
                candidate.EndedAt,
                candidate.Task.Title))
            .FirstOrDefaultAsync(cancellationToken);

        if (run is null)
        {
            return DeskTranscript.NoRun(
                agentId,
                UiText.Desk.TranscriptNoRun);
        }

        if (string.IsNullOrWhiteSpace(run.OpenCodeSessionId))
        {
            return DeskTranscript.NoSession(
                agentId,
                run.Id,
                run.Attempt,
                run.Status,
                run.TaskTitle,
                run.StartedAt,
                run.EndedAt,
                sessionId: null,
                UiText.Desk.TranscriptNoSession);
        }

        try
        {
            var transcript = await openCode.GetSessionTranscriptAsync(
                run.OpenCodeSessionId,
                messageLimit,
                cancellationToken);

            var messages = transcript.Messages
                .Select(NormalizeMessage)
                .ToArray();

            return new DeskTranscript(
                agentId,
                DeskTranscriptState.Ready,
                run.Id,
                run.Attempt,
                run.Status,
                run.TaskTitle,
                run.OpenCodeSessionId,
                run.StartedAt,
                run.EndedAt,
                messages,
                transcript.IsTruncated
                    ? string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Desk.TranscriptTruncated, messages.Length)
                    : null,
                transcript.FetchedAt);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OpenCodeSessionNotFoundException)
        {
            return DeskTranscript.NoSession(
                agentId,
                run.Id,
                run.Attempt,
                run.Status,
                run.TaskTitle,
                run.StartedAt,
                run.EndedAt,
                run.OpenCodeSessionId,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Desk.TranscriptUnknownSession, run.OpenCodeSessionId));
        }
        catch (OpenCodeUnavailableException ex)
        {
            return NoTranscript(
                agentId,
                run,
                DeskTranscriptState.Unavailable,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Desk.TranscriptUnavailable, Describe(ex)));
        }
        catch (OpenCodeProtocolException ex)
        {
            return NoTranscript(
                agentId,
                run,
                DeskTranscriptState.Error,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Desk.TranscriptUnreadable, Describe(ex)));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return NoTranscript(
                agentId,
                run,
                DeskTranscriptState.Unavailable,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Desk.TranscriptUnavailable, Describe(ex)));
        }
    }

    private static DeskTranscript NoTranscript(
        Guid agentId,
        ActiveRun run,
        DeskTranscriptState state,
        string message) => new(
        agentId,
        state,
        run.Id,
        run.Attempt,
        run.Status,
        run.TaskTitle,
        run.OpenCodeSessionId,
        run.StartedAt,
        run.EndedAt,
        Message: message);

    private static DeskTranscriptMessage NormalizeMessage(OpenCodeTranscriptMessage message)
    {
        var parts = message.Parts
            .Select(NormalizePart)
            .ToArray();

        return new DeskTranscriptMessage(
            message.Id,
            message.Role,
            message.Text,
            message.CreatedAt,
            parts,
            message.Outcome);
    }

    private static DeskTranscriptPart NormalizePart(OpenCodeTranscriptPart part)
    {
        if (part.Kind != OpenCodeTranscriptPartKind.Image)
        {
            return new DeskTranscriptPart(
                part.Kind,
                part.Text,
                part.Name,
                part.Status,
                part.Url,
                part.Path,
                part.IsAvailable);
        }

        var hasSource = !string.IsNullOrWhiteSpace(part.Url) ||
                        !string.IsNullOrWhiteSpace(part.Path);
        var available = part.IsAvailable && hasSource;

        return new DeskTranscriptPart(
            OpenCodeTranscriptPartKind.Image,
            available ? part.Text : part.Text ??
                UiText.Desk.TranscriptImageUnavailable,
            part.Name,
            part.Status,
            part.Url,
            part.Path,
            available,
            available ? null : UiText.Desk.TranscriptImageNoSource);
    }

    private static string Describe(Exception exception) =>
        string.IsNullOrWhiteSpace(exception.Message)
            ? exception.GetType().Name
            : exception.Message;

    private sealed record ActiveRun(
        Guid Id,
        int Attempt,
        RunStatus Status,
        string? OpenCodeSessionId,
        DateTimeOffset StartedAt,
        DateTimeOffset? EndedAt,
        string? TaskTitle);
}
