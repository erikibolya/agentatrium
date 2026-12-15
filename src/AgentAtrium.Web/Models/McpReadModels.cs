namespace AgentAtrium.Web.Models;

/// <summary>
/// One page of a read-only Atrium query. <see cref="Total"/> is the unpaged count under the same
/// filters, so a client can tell an empty project from a page that simply starts past the end.
/// </summary>
public sealed record PageResult<T>(
    IReadOnlyList<T> Items,
    int Total,
    int Limit,
    int Offset)
{
    public bool HasMore => Offset + Items.Count < Total;

    public static PageResult<T> Empty(int limit, int offset) =>
        new([], 0, limit, offset);
}

/// <summary>One project as the MCP tools expose it. There is no filesystem or secret material here.</summary>
public sealed record ProjectRead(
    Guid Id,
    string Name,
    string RepoPath,
    string DefaultBranch,
    decimal BudgetUsd,
    decimal? DailyBudgetUsd,
    string ReviewMode,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ArchivedAt)
{
    public bool IsArchived => ArchivedAt is not null;
}

/// <summary>A dependency or dependent reference, carrying only the persisted identity and status.</summary>
public sealed record TaskRefRead(Guid Id, string Title, string Status);

/// <summary>One row of the task list. Detail fields stay on <see cref="TaskDetailRead"/>.</summary>
public sealed record TaskSummaryRead(
    Guid Id,
    Guid ProjectId,
    string ProjectName,
    string Title,
    string Role,
    string Status,
    int Priority,
    Guid? ParentTaskId,
    string? ParentTitle,
    string? WorkScope,
    int ChildTaskCount,
    int ChildTasksDone,
    int ChildTasksRunning,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string? StopReason,
    string? StopDetail,
    Guid? LatestRunId,
    string? LatestRunStatus,
    string Kind = "Implementation",
    Guid? SourceDesignStudyId = null,
    Guid? DesignStudyId = null,
    string? DesignStudyTitle = null,
    string? DesignStudyStatus = null);

/// <summary>A single task with its acceptance criteria, dependency edges and recent run history.</summary>
public sealed record TaskDetailRead(
    Guid Id,
    Guid ProjectId,
    string ProjectName,
    string Title,
    string Description,
    string AcceptanceCriteria,
    string Role,
    string Status,
    int Priority,
    Guid? ParentTaskId,
    string? ParentTitle,
    string? WorkScope,
    DateTimeOffset CreatedAt,
    DateTimeOffset AvailableAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    int Attempts,
    int AgentAttempts,
    int MaxAttempts,
    int InfrastructureAttempts,
    string? StopReason,
    string? StopDetail,
    IReadOnlyList<TaskRefRead> DependsOn,
    IReadOnlyList<TaskRefRead> Dependents,
    IReadOnlyList<RunSummaryRead> Runs,
    string Kind = "Implementation",
    Guid? SourceDesignStudyId = null,
    Guid? DesignStudyId = null,
    string? DesignStudyTitle = null,
    string? DesignStudyStatus = null);

/// <summary>A persisted run without prompts, provider session ids, raw verify output or worktree paths.</summary>
public sealed record RunSummaryRead(
    Guid Id,
    Guid TaskId,
    string TaskTitle,
    Guid ProjectId,
    string ProjectName,
    Guid AgentId,
    string AgentName,
    string AgentInitials,
    int Attempt,
    string Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    double? DurationSeconds,
    decimal CostUsd,
    long Tokens,
    string? FailureReason,
    string? CommitSha,
    string? BranchName,
    int? VerifyExitCode);

/// <summary>One persisted run event. Payloads are scrubbed and bounded before they leave Atrium.</summary>
public sealed record RunEventRead(
    Guid Id,
    Guid RunId,
    string Type,
    DateTimeOffset CreatedAt,
    string PayloadJson);

/// <summary>A single run's read-only detail. Raw provider text and verify streams are deliberately absent.</summary>
public sealed record RunDetailRead(
    Guid Id,
    Guid TaskId,
    string TaskTitle,
    Guid ProjectId,
    string ProjectName,
    Guid AgentId,
    string AgentName,
    string AgentInitials,
    int Attempt,
    string Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    double? DurationSeconds,
    decimal CostUsd,
    long Tokens,
    string? Summary,
    string? DiffStat,
    string? CommitSha,
    string? BranchName,
    int? VerifyExitCode,
    int? VerifyDurationMs,
    string? FailureReason,
    string? Feedback,
    string? TaskStatus,
    bool IsLatestRun,
    IReadOnlyList<RunEventRead> Events,
    ReviewSummaryRead? Review,
    DecisionSummaryRead? Decision);

