namespace AgentAtrium.Core.Domain;

public sealed class Project
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string RepoPath { get; set; } = string.Empty;
    public string DefaultBranch { get; set; } = "main";
    public string? SetupCommand { get; set; }

    /// <summary>
    /// Full shell command line the supervisor runs in the task worktree. It is evaluated by the
    /// host shell and is host-specific. It must not include a shell prefix: use
    /// <c>call "verify.cmd"</c> on Windows and <c>'./verify.sh'</c> on Unix; the runner adds
    /// <c>cmd.exe /d /c</c> or <c>/bin/sh -c</c> itself. On Unix a bare quoted path needs the
    /// executable bit and a shebang; otherwise use <c>sh './verify.sh'</c>. Exit code 0 verifies
    /// the run. It is a command line, not a bare script path.
    /// </summary>
    public string? VerifyCommand { get; set; }
    public string? WorktreeRoot { get; set; }

    /// <summary>Optional default worker for this project; null keeps runs on the local OpenCode.</summary>
    public Guid? DefaultWorkerId { get; set; }
    public WorkerNode? DefaultWorker { get; set; }
    /// <summary>
    /// Hard project budget in USD. Zero allows no spend and is exhausted immediately; a negative
    /// value is invalid and is treated as an exhausted budget stop with an explicit detail.
    /// </summary>
    public decimal BudgetUsd { get; set; } = 25m;

    /// <summary>
    /// Optional daily hard budget in USD. Null disables the daily gate; zero allows no spend today;
    /// a negative value is invalid and is treated as an exhausted budget stop.
    /// </summary>
    public decimal? DailyBudgetUsd { get; set; }

    /// <summary>
    /// Human (default) waits for a human on reviewer-approved work. Autonomous lets the supervisor
    /// merge reviewer-approved work; reviewer rejects and reviewer errors always retry automatically.
    /// </summary>
    public ReviewMode ReviewMode { get; set; } = ReviewMode.Human;

    /// <summary>The role used for read-only reviews in this project. Empty falls back to Supervisor options.</summary>
    public string ReviewerRoleName { get; set; } = "Reviewer";

    /// <summary>
    /// The project kill switch for automatic recovery. It does not block a human Retry; it only
    /// stops the coordinator from creating a recovery on its own. Defaults to enabled.
    /// </summary>
    public bool AutoRecoveryEnabled { get; set; } = true;

    /// <summary>
    /// The maximum number of recoveries one task may start inside a rolling 24 hours. Zero means
    /// no automatic recovery for the project's tasks; a human Retry is never affected.
    /// </summary>
    public int RecoveryDailyCap { get; set; } = 2;

    /// <summary>
    /// Controls when the platform publishes local reviewer-approved commits as an auto-sync PR.
    /// Stable (default) keeps the historical per-task publish; Rapid batches until a threshold,
    /// oldest-commit age, deterministic idle flush or a human Publish now fires.
    /// </summary>
    public PublishPolicy PublishPolicy { get; set; } = PublishPolicy.Stable;

    /// <summary>Rapid mode: minimum unpublished commits before a batch publishes.</summary>
    public int PublishBatchMinCommits { get; set; } = PublishPolicyRules.DefaultBatchMinCommits;

    /// <summary>Rapid mode: maximum age in minutes of the oldest unpublished commit.</summary>
    public int PublishBatchMaxAgeMinutes { get; set; } = PublishPolicyRules.DefaultBatchMaxAgeMinutes;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Set when a human archives the project. An archived project is hidden from the project
    /// directory and the supervisor, cannot be claimed from, and keeps every task, run, agent and
    /// workspace artifact as read-only history. Restore clears it.
    /// </summary>
    public DateTimeOffset? ArchivedAt { get; set; }

    /// <summary>
    /// The first-party account that owns this project. Existing rows are backfilled to the
    /// bootstrap admin on the first authenticated start; a null owner is a pre-auth row until then.
    /// </summary>
    public Guid? OwnerAccountId { get; set; }
    public Account? OwnerAccount { get; set; }

    public List<AgentInstance> Agents { get; set; } = [];
    public List<Team> Teams { get; set; } = [];
    public List<TaskItem> Tasks { get; set; } = [];
    public List<TemporaryBoost> TemporaryBoosts { get; set; } = [];
    public List<ProjectMembership> Memberships { get; set; } = [];
    public List<DesignStudy> DesignStudies { get; set; } = [];
    public List<ProjectAudit> Audits { get; set; } = [];
    public ProjectLoop? Loop { get; set; }
}

