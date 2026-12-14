using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Api;

/// <summary>The start payload for a live preview.</summary>
public sealed record DesignLivePreviewStartRequest(Guid VariantId);

/// <summary>A typed error for a live preview request.</summary>
public sealed record DesignLivePreviewError(string Error, string Message);

/// <summary>
/// The on-demand live preview surface. Starting and stopping require the project management
/// capability; opening the signed URL requires project read membership plus a valid, unexpired
/// token. The platform proxies to a loopback-only instance, so the isolated container address never
/// reaches the browser. The static snapshot endpoint stays the default and the fallback.
/// </summary>
public static class DesignLivePreviewApi
{
    public const string TokenCookieName = "atrium_live_preview";
    public const string HttpClientName = "design-live-preview";

    public static IEndpointRouteBuilder MapDesignLivePreviewApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/designs/{studyId:guid}/live-preview");

        group.MapGet("", StatusAsync);
        group.MapPost("", StartAsync);
        group.MapDelete("", StopAsync);

        // The signed short-lived URL and its relative assets. The token is required on the first
        // request; the response sets a scoped session cookie so assets load without the token in
        // every URL. Both paths still require project membership and an unexpired session.
        group.MapGet("/{sessionId:guid}", ProxyRootAsync);
        group.MapGet("/{sessionId:guid}/{**path}", ProxyAssetAsync);

