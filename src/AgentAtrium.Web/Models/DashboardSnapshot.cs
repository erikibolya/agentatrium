using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Supervisor;

namespace AgentAtrium.Web.Models;

public sealed record DashboardSnapshot(
    Guid? ProjectId,
    string ProjectName,
    string ProjectPath,
    string Branch,
    IReadOnlyList<AgentCard> Agents,
    IReadOnlyList<TaskCard> Tasks,
    OpenCodeHealth OpenCode,
    int SessionCount,
    SupervisorSnapshot Supervisor,
    IReadOnlyList<ProjectSummary>? Projects = null,
    IReadOnlyList<OpenCodeLiveSession>? LiveSessions = null,
    bool OpenCodeStreamConnected = false,
    Guid? OpenCodeWorkerId = null,
    string? OpenCodeWorkerName = null,
    DateTimeOffset? OpenCodeWorkerFetchedAt = null,
    bool OpenCodeWorkerStale = false,
    bool OpenCodeProbeDelayed = false,
    IReadOnlyList<TemporaryBoostSummary>? TemporaryBoosts = null,
    bool CanManage = true,
    bool CanReview = true,
    ProjectSyncReport? ProjectSync = null,
    bool CanSubmitTask = true,
    /// <summary>
    /// Every team of the rendered project, default first, then active by name, then archived.
    /// <c>null</c> is only the old-fake/test state; the UI renders its corrupt-read state instead
    /// of inventing a team.
    /// </summary>
    IReadOnlyList<TeamCard>? Teams = null);

/// <summary>
/// One persisted project team and its board-visible counts. The board panel and the office roster
/// read this list and never query teams themselves, so the two projections cannot disagree.
/// </summary>
public sealed record TeamCard(
    Guid Id,
    string Name,
    string Slug,
    string Color,
    string? Description,
    bool IsDefault,
    bool Archived,
    int AgentCount,
    int RetainedAgentCount,
    int BusyAgentCount,
    int RoleCount,
    int TaskCount);

/// <summary>Active temporary capacity shown beside the permanent roster.</summary>
/// <param name="TaskSetSize">
/// The immutable task-set size for a task-set boost, so the board/office badge can show progress
/// without a second read. Zero for duration and auto boosts.
/// </param>
public sealed record TemporaryBoostSummary(
    Guid Id,
    TemporaryBoostMode Mode,
    int GrantedAgents,
    DateTimeOffset? ExpiresAt,
    int? RemainingTaskSetTasks,
    string? Warning,
    int TaskSetSize = 0);

/// <summary>One project option in the board switcher.</summary>
public sealed record ProjectSummary(Guid Id, string Name);

public sealed record AgentCard(
    Guid Id,
    string Name,
    string Role,
    string Initials,
    string Color,
    AgentState State,
    string? CurrentTask,
    int DeskIndex,
    DateTimeOffset? StateChangedAt,
    decimal CostToday,
    string Avatar = AgentAvatars.DefaultId,
    int CharacterRow = 0,
    bool IsTemporary = false,
    Guid? TemporaryBoostId = null,
    Guid? TeamId = null,
    string? TeamName = null,
    string? TeamColor = null,
    bool TeamArchived = false);

public sealed record TaskCard(
    Guid Id,
    string Title,
    string Role,
    WorkItemStatus Status,
    int Priority,
    string? AgentName,
    string? AgentInitials,
    string? AgentColor,
    DateTimeOffset? StartedAt,
    string? Description,
    DateTimeOffset CreatedAt,
    TaskRunEvidence? LatestRun = null,
    Guid? ParentTaskId = null,
    string? ParentTitle = null,
    int ChildTaskCount = 0,
    int ChildTasksDone = 0,
    int ChildTasksRunning = 0,
    string? AcceptanceCriteria = null,
    TaskStopReason? StopReason = null,
    string? StopDetail = null,
    string? RetryGuidance = null,
    string? RetryGuidanceActor = null,
    bool RetryGuidancePending = false,
    DateTimeOffset? RetryGuidanceUpdatedAt = null,
    DateTimeOffset? RetryGuidanceAppliedAt = null,
    int Attempts = 0,
    int AgentAttempts = 0,
    int MaxAttempts = 0,
    TaskKind Kind = TaskKind.Implementation,
    Guid? DesignStudyId = null,
    string? DesignStudyTitle = null,
    DesignStudyStatus? DesignStudyStatus = null,
    Guid? TeamId = null,
    string? TeamName = null,
    string? TeamColor = null,
    Guid? AuditId = null,
    ProjectAuditStatus? AuditStatus = null,
    int InfrastructureAttempts = 0)
{
    /// <summary>A design task belongs to the Design Studio, not the implementation lane.</summary>
    public bool IsDesignTask => Kind == TaskKind.DesignStudy;

    /// <summary>An implementation task created from an approved design study.</summary>
    public bool IsFromDesign => Kind == TaskKind.Implementation && DesignStudyId is not null;

    /// <summary>A read-only audit report task; it never merges and links to its report.</summary>
    public bool IsAuditTask => Kind == TaskKind.Audit;
}

/// <summary>
/// The newest persisted run of a task, projected for the board card. It carries only columns
/// stored on the run row; a task without a run has no evidence instead of a placeholder.
/// </summary>
public sealed record TaskRunEvidence(
    Guid Id,
    RunStatus Status,
    int Attempt,
    string? FailureReason,
    int? VerifyExitCode,
    string? CommitSha,
    string? BranchName,
    decimal CostUsd,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    ReviewEvidence? Review = null,
    ReviewDecisionEvidence? Decision = null);