/// <summary>
/// One supervisor loop per project. The row is the durable state of the outer loop: whether it is
/// running, why it stopped and when it last heartbeated. Transitions are owned by M2.12.
/// </summary>
public sealed class ProjectLoop
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;
    public LoopStatus Status { get; set; } = LoopStatus.Stopped;
    public LoopStopReason? StopReason { get; set; }
    public string? StopDetail { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? DeadlineAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string UpdatedBy { get; set; } = ProjectLoopActors.Supervisor;
    public DateTimeOffset? LastHeartbeatAt { get; set; }
}

/// <summary>The actors allowed to write <see cref="ProjectLoop.UpdatedBy"/>.</summary>
public static class ProjectLoopActors
{
    public const string Human = "human";
    public const string Supervisor = "supervisor";

    /// <summary>
    /// Written by the working-hours scheduler when it starts or resumes a loop inside a window and
    /// when it pauses a loop at a window end. The schedule never uses this actor to override a
    /// human or safety stop.
    /// </summary>
    public const string Scheduler = "scheduler";

    /// <summary>
    /// Default actor recorded when a deployment drain does not name one. The drain still records
    /// the caller's actor (<c>ci-deploy</c>, <c>human</c>); the next app process resumes only loops
    /// carrying <see cref="LoopStopReason.PausedForDeploy"/>, so a human pause is never overridden.
    /// </summary>
    public const string Deploy = "deploy";
    public const string Migration = "migration";
    public const string Seed = "seed";
}

/// <summary>
/// The only actor allowed to archive, restore or permanently delete a project. The lifecycle
/// service rejects every other actor before it reads or writes project state; agents, the
/// supervisor and API clients have no lifecycle method.
/// </summary>
public static class ProjectLifecycleActors
{
    public const string Human = "human";
}

public sealed class Role
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string AgentName { get; set; } = string.Empty;
    public string? Model { get; set; }
    public string SystemPrompt { get; set; } = string.Empty;
    public string PermissionsJson { get; set; } = "{}";

    /// <summary>
    /// <c>NULL</c> means the shared role library, usable by every project and team. A value scopes
    /// the role to one team; its scope is immutable after creation.
    /// </summary>
    public Guid? TeamId { get; set; }
    public Team? Team { get; set; }

    public List<AgentInstance> Agents { get; set; } = [];
}

public sealed class AgentInstance
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;
    public Guid RoleId { get; set; }
    public Role Role { get; set; } = null!;

    /// <summary>
    /// The team the agent works in. Every agent may belong to exactly one team of its own project;
    /// a team role may only be assigned to an agent of that role's team.
    /// </summary>
    public Guid? TeamId { get; set; }
    public Team? Team { get; set; }

    /// <summary>Optional per-project model override. Null uses the role model.</summary>
    public string? Model { get; set; }

    /// <summary>Optional worker override for this agent; falls back to the project default.</summary>
    public Guid? WorkerId { get; set; }
    public WorkerNode? Worker { get; set; }

    public string DisplayName { get; set; } = string.Empty;
    public string Initials { get; set; } = string.Empty;
    public string Color { get; set; } = "#b8f36b";

    /// <summary>
    /// The persisted pixel character id from <see cref="AgentAvatars"/>. The office canvas uses the
    /// matching sprite row; an unknown legacy value resolves to the default look.
    /// </summary>
    public string Avatar { get; set; } = AgentAvatars.Default.Id;

    public int DeskIndex { get; set; }
    public AgentState State { get; set; } = AgentState.Idle;
    public string? CurrentTask { get; set; }
    public DateTimeOffset? StateChangedAt { get; set; }
    public decimal CostToday { get; set; }

    /// <summary>
    /// When set, this is a temporary externalist: the agent contributes capacity and appears in the
    /// office only until this instant. The row is retained because its runs are history; every
    /// capacity, claim and display read filters expired temporary agents.
    /// </summary>
    public DateTimeOffset? TemporaryUntil { get; set; }

    /// <summary>
    /// The temporary boost that created this externalist. Null on the permanent roster; a non-null
    /// value keeps the agent out of the hiring projection, the permanent cost baseline and every
    /// permanent-roster count. The boost row is retained as audit history.
    /// </summary>
    public Guid? TemporaryBoostId { get; set; }
    public TemporaryBoost? TemporaryBoost { get; set; }

    public List<Run> Runs { get; set; } = [];
}