        return app;
    }

    private static async Task<IResult> StatusAsync(
        Guid studyId,
        HttpContext context,
        IDbContextFactory<AtriumDbContext> factory,
        IDesignPreviewService previews,
        CancellationToken cancellationToken)
    {
        var study = await LoadStudyAsync(factory, studyId, cancellationToken);
        if (study is null)
        {
            return Results.NotFound(new DesignLivePreviewError(
                "design_not_found",
                "The design study does not exist."));
        }

        if (await context.AuthorizeProjectAsync(
                study.ProjectId,
                ProjectCapability.Read,
                cancellationToken) is { } denied)
        {
            return denied;
        }

        var session = await previews.GetLatestAsync(study.ProjectId, studyId, cancellationToken);
        return Results.Ok(new
        {
            enabled = previews.Enabled,
            session
        });
    }

    private static async Task<IResult> StartAsync(
        Guid studyId,
        DesignLivePreviewStartRequest? request,
        HttpContext context,
        IDbContextFactory<AtriumDbContext> factory,
        IDesignPreviewService previews,
        CancellationToken cancellationToken)
    {
        var study = await LoadStudyAsync(factory, studyId, cancellationToken);
        if (study is null)
        {
            return Results.NotFound(new DesignLivePreviewError(
                "design_not_found",
                "The design study does not exist."));
        }

        if (await context.AuthorizeProjectAsync(
                study.ProjectId,
                ProjectCapability.ManageProject,
                cancellationToken) is { } denied)
        {
            return denied;
        }

        if (request is null || request.VariantId == Guid.Empty)
        {
            return Results.BadRequest(new DesignLivePreviewError(
                "validation",
                "A variant id is required."));
        }

        var result = await previews.StartAsync(
            study.ProjectId,
            studyId,
            request.VariantId,
            cancellationToken: cancellationToken);
        return result.Succeeded && result.Session is not null
            ? Results.Ok(result.Session)
            : DesignErrorResult(result);
    }

    private static async Task<IResult> StopAsync(
        Guid studyId,
        HttpContext context,
        IDbContextFactory<AtriumDbContext> factory,
        IDesignPreviewService previews,
        CancellationToken cancellationToken)
    {
        var study = await LoadStudyAsync(factory, studyId, cancellationToken);
        if (study is null)
        {
            return Results.NotFound(new DesignLivePreviewError(
                "design_not_found",
                "The design study does not exist."));
        }

        if (await context.AuthorizeProjectAsync(
                study.ProjectId,
                ProjectCapability.ManageProject,
                cancellationToken) is { } denied)
        {
            return denied;
        }

        var result = await previews.StopAsync(study.ProjectId, studyId, cancellationToken: cancellationToken);
        return result.Succeeded && result.Session is not null
            ? Results.Ok(result.Session)
            : DesignErrorResult(result);
    }

    private static async Task<IResult> ProxyRootAsync(
        Guid studyId,
        Guid sessionId,
        string? token,
        HttpContext context,
        IDbContextFactory<AtriumDbContext> factory,
        IDesignPreviewService previews,
        IHttpClientFactory httpClientFactory,
        CancellationToken cancellationToken)
    {
        var authorized = await AuthorizeAsync(
            studyId,
            sessionId,
            context,
            factory,
            allowCookie: false,
            cancellationToken);
        if (authorized is not null)
        {
            return authorized;
        }

        var access = await previews.AuthorizeOpenAsync(studyId, sessionId, token, cancellationToken);
        if (access.Status != DesignPreviewAccessStatus.Ok || access.InstanceUrl is null)
        {
            return AccessError(access.Status);
        }

        // The session cookie carries only the session id, is scoped to this preview path and is
        // HttpOnly. The signed token never becomes a long-lived cookie.
        context.Response.Cookies.Append(
            TokenCookieName,
            sessionId.ToString("N"),
            new CookieOptions
            {
                HttpOnly = true,
                Secure = context.Request.IsHttps,
                SameSite = SameSiteMode.Strict,
                Path = $"/api/designs/{studyId}/live-preview/{sessionId}",
                MaxAge = TimeSpan.FromHours(1)
            });

        return await ProxyAsync(
            access.InstanceUrl,
            "/",
            context,
            httpClientFactory,
            cancellationToken);
    }

    private static async Task<IResult> ProxyAssetAsync(
        Guid studyId,
        Guid sessionId,
        string? path,
        HttpContext context,
        IDbContextFactory<AtriumDbContext> factory,
        IDesignPreviewService previews,
        IHttpClientFactory httpClientFactory,
        CancellationToken cancellationToken)
    {
        var authorized = await AuthorizeAsync(
            studyId,
            sessionId,
            context,
            factory,
            allowCookie: true,
            cancellationToken);
        if (authorized is not null)
        {
            return authorized;
        }

        // The cookie authorizes relative assets; the TTL and Ready state are still re-checked.
        var access = await previews.AuthorizeSessionAsync(studyId, sessionId, cancellationToken);
        if (access.Status == DesignPreviewAccessStatus.Ok && access.InstanceUrl is not null)
        {
            var safe = IsAllowedAssetPath(path);
            return safe
                ? await ProxyAsync(
                    access.InstanceUrl,
                    "/" + (path ?? string.Empty),
                    context,
                    httpClientFactory,
                    cancellationToken)
                : Results.NotFound();
        }

        return AccessError(access.Status);
    }

    /// <summary>
    /// Membership is required for every proxy call. The root call uses the signed token; an asset
    /// call may use the scoped session cookie instead. The cookie is not an access grant by itself:
    /// the session state and TTL are still checked afterwards.
    /// </summary>
    private static async Task<IResult?> AuthorizeAsync(
        Guid studyId,
        Guid sessionId,
        HttpContext context,
        IDbContextFactory<AtriumDbContext> factory,
        bool allowCookie,
        CancellationToken cancellationToken)
    {
        var study = await LoadStudyAsync(factory, studyId, cancellationToken);
        if (study is null)
        {
            return Results.NotFound(new DesignLivePreviewError(
                "design_not_found",
                "The design study does not exist."));
        }

        if (await context.AuthorizeProjectAsync(
                study.ProjectId,
                ProjectCapability.Read,
                cancellationToken) is { } denied)
        {
            return denied;
        }

        if (allowCookie
            && !string.Equals(
                context.Request.Cookies[TokenCookieName],
                sessionId.ToString("N"),
                StringComparison.OrdinalIgnoreCase))
        {
            return Results.NotFound(new DesignLivePreviewError(
                "preview_not_found",
                "The live preview is no longer available."));
        }

        return null;
    }

    private static async Task<IResult> ProxyAsync(
        string instanceUrl,
        string path,
        HttpContext context,
        IHttpClientFactory httpClientFactory,
        CancellationToken cancellationToken)
    {
        if (!IsLoopbackInstance(instanceUrl))
        {
            return Results.Problem(
                "The preview instance address is not a loopback address.",
                statusCode: StatusCodes.Status502BadGateway);
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(new Uri(instanceUrl.TrimEnd('/') + "/"), path.TrimStart('/')));
        request.Headers.TryAddWithoutValidation("Accept", "text/html,text/css,application/javascript,image/*,*/*");

        var client = httpClientFactory.CreateClient(HttpClientName);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return Results.Problem(
                "The isolated preview instance is not reachable.",
                statusCode: StatusCodes.Status502BadGateway);
        }

        using (response)
        {
            context.Response.StatusCode = (int)response.StatusCode;
            context.Response.Headers["Cache-Control"] = "private, no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Content-Security-Policy"] = BuildPreviewCsp(context);

            if (response.Content.Headers.ContentType is { } contentType)
            {
                context.Response.ContentType = contentType.ToString();
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            await stream.CopyToAsync(context.Response.Body, cancellationToken);
        }

        return Results.Empty;
    }

    /// <summary>
    /// The live preview is agent-authored code on the platform origin, so the document is served
    /// in an opaque-origin sandbox without <c>allow-same-origin</c>. It cannot read the platform
    /// cookies or session, <c>connect-src 'none'</c> blocks every fetch/XHR/WebSocket, and
    /// <c>form-action 'none'</c> blocks form posts. Scripts may still run for a preview app, but
    /// they can only reach production through the CSP-free platform page, not from this document.
    /// </summary>
    private static string BuildPreviewCsp(HttpContext context)
    {
        var origin = $"{context.Request.Scheme}://{context.Request.Host}";
        return "default-src 'none'; "
            + $"script-src 'unsafe-inline' {origin}; "
            + $"style-src 'unsafe-inline' {origin}; "
            + $"img-src {origin} data: blob:; "
            + $"font-src {origin} data:; "
            + $"media-src {origin} data:; "
            + "connect-src 'none'; form-action 'none'; frame-ancestors 'self'; base-uri 'none'; "
            + "sandbox allow-scripts";
    }

    private static bool IsAllowedAssetPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = path.Replace('\\', '/');
        return !normalized.Contains("..", StringComparison.Ordinal)
            && !normalized.StartsWith('/')
            && !Uri.TryCreate(normalized, UriKind.Absolute, out _);
    }

    /// <summary>The proxy only ever talks to a loopback address; a stored foreign URL is refused.</summary>
    public static bool IsLoopbackInstance(string instanceUrl) =>
        Uri.TryCreate(instanceUrl, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttp
        && (uri.IsLoopback
            || string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal)
            || string.Equals(uri.Host, "[::1]", StringComparison.Ordinal)
            || string.Equals(uri.Host, "::1", StringComparison.Ordinal));

    private static IResult AccessError(DesignPreviewAccessStatus status) => status switch
    {
        DesignPreviewAccessStatus.Expired => Results.Json(
            new DesignLivePreviewError(
                "preview_expired",
                "The live preview expired. The static snapshot is still available."),
            statusCode: StatusCodes.Status410Gone),
        DesignPreviewAccessStatus.InvalidToken => Results.Json(
            new DesignLivePreviewError(
                "preview_access_denied",
                "The live preview link is not valid."),
            statusCode: StatusCodes.Status403Forbidden),
        _ => Results.NotFound(new DesignLivePreviewError(
            "preview_not_found",
            "The live preview is no longer available."))
    };

    private static IResult DesignErrorResult(DesignPreviewOperationResult result)
    {
        var status = result.Error switch
        {
            DesignError.DesignNotFound => StatusCodes.Status404NotFound,
            DesignError.VariantNotFound => StatusCodes.Status404NotFound,
            DesignError.PreviewUnavailable => StatusCodes.Status409Conflict,
            DesignError.PreviewStopFailed => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status400BadRequest
        };
        return Results.Json(
            new DesignLivePreviewError(result.Error.Code(), result.Message ?? "The request failed."),
            statusCode: status);
    }

    private static async Task<DesignStudySummary?> LoadStudyAsync(
        IDbContextFactory<AtriumDbContext> factory,
        Guid studyId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.DesignStudies
            .AsNoTracking()
            .Where(study => study.Id == studyId)
            .Select(study => new DesignStudySummary(study.Id, study.ProjectId))
            .SingleOrDefaultAsync(cancellationToken);
    }

    private sealed record DesignStudySummary(Guid Id, Guid ProjectId);
}
