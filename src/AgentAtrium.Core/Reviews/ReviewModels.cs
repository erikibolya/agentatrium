using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentAtrium.Core.Reviews;

/// <summary>The reviewer's structured decision. <see cref="Error"/> is produced by AgentAtrium, never by a model.</summary>
public enum ReviewVerdict
{
    Approve,
    Reject,
    Error
}

/// <summary>How serious a reviewer finding is. The reviewer prompt asks for exactly these names.</summary>
public enum ReviewFindingSeverity
{
    Blocker,
    Major,
    Minor,
    Nit
}

/// <summary>The final decision on a reviewed run.</summary>
public enum ReviewDecisionKind
{
    Approve,
    Reject,

    /// <summary>
    /// A human asks for more work. Like a reject it is a decision record, not a direct status
    /// write: the supervisor coordinator returns the task to the queue with the feedback.
    /// </summary>
    RequestChanges
}

/// <summary>The actors that can write a review decision.</summary>
public static class ReviewActors
{
    public const string Human = "human";
    public const string Supervisor = "supervisor";

    /// <summary>
    /// A human action is written as the authenticated account's 32-character id. This reads the
    /// id back from a decision actor, so the payload can carry a structured <c>accountId</c> while
    /// the existing <c>actor</c> field stays compatible.
    /// </summary>
    public static Guid? ParseAccountId(string? actor)
    {
        if (string.IsNullOrWhiteSpace(actor))
        {
            return null;
        }

        var trimmed = actor.Trim();
        if (trimmed.Length == 32 && Guid.TryParseExact(trimmed, "N", out var accountId))
        {
            return accountId;
        }

        return trimmed.Length == 36 && Guid.TryParseExact(trimmed, "D", out accountId)
            ? accountId
            : null;
    }
}

/// <summary>One file/line finding from the reviewer.</summary>
public sealed record ReviewFinding(
    string File,
    int? Line,
    ReviewFindingSeverity Severity,
    string Message)
{
    public string Location => Line is { } line ? $"{File}:{line}" : File;
}

/// <summary>A parsed, typed reviewer verdict. It is evidence; it is never the final task decision.</summary>
public sealed record ReviewVerdictResult(
    ReviewVerdict Verdict,
    string Summary,
    IReadOnlyList<ReviewFinding> Findings,
    string Feedback);

/// <summary>Result of parsing a model's reviewer output.</summary>
public sealed record ReviewParseResult
{
    private ReviewParseResult(ReviewVerdictResult? result, string? errorCode, string? error)
    {
        Result = result;
        ErrorCode = errorCode;
        Error = error;
    }

    public ReviewVerdictResult? Result { get; }

    /// <summary>A stable machine-readable failure code, for example <c>MalformedVerdict</c>.</summary>
    public string? ErrorCode { get; }

    /// <summary>A human-readable explanation that never includes fabricated approval text.</summary>
    public string? Error { get; }

    public bool Succeeded => Result is not null;

    public static ReviewParseResult Success(ReviewVerdictResult result) => new(result, null, null);

    public static ReviewParseResult Failure(string errorCode, string error) => new(null, errorCode, error);
}

/// <summary>Shared JSON options for reviewer prompts, approval payloads and the read model.</summary>
public static class ReviewJson
{
    public static readonly JsonSerializerOptions Options = CreateOptions();

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, Options);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}

/// <summary>The stable schema marker stored in a <c>review</c> approval payload.</summary>
public static class ReviewSchema
{
    public const string ReviewKind = "review";
    public const string DecisionKind = "review.decision";
    public const string Version = "review/v1";
    public const string DecisionVersion = "review.decision/v1";
}

/// <summary>The durable payload of one reviewer verdict, stored on an <c>Approval</c> row.</summary>
public sealed record ReviewApprovalPayload
{
    public string Schema { get; init; } = ReviewSchema.Version;
    public Guid TaskId { get; init; }
    public Guid RunId { get; init; }
    public int Attempt { get; init; }
    public ReviewVerdict Verdict { get; init; } = ReviewVerdict.Error;
    public string Summary { get; init; } = string.Empty;
    public IReadOnlyList<ReviewFinding> Findings { get; init; } = [];
    public string Feedback { get; init; } = string.Empty;
    public ReviewReviewerInfo Reviewer { get; init; } = new();
    public string? CommitSha { get; init; }
    public string? BranchName { get; init; }
    public string? WorktreePath { get; init; }
    public string? DiffStat { get; init; }
    public ReviewVerifyEvidence? Verify { get; init; }

    /// <summary>
    /// A human-readable notice when the worker could not provide visual evidence. It never turns
    /// an otherwise valid review into a failure.
    /// </summary>
    public string? EvidenceNotice { get; init; }