public sealed class TaskItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;
    public Guid? RoleId { get; set; }
    public Role? Role { get; set; }

    /// <summary>
    /// Normal delivery work or a Design Studio study. The default keeps every existing task an
    /// implementation task, so the queue behaves exactly as before.
    /// </summary>
    public TaskKind Kind { get; set; } = TaskKind.Implementation;

    /// <summary>
    /// On an implementation task created by an approved design, the study that produced it. Null
    /// for every normal task and for the design task itself.
    /// </summary>
    public Guid? SourceDesignStudyId { get; set; }
    public DesignStudy? SourceDesignStudy { get; set; }

    /// <summary>
    /// The branch the run worktree starts from. Null keeps the project default branch, which is
    /// today's behaviour; an approved design sets it to the retained design branch.
    /// </summary>
    public string? BaseBranch { get; set; }

    /// <summary>The commit the design branch was frozen at when the variant was approved.</summary>
    public string? BaseCommit { get; set; }

    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string AcceptanceCriteria { get; set; } = string.Empty;
    public WorkItemStatus Status { get; set; } = WorkItemStatus.Backlog;
    public int Priority { get; set; } = 3;

    /// <summary>
    /// Monotonic claim sequence and the run's <see cref="Run.Attempt"/>. It grows with every claim
    /// (including an infrastructure retry) so the run history and the lease guard stay unique.
    /// User-visible agent attempts are counted by <see cref="AgentAttempts"/>.
    /// </summary>
    public int Attempts { get; set; }

    /// <summary>
    /// Normal agent attempts. A claim increments it, and a requeue after an infrastructure failure
    /// gives the attempt back, so a worker/OpenCode outage does not spend the task's agent budget.
    /// </summary>
    public int AgentAttempts { get; set; }

    /// <summary>
    /// Consecutive infrastructure failures (worker, OpenCode, command lane or run/review timeout).
    /// The supervisor blocks the task only after <c>Supervisor:MaxInfrastructureFailures</c>, with
    /// a separate budget from <see cref="AgentAttempts"/>.
    /// </summary>
    public int InfrastructureAttempts { get; set; }

    public int MaxAttempts { get; set; } = 3;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset AvailableAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? LeaseOwner { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }

    /// <summary>
    /// The agent the queue reserved for this attempt. The claim chooses an idle agent of the
    /// task's role and reserves it here atomically; the executor runs as exactly that agent, so
    /// two tasks of one role use distinct agents until every roster agent is busy. It is cleared
    /// when the task leaves the claim (requeue, release or block).
    /// </summary>
    public Guid? ClaimedAgentId { get; set; }

    public TaskStopReason? StopReason { get; set; }
    public string? StopDetail { get; set; }

    /// <summary>
    /// Optional human guidance attached to the retry that made this task claimable again. It is
    /// injected into the next run prompt as advice only; it never replaces the task or its
    /// acceptance criteria and cannot bypass verify, review, budget or safety rules.
    /// </summary>
    public string? RetryGuidance { get; set; }

    /// <summary>The actor that supplied <see cref="RetryGuidance"/>; the retry surface writes a human.</summary>
    public string? RetryGuidanceActor { get; set; }

    /// <summary>When the current guidance note was recorded.</summary>
    public DateTimeOffset? RetryGuidanceUpdatedAt { get; set; }

    /// <summary>
    /// True between a retry that carried a note and the next claim that renders it into the run
    /// prompt. The board shows this as the note's pending state; the executor clears it after the
    /// prompt is persisted, so the note is applied exactly once.
    /// </summary>
    public bool RetryGuidancePending { get; set; }

    /// <summary>When the pending guidance was rendered into a run prompt; null while pending.</summary>
    public DateTimeOffset? RetryGuidanceAppliedAt { get; set; }

    /// <summary>
    /// The durable review-decision claim currently applying to this task. A decision must acquire
    /// the claim before it merges or transitions the task, so a concurrent reject or request
    /// changes cannot win the status CAS while a merge is in flight. The claim is cleared on every
    /// terminal decision path; an expired claim is reclaimable after a crash.
    /// </summary>
    public Guid? DecisionClaimToken { get; set; }

    /// <summary>When <see cref="DecisionClaimToken"/> stops blocking another decision. Null means no claim.</summary>
    public DateTimeOffset? DecisionClaimUntil { get; set; }

    /// <summary>
    /// Optional hard budget in USD for this task. Null disables the per-task cap; zero allows no
    /// spend and blocks the task immediately. A negative value is rejected at creation and treated
    /// as an invalid, exhausted budget if it reaches evaluation. Spend is the persisted cost of the
    /// task's terminal runs, and a run that crosses the cap mid-flight is interrupted.
    /// </summary>
    public decimal? BudgetUsd { get; set; }

    /// <summary>The goal task that delegated this task, when it came from an orchestrator plan.</summary>
    public Guid? ParentTaskId { get; set; }
    public TaskItem? ParentTask { get; set; }

    /// <summary>
    /// Tasks that must be <see cref="WorkItemStatus.Done"/> before this task may be claimed.
    /// Stored as a jsonb array of task ids; an empty list means the task has no dependencies.
    /// A dependency that does not exist is treated like an unfinished one, so a dangling id can
    /// never make a task claimable.
    /// </summary>
    public List<Guid> DependsOnTaskIds { get; set; } = [];

    /// <summary>
    /// Optional work-scope key. Ready tasks that share a scope are claimed strictly oldest-first
    /// and never concurrently: a task is not claimable while an earlier task in the same scope is
    /// <see cref="WorkItemStatus.Ready"/>, <see cref="WorkItemStatus.Running"/> or
    /// <see cref="WorkItemStatus.Review"/>. <see cref="WorkItemStatus.Done"/>,
    /// <see cref="WorkItemStatus.Blocked"/> and <see cref="WorkItemStatus.Cancelled"/> release the
    /// next task. A null scope means the task is independent of every scope.
    /// </summary>
    public string? WorkScope { get; set; }

    /// <summary>
    /// The account that owns this task. It is backfilled together with its project to the
    /// bootstrap admin; a task submitted by a project member records that member here as well.
    /// </summary>
    public Guid? OwnerAccountId { get; set; }
    public Account? OwnerAccount { get; set; }

    /// <summary>
    /// The human account that created this task, when it came from a board submission or the
    /// chat intake. Null for supervisor/orchestrator-created work. This is the audit trail that
    /// survives a later ownership change; the project is always the task's <see cref="ProjectId"/>.
    /// </summary>
    public Guid? CreatedByAccountId { get; set; }
    public Account? CreatedByAccount { get; set; }

    /// <summary>
    /// The autonomy session that created this task, when it came from an autonomy proposal. The
    /// task's <see cref="WorkScope"/> should be <see cref="AutonomyWorkScope.ForSession"/> so the
    /// session's tasks are serialized oldest-first without blocking unrelated work.
    /// </summary>
    public Guid? AutonomySessionId { get; set; }
    public AutonomySession? AutonomySession { get; set; }

    /// <summary>The autonomy proposal that created this task, when it came from one.</summary>
    public Guid? AutonomyProposalId { get; set; }
    public AutonomyProposal? AutonomyProposal { get; set; }

    /// <summary>The study this task is the design task of; null for implementation tasks.</summary>
    public DesignStudy? DesignStudy { get; set; }

    /// <summary>The report owned by an <see cref="TaskKind.Audit"/> task; null for every other kind.</summary>
    public ProjectAudit? AuditReport { get; set; }

    public List<Run> Runs { get; set; } = [];
}

