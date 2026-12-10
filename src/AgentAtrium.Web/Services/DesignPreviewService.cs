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
        Status is DesignPreviewStatus.Starting or DesignPreviewStatus.Ready && ExpiresAt <= now;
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

        return session is null ? null : ToView(session);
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
                && (row.Status == DesignPreviewStatus.Starting || row.Status == DesignPreviewStatus.Ready))
            .SingleOrDefaultAsync(cancellationToken);
        if (active is not null)
        {
            if (active.ExpiresAt > now)
            {
                // One active preview per study: a second click opens the same instance.
                return DesignPreviewOperationResult.Ok(ToView(active));
            }

            await StopSessionAsync(db, active, study, now, ExpiredReason, cancellationToken);
        }

        var sessionId = Guid.CreateVersion7();
        var expiresAt = now + _options.ResolvePreviewRetention();
        var token = SignToken(sessionId, expiresAt, _options.PreviewSigningKey!);
        var signedUrl = BuildSignedUrl(studyId, sessionId, token);
        var databaseName = "atrium_dp_" + sessionId.ToString("N");
        var hostPort = ReserveLoopbackPort(_options.PreviewBindAddress);
        var containerName = "atrium-design-preview-" + sessionId.ToString("N");

        var session = new DesignPreviewSession
        {
            Id = sessionId,
            StudyId = studyId,
            VariantId = variantId,
            Status = DesignPreviewStatus.Starting,
            Url = signedUrl,
            TokenHash = HashToken(token),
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
                    && (row.Status == DesignPreviewStatus.Starting || row.Status == DesignPreviewStatus.Ready))
                .OrderByDescending(row => row.StartedAt)
                .FirstOrDefaultAsync(cancellationToken);
            if (winner is not null)
            {
                return DesignPreviewOperationResult.Ok(ToView(winner));
            }

            throw;
        }

        var launched = await host.StartAsync(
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
            cancellationToken);

        if (!launched.Succeeded)
        {
            await using var failed = await factory.CreateDbContextAsync(cancellationToken);
            var row = await failed.DesignPreviewSessions.SingleAsync(
                candidate => candidate.Id == sessionId,
                cancellationToken);
            row.Status = DesignPreviewStatus.Failed;
            row.LastError = launched.Error ?? "The isolated preview instance did not start.";
            row.StoppedAt = time.GetUtcNow();
            await failed.SaveChangesAsync(cancellationToken);

            logger?.LogWarning(
                "Live preview session {SessionId} of study {StudyId} failed to start; the static snapshot stays.",
                sessionId,
                studyId);

            return DesignPreviewOperationResult.Failed(
                DesignError.PreviewUnavailable,
                UiText.Design.LivePreviewUnavailable);
        }

        session.Status = DesignPreviewStatus.Ready;
        session.ContainerId = launched.InstanceId;
        session.InstanceUrl = launched.InstanceUrl;
        await db.SaveChangesAsync(cancellationToken);

        await EmitAsync(
            study,
            session,
            StartedEventType,
            new { reason = (string?)null },
            cancellationToken);

        logger?.LogInformation(
            "Live preview session {SessionId} started for study {StudyId}, variant {VariantId}, expires {ExpiresAt}.",
            session.Id,
            studyId,
            variantId,
            expiresAt);

        return DesignPreviewOperationResult.Ok(ToView(session));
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
                && (row.Status == DesignPreviewStatus.Starting || row.Status == DesignPreviewStatus.Ready))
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
                : DesignPreviewOperationResult.Ok(ToView(latest));
        }

        await StopSessionAsync(db, session, session.Study, time.GetUtcNow(), reason: null, cancellationToken);
        return DesignPreviewOperationResult.Ok(ToView(session));
    }

    public async Task<int> ExpireAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        List<Guid> expired;
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            expired = await db.DesignPreviewSessions
                .AsNoTracking()
                .Where(row => (row.Status == DesignPreviewStatus.Starting
                        || row.Status == DesignPreviewStatus.Ready)
                    && row.ExpiresAt <= now)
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
                            || row.Status == DesignPreviewStatus.Ready),
                    cancellationToken);
            if (session is null)
            {
                continue;
            }

            await StopSessionAsync(db, session, session.Study, now, ExpiredReason, cancellationToken);
            stopped++;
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

    private string BuildSignedUrl(Guid studyId, Guid sessionId, string token)
    {
        var path = $"/api/designs/{studyId}/live-preview/{sessionId}?token={Uri.EscapeDataString(token)}";
        return string.IsNullOrWhiteSpace(_options.PreviewPublicBaseUrl)
            ? path
            : _options.PreviewPublicBaseUrl.TrimEnd('/') + path;
    }

    private async Task StopSessionAsync(
        AtriumDbContext db,
        DesignPreviewSession session,
        DesignStudy? study,
        DateTimeOffset now,
        string? reason,
        CancellationToken cancellationToken)
    {
        try
        {
            await host.StopAsync(session.ContainerId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The row is still stopped so the studio falls back to the static snapshot; a stale
            // container is retried by the next TTL pass.
            logger?.LogWarning(
                ex,
                "The live preview instance {Container} of session {SessionId} could not be stopped.",
                session.ContainerId,
                session.Id);
        }

        session.Status = DesignPreviewStatus.Stopped;
        session.StoppedAt = now;
        session.LastError = reason;
        // A stopped session can never be opened again, so its signed URL is cleared.
        session.Url = null;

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

    private static DesignPreviewSessionView ToView(DesignPreviewSession session) => new(
        session.Id,
        session.StudyId,
        session.VariantId,
        session.Status,
        session.Status == DesignPreviewStatus.Ready ? session.Url : null,
        session.StartedAt,
        session.ExpiresAt,
        session.StoppedAt,
        session.LastError);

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
