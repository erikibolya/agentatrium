using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Web.Api;

/// <summary>Request body for one autonomy feature decision. The actor is always the local human.</summary>
public sealed record AutonomyReviewDecisionRequest(string? Decision, string? Note, Guid? RunId);

/// <summary>One persisted report written by an autonomy session.</summary>
public sealed record AutonomySessionReportResponse(
    string Kind,
    string Title,
    string Body,
    DateTimeOffset CreatedAt);

/// <summary>The persisted feature-level autonomy decision.</summary>
public sealed record AutonomyFeatureDecisionResponse(
    Guid ApprovalId,
    string Decision,
    string Actor,
    string? Note,
    bool Merged,
    string? MergeCommitSha,
    string? DefaultBranch,
    bool Requeued,
    string TaskStatusAfter,
    DateTimeOffset DecidedAt);

/// <summary>One screenshot gallery link for a feature run.</summary>
public sealed record AutonomyEvidenceResponse(
    string FileName,
    string Title,
    string Caption,
    string Url);

/// <summary>One feature card with its latest run, reviewer evidence and decision state.</summary>
public sealed record AutonomyFeatureResponse(
    Guid TaskId,
    Guid? RunId,
    bool IsLatestRun,
    string Title,
    string Description,
    string AcceptanceCriteria,
    string TaskStatus,
    string? RunStatus,
    int? Attempt,
    string? BranchName,
    string? CommitSha,
    string? WorktreePath,
    string? VerifyCommand,
    int? VerifyExitCode,
    int? VerifyDurationMs,
    string? VerifyStdout,
    string? VerifyStderr,
    ReviewFindingResponse[] ReviewerFindings,
    string? ReviewerVerdict,
    string? ReviewerSummary,
    string? ReviewerFeedback,
    ReviewVerifyResponse? ReviewerVerify,
    string? ReviewDecision,
    string Risk,
    string? RecommendedDecision,
    string RecommendationReason,
    AutonomyFeatureDecisionResponse? Decision,
    AutonomyEvidenceResponse[] Evidence,
    bool CanDecide,
    bool CanRequestChanges)
{
    public static AutonomyFeatureResponse From(AutonomyFeatureView feature) =>
        new(
            feature.TaskId,
            feature.RunId,
            feature.IsLatestRun,
            feature.Title,
            feature.Description,
            feature.AcceptanceCriteria,
            feature.TaskStatus.ToString(),
            feature.RunStatus?.ToString(),
            feature.Attempt,
            feature.BranchName,
            feature.CommitSha,
            feature.WorktreePath,
            feature.VerifyCommand,
            feature.VerifyExitCode,
            feature.VerifyDurationMs,
            feature.VerifyStdout,
            feature.VerifyStderr,
            feature.Review?.Findings.Select(finding => new ReviewFindingResponse(
                finding.File,
                finding.Line,
                finding.Severity.ToString(),
                finding.Message)).ToArray() ?? [],
            feature.Review?.Verdict.ToString(),
            feature.Review?.Summary,
            feature.Review?.Feedback,
            feature.Review?.Verify is null
                ? null
                : new ReviewVerifyResponse(
                    feature.Review.Verify.Command,
                    feature.Review.Verify.ExitCode,
                    feature.Review.Verify.DurationMs,
                    feature.Review.Verify.StdoutExcerpt,
                    feature.Review.Verify.StderrExcerpt),
            feature.ReviewDecision?.Decision.ToString(),
            feature.Risk.ToString(),
            feature.RecommendedDecision?.ToString(),
            feature.RecommendationReason,
            feature.Decision is null
                ? null
                : new AutonomyFeatureDecisionResponse(
                    feature.Decision.ApprovalId,
                    feature.Decision.Decision.ToString(),
                    feature.Decision.Actor,
                    feature.Decision.Note,
                    feature.Decision.Merged,
                    feature.Decision.MergeCommitSha,
                    feature.Decision.DefaultBranch,
                    feature.Decision.Requeued,
                    feature.Decision.TaskStatusAfter.ToString(),
                    feature.Decision.DecidedAt),
            feature.Screenshots.Select(screenshot => new AutonomyEvidenceResponse(
                screenshot.FileName,
                screenshot.Title,
                screenshot.Caption,
                ScreenshotUrl(feature.RunId!.Value, screenshot.FileName))).ToArray(),
            feature.CanDecide,
            feature.CanRequestChanges);

    private static string ScreenshotUrl(Guid runId, string fileName) =>
        $"/api/runs/{runId}/evidence/{Uri.EscapeDataString(fileName)}";
}

/// <summary>The persisted report and every feature card of one autonomy session.</summary>
public sealed record AutonomySessionReviewResponse(
    Guid SessionId,
    Guid ProjectId,
    string ProjectName,
    string DefaultBranch,
    string Status,
    string Objective,
    string? Summary,
    string? Error,
    string OccurrenceKey,
    DateTimeOffset ScheduledFor,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    string? ScheduleName,
    AutonomySessionReportResponse[] Reports,
    AutonomyFeatureResponse[] Features,
    string? Message = null)
{
    public static AutonomySessionReviewResponse From(
        AutonomySessionReviewView view,
        string? message = null) =>
        new(
            view.SessionId,
            view.ProjectId,
            view.ProjectName,
            view.DefaultBranch,
            view.Status.ToString(),
            view.Objective,
            view.Summary,
            view.Error,
            view.OccurrenceKey,
            view.ScheduledFor,
            view.CreatedAt,
            view.StartedAt,
            view.EndedAt,
            view.ScheduleName,
            view.Reports.Select(report => new AutonomySessionReportResponse(
                report.Kind.ToString(),
                report.Title,
                report.Body,
                report.CreatedAt)).ToArray(),
            view.Features.Select(AutonomyFeatureResponse.From).ToArray(),
            message);
}

