using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Web.Localization;

namespace AgentAtrium.Web.Models;

/// <summary>
/// One persisted reviewer verdict, projected from the <c>review</c> approval payload. It is
/// evidence; the review policy decides whether an approved run waits for a human or merges.
/// </summary>
public sealed record ReviewEvidence(
    Guid ApprovalId,
    ReviewVerdict Verdict,
    string Summary,
    IReadOnlyList<ReviewFinding> Findings,
    string Feedback,
    string? ErrorCode,
    string? Error,
    string ReviewerAgent,
    string? ReviewerRole,
    string? SessionId,
    string? CommitSha,
    string? DiffStat,
    DateTimeOffset CreatedAt,
    ReviewVerifyEvidence? Verify = null,
    string? EvidenceNotice = null)
{
    public bool IsError => Verdict == ReviewVerdict.Error;

    public string VerdictLabel => ReviewDisplay.VerdictLabel(Verdict);

    public string VerdictTone => ReviewDisplay.VerdictTone(Verdict);

    public static ReviewEvidence? FromApproval(Approval approval) =>
        FromPayload(approval.Id, approval.PayloadJson, approval.CreatedAt);

    public static ReviewEvidence? FromPayload(
        Guid approvalId,
        string? payloadJson,
        DateTimeOffset createdAt)
    {
        var payload = ReviewJson.Deserialize<ReviewApprovalPayload>(payloadJson);
        if (payload is null)
        {
            return null;
        }

        return new ReviewEvidence(
            approvalId,
            payload.Verdict,
            payload.Summary,
            payload.Findings,
            payload.Feedback,
            payload.ErrorCode,
            payload.Error,
            payload.Reviewer.AgentName,
            payload.Reviewer.RoleName,
            payload.Reviewer.SessionId,
            payload.CommitSha,
            payload.DiffStat,
            payload.CreatedAt == default ? createdAt : payload.CreatedAt,
            payload.Verify,
            payload.EvidenceNotice);
    }
}

/// <summary>One persisted decision, projected from the <c>review.decision</c> approval.</summary>
public sealed record ReviewDecisionEvidence(
    Guid ApprovalId,
    ReviewDecisionKind Decision,
    string Actor,
    string? Feedback,
    ReviewVerdict? ReviewerVerdict,
    string? ReviewerSummary,
    string? ReviewerFeedback,
    IReadOnlyList<ReviewFinding> ReviewerFindings,
    bool Merged,
    string? MergeCommitSha,
    string? DefaultBranch,
    bool WorktreePruned,
    bool BranchDeleted,
    string? PruneError,
    DateTimeOffset DecidedAt,
    string? ReviewerErrorCode = null,
    string? ReviewerError = null,
    string? ErrorCode = null,
    string? Error = null,
    Guid? AccountId = null,
    string? FeedbackSignature = null,
    int? FeedbackRepeat = null,
    int? FeedbackDistinct = null,
    Guid? SplitGoalTaskId = null,
    string? SplitReason = null)
{
    public bool IsAutomatic => string.Equals(Actor, ReviewActors.Supervisor, StringComparison.Ordinal);

    /// <summary>The stable acting account when the payload has one; legacy rows keep their actor.</summary>
    public string ActorLabel => AccountId is { } accountId ? accountId.ToString("N") : Actor;

    public string DecisionLabel => ReviewDisplay.DecisionLabel(Decision, Actor);

    public string DecisionTone => ReviewDisplay.DecisionTone(Decision);

    public static ReviewDecisionEvidence? FromApproval(Approval approval) =>
        FromPayload(approval.Id, approval.PayloadJson, approval.CreatedAt);

    public static ReviewDecisionEvidence? FromPayload(
        Guid approvalId,
        string? payloadJson,
        DateTimeOffset createdAt)
    {
        var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(payloadJson);
        if (payload is null)
        {
            return null;
        }

        return new ReviewDecisionEvidence(
            approvalId,
            payload.Decision,
            payload.Actor,
            payload.Feedback,
            payload.ReviewerVerdict,
            payload.ReviewerSummary,
            payload.ReviewerFeedback,
            payload.ReviewerFindings,
            payload.Merged,
            payload.MergeCommitSha,
            payload.DefaultBranch,
            payload.WorktreePruned,
            payload.BranchDeleted,
            payload.PruneError,
            payload.DecidedAt == default ? createdAt : payload.DecidedAt,
            payload.ReviewerErrorCode,
            payload.ReviewerError,
            payload.ErrorCode,
            payload.Error,
            payload.AccountId,
            payload.ReviewFeedbackSignature,
            payload.ReviewFeedbackRepeat,
            payload.ReviewFeedbackDistinct,
            payload.SplitGoalTaskId,
            payload.SplitReason);
    }
}

