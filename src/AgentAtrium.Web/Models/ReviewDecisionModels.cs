using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;

namespace AgentAtrium.Web.Models;

/// <summary>The persisted review state of one run, used by the HTTP status endpoint.</summary>
public sealed record ReviewView(
    Guid RunId,
    Guid TaskId,
    string TaskTitle,
    WorkItemStatus TaskStatus,
    RunStatus RunStatus,
    string ProjectName,
    string ProjectDefaultBranch,
    bool CanDecide,
    ReviewEvidence? Reviewer,
    ReviewDecisionEvidence? Decision);

/// <summary>Typed failure modes of a review decision; the API maps them to status codes.</summary>
public enum ReviewDecisionError
{
    None,
    RunNotFound,
    InvalidState,
    Conflict,
    MergeFailed,
    Validation,
    Unexpected
}

/// <summary>Result of a human approve/reject. It always carries the re-read persisted state on success.</summary>
public sealed record ReviewDecisionResult(
    ReviewView? Review,
    ReviewDecisionError Error,
    string? Message)
{
    public bool Succeeded => Error == ReviewDecisionError.None && Review is not null;

    public static ReviewDecisionResult Success(ReviewView review, string? message = null) =>
        new(review, ReviewDecisionError.None, message);

    public static ReviewDecisionResult Failure(ReviewDecisionError error, string message) =>
        new(null, error, message);
}