/// <summary>HTTP error body for a rejected autonomy review action.</summary>
public sealed record AutonomyReviewErrorResponse(string Error, string Message);

/// <summary>
/// The autonomy session review HTTP surface. It is the read model for the review page and the
/// same decision path the page calls. Like every other human-facing control surface it sits behind
/// the cookie gate in <c>Program.cs</c>, so an anonymous caller gets 401 and a page request gets a
/// login redirect.
/// </summary>
public static class AutonomySessionReviewApi
{
    public static IEndpointRouteBuilder MapAutonomySessionReviewApi(this IEndpointRouteBuilder app)
    {
        var sessions = app.MapGroup("/api/autonomy/sessions");

        sessions.MapGet("/{sessionId:guid}", async (
            Guid sessionId,
            HttpContext context,
            IAutonomySessionReviewService reviews,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeAutonomySessionAsync(
                    sessionId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var view = await reviews.GetAsync(sessionId, cancellationToken);
            return view is null
                ? Results.NotFound(new AutonomyReviewErrorResponse(
                    "session_not_found",
                    $"No autonomy session exists with id {sessionId}."))
                : Results.Ok(AutonomySessionReviewResponse.From(view));
        });

        sessions.MapPost("/{sessionId:guid}/features/{taskId:guid}/decision", async (
            Guid sessionId,
            Guid taskId,
            AutonomyReviewDecisionRequest request,
            HttpContext context,
            IAutonomySessionReviewService reviews,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeAutonomySessionAsync(
                    sessionId,
                    ProjectCapability.ReviewDecision,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            if (!TryParseDecision(request.Decision, out var decision))
            {
                return Results.BadRequest(new AutonomyReviewErrorResponse(
                    "validation",
                    "decision must be 'approve', 'reject' or 'request-changes'."));
            }

            if (request.RunId is not { } runId)
            {
                return Results.BadRequest(new AutonomyReviewErrorResponse(
                    "validation",
                    "runId is required so a stale page can never decide a newer run."));
            }

            var outcome = await reviews.DecideAsync(
                sessionId,
                taskId,
                runId,
                decision,
                request.Note,
                cancellationToken);

            if (!outcome.Succeeded)
            {
                return ToError(outcome);
            }

            return Results.Ok(AutonomySessionReviewResponse.From(outcome.Review!, outcome.Message));
        });

        return app;
    }

    private static bool TryParseDecision(string? value, out AutonomyDecisionKind decision)
    {
        decision = AutonomyDecisionKind.Approve;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "approve":
            case "approved":
                decision = AutonomyDecisionKind.Approve;
                return true;
            case "reject":
            case "rejected":
                decision = AutonomyDecisionKind.Reject;
                return true;
            case "request-changes":
            case "request_changes":
            case "requestchanges":
            case "changes":
                decision = AutonomyDecisionKind.RequestChanges;
                return true;
            default:
                return false;
        }
    }

    private static IResult ToError(AutonomyReviewOutcome outcome) => outcome.Error switch
    {
        AutonomyReviewError.SessionNotFound => Results.NotFound(
            new AutonomyReviewErrorResponse(
                "session_not_found",
                outcome.Message ?? "The autonomy session does not exist.")),
        AutonomyReviewError.TaskNotFound => Results.NotFound(
            new AutonomyReviewErrorResponse(
                "feature_not_found",
                outcome.Message ?? "The feature does not exist.")),
        AutonomyReviewError.Validation => Results.BadRequest(
            new AutonomyReviewErrorResponse(
                "validation",
                outcome.Message ?? "The decision is invalid.")),
        AutonomyReviewError.NotEligible => Results.Conflict(
            new AutonomyReviewErrorResponse(
                "not_eligible",
                outcome.Message ?? "The feature is not eligible for a decision.")),
        AutonomyReviewError.Conflict => Results.Conflict(
            new AutonomyReviewErrorResponse(
                "conflict",
                outcome.Message ?? "Another decision already won.")),
        AutonomyReviewError.SessionEnded => Results.Conflict(
            new AutonomyReviewErrorResponse(
                "session_ended",
                outcome.Message ?? "The autonomy session has ended; the feature was not requeued.")),
        AutonomyReviewError.Forbidden => Results.Json(
            new AutonomyReviewErrorResponse(
                "forbidden",
                outcome.Message ?? "Your project membership does not include review decisions."),
            statusCode: StatusCodes.Status403Forbidden),
        AutonomyReviewError.MergeFailed => Results.Conflict(
            new AutonomyReviewErrorResponse(
                "merge_failed",
                outcome.Message ?? "The merge failed.")),
        _ => Results.Problem(outcome.Message)
    };
}
