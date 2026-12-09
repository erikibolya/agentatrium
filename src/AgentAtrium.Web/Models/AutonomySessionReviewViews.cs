using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;

namespace AgentAtrium.Web.Models;

/// <summary>The durable schema marker stored in an <c>autonomy.decision</c> approval payload.</summary>
public static class AutonomyReviewSchema
{
    public const string DecisionKind = "autonomy.decision";
    public const string Version = "autonomy.decision/v1";
}

/// <summary>
/// The persisted feature-level decision taken on the autonomy session review page. It is stored as
/// an <see cref="Approval"/> row next to the reviewer verdict, so a repeated action can be detected
/// and a different action can be rejected as a conflict.
/// </summary>
public sealed record AutonomyReviewDecisionPayload
{
    public string Schema { get; init; } = AutonomyReviewSchema.Version;
    public Guid SessionId { get; init; }
    public Guid TaskId { get; init; }
    public Guid RunId { get; init; }
    public AutonomyDecisionKind Decision { get; init; }
    public string Actor { get; init; } = ReviewActors.Human;
    public string? Note { get; init; }
    public bool Merged { get; init; }
    public string? MergeCommitSha { get; init; }
    public string? DefaultBranch { get; init; }
    public bool Requeued { get; init; }
    public WorkItemStatus TaskStatusAfter { get; init; }
    public DateTimeOffset DecidedAt { get; init; }
}

/// <summary>One persisted report written by the autonomy session.</summary>
public sealed record AutonomySessionReportView(
    AutonomyReportKind Kind,
    string Title,
    string Body,
    DateTimeOffset CreatedAt)
{
    public string KindLabel => AutonomyReviewDisplay.ReportKindLabel(Kind);
}

/// <summary>
/// The persisted decision on one feature, projected from the <c>autonomy.decision</c> approval.
/// </summary>
public sealed record AutonomyFeatureDecisionView(
    Guid ApprovalId,
    AutonomyDecisionKind Decision,
    string Actor,
    string? Note,
    bool Merged,
    string? MergeCommitSha,
    string? DefaultBranch,
    bool Requeued,
    WorkItemStatus TaskStatusAfter,
    DateTimeOffset DecidedAt)
{
    public string DecisionLabel => AutonomyReviewDisplay.DecisionLabel(Decision);

    public string DecisionTone => AutonomyReviewDisplay.DecisionTone(Decision);

    public static AutonomyFeatureDecisionView? FromPayload(
        Guid approvalId,
        string? payloadJson,
        DateTimeOffset createdAt)
    {
        var payload = ReviewJson.Deserialize<AutonomyReviewDecisionPayload>(payloadJson);
        if (payload is null)
        {
            return null;
        }

        return new AutonomyFeatureDecisionView(
            approvalId,
            payload.Decision,
            payload.Actor,
            payload.Note,
            payload.Merged,
            payload.MergeCommitSha,
            payload.DefaultBranch,
            payload.Requeued,
            payload.TaskStatusAfter,
            payload.DecidedAt == default ? createdAt : payload.DecidedAt);
    }
}

/// <summary>The review risk of one feature, derived only from persisted reviewer and run evidence.</summary>
public enum AutonomyFeatureRisk
{
    Low,
    Medium,
    High
}

/// <summary>
/// One feature card: the task the autonomy session created, its latest run, the reviewer evidence,
/// the persisted decision and the deterministic recommendation.
/// </summary>
public sealed record AutonomyFeatureView(
    Guid SessionId,
    Guid TaskId,
    Guid? RunId,
    bool IsLatestRun,
    string Title,
    string Description,
    string AcceptanceCriteria,
    WorkItemStatus TaskStatus,
    RunStatus? RunStatus,
    int? Attempt,
    string? BranchName,
    string? CommitSha,
    string? WorktreePath,
    string? VerifyCommand,
    int? VerifyExitCode,
    int? VerifyDurationMs,
    string? VerifyStdout,
    string? VerifyStderr,
    ReviewEvidence? Review,
    ReviewDecisionEvidence? ReviewDecision,
    AutonomyFeatureDecisionView? Decision,
    AutonomyFeatureRisk Risk,
    AutonomyDecisionKind? RecommendedDecision,
    string RecommendationReason,
    IReadOnlyList<ReviewScreenshot> Screenshots,
    bool CanReview = true,

    /// <summary>
    /// True while the owning session can still accept a requeued attempt. Request changes is
    /// hidden/disabled for a terminal session; approve and reject remain available because they
    /// do not create a run.
    /// </summary>
    bool CanRequestChanges = true)
{
    /// <summary>
    /// The exact eligibility rule for the page's controls: the task is in Review, this is the
    /// latest succeeded run, the reviewer approved it, the member has review permission and no
    /// decision is persisted yet.
    /// </summary>
    public bool CanDecide =>
        CanReview &&
        IsLatestRun &&
        TaskStatus == WorkItemStatus.Review &&
        RunStatus is AgentAtrium.Core.Domain.RunStatus.Succeeded &&
        Review is { Verdict: ReviewVerdict.Approve } &&
        ReviewDecision is null &&
        Decision is null;

    public string RiskLabel => AutonomyReviewDisplay.RiskLabel(Risk);

    public string RiskTone => AutonomyReviewDisplay.RiskTone(Risk);

    public string RecommendedDecisionLabel => AutonomyReviewDisplay.DecisionLabel(RecommendedDecision);

    public string StatusLabel => AutonomyReviewDisplay.SessionStatusLabel(TaskStatus);

    public string? ShortCommit => ReviewDisplay.ShortCommit(CommitSha);
}

