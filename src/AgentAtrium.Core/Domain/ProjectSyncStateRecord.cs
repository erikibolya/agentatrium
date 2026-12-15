using AgentAtrium.Core.Worktrees;

namespace AgentAtrium.Core.Domain;

/// <summary>
/// The durable last synchronization and publish-batch observation for one project. The hosted
/// service, the project settings page, the HTTP surface and the board read the same row, so batch
/// count/age/policy/waiting trigger survive a process restart instead of living only in memory.
/// </summary>
public sealed class ProjectSyncStateRecord
{
    public Guid ProjectId { get; set; }
    public Project? Project { get; set; }
    public Guid? WorkerId { get; set; }

    public ProjectSyncState State { get; set; } = ProjectSyncState.Idle;
    public string Message { get; set; } = string.Empty;
    public DateTimeOffset OccurredAt { get; set; }

    public ProjectCheckoutState? CheckoutState { get; set; }
    public string? CheckoutDefaultBranch { get; set; }
    public string? CheckoutCurrentBranch { get; set; }
    public string? CheckoutHeadSha { get; set; }
    public string? CheckoutUpstreamRef { get; set; }
    public string? CheckoutUpstreamSha { get; set; }
    public int CheckoutAhead { get; set; }
    public int CheckoutBehind { get; set; }
    public string? CheckoutDetail { get; set; }
    public DateTimeOffset? OldestUnpublishedCommitAt { get; set; }

    public string? Branch { get; set; }
    public string? CommitSha { get; set; }
    public string? PullRequestUrl { get; set; }
    public List<string> SupersededBranches { get; set; } = [];
    public List<string> BackupBranches { get; set; } = [];
    public List<string> SupersededPullRequests { get; set; } = [];
    public string? Error { get; set; }

    public PublishPolicy PublishPolicy { get; set; } = PublishPolicy.Stable;
    public int PendingCommitCount { get; set; }
    public DateTimeOffset? OldestPendingCommitAt { get; set; }
    public string? WaitingReason { get; set; }
    public DateTimeOffset? NextTriggerAt { get; set; }
    public PublishBatchTrigger? LastTrigger { get; set; }
    public DateTimeOffset? LastPublishAt { get; set; }
    public DateTimeOffset? ManualPublishRequestedAt { get; set; }
    public string? ManualPublishRequestedBy { get; set; }
    public DateTimeOffset? ManualPublishCompletedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public ProjectSyncReport ToReport()
    {
        var checkout = CheckoutState is { } checkoutState
            ? new ProjectCheckoutStatus(
                checkoutState,
                CheckoutDefaultBranch ?? string.Empty,
                CheckoutCurrentBranch ?? string.Empty,
                CheckoutHeadSha,
                CheckoutUpstreamRef,
                CheckoutUpstreamSha,
                CheckoutAhead,
                CheckoutBehind,
                CheckoutDetail,
                OldestUnpublishedCommitAt)
            : null;

        return new ProjectSyncReport(
            ProjectId,
            WorkerId,
            State,
            Message,
            OccurredAt,
            checkout,
            Branch,
            CommitSha,
            PullRequestUrl,
            SupersededBranches.ToArray(),
            BackupBranches.ToArray(),
            SupersededPullRequests.ToArray(),
            Error,
            PublishPolicy,
            PendingCommitCount,
            OldestPendingCommitAt ?? OldestUnpublishedCommitAt,
            WaitingReason,
            NextTriggerAt,
            LastTrigger,
            LastPublishAt,
            ManualPublishRequestedAt,
            ManualPublishRequestedBy,
            ManualPublishCompletedAt);
    }

    public void Apply(ProjectSyncReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        ProjectId = report.ProjectId;
        WorkerId = report.WorkerId;
        State = report.State;
        Message = report.Message;
        OccurredAt = report.OccurredAt;

        CheckoutState = report.Checkout?.State;
        CheckoutDefaultBranch = report.Checkout?.DefaultBranch;
        CheckoutCurrentBranch = report.Checkout?.CurrentBranch;
        CheckoutHeadSha = report.Checkout?.HeadSha;
        CheckoutUpstreamRef = report.Checkout?.UpstreamRef;
        CheckoutUpstreamSha = report.Checkout?.UpstreamSha;
        CheckoutAhead = report.Checkout?.Ahead ?? 0;
        CheckoutBehind = report.Checkout?.Behind ?? 0;
        CheckoutDetail = report.Checkout?.Detail;
        OldestUnpublishedCommitAt = report.Checkout?.OldestUnpublishedCommitAt ?? report.OldestPendingCommitAt;

        Branch = report.Branch;
        CommitSha = report.CommitSha;
        PullRequestUrl = report.PullRequestUrl;
        SupersededBranches = report.SupersededBranches?.ToList() ?? [];
        BackupBranches = report.BackupBranches?.ToList() ?? [];
        SupersededPullRequests = report.SupersededPullRequests?.ToList() ?? [];
        Error = report.Error;

        PublishPolicy = report.PublishPolicy;
        PendingCommitCount = report.PendingCommitCount;
        OldestPendingCommitAt = report.OldestPendingCommitAt ?? report.Checkout?.OldestUnpublishedCommitAt;
        WaitingReason = report.WaitingReason;
        NextTriggerAt = report.NextTriggerAt;
        LastTrigger = report.LastTrigger;
        LastPublishAt = report.LastPublishAt;
        ManualPublishRequestedAt = report.ManualPublishRequestedAt;
        ManualPublishRequestedBy = report.ManualPublishRequestedBy;
        ManualPublishCompletedAt = report.ManualPublishCompletedAt;
        UpdatedAt = report.OccurredAt;
    }
}