/// <summary>The reviewer verdict portion of a run. The reviewer session id is not exposed.</summary>
public sealed record ReviewSummaryRead(
    string Verdict,
    string Summary,
    string Feedback,
    string ReviewerAgent,
    string? ReviewerRole,
    string? ErrorCode,
    string? Error,
    DateTimeOffset CreatedAt,
    IReadOnlyList<ReviewFindingRead> Findings);

/// <summary>One reviewer finding with its location and severity.</summary>
public sealed record ReviewFindingRead(string File, int? Line, string Severity, string Message);

/// <summary>The human or supervisor decision portion of a run.</summary>
public sealed record DecisionSummaryRead(
    string Decision,
    string Actor,
    string? Feedback,
    bool Merged,
    string? MergeCommitSha,
    DateTimeOffset DecidedAt,
    string? ErrorCode,
    string? Error);

/// <summary>One agent instance on a project roster. Tokens, workers and provider secrets stay out.</summary>
public sealed record AgentRead(
    Guid Id,
    Guid ProjectId,
    string ProjectName,
    string DisplayName,
    string Role,
    string Initials,
    string Color,
    string State,
    string? CurrentTask,
    int DeskIndex,
    DateTimeOffset? StateChangedAt,
    decimal CostToday);

/// <summary>One task as the queue projection sees it. <see cref="WaitReason"/> explains a non-claimable Ready row.</summary>
public sealed record QueueTaskRead(
    Guid Id,
    string Title,
    string Status,
    int Priority,
    string Role,
    string? WorkScope,
    int AgentAttempts,
    int MaxAttempts,
    DateTimeOffset AvailableAt,
    DateTimeOffset? StartedAt,
    bool Claimable,
    string? WaitReason,
    string? StopReason,
    string? StopDetail,
    Guid? LatestRunId,
    string? LatestRunStatus,
    IReadOnlyList<TaskRefRead> DependsOn);

/// <summary>The persisted queue state for one project, grouped by the supervisor's own predicate.</summary>
public sealed record QueueStatusRead(
    Guid ProjectId,
    string ProjectName,
    DateTimeOffset ObservedAt,
    bool ProjectArchived,
    int ReadyCount,
    DateTimeOffset? NextReadyAt,
    int ClaimableCount,
    int ArchivedCount,
    int BackoffCount,
    int DependencyWaitCount,
    int ScopeWaitCount,
    int AttemptsExhaustedCount,
    int BlockedCount,
    int ReviewCount,
    int ActiveCount,
    IReadOnlyList<QueueTaskRead> Claimable,
    IReadOnlyList<QueueTaskRead> Archived,
    IReadOnlyList<QueueTaskRead> Backoff,
    IReadOnlyList<QueueTaskRead> DependencyWaits,
    IReadOnlyList<QueueTaskRead> ScopeWaits,
    IReadOnlyList<QueueTaskRead> AttemptsExhausted,
    IReadOnlyList<QueueTaskRead> Blocked,
    IReadOnlyList<QueueTaskRead> Review,
    IReadOnlyList<QueueTaskRead> Active);

/// <summary>Supervisor process state mirrored from the in-memory snapshot.</summary>
public sealed record SupervisorRead(
    bool IsAlive,
    string WorkerId,
    string Status,
    DateTimeOffset? LastTick,
    IReadOnlyList<Guid> ActiveTaskIds,
    int MaxConcurrentRuns,
    DateTimeOffset? LastRecoveryAt,
    int? LastRecoveredCount,
    string? LastRecoveryError,
    SupervisorLeaseRead? Lease = null);

/// <summary>
/// Durable supervisor lease evidence: which process may schedule, and when a passive process may
/// take over. A null lease means the host was built without the supervisor lease service.
/// </summary>
public sealed record SupervisorLeaseRead(
    bool IsOwner,
    string InstanceId,
    string? OwnerId,
    string? WorkerId,
    DateTimeOffset? LeaseExpiresAt,
    DateTimeOffset? AcquiredAt,
    DateTimeOffset? ReleasedAt,
    DateTimeOffset? UpdatedAt,
    string? LastError = null);

