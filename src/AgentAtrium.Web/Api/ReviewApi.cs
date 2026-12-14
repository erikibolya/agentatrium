using AgentAtrium.Core.Reviews;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Web.Api;

/// <summary>
/// Request body for a human review decision. The actor is resolved from the authenticated
/// account, never from a client claim.
/// </summary>
public sealed record ReviewDecisionRequest(string? Decision, string? Feedback);

/// <summary>One reviewer finding as returned by the HTTP surface.</summary>
public sealed record ReviewFindingResponse(
    string File,
    int? Line,
    string Severity,
    string Message);

/// <summary>The verify evidence snapshotted by the reviewer.</summary>
public sealed record ReviewVerifyResponse(
    string? Command,
    int? ExitCode,
    int? DurationMs,
    string? StdoutExcerpt,
    string? StderrExcerpt);

/// <summary>The persisted reviewer verdict.</summary>
public sealed record ReviewEvidenceResponse(
    Guid ApprovalId,
    string Verdict,
    string Summary,
    IReadOnlyList<ReviewFindingResponse> Findings,
    string Feedback,
    string? ErrorCode,
    string? Error,
    string Reviewer,
    string? ReviewerRole,
    string? SessionId,
    string? CommitSha,
    string? DiffStat,
    ReviewVerifyResponse? Verify,
    DateTimeOffset CreatedAt);

/// <summary>The persisted human decision and its merge/prune outcome.</summary>
public sealed record ReviewDecisionEvidenceResponse(
    Guid ApprovalId,
    string Decision,
    string Actor,
    Guid? AccountId,
    string? Feedback,
    string? ReviewerVerdict,
    string? ReviewerSummary,
    bool Merged,
    string? MergeCommitSha,
    string? DefaultBranch,
    bool WorktreePruned,
    bool BranchDeleted,
    string? PruneError,
    DateTimeOffset DecidedAt);

/// <summary>The persisted review state of one run, never an optimistic result.</summary>
public sealed record ReviewResponse(
    Guid RunId,
    Guid TaskId,
    string TaskTitle,
    string TaskStatus,
    string RunStatus,
    string ProjectName,
    string DefaultBranch,
    bool CanDecide,
    bool ReviewPending,
    ReviewEvidenceResponse? Reviewer,
    ReviewDecisionEvidenceResponse? Decision,
    string? Message)
{
    public static ReviewResponse From(ReviewView view, string? message = null) =>
        new(
            view.RunId,
            view.TaskId,
            view.TaskTitle,
            view.TaskStatus.ToString(),
            view.RunStatus.ToString(),
            view.ProjectName,
            view.ProjectDefaultBranch,
            view.CanDecide,
            view.ReviewPending,
            view.Reviewer is null
                ? null
                : new ReviewEvidenceResponse(
                    view.Reviewer.ApprovalId,
                    view.Reviewer.Verdict.ToString(),
                    view.Reviewer.Summary,
                    view.Reviewer.Findings.Select(finding => new ReviewFindingResponse(
                        finding.File,
                        finding.Line,
                        finding.Severity.ToString(),
                        finding.Message)).ToArray(),
                    view.Reviewer.Feedback,
                    view.Reviewer.ErrorCode,
                    view.Reviewer.Error,
                    view.Reviewer.ReviewerAgent,
                    view.Reviewer.ReviewerRole,
                    view.Reviewer.SessionId,
                    view.Reviewer.CommitSha,
                    view.Reviewer.DiffStat,
                    view.Reviewer.Verify is null
                        ? null
                        : new ReviewVerifyResponse(
                            view.Reviewer.Verify.Command,
                            view.Reviewer.Verify.ExitCode,
                            view.Reviewer.Verify.DurationMs,
                            view.Reviewer.Verify.StdoutExcerpt,
                            view.Reviewer.Verify.StderrExcerpt),
                    view.Reviewer.CreatedAt),
            view.Decision is null
                ? null
                : new ReviewDecisionEvidenceResponse(
                    view.Decision.ApprovalId,
                    view.Decision.Decision.ToString(),
                    view.Decision.Actor,
                    view.Decision.AccountId,
                    view.Decision.Feedback,
                    view.Decision.ReviewerVerdict?.ToString(),
                    view.Decision.ReviewerSummary,
                    view.Decision.Merged,
                    view.Decision.MergeCommitSha,
                    view.Decision.DefaultBranch,
                    view.Decision.WorktreePruned,
                    view.Decision.BranchDeleted,
                    view.Decision.PruneError,
                    view.Decision.DecidedAt),
            message);
}

