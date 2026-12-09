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
    ReviewDecisionEvidence? Decision,
    bool IsLatestRun = true)
{
    /// <summary>
    /// The task is waiting for the reviewer verdict. The human decision is blocked until the gate
    /// writes the durable approval (even an error approval).
    /// </summary>
    public bool ReviewPending =>
        IsLatestRun &&
        Reviewer is null &&
        TaskStatus == WorkItemStatus.Review &&
        RunStatus == RunStatus.Succeeded &&
        Decision is null;
}
/// <summary>Typed failure modes of a review decision; the API maps them to status codes.</summary>
public enum ReviewDecisionError
{
    None,
    RunNotFound,

    /// <summary>The reviewer verdict is not recorded yet; the review gate is still running or crashed.</summary>
    ReviewPending,

    InvalidState,
    Conflict,
    MergeFailed,

    /// <summary>The project checkout is not a safe merge target: wrong branch, dirty, behind or diverged.</summary>
    PreflightFailed,

    Validation,

    /// <summary>The caller is a member without review permission; the server refused the decision.</summary>
    Forbidden,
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