/// <summary>
/// The durable per-project loop row together with the supervisor's active-task evidence.
/// <see cref="ProjectCapacity"/> is this project's own roster capacity, the same number the loop
/// API returns as <c>projectCapacity</c> and the panel renders on the project's card.
/// <see cref="PoolCapacity"/> is the process-wide supervisor pool, which may span several
/// projects. <see cref="MaxConcurrentRuns"/> is the legacy name for the pool: its value is unchanged
/// for existing MCP clients, but a caller asking how many runs one project can start must read
/// <see cref="ProjectCapacity"/>.
/// </summary>
public sealed record LoopRead(
    Guid ProjectId,
    string ProjectName,
    string ReviewMode,
    string Status,
    string? StopReason,
    string? StopDetail,
    DateTimeOffset? StartedAt,
    DateTimeOffset? DeadlineAt,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy,
    DateTimeOffset? LastHeartbeatAt,
    int ReadyCount,
    int ActiveRunCount,
    LoopActiveTaskRead? ActiveTask,
    int MaxConcurrentRuns,
    int ProjectCapacity,
    int PoolCapacity,
    SupervisorRead Worker);

public sealed record LoopActiveTaskRead(
    Guid TaskId,
    string Title,
    string RunStatus,
    DateTimeOffset StartedAt);

/// <summary>One board agent. The office and the board share these persisted values.</summary>
public sealed record BoardAgentRead(
    Guid Id,
    string Name,
    string Role,
    string Initials,
    string Color,
    string State,
    string? CurrentTask,
    int DeskIndex,
    DateTimeOffset? StateChangedAt,
    decimal CostToday);

/// <summary>One board task card with its latest run evidence and child progress.</summary>
public sealed record BoardTaskRead(
    Guid Id,
    string Title,
    string Role,
    string Status,
    int Priority,
    Guid? ParentTaskId,
    string? ParentTitle,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    int ChildTaskCount,
    int ChildTasksDone,
    int ChildTasksRunning,
    string? StopReason,
    string? StopDetail,
    BoardRunRead? LatestRun);

/// <summary>The newest run columns the board card already renders. No prompts or provider ids.</summary>
public sealed record BoardRunRead(
    Guid Id,
    string Status,
    int Attempt,
    string? FailureReason,
    int? VerifyExitCode,
    string? CommitSha,
    string? BranchName,
    decimal CostUsd,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string? AgentName,
    string? AgentInitials,
    string? ReviewVerdict,
    string? Decision);

/// <summary>The same snapshot the board renders: active work, done work, goals, agents and loop.</summary>
public sealed record BoardRead(
    Guid? ProjectId,
    string? ProjectName,
    string? Branch,
    bool OpenCodeOnline,
    IReadOnlyList<BoardAgentRead> Agents,
    IReadOnlyList<BoardTaskRead> ActiveTasks,
    IReadOnlyList<BoardTaskRead> DoneTasks,
    IReadOnlyList<BoardTaskRead> Goals,
    LoopRead? Loop,
    SupervisorRead Supervisor);

/// <summary>One persisted task transition event, newest first.</summary>
public sealed record TaskTransitionRead(
    Guid EventId,
    Guid RunId,
    Guid TaskId,
    string TaskTitle,
    Guid ProjectId,
    string Type,
    string? From,
    string? To,
    string? Actor,
    string? Reason,
    string? Detail,
    int? Attempt,
    DateTimeOffset OccurredAt);

// Metrics reads return the existing MetricsDashboard read model from MetricsModels.cs, so the
// MCP surface and the /metrics page share one definition and one set of formulas.

/// <summary>
/// One curated knowledge entry as the MCP surface exposes it. There is no account id, embedding
/// vector or audit payload here: only the content a reader needs plus the source links.
/// </summary>
public sealed record KnowledgeEntryRead(
    Guid Id,
    Guid ProjectId,
    string Scope,
    Guid? RoleId,
    string Title,
    string Body,
    string Status,
    bool Pinned,
    IReadOnlyList<string> Tags,
    string SourceKind,
    Guid? SourceTaskId,
    Guid? SourceRunId,
    string Author,
    string? ApprovedBy,
    DateTimeOffset? ApprovedAt,
    Guid? RevisionOfEntryId,
    Guid? SupersededById,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ReviewAfter,
    int Version);
