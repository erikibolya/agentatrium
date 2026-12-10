using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Services;

/// <summary>One live preview session as the studio renders it.</summary>
public sealed record DesignPreviewSessionView(
    Guid Id,
    Guid StudyId,
    Guid VariantId,
    DesignPreviewStatus Status,
    string? Url,
    DateTimeOffset StartedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? StoppedAt,
    string? LastError)
{
    /// <summary>Ready and inside its TTL. An expired row is history, not an active preview.</summary>
    public bool IsActive(DateTimeOffset now) =>
        Status == DesignPreviewStatus.Ready && ExpiresAt > now;

    /// <summary>The static snapshot is the fallback whenever this is false.</summary>
    public bool IsExpired(DateTimeOffset now) =>
        Status is DesignPreviewStatus.Starting
            or DesignPreviewStatus.Ready
            or DesignPreviewStatus.StopFailed
        && ExpiresAt <= now;

    /// <summary>True when a stop was attempted but the host did not confirm the instance is gone.</summary>
    public bool IsStopFailed => Status == DesignPreviewStatus.StopFailed;
}

/// <summary>Result of a start or stop call; a failure never leaves a half-started container.</summary>
public sealed record DesignPreviewOperationResult(
    bool Succeeded,
    DesignPreviewSessionView? Session,
    DesignError Error,
    string? Message)
{
    public static DesignPreviewOperationResult Ok(DesignPreviewSessionView session) =>
        new(true, session, DesignError.None, null);

    public static DesignPreviewOperationResult Failed(DesignError error, string message) =>
        new(false, null, error, message);
}

/// <summary>Why an open request for a live preview was refused.</summary>
public enum DesignPreviewAccessStatus
{
    Ok,
    NotFound,
    Expired,
    InvalidToken
}

/// <summary>
/// The proxy target for one signed preview request. <see cref="InstanceUrl"/> is a loopback
/// address and never leaves the server.
/// </summary>
public sealed record DesignPreviewAccessResult(
    DesignPreviewAccessStatus Status,
    string? InstanceUrl)
{
    public static DesignPreviewAccessResult Ok(string instanceUrl) =>
        new(DesignPreviewAccessStatus.Ok, instanceUrl);

    public static DesignPreviewAccessResult NotFound() =>
        new(DesignPreviewAccessStatus.NotFound, null);

    public static DesignPreviewAccessResult Expired() =>
        new(DesignPreviewAccessStatus.Expired, null);

    public static DesignPreviewAccessResult InvalidToken() =>
        new(DesignPreviewAccessStatus.InvalidToken, null);
}

/// <summary>
/// Owns the on-demand live preview lifecycle. Starting requires <see cref="ProjectCapability.ManageProject"/>
/// and a fully configured isolated host; the signed URL is short-lived, access is limited to the
/// project, and the TTL/cleanup path stops the instance. Without a host the static snapshot remains
/// the default and the fallback, so a normal design review is never blocked.
/// </summary>
public interface IDesignPreviewService
{
    /// <summary>True only when the feature and the isolated host are both configured.</summary>
    bool Enabled { get; }

    /// <summary>The latest session for a study, or null when no preview was ever started.</summary>
    Task<DesignPreviewSessionView?> GetLatestAsync(
        Guid projectId,
        Guid studyId,
        CancellationToken cancellationToken = default);

    /// <summary>Starts the live preview for one rendered variant. Requires project management.</summary>
    Task<DesignPreviewOperationResult> StartAsync(
        Guid projectId,
        Guid studyId,
        Guid variantId,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default);