    /// <summary>Set only when the reviewer could not produce a valid verdict; no approval is fabricated.</summary>
    public string? ErrorCode { get; init; }

    public string? Error { get; init; }

    /// <summary>The model's final assistant text, capped, kept for diagnosing a malformed verdict.</summary>
    public string? RawOutput { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
    public decimal CostUsd { get; init; }
    public long Tokens { get; init; }
}

/// <summary>Which role/session produced the verdict.</summary>
public sealed record ReviewReviewerInfo
{
    public string RoleName { get; init; } = string.Empty;
    public string AgentName { get; init; } = string.Empty;
    public string? Model { get; init; }
    public string? SessionId { get; init; }
    public string? Directory { get; init; }

    /// <summary>AgentAtrium asks the reviewer to read only and checks that the worktree is unchanged.</summary>
    public bool ReadOnly { get; init; } = true;
}

/// <summary>The verify evidence the reviewer was given, copied from the run row.</summary>
public sealed record ReviewVerifyEvidence(
    string? Command,
    int? ExitCode,
    int? DurationMs,
    string? StdoutExcerpt,
    string? StderrExcerpt);

/// <summary>The durable payload of one human decision, stored on a <c>review.decision</c> approval row.</summary>
public sealed record ReviewDecisionPayload
{
    public string Schema { get; init; } = ReviewSchema.DecisionVersion;
    public Guid TaskId { get; init; }
    public Guid RunId { get; init; }
    public ReviewDecisionKind Decision { get; init; }
    public string Actor { get; init; } = "human";

    /// <summary>The authenticated account that decided, when the actor is an account id.</summary>
    public Guid? AccountId { get; init; }

    public string? Feedback { get; init; }
    public ReviewVerdict? ReviewerVerdict { get; init; }
    public string? ReviewerSummary { get; init; }
    public string? ReviewerFeedback { get; init; }
    public IReadOnlyList<ReviewFinding> ReviewerFindings { get; init; } = [];
    public string? ReviewerErrorCode { get; init; }
    public string? ReviewerError { get; init; }
    public Guid? ReviewerApprovalId { get; init; }
    public string? CommitSha { get; init; }
    public string? BranchName { get; init; }
    public string? WorktreePath { get; init; }
    public string? DefaultBranch { get; init; }

    /// <summary>True after the source branch was merged into the project default branch.</summary>
    public bool Merged { get; init; }

    public string? MergeCommitSha { get; init; }

    /// <summary>True after the run worktree was removed. It is only attempted after a successful merge.</summary>
    public bool WorktreePruned { get; init; }

    /// <summary>True after the run branch was deleted. It is only attempted after a successful merge.</summary>
    public bool BranchDeleted { get; init; }

    public string? PruneError { get; init; }

    /// <summary>How many automatic default-branch integration attempts ran before the decision.</summary>
    public int IntegrationAttempts { get; init; }

    /// <summary>True when an automatic integration recovered a conflicting merge.</summary>
    public bool IntegrationRecovered { get; init; }

    /// <summary>
    /// The run branch tip after the successful integration, including the integrated default
    /// branch. A later approval retry reuses this exact tip; the merge is refused unless the
    /// reviewed commit is still its ancestor.
    /// </summary>
    public string? IntegrationCommitSha { get; init; }

    /// <summary>A bounded summary of the automatic integration attempts.</summary>
    public string? IntegrationDetail { get; init; }

    /// <summary>
    /// The instruction written when an approved run was returned to the queue because automatic
    /// integration failed. It carries the rebase expectation and the bounded integration evidence
    /// into the next attempt's prompt.
    /// </summary>
    public string? RemediationDetail { get; init; }

    public string? ErrorCode { get; init; }
    public string? Error { get; init; }
    public DateTimeOffset DecidedAt { get; init; }

    /// <summary>
    /// SHA-256 of the reviewer evidence that drove this automatic retry/block/split. Null on a
    /// human decision or an older automatic decision written before the signature existed.
    /// </summary>
    public string? ReviewFeedbackSignature { get; init; }

    /// <summary>How many consecutive automatic attempts carried this same signature.</summary>
    public int? ReviewFeedbackRepeat { get; init; }

    /// <summary>How many distinct reviewer signatures the task has seen, including this one.</summary>
    public int? ReviewFeedbackDistinct { get; init; }

    /// <summary>The deterministic policy reason when the task was split.</summary>
    public string? SplitReason { get; init; }

    /// <summary>The Orchestrator remediation goal created for a split, when one exists.</summary>
    public Guid? SplitGoalTaskId { get; init; }
}