/// <summary>
/// Durable audit of one human retry decision and the guidance state before and after it. It exists
/// independently of the run timeline because a blocked task can be retried before it has any run;
/// the <c>task.retried</c> run event remains the per-run view, and this row keeps the old and new
/// note plus both actors even when there is no run to attach the event to.
/// </summary>
public sealed class RetryGuidanceAudit
{
    /// <summary>Time-ordered UUIDv7 so audit rows sort with their creation time.</summary>
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid TaskId { get; set; }
    public TaskItem Task { get; set; } = null!;

    /// <summary>The latest run at retry time, when one exists; null for a task blocked before any run.</summary>
    public Guid? RunId { get; set; }
    public Run? Run { get; set; }

    /// <summary>The actor that performed the retry.</summary>
    public string Actor { get; set; } = string.Empty;

    public string? PreviousGuidance { get; set; }
    public string? PreviousGuidanceActor { get; set; }
    public DateTimeOffset? PreviousGuidanceUpdatedAt { get; set; }
    public bool PreviousGuidancePending { get; set; }
    public DateTimeOffset? PreviousGuidanceAppliedAt { get; set; }

    /// <summary>The guidance state after the retry; equal to the previous note when no note was supplied.</summary>
    public string? Guidance { get; set; }
    public string? GuidanceActor { get; set; }
    public DateTimeOffset? GuidanceUpdatedAt { get; set; }
    public bool GuidancePending { get; set; }
    public DateTimeOffset? GuidanceAppliedAt { get; set; }