/// <summary>HTTP error body for a rejected review transition.</summary>
public sealed record ReviewErrorResponse(string Error, string Message);

/// <summary>
/// The review HTTP surface. Like the loop API it is protected by the first-party cookie gate; an
/// anonymous call returns 401 before the handler runs.
/// </summary>
public static class ReviewApi
{
    public static IEndpointRouteBuilder MapReviewApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/runs/{runId:guid}/review");

        group.MapGet("/", async (
            Guid runId,
            HttpContext context,
            IReviewService reviews,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeRunAsync(
                    runId,
                    ProjectCapability.Read,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            var view = await reviews.GetAsync(runId, cancellationToken);
            return view is null
                ? Results.NotFound(new ReviewErrorResponse("run_not_found", $"No run exists with id {runId}."))
                : Results.Ok(ReviewResponse.From(view));
        });

        group.MapPost("/decision", async (
            Guid runId,
            ReviewDecisionRequest request,
            HttpContext context,
            IReviewService reviews,
            CancellationToken cancellationToken) =>
        {
            if (await context.AuthorizeRunAsync(
                    runId,
                    ProjectCapability.ReviewDecision,
                    cancellationToken) is { } denied)
            {
                return denied;
            }

            if (!TryParseDecision(request.Decision, out var decision))
            {
                return Results.BadRequest(new ReviewErrorResponse(
                    "validation",
                    "decision must be 'approve', 'reject' or 'request-changes'."));
            }

            var actor = await context.RequestServices.ResolveActorIdAsync(cancellationToken);
            var result = await reviews.DecideAsync(
                runId,
                decision,
                actor,
                request.Feedback,
                cancellationToken);

            if (!result.Succeeded)
            {
                return ToError(result);
            }

            return Results.Ok(ReviewResponse.From(result.Review!, result.Message));
        });

        return app;
    }

    private static bool TryParseDecision(string? value, out ReviewDecisionKind decision)
    {
        decision = ReviewDecisionKind.Approve;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "approve":
            case "approved":
                decision = ReviewDecisionKind.Approve;
                return true;
            case "reject":
            case "rejected":
                decision = ReviewDecisionKind.Reject;
                return true;
            case "request-changes":
            case "request_changes":
            case "requestchanges":
            case "changes-requested":
                decision = ReviewDecisionKind.RequestChanges;
                return true;
            default:
                return false;
        }
    }

    private static IResult ToError(ReviewDecisionResult result) => result.Error switch
    {
        ReviewDecisionError.RunNotFound => Results.NotFound(
            new ReviewErrorResponse("run_not_found", result.Message ?? "The run does not exist.")),
        ReviewDecisionError.Validation => Results.BadRequest(
            new ReviewErrorResponse("validation", result.Message ?? "The decision is invalid.")),
        ReviewDecisionError.ReviewPending => Results.Conflict(
            new ReviewErrorResponse("review_pending", result.Message ?? "The reviewer verdict is not recorded yet.")),
        ReviewDecisionError.InvalidState => Results.Conflict(
            new ReviewErrorResponse("invalid_state", result.Message ?? "The task is not in Review.")),
        ReviewDecisionError.Conflict => Results.Conflict(
            new ReviewErrorResponse("conflict", result.Message ?? "Another decision already won.")),
        ReviewDecisionError.MergeFailed => Results.Conflict(
            new ReviewErrorResponse("merge_failed", result.Message ?? "The merge failed.")),
        ReviewDecisionError.PreflightFailed => Results.Conflict(
            new ReviewErrorResponse("preflight_failed", result.Message ?? "The project checkout is not ready for a merge.")),
        ReviewDecisionError.Forbidden => Results.Json(
            new ReviewErrorResponse(
                "forbidden",
                result.Message ?? "Your project membership does not include review decisions."),
            statusCode: StatusCodes.Status403Forbidden),
        _ => Results.Problem(result.Message)
    };
}