    /// <summary>Stops the active session. Requires project management; a repeat is a no-op.</summary>
    Task<DesignPreviewOperationResult> StopAsync(
        Guid projectId,
        Guid studyId,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops every session past its TTL. Called by the reaper and safe to call repeatedly. It only
    /// touches rows whose TTL has elapsed, so a running preview is never interrupted.
    /// </summary>
    Task<int> ExpireAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates the signed token, the TTL and the session state before the platform proxies the
    /// request. Project membership is checked separately by the endpoint.
    /// </summary>
    Task<DesignPreviewAccessResult> AuthorizeOpenAsync(
        Guid studyId,
        Guid sessionId,
        string? token,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks that the session is Ready and inside its TTL without re-checking the token. Used for
    /// relative assets after the signed root request set the scoped session cookie.
    /// </summary>
    Task<DesignPreviewAccessResult> AuthorizeSessionAsync(
        Guid studyId,
        Guid sessionId,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class DesignPreviewService(
    IDbContextFactory<AtriumDbContext> factory,
    IProjectDesignPreviewHost host,
    IOptions<DesignStudioOptions> options,
    TimeProvider time,
    IProjectAccess? access = null,
    IRunEventSink? events = null,
    ILogger<DesignPreviewService>? logger = null) : IDesignPreviewService
{
    public const string StartedEventType = "design.preview_started";
    public const string StoppedEventType = "design.preview_stopped";
    public const string ExpiredReason = "preview_expired";
    public const string StopFailedReason = "preview_stop_failed";

    /// <summary>A launch that never reached Ready by this window is treated as a stale start.</summary>
    public static readonly TimeSpan StaleStartingWindow = TimeSpan.FromMinutes(10);

    private const int MinimumSigningKeyLength = 32;

    private readonly DesignStudioOptions _options = options.Value;

    public bool Enabled =>
        _options.LivePreviewEnabled
        && host.IsAvailable
        && !string.IsNullOrWhiteSpace(_options.PreviewSigningKey)
        && _options.PreviewSigningKey.Trim().Length >= MinimumSigningKeyLength;

    public async Task<DesignPreviewSessionView?> GetLatestAsync(
        Guid projectId,
        Guid studyId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.Read, cancellationToken))
        {
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var session = await db.DesignPreviewSessions
            .AsNoTracking()
            .Where(row => row.StudyId == studyId && row.Study.ProjectId == projectId)
            .OrderByDescending(row => row.StartedAt)
            .ThenByDescending(row => row.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return session is null ? null : ToView(session, _options);
    }

    public async Task<DesignPreviewOperationResult> StartAsync(
        Guid projectId,
        Guid studyId,
        Guid variantId,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.ManageProject, cancellationToken))
        {
            return NotFound();
        }

        if (!Enabled)
        {
            return DesignPreviewOperationResult.Failed(
                DesignError.PreviewUnavailable,
                UiText.Design.LivePreviewUnavailable);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var study = await db.DesignStudies
            .Include(row => row.Task)
            .Include(row => row.Variants)
            .SingleOrDefaultAsync(row => row.Id == studyId && row.ProjectId == projectId, cancellationToken);
        if (study is null)
        {
            return NotFound();
        }

        var variant = study.Variants.FirstOrDefault(row => row.Id == variantId);
        if (variant is null)
        {
            return DesignPreviewOperationResult.Failed(
                DesignError.VariantNotFound,
                UiText.Design.VariantNotFound);
        }

        if (variant.Status is not (DesignVariantStatus.Rendered or DesignVariantStatus.Selected))
        {
            return DesignPreviewOperationResult.Failed(
                DesignError.VariantNotRendered,
                UiText.Design.VariantNotRendered);
        }

        var now = time.GetUtcNow();
        var active = await db.DesignPreviewSessions
            .Where(row => row.StudyId == studyId
                && (row.Status == DesignPreviewStatus.Starting
                    || row.Status == DesignPreviewStatus.Ready
                    || row.Status == DesignPreviewStatus.StopFailed))
            .SingleOrDefaultAsync(cancellationToken);
        if (active is not null)
        {
            if (active.Status == DesignPreviewStatus.Ready && active.ExpiresAt > now)
            {
                // One active preview per study: a second click opens the same instance.
                return DesignPreviewOperationResult.Ok(ToView(active, _options));
            }

            if (active.Status == DesignPreviewStatus.Starting
                && active.ExpiresAt > now
                && active.StartedAt > now - StaleStartingWindow)
            {
                // A concurrent start is still launching; report the row instead of starting a
                // second container. A Starting row past the grace window falls through to a
                // confirmed stop, so a crashed launch cannot block the studio for its whole TTL.
                return DesignPreviewOperationResult.Ok(ToView(active, _options));
            }

            // An expired session or an earlier failed stop must be confirmed gone before a new
            // container is created, otherwise the old instance leaks.
            if (!await StopSessionAsync(db, active, study, now, ExpiredReason, cancellationToken))
            {
                return DesignPreviewOperationResult.Failed(
                    DesignError.PreviewStopFailed,
                    UiText.Design.LivePreviewStopFailed);
            }
        }

        var sessionId = Guid.CreateVersion7();
        var expiresAt = now + _options.ResolvePreviewRetention();
        var token = SignToken(sessionId, expiresAt, _options.PreviewSigningKey!);
        var databaseName = "atrium_dp_" + sessionId.ToString("N");
        var hostPort = ReserveLoopbackPort(_options.PreviewBindAddress);
        var containerName = "atrium-design-preview-" + sessionId.ToString("N");

        var session = new DesignPreviewSession
        {
            Id = sessionId,
            StudyId = studyId,
            VariantId = variantId,
            Status = DesignPreviewStatus.Starting,
            TokenHash = HashToken(token),
            // The deterministic container name is recorded before the launch. Even if the process
            // dies between the host start and the save, the reaper can stop the instance by name.
            ContainerId = containerName,
            StartedAt = now,
            ExpiresAt = expiresAt,
            StartedByAccountId = actorAccountId
                ?? (access is null ? null : await access.GetAccountIdAsync(cancellationToken))
        };
        db.DesignPreviewSessions.Add(session);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // A concurrent start won the one-active-session fence. Return the winner instead of
            // creating a second container.
            await using var reload = await factory.CreateDbContextAsync(cancellationToken);
            var winner = await reload.DesignPreviewSessions
                .AsNoTracking()
                .Where(row => row.StudyId == studyId
                    && (row.Status == DesignPreviewStatus.Starting
                        || row.Status == DesignPreviewStatus.Ready
                        || row.Status == DesignPreviewStatus.StopFailed))
                .OrderByDescending(row => row.StartedAt)
                .FirstOrDefaultAsync(cancellationToken);
            if (winner is not null)
            {
                return DesignPreviewOperationResult.Ok(ToView(winner, _options));
            }

            throw;
        }

        var launched = await LaunchAsync(
            new DesignPreviewLaunchRequest(
                sessionId,
                projectId,
                studyId,
                variantId,
                study.Round,
                containerName,
                _options.PreviewImage,
                _options.PreviewNetwork,
                _options.PreviewBindAddress,
                hostPort,
                databaseName,
                _options.PreviewDatabaseConnection!,
                Path.Combine(
                    _options.ResolveArtifactRoot(),
                    DesignStudioLayout.VariantDirectoryPath(projectId, studyId, variant.Round, variant.Id)),
                expiresAt,
                _options.PreviewMemoryLimit,
                _options.PreviewCpuLimit,
                _options.PreviewPidsLimit),
            containerName);

        if (!launched.Succeeded)
        {
            var cleaned = await StopQuietlyAsync(containerName);
            await MarkFailedAsync(
                sessionId,
                launched.Error ?? "The isolated preview instance did not start.",
                cleaned);

            logger?.LogWarning(
                "Live preview session {SessionId} of study {StudyId} failed to start; the static snapshot stays.",
                sessionId,
                studyId);

            return DesignPreviewOperationResult.Failed(
                DesignError.PreviewUnavailable,
                UiText.Design.LivePreviewUnavailable);
        }

        session.Status = DesignPreviewStatus.Ready;
        session.ContainerId = launched.InstanceId ?? containerName;
        session.InstanceUrl = launched.InstanceUrl;

        try
        {
            // The launch already happened, so the ready save is server-owned: a browser abort must
            // not leave a running container behind an untracked Starting row.
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(
                ex,
                "The live preview session {SessionId} could not be marked ready; the instance is stopped.",
                sessionId);
            var cleaned = await StopQuietlyAsync(session.ContainerId);
            await MarkFailedAsync(sessionId, "The preview session could not be saved.", cleaned);
            return DesignPreviewOperationResult.Failed(
                DesignError.PreviewUnavailable,
                UiText.Design.LivePreviewUnavailable);
        }

        await EmitAsync(
            study,
            session,
            StartedEventType,
            new { reason = (string?)null },
            CancellationToken.None);

        logger?.LogInformation(
            "Live preview session {SessionId} started for study {StudyId}, variant {VariantId}, expires {ExpiresAt}.",
            session.Id,
            studyId,
            variantId,
            expiresAt);

        return DesignPreviewOperationResult.Ok(ToView(session, _options));
    }

    /// <summary>
    /// Launches with a server-owned budget. The request token is deliberately not used: a client
    /// disconnect must not cancel a Docker start after the container was created.
    /// </summary>
    private async Task<DesignPreviewHostResult> LaunchAsync(
        DesignPreviewLaunchRequest request,
        string containerName)
    {
        using var timeout = new CancellationTokenSource(_options.ResolvePreviewLaunchTimeout());
        try
        {
            return await host.StartAsync(request, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            await StopQuietlyAsync(containerName);
            return DesignPreviewHostResult.Failed(
                "The isolated preview instance did not start within its launch budget.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(
                ex,
                "The live preview launch of session {SessionId} threw; the instance is stopped.",
                request.SessionId);
            await StopQuietlyAsync(containerName);
            return DesignPreviewHostResult.Failed("The isolated preview instance did not start.");
        }
    }

    /// <summary>
    /// Records a failed start. When the container could not be confirmed gone the row stays
    /// StopFailed (not Failed), so the reaper retries the cleanup on every pass.
    /// </summary>
    private async Task MarkFailedAsync(Guid sessionId, string error, bool containerGone)
    {
        try
        {
            await using var failed = await factory.CreateDbContextAsync(CancellationToken.None);
            var row = await failed.DesignPreviewSessions.SingleAsync(
                candidate => candidate.Id == sessionId,
                CancellationToken.None);
            row.Status = containerGone
                ? DesignPreviewStatus.Failed
                : DesignPreviewStatus.StopFailed;
            row.LastError = containerGone ? error : StopFailedReason;
            row.StoppedAt = containerGone ? time.GetUtcNow() : null;
            await failed.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(
                ex,
                "The failed live preview session {SessionId} could not be recorded; the reaper retries.",
                sessionId);
        }
    }

    private async Task<bool> StopQuietlyAsync(string? containerId)
    {
        try
        {
            return (await host.StopAsync(containerId, CancellationToken.None)).Succeeded;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(
                ex,
                "The live preview instance {Container} could not be stopped; the reaper retries.",
                containerId);
            return false;
        }
    }

    public async Task<DesignPreviewOperationResult> StopAsync(
        Guid projectId,
        Guid studyId,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.ManageProject, cancellationToken))
        {
            return NotFound();
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var session = await db.DesignPreviewSessions
            .Include(row => row.Study)
            .Where(row => row.StudyId == studyId
                && row.Study.ProjectId == projectId
                && (row.Status == DesignPreviewStatus.Starting
                    || row.Status == DesignPreviewStatus.Ready
                    || row.Status == DesignPreviewStatus.StopFailed))
            .SingleOrDefaultAsync(cancellationToken);
        if (session is null)
        {
            // Stopping an already stopped preview is the desired state, not an error.
            var latest = await db.DesignPreviewSessions
                .AsNoTracking()
                .Where(row => row.StudyId == studyId && row.Study.ProjectId == projectId)
                .OrderByDescending(row => row.StartedAt)
                .FirstOrDefaultAsync(cancellationToken);
            return latest is null
                ? NotFound()
                : DesignPreviewOperationResult.Ok(ToView(latest, _options));
        }

        var stopped = await StopSessionAsync(
            db,
            session,
            session.Study,
            time.GetUtcNow(),
            reason: null,
            cancellationToken);
        return stopped
            ? DesignPreviewOperationResult.Ok(ToView(session, _options))
            : DesignPreviewOperationResult.Failed(
                DesignError.PreviewStopFailed,
                UiText.Design.LivePreviewStopFailed);
    }

    public async Task<int> ExpireAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var staleStart = now - StaleStartingWindow;
        List<Guid> expired;
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            // StopFailed rows are retried on every pass, regardless of TTL: a failed stop must
            // never leak a running container. A Starting row past its grace window is a crashed or
            // cancelled launch; its deterministic container id is recorded before the launch, so
            // it can be removed. A Ready row is reaped only after its TTL.
            expired = await db.DesignPreviewSessions
                .AsNoTracking()
                .Where(row => row.Status == DesignPreviewStatus.StopFailed
                    || ((row.Status == DesignPreviewStatus.Starting
                            || row.Status == DesignPreviewStatus.Ready)
                        && row.ExpiresAt <= now)
                    || (row.Status == DesignPreviewStatus.Starting && row.StartedAt <= staleStart))
                .Select(row => row.Id)
                .ToListAsync(cancellationToken);
        }

        var stopped = 0;
        foreach (var sessionId in expired)
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var session = await db.DesignPreviewSessions
                .Include(row => row.Study)
                .SingleOrDefaultAsync(
                    row => row.Id == sessionId
                        && (row.Status == DesignPreviewStatus.Starting
                            || row.Status == DesignPreviewStatus.Ready
                            || row.Status == DesignPreviewStatus.StopFailed),
                    cancellationToken);
            if (session is null)
            {
                continue;
            }

            if (await StopSessionAsync(db, session, session.Study, now, ExpiredReason, cancellationToken))
            {
                stopped++;
            }
        }

