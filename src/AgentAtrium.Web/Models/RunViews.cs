using System.Globalization;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Core.Reviews;

namespace AgentAtrium.Web.Models;

/// <summary>One row of the read-only run history. Every value comes from persisted state.</summary>
public sealed record RunListItem(
    Guid Id,
    string TaskTitle,
    string AgentName,
    string AgentInitials,
    string AgentColor,
    int Attempt,
    RunStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    TimeSpan? Duration,
    decimal CostUsd,
    string? FailureReason,
    ReviewEvidence? Review = null,
    ReviewDecisionEvidence? Decision = null,
    Guid TaskId = default,
    Guid ProjectId = default,
    Guid AgentId = default,
    string? ProjectName = null,
    long Tokens = 0,
    string? CommitSha = null,
    string? BranchName = null,
    int? VerifyExitCode = null);

/// <summary>
/// The read-only project header for a filtered run history. Archived projects are included; an
/// unknown id returns <see langword="null"/> instead of falling back to another project.
/// </summary>
public sealed record RunHistoryProject(
    Guid Id,
    string Name,
    DateTimeOffset? ArchivedAt)
{
    public bool IsArchived => ArchivedAt is not null;
}

/// <summary>One persisted <see cref="RunEvent"/>, ordered by creation time and id.</summary>
public sealed record RunEventLine(
    Guid Id,
    string Type,
    string PayloadJson,
    DateTimeOffset CreatedAt);

/// <summary>A single run with its task, agent, evidence and event timeline.</summary>
public sealed record RunDetail(
    Guid Id,
    string TaskTitle,
    string TaskDescription,
    string AcceptanceCriteria,
    string ProjectName,
    string AgentName,
    string AgentInitials,
    string AgentColor,
    int Attempt,
    RunStatus Status,
    string? OpenCodeSessionId,
    string? PromptText,
    string? Summary,
    string? DiffStat,
    string? CommitSha,
    string? WorktreePath,
    string? BranchName,
    string? VerifyCommand,
    int? VerifyExitCode,
    string? VerifyStdout,
    string? VerifyStderr,
    int? VerifyDurationMs,
    string? FailureReason,
    string? Feedback,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    TimeSpan? Duration,
    decimal CostUsd,
    long Tokens,
    IReadOnlyList<RunEventLine> Events,
    WorkItemStatus? TaskStatus = null,
    string? ProjectDefaultBranch = null,
    ReviewEvidence? Review = null,
    ReviewDecisionEvidence? Decision = null,
    bool IsLatestRun = true,
    IReadOnlyList<ReviewScreenshot>? Screenshots = null,
    string? WorkerName = null,
    Guid TaskId = default,
    Guid AgentId = default,
    Guid ProjectId = default,
    Guid? AutonomySessionId = null,
    bool CanReview = true,
    IReadOnlyList<KnowledgeCitationView>? KnowledgeCitations = null,
    bool KnowledgeCitationsRecorded = true,
    bool KnowledgeCitationsFailed = false)
{
    /// <summary>
    /// A human may decide only while the task is still in Review, the run is Succeeded, the
    /// reviewer approved it, this run is the newest attempt and no decision is persisted. A
    /// reviewer reject or error retries automatically and never offers a human approval. An
    /// autonomy feature is decided on its session review page, never on the run page.
    /// </summary>
    public bool CanDecide =>
        CanReview &&
        IsLatestRun &&
        AutonomySessionId is null &&
        Review is { Verdict: ReviewVerdict.Approve } &&
        TaskStatus == WorkItemStatus.Review &&
        Status == RunStatus.Succeeded &&
        Decision is null;
}

/// <summary>Display formatting shared by the run history list and detail page.</summary>
public static class RunDisplay
{
    public const string Missing = "—";

    public static string Text(string? value) =>
        string.IsNullOrWhiteSpace(value) ? Missing : value;

    public static string ShortId(Guid id) => id.ToString("N")[..8];

    public static string Timestamp(DateTimeOffset? value) => value is null
        ? Missing
        : value.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static string Duration(TimeSpan? value)
    {
        if (value is null)
        {
            return Missing;
        }

        var duration = value.Value;
        if (duration < TimeSpan.Zero)
        {
            return Missing;
        }

        if (duration.TotalHours >= 1)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{(int)duration.TotalHours}h {duration.Minutes:00}m {duration.Seconds:00}s");
        }

        if (duration.TotalMinutes >= 1)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{duration.Minutes}m {duration.Seconds:00}s");
        }

        return duration.TotalSeconds >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)duration.TotalSeconds}s")
            : string.Create(CultureInfo.InvariantCulture, $"{duration.Milliseconds}ms");
    }

    public static string Milliseconds(int? value) => value is null
        ? Missing
        : string.Create(CultureInfo.InvariantCulture, $"{value.Value} ms");

    public static string Cost(decimal value) =>
        string.Create(CultureInfo.InvariantCulture, $"${value:0.00}");

    public static string Tokens(long value) =>
        value.ToString("N0", CultureInfo.InvariantCulture);
}