    /// <summary>True when this retry replaced an existing note with a new one.</summary>
    public bool GuidanceReplaced { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class Run
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TaskId { get; set; }
    public TaskItem Task { get; set; } = null!;
    public Guid AgentInstanceId { get; set; }
    public AgentInstance Agent { get; set; } = null!;
    public string? OpenCodeSessionId { get; set; }
    public RunStatus Status { get; set; } = RunStatus.Starting;
    public int Attempt { get; set; } = 1;
    public string? WorktreePath { get; set; }
    public string? BranchName { get; set; }

    /// <summary>The worker whose OpenCode runs this session; null means the server-local OpenCode.</summary>
    public Guid? WorkerId { get; set; }
    public WorkerNode? Worker { get; set; }

    public string? CommitSha { get; set; }
    public string? PromptText { get; set; }
    public string? UsageJson { get; set; }
    public string? DiffStat { get; set; }
    public string? VerifyCommand { get; set; }
    public int? VerifyExitCode { get; set; }
    public string? VerifyStdout { get; set; }
    public string? VerifyStderr { get; set; }
    public int? VerifyDurationMs { get; set; }
    public string? FailureReason { get; set; }
    public string? Feedback { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAt { get; set; }
    public decimal CostUsd { get; set; }

    /// <summary>
    /// Reviewer spend attributed to this run, accumulated from <see cref="ReviewCosts"/>. It is
    /// separate from <see cref="CostUsd"/> so the builder's own spend is never counted twice; the
    /// budget gates sum both columns. The review approval payload keeps the per-session evidence.
    /// </summary>
    public decimal ReviewCostUsd { get; set; }

    public long Tokens { get; set; }
    public string? Summary { get; set; }

    /// <summary>
    /// True when citation recording was active when this run started. New runs always record, even
    /// when no knowledge was injected, so the run detail can distinguish "recorded, none" from a
    /// run that predates citation recording. The database migration backfills existing rows to false.
    /// </summary>
    public bool KnowledgeCitationsRecorded { get; set; } = true;

    public List<RunEvent> Events { get; set; } = [];
    public List<Approval> Approvals { get; set; } = [];
    public List<KnowledgeCitation> KnowledgeCitations { get; set; } = [];
    public List<RunReviewCost> ReviewCosts { get; set; } = [];
}

/// <summary>
/// One reviewer session's durable cost. The unique <c>(RunId, SessionId)</c> key makes a repeated
/// write for the same session idempotent; distinct reviewer attempts accumulate on
/// <see cref="Run.ReviewCostUsd"/>. This is the ledger behind that column, not a second budget input.
/// </summary>
public sealed class RunReviewCost
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RunId { get; set; }
    public Run Run { get; set; } = null!;
    public string SessionId { get; set; } = string.Empty;
    public decimal CostUsd { get; set; }
    public long Tokens { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class RunEvent
{
    /// <summary>Time-ordered UUIDv7 so event ids sort with their creation time.</summary>
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid RunId { get; set; }
    public Run Run { get; set; } = null!;
    public string Type { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// One machine that can execute project work. The token is shown once at creation and stored only
/// as a hash; the worker reports its repositories on every heartbeat. Execution claims are added
/// in the next worker-fabric slice.
/// </summary>
public sealed class WorkerNode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string TokenHash { get; set; } = string.Empty;
    public string? MachineName { get; set; }
    public string? OperatingSystem { get; set; }
    public string? AppVersion { get; set; }

    /// <summary>The git commit the worker binary was built from, reported on each heartbeat.</summary>
    public string? BuildCommit { get; set; }

    /// <summary>
    /// The heartbeat interval the worker actually runs, in seconds, reported on each heartbeat. The
    /// server derives the stale warning window from it so a slower heartbeat is not called stale
    /// between every pair of beats.
    /// </summary>
    public int? HeartbeatSeconds { get; set; }

    public string RepositoriesJson { get; set; } = "[]";
    public string CapabilitiesJson { get; set; } = "[]";
    public string PathMappingsJson { get; set; } = "[]";

    /// <summary>
    /// The worker's reported OpenCode lane width as run + review + live sessions. Zero means the
    /// worker has not reported it; a temporary boost then uses the conservative default.
    /// </summary>
    public int OpenCodeLaneCapacity { get; set; }

    /// <summary>The last hardware profile the worker reported, serialized as JSON. Null until a probe.</summary>
    public string? HardwareProfileJson { get; set; }

    /// <summary>The capacity formula's result for the last reported profile.</summary>
    public int? RecommendedSessionCapacity { get; set; }

    /// <summary>An operator-configured maximum, stored separately so a reload never loses it.</summary>
    public int? SessionCapacityOverride { get; set; }

    /// <summary>The cap the scheduler enforces: the override when set, otherwise the recommendation.</summary>
    public int? EffectiveSessionCapacity { get; set; }

    /// <summary>
    /// The worker's reported full-test-suite lane width. Zero means an older worker that does not
    /// report one; the separate conservative default is then enforced and displayed.
    /// </summary>
    public int? ReportedTestSuiteCapacity { get; set; }

    /// <summary>
    /// An operator-configured maximum for concurrent full test/verify suites. It is separate from
    /// the agent-session cap so lowering suite concurrency never reduces coding parallelism.
    /// </summary>
    public int? TestSuiteCapacityOverride { get; set; }

    /// <summary>
    /// The full-suite cap the verify lane enforces: the operator override when set, otherwise the
    /// worker's report, otherwise the conservative 2-4 range default.
    /// </summary>
    public int? EffectiveTestSuiteCapacity { get; set; }

    /// <summary>When the hardware profile was last refreshed.</summary>
    public DateTimeOffset? HardwareProbedAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? RevokedAt { get; set; }
}

/// <summary>A command queued for one worker; the worker polls, runs it and posts the result.</summary>
public sealed class WorkerCommand
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid WorkerId { get; set; }
    public WorkerNode Worker { get; set; } = null!;
    public string Kind { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = "{}";
    public WorkerCommandStatus Status { get; set; } = WorkerCommandStatus.Pending;
    public string? ResultJson { get; set; }
    public string? Error { get; set; }

    /// <summary>
    /// Set when platform maintenance failed the command without a worker result. Null for a command
    /// the worker itself completed or failed.
    /// </summary>
    public WorkerCommandFailureReason? FailureReason { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Absolute deadline for the command to be claimed and executed. The enqueueing waiter and the
    /// worker claim share it, so a command left behind by a crashed server cannot run after its
    /// caller is gone. Null is a legacy row enqueued before the deadline was persisted; such a row
    /// stays claimable and is covered by the heartbeat and lease sweep instead.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
}

public sealed class Approval
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RunId { get; set; }
    public Run Run { get; set; } = null!;
    public string Kind { get; set; } = "permission";
    public string PayloadJson { get; set; } = "{}";
    public ApprovalStatus Status { get; set; } = ApprovalStatus.Pending;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DecidedAt { get; set; }
}
