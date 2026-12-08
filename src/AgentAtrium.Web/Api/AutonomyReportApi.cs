using AgentAtrium.Core.Autonomy;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Web.Api;

/// <summary>The persisted autonomy report and its version metadata.</summary>
public sealed record AutonomyReportResponse(
    Guid Id,
    Guid SessionId,
    int Version,
    string ContentHash,
    string Trigger,
    AutonomyReportPayload Report)
{
    public static AutonomyReportResponse From(AutonomyReportView view) =>
        new(
            view.Id,
            view.SessionId,
            view.Version,
            view.ContentHash,
            view.Trigger,
            view.Report);
}

/// <summary>HTTP error body for an unknown, not-ready or conflicting report request.</summary>
public sealed record AutonomyReportErrorResponse(string Error, string Message);

/// <summary>
/// The autonomy report surface. Like the loop and review APIs it is protected by the first-party
/// cookie gate; an anonymous call returns 401 before the handler runs.
/// </summary>
public static class AutonomyReportApi
{
    public static IEndpointRouteBuilder MapAutonomyReportApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/autonomy/sessions/{sessionId:guid}/report");

        group.MapGet("/", async (
            Guid sessionId,
            HttpContext context,
            IAutonomyReportService reports,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeAutonomySessionAsync(
                    sessionId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var result = await reports.GetAsync(sessionId, cancellationToken);
            return result.Succeeded
                ? Results.Ok(AutonomyReportResponse.From(result.Report!))
                : ToError(result);
        });

        group.MapPost("/regenerate", async (
            Guid sessionId,
            HttpContext context,
            IAutonomyReportService reports,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeAutonomySessionAsync(
                    sessionId,
                    ProjectCapability.ManageLoop,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var result = await reports.RegenerateAsync(sessionId, cancellationToken);
            return result.Succeeded
                ? Results.Ok(AutonomyReportResponse.From(result.Report!))
                : ToError(result);
        });

        return app;
    }

    private static IResult ToError(AutonomyReportResult result) => result.Error switch
    {
        AutonomyReportError.SessionNotFound => Results.NotFound(
            new AutonomyReportErrorResponse(
                "session_not_found",
                result.Message ?? "The autonomy session does not exist.")),
        AutonomyReportError.NotReady => Results.Conflict(
            new AutonomyReportErrorResponse(
                "report_not_ready",
                result.Message ?? "The session window has not ended and no on-demand report exists.")),
        AutonomyReportError.InvalidPayload => Results.Conflict(
            new AutonomyReportErrorResponse(
                "report_invalid",
                result.Message ?? "The stored autonomy report payload is not usable; regenerate it.")),
        AutonomyReportError.Conflict => Results.Conflict(
            new AutonomyReportErrorResponse(
                "conflict",
                result.Message ?? "Another writer generated this report version.")),
        _ => Results.Problem(result.Message ?? "The autonomy report could not be generated.")
    };
}