/// <summary>
/// The persisted read model of one autonomy session review. The page renders this record and never
/// invents a state the database does not hold.
/// </summary>
public sealed record AutonomySessionReviewView(
    Guid SessionId,
    Guid ProjectId,
    string ProjectName,
    string DefaultBranch,
    AutonomySessionStatus Status,
    string Objective,
    string? Summary,
    string? Error,
    string OccurrenceKey,
    DateTimeOffset ScheduledFor,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    string? ScheduleName,
    IReadOnlyList<AutonomySessionReportView> Reports,
    IReadOnlyList<AutonomyFeatureView> Features)
{
    public string StatusLabel => AutonomyReviewDisplay.SessionStatusLabel(Status);

    public bool CanMergeToDefaultBranch => AutonomyReviewDisplay.IsIntegrationBranch(DefaultBranch);
}

/// <summary>Display helpers shared by the autonomy review page and its HTTP surface.</summary>
public static class AutonomyReviewDisplay
{
    public static bool IsIntegrationBranch(string? branch) =>
        !string.IsNullOrWhiteSpace(branch) &&
        !string.Equals(branch, "main", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(branch, "master", StringComparison.OrdinalIgnoreCase);

    public static string DecisionLabel(AutonomyDecisionKind? decision) => decision switch
    {
        AutonomyDecisionKind.Approve => "Approve",
        AutonomyDecisionKind.Reject => "Reject",
        AutonomyDecisionKind.RequestChanges => "Request changes",
        AutonomyDecisionKind.Cancel => "Cancel",
        _ => "No decision"
    };

    public static string DecisionLabel(AutonomyDecisionKind decision) => DecisionLabel((AutonomyDecisionKind?)decision);

    public static string DecisionPastLabel(AutonomyDecisionKind? decision) => decision switch
    {
        AutonomyDecisionKind.Approve => "approved",
        AutonomyDecisionKind.Reject => "rejected",
        AutonomyDecisionKind.RequestChanges => "sent back for changes",
        AutonomyDecisionKind.Cancel => "cancelled",
        _ => "decided"
    };

    public static string DecisionTone(AutonomyDecisionKind? decision) => decision switch
    {
        AutonomyDecisionKind.Approve => "border-[#34d399]/30 bg-[#34d399]/10 text-[#a7f3d0]",
        AutonomyDecisionKind.RequestChanges => "border-[#fbbf24]/30 bg-[#fbbf24]/10 text-[#fde68a]",
        AutonomyDecisionKind.Reject => "border-[#f87171]/30 bg-[#f87171]/10 text-[#fecaca]",
        _ => "border-[#334155] bg-[#1e293b] text-[#94a3b8]"
    };

    public static string DecisionTone(AutonomyDecisionKind decision) => DecisionTone((AutonomyDecisionKind?)decision);

    public static string RiskLabel(AutonomyFeatureRisk risk) => risk switch
    {
        AutonomyFeatureRisk.Low => "low risk",
        AutonomyFeatureRisk.Medium => "medium risk",
        _ => "high risk"
    };

    public static string RiskTone(AutonomyFeatureRisk risk) => risk switch
    {
        AutonomyFeatureRisk.Low => "border-[#34d399]/30 bg-[#34d399]/10 text-[#a7f3d0]",
        AutonomyFeatureRisk.Medium => "border-[#fbbf24]/30 bg-[#fbbf24]/10 text-[#fde68a]",
        _ => "border-[#f87171]/30 bg-[#f87171]/10 text-[#fecaca]"
    };

    public static string ReportKindLabel(AutonomyReportKind kind) => kind switch
    {
        AutonomyReportKind.Outcome => "outcome",
        AutonomyReportKind.Anomaly => "anomaly",
        _ => "progress"
    };

    public static string SessionStatusLabel(AutonomySessionStatus status) => status switch
    {
        AutonomySessionStatus.Planned => "planned",
        AutonomySessionStatus.Running => "running",
        AutonomySessionStatus.WaitingForDecision => "waiting for decision",
        AutonomySessionStatus.Completed => "completed",
        AutonomySessionStatus.Failed => "failed",
        AutonomySessionStatus.Cancelled => "cancelled",
        _ => "skipped"
    };

    public static string SessionStatusLabel(WorkItemStatus status) => status switch
    {
        WorkItemStatus.Backlog => "backlog",
        WorkItemStatus.Ready => "ready",
        WorkItemStatus.Running => "running",
        WorkItemStatus.Review => "review",
        WorkItemStatus.Blocked => "blocked",
        WorkItemStatus.Done => "done",
        _ => "cancelled"
    };

    public static string SessionStatusTone(AutonomySessionStatus status) => status switch
    {
        AutonomySessionStatus.Completed => "border-[#34d399]/30 bg-[#34d399]/10 text-[#a7f3d0]",
        AutonomySessionStatus.WaitingForDecision => "border-[#38bdf8]/30 bg-[#38bdf8]/10 text-[#bae6fd]",
        AutonomySessionStatus.Running => "border-[#38bdf8]/30 bg-[#38bdf8]/10 text-[#bae6fd]",
        AutonomySessionStatus.Failed => "border-[#f87171]/30 bg-[#f87171]/10 text-[#fecaca]",
        _ => "border-[#334155] bg-[#1e293b] text-[#94a3b8]"
    };
}