        if (stopped > 0)
        {
            logger?.LogInformation(
                "The design preview reaper stopped {Count} expired live preview session(s).",
                stopped);
        }

        return stopped;
    }

    public async Task<DesignPreviewAccessResult> AuthorizeOpenAsync(
        Guid studyId,
        Guid sessionId,
        string? token,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token)
            || string.IsNullOrWhiteSpace(_options.PreviewSigningKey))
        {
            return DesignPreviewAccessResult.InvalidToken();
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var session = await db.DesignPreviewSessions
            .AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.Id == sessionId && row.StudyId == studyId,
                cancellationToken);
        if (session is null || session.Status != DesignPreviewStatus.Ready)
        {
            return DesignPreviewAccessResult.NotFound();
        }

        if (session.ExpiresAt <= time.GetUtcNow())
        {
            return DesignPreviewAccessResult.Expired();
        }

        var expected = HashToken(SignToken(session.Id, session.ExpiresAt, _options.PreviewSigningKey));
        var provided = HashToken(token.Trim());
        if (session.TokenHash is null
            || !CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(expected),
                Encoding.ASCII.GetBytes(provided))
            || !CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(expected),
                Encoding.ASCII.GetBytes(session.TokenHash)))
        {
            return DesignPreviewAccessResult.InvalidToken();
        }

        return string.IsNullOrWhiteSpace(session.InstanceUrl)
            ? DesignPreviewAccessResult.NotFound()
            : DesignPreviewAccessResult.Ok(session.InstanceUrl);
    }

    public async Task<DesignPreviewAccessResult> AuthorizeSessionAsync(
        Guid studyId,
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var session = await db.DesignPreviewSessions
            .AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.Id == sessionId && row.StudyId == studyId,
                cancellationToken);
        if (session is null || session.Status != DesignPreviewStatus.Ready)
        {
            return DesignPreviewAccessResult.NotFound();
        }

        if (session.ExpiresAt <= time.GetUtcNow())
        {
            return DesignPreviewAccessResult.Expired();
        }

        return string.IsNullOrWhiteSpace(session.InstanceUrl)
            ? DesignPreviewAccessResult.NotFound()
            : DesignPreviewAccessResult.Ok(session.InstanceUrl);
    }

    /// <summary>The signed token: HMAC-SHA256 over session id and expiry, base64url encoded.</summary>
    public static string SignToken(Guid sessionId, DateTimeOffset expiresAt, string signingKey)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(signingKey));
        var payload = $"{sessionId:N}.{expiresAt.ToUnixTimeSeconds()}";
        return Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)));
    }

    /// <summary>The stored token hash. The raw token is never persisted or logged.</summary>
    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    internal static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static string BuildSignedUrl(
        Guid studyId,
        Guid sessionId,
        string token,
        string? publicBaseUrl)
    {
        var path = $"/api/designs/{studyId}/live-preview/{sessionId}?token={Uri.EscapeDataString(token)}";
        return string.IsNullOrWhiteSpace(publicBaseUrl)
            ? path
            : publicBaseUrl.TrimEnd('/') + path;
    }

    /// <summary>
    /// Stops the instance and closes the row only when the host confirms it is gone. A failed stop
    /// leaves a StopFailed row behind; the reaper retries it, so a container is never leaked.
    /// </summary>
    private async Task<bool> StopSessionAsync(
        AtriumDbContext db,
        DesignPreviewSession session,
        DesignStudy? study,
        DateTimeOffset now,
        string? reason,
        CancellationToken cancellationToken)
    {
        DesignPreviewStopResult stopped;
        try
        {
            stopped = await host.StopAsync(session.ContainerId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(
                ex,
                "The live preview instance {Container} of session {SessionId} could not be stopped.",
                session.ContainerId,
                session.Id);
            stopped = DesignPreviewStopResult.Failed("The isolated preview instance could not be stopped.");
        }

        if (!stopped.Succeeded)
        {
            session.Status = DesignPreviewStatus.StopFailed;
            session.StoppedAt = null;
            session.LastError = StopFailedReason;
            await db.SaveChangesAsync(cancellationToken);
            return false;
        }

        session.Status = DesignPreviewStatus.Stopped;
        session.StoppedAt = now;
        session.LastError = reason;

        await db.SaveChangesAsync(cancellationToken);

        if (study is not null)
        {
            await EmitAsync(
                study,
                session,
                StoppedEventType,
                new { reason },
                cancellationToken);
        }

        return true;
    }

    private async Task EmitAsync(
        DesignStudy study,
        DesignPreviewSession session,
        string eventType,
        object payload,
        CancellationToken cancellationToken)
    {
        if (events is null)
        {
            return;
        }

        try
        {
            var runId = await FindRunIdAsync(study, cancellationToken);
            if (runId is null)
            {
                return;
            }

            await events.EmitAsync(
                runId.Value,
                eventType,
                new
                {
                    projectId = study.ProjectId,
                    studyId = study.Id,
                    variantId = session.VariantId,
                    sessionId = session.Id,
                    expiresAt = session.ExpiresAt,
                    payload
                },
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The event timeline is best-effort; the session row is the durable evidence.
            logger?.LogDebug(ex, "The {EventType} event could not be emitted.", eventType);
        }
    }

    private async Task<Guid?> FindRunIdAsync(DesignStudy study, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Runs
            .AsNoTracking()
            .Where(run => run.TaskId == study.TaskId)
            .OrderByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .Select(run => (Guid?)run.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The signed URL is rebuilt from the session id and expiry. The raw token is never stored, so
    /// a database copy cannot be replayed; only the hash is persisted and compared on open.
    /// </summary>
    private static DesignPreviewSessionView ToView(
        DesignPreviewSession session,
        DesignStudioOptions options)
    {
        string? url = null;
        if (session.Status == DesignPreviewStatus.Ready
            && !string.IsNullOrWhiteSpace(options.PreviewSigningKey))
        {
            var token = SignToken(session.Id, session.ExpiresAt, options.PreviewSigningKey);
            url = BuildSignedUrl(
                session.StudyId,
                session.Id,
                token,
                options.PreviewPublicBaseUrl);
        }

        return new DesignPreviewSessionView(
            session.Id,
            session.StudyId,
            session.VariantId,
            session.Status,
            url,
            session.StartedAt,
            session.ExpiresAt,
            session.StoppedAt,
            session.LastError);
    }

    private static int ReserveLoopbackPort(string bindAddress)
    {
        var address = IPAddress.TryParse(bindAddress, out var parsed) ? parsed : IPAddress.Loopback;
        using var listener = new TcpListener(address, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static DesignPreviewOperationResult NotFound() =>
        DesignPreviewOperationResult.Failed(DesignError.DesignNotFound, UiText.Design.NotFound);
}