/// <summary>Display helpers shared by the board, the run detail and the office.</summary>
public static class ReviewDisplay
{
    public static string VerdictLabel(ReviewVerdict verdict) => verdict switch
    {
        ReviewVerdict.Approve => UiText.Review.ReviewerApproved,
        ReviewVerdict.Reject => UiText.Review.ReviewerRejected,
        _ => UiText.Review.ReviewerError
    };

    public static string VerdictTone(ReviewVerdict verdict) => verdict switch
    {
        ReviewVerdict.Approve => "border-[#34d399]/30 bg-[#34d399]/10 text-[#a7f3d0]",
        ReviewVerdict.Reject => "border-[#f87171]/30 bg-[#f87171]/10 text-[#fecaca]",
        _ => "border-[#fbbf24]/30 bg-[#fbbf24]/10 text-[#fde68a]"
    };

    public static string DecisionLabel(ReviewDecisionKind decision, string actor)
    {
        if (string.Equals(actor, ReviewActors.Supervisor, StringComparison.Ordinal))
        {
            return decision switch
            {
                ReviewDecisionKind.Approve => UiText.Review.AutoApproved,
                ReviewDecisionKind.RequestChanges => UiText.Review.AutoRetried,
                _ => UiText.Review.AutoRetried
            };
        }

        return decision switch
        {
            ReviewDecisionKind.Approve => UiText.Review.ApprovedByHuman,
            ReviewDecisionKind.RequestChanges => UiText.Review.ChangesRequestedByHuman,
            _ => UiText.Review.RejectedByHuman
        };
    }

    public static string DecisionTone(ReviewDecisionKind decision) => decision switch
    {
        ReviewDecisionKind.Approve => "border-[#34d399]/30 bg-[#34d399]/10 text-[#a7f3d0]",
        ReviewDecisionKind.RequestChanges => "border-[#fbbf24]/30 bg-[#fbbf24]/10 text-[#fde68a]",
        _ => "border-[#f87171]/30 bg-[#f87171]/10 text-[#fecaca]"
    };

    public static string SeverityLabel(ReviewFindingSeverity severity) => severity switch
    {
        ReviewFindingSeverity.Blocker => UiText.Review.Blocker,
        ReviewFindingSeverity.Major => UiText.Review.Major,
        ReviewFindingSeverity.Minor => UiText.Review.Minor,
        _ => UiText.Review.Nit
    };

    public static string SeverityTone(ReviewFindingSeverity severity) => severity switch
    {
        ReviewFindingSeverity.Blocker => "border-[#f87171]/40 bg-[#f87171]/10 text-[#fecaca]",
        ReviewFindingSeverity.Major => "border-[#fb923c]/40 bg-[#fb923c]/10 text-[#fed7aa]",
        ReviewFindingSeverity.Minor => "border-[#fbbf24]/30 bg-[#fbbf24]/10 text-[#fde68a]",
        _ => "border-[#334155] bg-[#1e293b] text-[#94a3b8]"
    };

    public static string? ShortCommit(string? sha) =>
        sha is { Length: > 0 } ? sha[..Math.Min(7, sha.Length)] : null;
}
