# Persisted schema review

Review-only audit of the AgentAtrium database schema against `docs/SPEC.md` (data model, queue and
budget rules) and `docs/ARCHITECTURE.md`. No entity, `DbContext`, migration or seed file was changed;
the only artefact of this task is this document.

- Worktree: `D:\dev\agentatrium\.atrium\worktrees\01a24abdf6e47c9e8b486668aede5076`
- Base: `dev` at `7790f1a`
- Date: 2026-12-07
- Verdict: see the final section.

## 1. Scope and method

Read in full:

- `src/AgentAtrium.Core/Domain/Entities.cs` and `AgentAvatars.cs`
- `src/AgentAtrium.Infrastructure/Data/AtriumDbContext.cs`
- every migration in `src/AgentAtrium.Infrastructure/Data/Migrations/`, with emphasis on
  `20261201133909_M2QueueAndRuns.cs` (raw-SQL indexes and legacy repair),
  `20261202114527_M3ReviewAutonomy.cs`, `20261203145324_AddTaskDependenciesAndWorkScope.cs`
  and `20261204180056_AddProjectArchivedAt.cs`
- `AtriumDbContextModelSnapshot.cs`
- the consumers that define what the schema must support: `DapperTaskQueue.cs`, `RunExecutor.cs`,
  `RunLifecycle.cs`, `SupervisorLoop.cs`, `ReviewGate.cs`, `DashboardService.cs`,
  `RunQueryService.cs`, `ProjectLifecycleService.cs`, `ProjectSettingsService.cs`

Spec references use the numbering in the current `docs/SPEC.md`: **§10 is the data model**
(`SPEC.md:306-397`), **§12 is safety and budgets** (`SPEC.md:452-460`). The task brief referred to
"§11 data model"; that section is now UI (`SPEC.md:399`), so every finding below cites the real
section and line range.

Verification performed:

- `dotnet build AgentAtrium.slnx` — passed (0 errors, 4 pre-existing EF1002 warnings in tests).
- `dotnet test AgentAtrium.slnx` — result recorded in §8.
- One disposable probe of PostgreSQL referential-action ordering in a throwaway database
  (`cascade_probe`, dropped afterwards) to confirm finding F1. The probe mirrored the FK graph in
  migration creation order; it did not touch the repository or the application database.

No schema change is proposed as part of this review. Remediations in §7 are follow-ups only.

## 2. Table and column inventory

The persisted schema contains the tables inventoried below. Migration
`20261207120000_RosterCapacityAndAgentLook` (after the original review base and after the task
budget and maintenance-drain migrations) drops the `SupervisorSettings` singleton and adds
`Agents.Avatar` and `TaskItems.ClaimedAgentId`; the
autonomy and maintenance-drain tables added since the review base are not part of this inventory.
`NOT NULL` / `NULL` and defaults are the physical values from the migrations; "app:" marks a default that exists
only in the entity initialiser (no database `DEFAULT`), "db-only:" marks a database default that the
EF model does not declare (finding F11).

| Table | Column | Type | Null | Default | Notes |
|---|---|---|---|---|---|
| **Projects** | Id | uuid | NOT NULL | — | PK (`DbContext:29`); app-generated GUID |
| | Name | varchar(160) | NOT NULL | — | unique (`DbContext:40`) |
| | RepoPath | varchar(1024) | NOT NULL | — | `DbContext:31` |
| | DefaultBranch | varchar(120) | NOT NULL | — | `DbContext:32` |
| | SetupCommand | varchar(2048) | NULL | — | `DbContext:33` |
| | VerifyCommand | varchar(2048) | NULL | — | `DbContext:34`; required by M2 executor |
| | WorktreeRoot | varchar(1024) | NULL | — | `DbContext:35` |
| | DefaultWorkerId | uuid | NULL | — | FK → Workers, SetNull (`DbContext:43-46`) |
| | BudgetUsd | numeric(18,2) | NOT NULL | — (app: 25) | `DbContext:36`, `Entities.cs:29`; no DB default (F11) |
| | DailyBudgetUsd | numeric(18,2) | NULL | — | `DbContext:37`; null disables the daily gate |
| | ReviewMode | varchar(32) | NOT NULL | db-only: 'Human' | `DbContext:38`, `M3ReviewAutonomy.cs:13-19` |
| | ReviewerRoleName | varchar(120) | NOT NULL | db-only: 'Reviewer' | `DbContext:39`, `M3ProjectSettings.cs:13-19`; **not** an FK (F9) |
| | CreatedAt | timestamptz | NOT NULL | — | `Initial.cs:25`; absent from SPEC §10 key-field list, app sets it |
| | ArchivedAt | timestamptz | NULL | — | `AddProjectArchivedAt.cs:14-18`; null = active |
| **Roles** | Id | uuid | NOT NULL | — | PK |
| | Name | varchar(120) | NOT NULL | — | unique (`DbContext:63`) |
| | AgentName | varchar(120) | NOT NULL | — | `DbContext:59` |
| | Model | varchar(200) | NULL | — | `DbContext:60` |
| | SystemPrompt | text | NOT NULL | — | `DbContext:61` |
| | PermissionsJson | jsonb | NOT NULL | — (app: `{}`) | `DbContext:62`; no DB default |
| **Agents** | Id | uuid | NOT NULL | — | PK |
| | ProjectId | uuid | NOT NULL | — | FK → Projects, Cascade (`DbContext:80-83`) |
| | RoleId | uuid | NOT NULL | — | FK → Roles, Restrict (`DbContext:85-88`) |
| | WorkerId | uuid | NULL | — | FK → Workers, SetNull (`DbContext:90-93`) |
| | Model | varchar(200) | NULL | — | `M3ProjectSettings.cs:21-26`; per-agent override |
| | DisplayName | varchar(120) | NOT NULL | — | `DbContext:69` |
| | Initials | varchar(8) | NOT NULL | — | `DbContext:70` |
| | Color | varchar(16) | NOT NULL | — | `DbContext:71` |
| | Avatar | varchar(32) | NOT NULL | EF: 'sprout' | `RosterCapacityAndAgentLook.cs:23-29`, `DbContext:77`; pixel look id, unknown resolves to the default (`AgentAvatars.cs`) |
| | DeskIndex | int | NOT NULL | — | unique with ProjectId (`DbContext:76`) |
| | State | varchar(32) | NOT NULL | — (app: Idle) | `DbContext:73`; no DB default, no CHECK (F8) |
| | CurrentTask | varchar(500) | NULL | — | `DbContext:74` |
| | StateChangedAt | timestamptz | NULL | — | `Initial.cs:61` |
| | CostToday | numeric(18,4) | NOT NULL | — | `DbContext:75`; display cache (§6) |
| **TaskItems** | Id | uuid | NOT NULL | — | PK |
| | ProjectId | uuid | NOT NULL | — | FK → Projects, Cascade (`DbContext:127-130`) |
| | RoleId | uuid | NULL | — | FK → Roles, SetNull (`DbContext:138-141`) |
| | Title | varchar(300) | NOT NULL | — | `DbContext:99` |
| | Description | text | NOT NULL | — | `DbContext:100` |
| | AcceptanceCriteria | text | NOT NULL | — | `DbContext:101` |
| | Status | varchar(32) | NOT NULL | — (app: Backlog) | `DbContext:102`; no DB default, no CHECK (F8) |
| | Priority | int | NOT NULL | DB: 3 | `DbContext:103`, `Initial.cs:92` |
| | Attempts | int | NOT NULL | — | monotonic claim sequence (`Entities.cs:152`) |
| | AgentAttempts | int | NOT NULL | db-only: 0 | `InfrastructureAttemptBudget.cs:13-18`; absent from SPEC §10 table (F7) |
| | InfrastructureAttempts | int | NOT NULL | db-only: 0 | `InfrastructureAttemptBudget.cs:20-25`; absent from SPEC §10 (F7) |
| | MaxAttempts | int | NOT NULL | — (app: 3) | `Entities.cs:167`; no DB default (F11) |
| | CreatedAt | timestamptz | NOT NULL | — | `Initial.cs:95` |
| | AvailableAt | timestamptz | NOT NULL | DB: now() | `DbContext:104`, `M2QueueAndRuns.cs:14-19` |
| | StartedAt | timestamptz | NULL | — | `Initial.cs:96` |
| | CompletedAt | timestamptz | NULL | — | `Initial.cs:97` |
| | LeaseOwner | varchar(200) | NULL | — | `M2QueueAndRuns.cs:21-26` |
| | LeaseUntil | timestamptz | NULL | — | `M2QueueAndRuns.cs:28-32` |
| | ClaimedAgentId | uuid | NULL | — | `RosterCapacityAndAgentLook.cs:17-21`; reserved agent (`DbContext:112,116`), cleared when the task leaves the claim |
| | StopReason | varchar(64) | NULL | — | `M2QueueAndRuns.cs:40-45` |
| | StopDetail | text | NULL | — | `M2QueueAndRuns.cs:34-38`; uncapped, unlike ProjectLoops (F13) |
| | ParentTaskId | uuid | NULL | — | `M5TaskDelegation.cs:14-31`, self-FK SetNull |
| | DependsOnTaskIds | jsonb | NOT NULL | DB: '[]'::jsonb | `DbContext:119-123`, `AddTaskDependenciesAndWorkScope.cs:15-20` |
| | WorkScope | varchar(120) | NULL | — | `DbContext:107`, `AddTaskDependenciesAndWorkScope.cs:22-27`; no index (F2) |
| **Runs** | Id | uuid | NOT NULL | — | PK |
| | TaskId | uuid | NOT NULL | — | FK → TaskItems, Cascade (`DbContext:210-213`) |
| | AgentInstanceId | uuid | NOT NULL | — | FK → Agents, Restrict (`DbContext:215-218`) |
| | WorkerId | uuid | NULL | — | FK → Workers, SetNull (`DbContext:220-223`, `M4WorkerBridge.cs:102-108`) |
| | OpenCodeSessionId | varchar(200) | NULL | — | `DbContext:194`; indexed, not unique |
| | Status | varchar(32) | NOT NULL | — (app: Starting) | `DbContext:195`; no DB default, no CHECK (F8) |
| | Attempt | int | NOT NULL | DB: 1 | `DbContext:196`, `M2QueueAndRuns.cs:47-52`; unique per task |
| | WorktreePath | varchar(1024) | NULL | — | `M2QueueAndRuns.cs:131-136` |
| | BranchName | varchar(255) | NULL | — | `M2QueueAndRuns.cs:54-59` |
| | CommitSha | varchar(64) | NULL | — | `M2QueueAndRuns.cs:61-66` |
| | PromptText | text | NULL | — | `M2QueueAndRuns.cs:88-92` |
| | UsageJson | jsonb | NULL | — | `M2QueueAndRuns.cs:94-98` |
| | DiffStat | varchar(4000) | NULL | — | `M2QueueAndRuns.cs:68-73` |
| | VerifyCommand | varchar(2048) | NULL | — | `M2QueueAndRuns.cs:100-105` |
| | VerifyExitCode | int | NULL | — | `M2QueueAndRuns.cs:113-117` |
| | VerifyStdout | text | NULL | — | `M2QueueAndRuns.cs:125-129` |
| | VerifyStderr | text | NULL | — | `M2QueueAndRuns.cs:119-123` |
| | VerifyDurationMs | int | NULL | — | `M2QueueAndRuns.cs:107-111` |
| | FailureReason | varchar(120) | NULL | — | `M2QueueAndRuns.cs:75-80` |
| | Feedback | text | NULL | — | `M2QueueAndRuns.cs:82-86` |
| | StartedAt | timestamptz | NOT NULL | — | `Initial.cs:125` |
| | EndedAt | timestamptz | NULL | — | `Initial.cs:126` |
| | CostUsd | numeric(18,4) | NOT NULL | — | `DbContext:204`, `Initial.cs:127` (§6) |
| | Tokens | bigint | NOT NULL | — | `Initial.cs:128` |
| | Summary | text | NULL | — | `Initial.cs:129` |
| **RunEvents** | Id | uuid | NOT NULL | — | PK; UUIDv7 from the entity (`Entities.cs:242`) |
| | RunId | uuid | NOT NULL | — | FK → Runs, Cascade (`DbContext:233-236`) |
| | Type | varchar(120) | NOT NULL | — | `DbContext:229` |
| | PayloadJson | jsonb | NOT NULL | — (app: `{}`) | `DbContext:230` |
| | CreatedAt | timestamptz | NOT NULL | — | `Initial.cs:179` |
| **Approvals** | Id | uuid | NOT NULL | — | PK |
| | RunId | uuid | NOT NULL | — | FK → Runs, Cascade (`DbContext:247-250`) |
| | Kind | varchar(80) | NOT NULL | — (app: permission) | `DbContext:242`, `Entities.cs:293`; `review` / `review.decision` reuse the row (§2.1) |
| | PayloadJson | jsonb | NOT NULL | — (app: `{}`) | `DbContext:243`; holds the whole review verdict (F3) |
| | Status | varchar(32) | NOT NULL | — (app: Pending) | `DbContext:244`; no CHECK (F8) |
| | CreatedAt | timestamptz | NOT NULL | — | `Initial.cs:157` |
| | DecidedAt | timestamptz | NULL | — | `Initial.cs:158` |
| **ProjectLoops** | Id | uuid | NOT NULL | — | PK (`M2QueueAndRuns.cs:157`) |
| | ProjectId | uuid | NOT NULL | — | FK → Projects, Cascade; unique (`DbContext:183-188`) |
| | Status | varchar(32) | NOT NULL | — (app: Stopped) | `DbContext:178`; no DB default |
| | StopReason | varchar(64) | NULL | — | `DbContext:179` |
| | StopDetail | varchar(1000) | NULL | — | `DbContext:180` |
| | StartedAt | timestamptz | NULL | — | `M2QueueAndRuns.cs:162` |
| | DeadlineAt | timestamptz | NULL | — | `M2QueueAndRuns.cs:163` |
| | UpdatedAt | timestamptz | NOT NULL | — | `DbContext:181` |
| | UpdatedBy | varchar(32) | NOT NULL | — | `DbContext:182` |
| | LastHeartbeatAt | timestamptz | NULL | — | `M2QueueAndRuns.cs:166` |
| **Workers** | Id | uuid | NOT NULL | — | PK |
| | Name | varchar(120) | NOT NULL | — | unique (`DbContext:155`) |
| | TokenHash | varchar(64) | NOT NULL | — | unique (`DbContext:156`); SHA-256 hex |
| | MachineName | varchar(200) | NULL | — | `M4WorkerRegistry.cs:21` |
| | OperatingSystem | varchar(100) | NULL | — | `M4WorkerRegistry.cs:22` |
| | AppVersion | varchar(40) | NULL | — | `M4WorkerRegistry.cs:23` |
| | RepositoriesJson | jsonb | NOT NULL | — (app: `[]`) | `DbContext:152`; no DB default |
| | CapabilitiesJson | jsonb | NOT NULL | — (app: `[]`) | `DbContext:153`; no DB default |
| | PathMappingsJson | jsonb | NOT NULL | db-only: '[]' | `M4WorkerBridge.cs:14-19`; inconsistent with the other two (F11) |
| | LastSeenAt | timestamptz | NULL | — | `M4WorkerRegistry.cs:26`; 180 s online window |
| | CreatedAt | timestamptz | NOT NULL | — | `M4WorkerRegistry.cs:27` |
| | RevokedAt | timestamptz | NULL | — | `M4WorkerRegistry.cs:28`; soft-revocation exists (F12) |
| **WorkerCommands** | Id | uuid | NOT NULL | — | PK; UUIDv7 (`Entities.cs:274`) |
| | WorkerId | uuid | NOT NULL | — | FK → Workers, Cascade (`DbContext:169-172`) |
| | Kind | varchar(80) | NOT NULL | — | `DbContext:162` |
| | PayloadJson | jsonb | NOT NULL | — (app: `{}`) | `DbContext:163` |
| | Status | varchar(32) | NOT NULL | — (app: Pending) | `DbContext:164`; no CHECK (F8) |
| | ResultJson | jsonb | NULL | — | `DbContext:165` |
| | Error | varchar(4000) | NULL | — | `DbContext:166` |
| | CreatedAt | timestamptz | NOT NULL | — | `M4WorkerBridge.cs:50` |
| | StartedAt | timestamptz | NULL | — | `M4WorkerBridge.cs:51` |
| | CompletedAt | timestamptz | NULL | — | `M4WorkerBridge.cs:52` |
| | LeaseUntil | timestamptz | NULL | — | `M4WorkerBridge.cs:53` |

Every column named in the SPEC §10 table (`SPEC.md:312-322`) exists with the expected type,
precision, nullability and default. No spec column is renamed or missing.

### 2.1 Spec columns modelled elsewhere

- **Approvals payload reuse.** The reviewer verdict (`Kind = "review"`) and the human/supervisor
  decision (`Kind = "review.decision"`) are rows in `Approvals` whose entire content is
  `PayloadJson` (`SPEC.md:320`). There is no `Reviews` table and no typed verdict column. The
  schema is exactly what the spec says it is; the consequence is finding F3.
- **Roster capacity replaces the settings singleton.** Capacity is the persisted roster: a role
  with N agents allows N concurrent tasks of that role, and each agent runs at most one task. There
  is no `SupervisorSettings` row and no global concurrency column; `Agents.Avatar` persists the
  chosen pixel look and `TaskItems.ClaimedAgentId` records the agent reserved by a claim. The
  `ClaimedAgentId` index (`IX_TaskItems_ClaimedAgentId`) supports the busy-agent predicate.
- **Task graph.** `ParentTaskId` (self-FK) and `DependsOnTaskIds` (jsonb array, no FK by design)
  are in the schema and in the spec prose (`SPEC.md:368-369`) but not in the §10 key-field row.
  A dangling dependency id is intentionally allowed to keep a task unclaimable; there is no FK to
  enforce it.
- **Attempt counters.** `AgentAttempts` and `InfrastructureAttempts` are in the schema
  (`InfrastructureAttemptBudget.cs:13-41`) but not in the SPEC §10 table, and the claim SQL in
  `SPEC.md:338` still tests `"Attempts" < "MaxAttempts"` while the implementation tests
  `"AgentAttempts" < "MaxAttempts"` (`DapperTaskQueue.cs:61`). The schema supports both; the spec
  text is stale (F7).

## 3. Indexes and their consumers

Twenty EF-model indexes (the snapshot's 20 `HasIndex` entries) plus five raw-SQL indexes from
`M2QueueAndRuns.cs:271-294`.

| Index | Definition | Evidence | Consumer / invariant | Verdict |
|---|---|---|---|---|
| `IX_Projects_Name` | unique (Name) | `DbContext:40`, `Initial.cs:208-212` | project identity; delete confirmation matches the name (`ProjectLifecycleService.cs:365`) | serves |
| `IX_Projects_DefaultWorkerId` | (DefaultWorkerId) | `DbContext:41`, `M4WorkerBridge.cs:71-74` | worker resolution and SetNull maintenance | serves |
| `ix_projects_archived_at` | partial (ArchivedAt) WHERE ArchivedAt IS NULL | `DbContext:50-52`, `AddProjectArchivedAt.cs:20-24` | active-project directory / default selector (`DashboardService.cs:61-63`); claim re-checks the row by PK | serves (low selectivity, partial keeps it small) |
| `IX_Roles_Name` | unique (Name) | `DbContext:63` | global role library identity | serves |
| `IX_Agents_ProjectId_DeskIndex` | unique (ProjectId, DeskIndex) | `DbContext:76`, `Initial.cs:192-196` | office desk invariant and roster ordering (`DashboardService.cs:80-83`) | serves |
| `IX_Agents_RoleId` | (RoleId) | `DbContext:77`, `Initial.cs:198-201` | role → agents and the Role Restrict check | serves |
| `IX_Agents_WorkerId` | (WorkerId) | `DbContext:78`, `M4WorkerBridge.cs:76-79` | worker roster and SetNull maintenance | serves |
| `IX_TaskItems_ProjectId_Status_Priority` | (ProjectId, Status, Priority) | `DbContext:125`, `Initial.cs:240-243` | board load by project and status/priority filters; also the earlier-same-scope subquery can use the ProjectId+Status prefix | serves, but no WorkScope key (F2) |
| `IX_TaskItems_ParentTaskId` | (ParentTaskId) | `DbContext:136`, `M5TaskDelegation.cs:20-23` | goal children / child progress (`DashboardService.cs:142-145`) | serves |
| `IX_TaskItems_RoleId` | (RoleId) | `Initial.cs:245-248` (FK convention) | Role SetNull maintenance; task → role read | serves |
| `IX_Runs_TaskId_StartedAt` | (TaskId, StartedAt) | `DbContext:206`, `Initial.cs:235-238` | newest run per task and per-task history (`DashboardService.cs:105-108`, `DapperTaskQueue.cs:221-227`) | serves |
| `IX_Runs_OpenCodeSessionId` | (OpenCodeSessionId) | `DbContext:207`, `Initial.cs:230-233` | session lookup for worker routing, interrupt and delete cleanup | serves (non-unique; a session can be recorded on retries) |
| `IX_Runs_WorkerId` | (WorkerId) | `DbContext:208`, `M4WorkerBridge.cs:66-69` | worker run listing and SetNull maintenance | serves |
| `IX_Runs_AgentInstanceId` | (AgentInstanceId) | `Initial.cs:225-228` (FK convention) | agent run history and the Restrict check | serves |
| `IX_RunEvents_RunId_CreatedAt` | (RunId, CreatedAt) | `DbContext:231`, `Initial.cs:220-223` | run timeline ordered by `CreatedAt` (`RunQueryService.cs:184`) | serves; `Id` tiebreak sorts in memory (nit) |
| `IX_Approvals_RunId_Status` | (RunId, Status) | `DbContext:245`, `Initial.cs:203-206` | pending approval lookup, recovery expiry, review/decision read by RunId (`DashboardService.cs:123-134`) | serves |
| `IX_Workers_Name` | unique (Name) | `DbContext:155`, `M4WorkerRegistry.cs:35-39` | worker identity | serves |
| `IX_Workers_TokenHash` | unique (TokenHash) | `DbContext:156`, `M4WorkerRegistry.cs:41-45` | authentication on every worker heartbeat | serves (hot, correct leading equality) |
| `IX_WorkerCommands_WorkerId_Status_CreatedAt` | (WorkerId, Status, CreatedAt) | `DbContext:167`, `M4WorkerBridge.cs:81-84` | worker polls its pending commands in creation order | serves |
| `IX_ProjectLoops_ProjectId` | unique (ProjectId) | `DbContext:183`, `M2QueueAndRuns.cs:179-183` | exactly one loop per project; GetOrCreate and selector join | serves |
| `ix_tasks_claim` | (ProjectId, Priority, CreatedAt, AvailableAt) WHERE Status = 'Ready' | `M2QueueAndRuns.cs:271-274` | claim / count / next-ready (`DapperTaskQueue.cs:90-115,192-207`, `SPEC.md:364`) | serves; `Id` tiebreak and WorkScope filter unsupported (F2, F6) |
| `ix_tasks_lease` | (LeaseUntil) WHERE LeaseUntil IS NOT NULL | `M2QueueAndRuns.cs:276-279` | expired-lease scan (`DapperTaskQueue.cs:209-218`, `SPEC.md:381`) | serves; no ProjectId (F5) |
| `ux_runs_active_task` | unique (TaskId) WHERE Status IN ('Starting','Running','WaitingForApproval') | `M2QueueAndRuns.cs:281-284` | at most one active run per task; executor maps the violation to `ActiveRunExists` (`RunExecutor.cs:104`) | serves (core invariant) |
| `ux_runs_task_attempt` | unique (TaskId, Attempt) | `M2QueueAndRuns.cs:286-289` | attempt numbering invariant; every retry gets a new number | serves (core invariant) |
| `ix_runs_active` | (Status, StartedAt) WHERE Status IN (active) | `M2QueueAndRuns.cs:291-294` | advertised as the active-run lookup (`ARCHITECTURE.md:118`) | **no defensible consumer** (F4) |

Notes on partial uniqueness:

- `ux_runs_active_task` is the only thing that makes "one live run per task" true. Its predicate
  must stay in sync with `RunStatus`; it is duplicated in the migration, `DapperTaskQueue`,
  `RunLifecycle` and tests, and there is no CHECK constraint on `Runs.Status` (F8).
- `ux_runs_task_attempt` is deliberately unconditional, including terminal rows, so history can
  never be renumbered silently.

## 4. Cascade behaviour

Every FK in the model, with the delete action and what it means for run/review history:

| Child → Parent | DeleteBehavior | Evidence | Effect |
|---|---|---|---|
| `AgentInstance.ProjectId → Projects` | Cascade | `DbContext:80-83`, `Initial.cs:67-72` | project delete removes agents |
| `AgentInstance.RoleId → Roles` | Restrict | `DbContext:85-88`, `Initial.cs:73-78` | a role used by an agent cannot be deleted |
| `AgentInstance.WorkerId → Workers` | SetNull | `DbContext:90-93`, `M4WorkerBridge.cs:86-92` | worker delete keeps the agent, clears its override |
| `TaskItem.ProjectId → Projects` | Cascade | `DbContext:127-130`, `Initial.cs:102-107` | project delete removes tasks |
| `TaskItem.ParentTaskId → TaskItems` | SetNull | `DbContext:132-136`, `M5TaskDelegation.cs:25-31` | deleting a goal keeps its steps as top-level tasks |
| `TaskItem.RoleId → Roles` | SetNull | `DbContext:138-141`, `Initial.cs:108-113` | role delete leaves an unassigned task |
| `ProjectLoop.ProjectId → Projects` | Cascade | `DbContext:185-188`, `M2QueueAndRuns.cs:171-176` | exactly one loop row follows the project |
| `Run.TaskId → TaskItems` | Cascade | `DbContext:210-213`, `Initial.cs:140-145` | task/project delete removes its runs |
| `Run.AgentInstanceId → Agents` | **Restrict** | `DbContext:215-218`, `Initial.cs:134-139` | an agent with runs cannot be deleted |
| `Run.WorkerId → Workers` | SetNull | `DbContext:220-223`, `M4WorkerBridge.cs:102-108` | worker delete keeps the run but loses which host ran it (F12) |
| `RunEvent.RunId → Runs` | Cascade | `DbContext:233-236`, `Initial.cs:184-189` | timeline follows its run |
| `Approval.RunId → Runs` | Cascade | `DbContext:247-250`, `Initial.cs:163-168` | reviewer verdict and decision follow their run |
| `WorkerCommand.WorkerId → Workers` | Cascade | `DbContext:169-172`, `M4WorkerBridge.cs:58-63` | worker delete removes its command queue |
| `Project.DefaultWorkerId → Workers` | SetNull | `DbContext:43-46`, `M4WorkerBridge.cs:94-100` | worker delete clears the project default |

Assessment:

- **History is preserved for the supported operations.** An agent with run history cannot be
  deleted (`ProjectSettingsService.cs:244-247` returns a typed refusal; the Restrict is the
  backstop). A worker delete never deletes runs; it clears `Run.WorkerId`, so run evidence survives
  but loses the host identity (F12). Review verdicts and decisions are `Approvals` rows and follow
  the run only when the run itself is removed.
- **Nothing is silently orphaned.** `RunEvent` and `Approval` cannot outlive their `Run`; there is
  no nullable FK that could leave an audit row pointing at nothing.
- **Task-level delete is now explicit and gated.** `TaskDeleteService` permanently deletes one
  task from the administrator-only board flow: it requires the explicit human actor, an
  administrator through `IProjectAccess`, and the exact trimmed case-sensitive task title. It
  refuses active runs, live leases, active review-decision claims, Running/Review tasks, goals
  with children and unsafe task kinds before any change. The row transaction deletes the task's
  dependent rows explicitly (runs, events, approvals, review attempts/costs, retry guidance
  audits, recoveries, remediation chats/messages, owned design/audit rows and task-scoped budget
  reservations), cleans stale task ids from dependency, boost and recovery JSON lists, and only
  after commit removes the recorded worktree, `atrium/<taskId>` branch, evidence and intake
  folders. There is no public API or MCP route for this operation, and the schema still relies on
  the same child-first delete order as the project delete.
- **Project deletion has a referential cycle.** The graph is
  `Projects → Agents → Runs` (Restrict) while `Projects → TaskItems → Runs` (Cascade). PostgreSQL
  does not order cascaded deletes to satisfy that cycle; the probe in §1 reproduced
  `ERROR: update or delete on table "Agents" violates foreign key constraint
  "Runs_AgentInstanceId_fkey" on table "Runs"` for a bare `DELETE FROM "Projects"`. The schema
  alone is therefore not project-deletable (F1).
- **The implied delete order** is the one `ProjectLifecycleService.cs:820-867` already executes:
  expire pending worker commands, then `Approvals` → `RunEvents` → `Runs` → `TaskItems` →
  `Agents` → `ProjectLoops` → `Projects`; restore an archived replacement only after the target
  row is gone. That order deletes every `Run` before its `Agent` (satisfying Restrict), and it
  deletes `TaskItems` in one statement, so the self-referencing `ParentTaskId` SetNull settles
  inside the statement. There is no corresponding schema object (function, view or documented
  contract) that enforces this order.
- **Worker deletion cannot deadlock or fail on FKs.** No table references a worker with Restrict:
  commands cascade, runs/agents/projects are nulled. A worker with historic runs is deletable,
  which is precisely why F12 matters.

## 5. Queue, lease and recovery mapping

The claim predicate is one shared SQL fragment (`DapperTaskQueue.cs:59-88`) used by
`TryClaimAsync`, `CountReadyAsync` and `GetNextReadyAtAsync` (`DapperTaskQueue.cs:90-115,192-207`).
It embeds status, `AgentAttempts < MaxAttempts`, dependency completeness and same-scope ordering,
so the supervisor counts exactly what it can claim (`SPEC.md:370`). The supporting indexes:

- `ix_tasks_claim` matches the outer `ProjectId` equality and the `Priority, CreatedAt` order;
  `AvailableAt` is the last key, which is correct for a range filter after the sort prefix.
- The dependency check is an `EXISTS` over `jsonb_array_elements_text` joined to `TaskItems.Id`
  (PK), so it costs one lookup per dependency and cannot use an index on the array.
- The work-scope check scans the project's active rows by `(ProjectId, Status)` and filters
  `WorkScope` and `CreatedAt`; no index contains `WorkScope` (F2).
- Every post-claim mutation is `Id + LeaseOwner + Attempts + Status` guarded
  (`DapperTaskQueue.cs:117-175`), so a superseded owner changes nothing (`SPEC.md:372-379`).
- Recovery selects `Status = 'Running' AND LeaseOwner IS NOT NULL AND LeaseUntil < now` and orders
  by `LeaseUntil` (`DapperTaskQueue.cs:209-218`); `ix_tasks_lease` serves the range but not the
  project scope (F5).

## 6. Budget fields and the decimal gate

| Field | Type | Evidence | Role |
|---|---|---|---|
| `Project.BudgetUsd` | numeric(18,2), NOT NULL | `DbContext:36`, `Entities.cs:29`, `Initial.cs:24` | project-wide hard limit |
| `Project.DailyBudgetUsd` | numeric(18,2), NULL | `DbContext:37`, `Entities.cs:35`, `M2QueueAndRuns.cs:138-144` | optional daily hard limit |
| `Run.CostUsd` | numeric(18,4), NOT NULL | `DbContext:204`, `Entities.cs:232`, `Initial.cs:127` | per-attempt cost, the budget source |
| `AgentInstance.CostToday` | numeric(18,4), NOT NULL | `DbContext:75`, `Entities.cs:130`, `Initial.cs:62` | display cache, not the source of truth |

**Equality gate.** `LoopBudgetCalculator.Evaluate` stops when
`totalSpentUsd >= projectBudgetUsd` and, when set, `spentTodayUsd >= daily`
(`LoopBudgetCalculator.cs:79-104`). Both operands are `decimal`; `25.0000m >= 25.00m` is true
because decimal equality ignores trailing scale. A spend of exactly the limit stops. Zero is valid:
`0.00` is stored, and `0.0000 >= 0.00` stops immediately with the normal "exhausted" detail. A
negative limit is accepted by the column and treated as an invalid, exhausted stop *before* the
equality test (`LoopBudgetCalculator.cs:70-95`), with an explicit "invalid (negative)" detail. No
CHECK, default or constraint contradicts those rules; SPEC §12 (`SPEC.md:458`) states this is
application-level behaviour, and the schema keeps it so. Adding a non-negative CHECK would be a
behaviour change, not a conformance fix.

**Sub-cent limits.** The limit columns cannot express fractions of a cent. PostgreSQL rounds a
numeric assignment to scale 2 (round half away from zero), so a requested `0.005` limit is stored
as `0.01` and `0.004` as `0.00` (instant stop); `25.005` becomes `25.01`. Costs can express
`0.0001`. A limit of `0.01` is the smallest non-zero budget, and a single run costing `0.0049`
does not stop until the accumulated spend reaches `0.01`.

**Summing 18,4 costs against an 18,2 limit.** The sum is performed by PostgreSQL `SUM(numeric)`
(Npgsql maps it to `decimal`) and compared in .NET. The spend is **not** cast to scale 2, so
sub-cent cost accumulates exactly and is compared at 4-decimal precision against a 2-decimal
limit; the only quantisation is the limit the operator typed. A 25.00 limit therefore stops at a
spend of 25.0000, not at 24.9999 and not at "24.99 rounded". `RunLifecycle` adds the same
18,4 `Run.CostUsd` to the 18,4 `CostToday` in one `UPDATE ... "CostToday" = a."CostToday" + cost`
(`RunLifecycle.cs:1189-1221`), so the cache does not lose cents either.

**Documented gaps (not schema violations, but budget blind spots):**

1. **Reviewer spend is outside the project budget.** The reviewer session's cost and tokens are
   written into `Approvals.PayloadJson` (`ReviewGate.cs:708,712-720`), not into a `Runs` row or a
   `Run.CostUsd`. The gate sums terminal `Runs` only (`SupervisorLoop.cs:374-389`), so reviewer
   spend never counts against `BudgetUsd`/`DailyBudgetUsd`. SPEC §10 documents the payload reuse
   (`SPEC.md:320`) and SPEC §12 defines spend as terminal-run cost, so this is a design boundary,
   not a contradiction — but a project can exceed its stated budget by all review cost (F3).
2. **A recovered run's cost is not added to `CostToday`.** Recovery fails the orphan run and
   resets the agent (`DapperTaskQueue.cs:240-266`) without touching `CostToday`. The run row keeps
   `CostUsd` and the project gate counts it; only the display cache is stale. This is documented
   in `SPEC.md:381` and `ARCHITECTURE.md:112` (F14).
3. `CostToday` is a cache, not a gate input (`ARCHITECTURE.md:67`, `SPEC.md:198`); no schema
   constraint derives it from runs, so a crash can leave it behind without changing a budget
   decision.

## 7. Findings

Severity: **blocker** = must not ship, **major** = correctness or operational risk to schedule,
**minor** = hygiene/scale risk, **nit** = cosmetic.

### F1 — Project deletion is not expressible by the FK graph alone (major)

- Evidence: `AtriumDbContext.cs:80-83` (Project → Agents Cascade), `:127-130` (Project → Tasks
  Cascade), `:210-213` (Run → Task Cascade), `:215-218` (Run → Agent **Restrict**);
  `Initial.cs:67-78,134-145`; only `ProjectLifecycleService.cs:820-867` performs the child-first
  delete.
- Spec: §10 tables (`SPEC.md:312-322`) and the safety/human-gate rules in §12
  (`SPEC.md:452-460`). Archive/restore keeps history; permanent delete is a human action.
- Detail: the FK graph contains the cycle `Projects → Agents → Runs → TaskItems → Projects`. A bare
  `DELETE FROM "Projects"` was reproduced against the exact action set and failed with
  `Runs_AgentInstanceId_fkey` because the agent Restrict is checked while the cascaded run delete
  has not completed. The application is safe only because it deletes `Runs` before `Agents`.
- Remediation: keep Restrict and make the order a first-class invariant: document it next to the
  model, add a database test that deletes a project with runs through the service (not a bare
  cascade), and never introduce an EF `Remove(project)` path. If a self-contained schema delete is
  wanted, change `Run.AgentInstanceId` to `ON DELETE SET NULL` plus a denormalised agent display
  name, or move the cleanup into a `SECURITY DEFINER` function used by the service.

### F2 — The work-scope serialization predicate has no supporting index (major)

- Evidence: `DapperTaskQueue.cs:70-87` (scoped `EXISTS` over `ProjectId`, `WorkScope`,
  `CreatedAt`, `Id`, `Status IN (...)`); `AtriumDbContext.cs:125` and `M2QueueAndRuns.cs:271-274`
  index only `ProjectId/Status/Priority` and the Ready claim rows; no index contains `WorkScope`.
- Spec: §10 work-scope rules (`SPEC.md:369-370`) and the claim predicate (`SPEC.md:345-356`).
- Detail: each scoped claim/count/next-ready scans every `Ready/Running/Review` row of the project
  that shares the scope, not just the earlier ones. Correctness is unaffected, but the core loop's
  cost grows with the active queue.
- Remediation: add a migration with
  `CREATE INDEX ix_tasks_work_scope ON "TaskItems" ("ProjectId", "WorkScope", "CreatedAt", "Id") WHERE "WorkScope" IS NOT NULL;`
  and, if the planner still prefers the status bands, add `"Status"` as a trailing included
  column; measure with `EXPLAIN (ANALYZE, BUFFERS)` on a seeded queue before and after.

### F3 — Reviewer cost is persisted only in the approval payload and is invisible to the budget gate (major)

- Evidence: `ReviewGate.cs:708` (`CostUsd = cost` in `ReviewApprovalPayload`), `:712-720`
  (insert as `Approval`); `SupervisorLoop.cs:374-389` sums `Runs.CostUsd` only;
  `AtriumDbContext.cs:239-251` has no cost column on `Approvals`.
- Spec: §10 approvals payload reuse (`SPEC.md:320`), §12 budget gate (`SPEC.md:458`).
- Detail: review sessions are real spend; a project can consume its whole limit in reviews and
  still look under budget. The payload is also not queryable by verdict or cost, so reporting
  requires deserialising every review row.
- Remediation: record review spend as a durable, queryable value — preferably a `Run`-like review
  record or a `Run.ReviewCostUsd`/`ReviewTokens` column — and include it in the project gate (or
  explicitly exclude documented review spend from the limit). Until then, state the exclusion in
  SPEC §12 so the budget contract is honest.

### F4 — `ix_runs_active` has no consumer that can use it (minor)

- Evidence: `M2QueueAndRuns.cs:291-294`; the only active-run lookups are task-scoped
  (`SupervisorLoop.cs:599-610`, `ProjectLifecycleService.cs:447-457`), served by
  `IX_Runs_TaskId_StartedAt`/`ux_runs_active_task`. The global run list
  (`RunQueryService.cs:29-31`) orders by `StartedAt` with no status predicate, so the partial
  index cannot serve it.
- Spec: §10 index list (`SPEC.md:383-389`) and `ARCHITECTURE.md:118` claim it serves the active-run
  lookup.
- Detail: an index that is never chosen still costs writes and vacuum work. The claim in the
  architecture document is inaccurate for the current queries.
- Remediation: either drop it in a migration and correct `ARCHITECTURE.md`, or add the one query
  it is meant for (a global "all active runs" operator view) and keep the documentation honest.

### F5 — `ix_tasks_lease` is not project-scoped while recovery is per project (minor)

- Evidence: `M2QueueAndRuns.cs:276-279` (single key `LeaseUntil`); recovery filters
  `ProjectId = @projectId` (`DapperTaskQueue.cs:209-218`) and runs for every project.
- Spec: §10 recovery and the lease index (`SPEC.md:381-386`).
- Detail: with many projects, each project's recovery scans the global expired-lease range and
  filters by `ProjectId` from the heap. The number of live leases is small, so this is a scale
  concern, not a correctness one.
- Remediation: replace with a partial index
  `("ProjectId", "LeaseUntil") WHERE "Status" = 'Running' AND "LeaseUntil" IS NOT NULL`; the
  `IS NOT NULL` predicate is already implied by the range.

### F6 — The claim index omits the final `Id` tie-break (minor)

- Evidence: `M2QueueAndRuns.cs:273` and `DapperTaskQueue.cs:104` (`ORDER BY Priority, CreatedAt,
  Id`); the index stops at `AvailableAt`.
- Spec: §10 deterministic ordering (`SPEC.md:357-364`).
- Detail: equal `(Priority, CreatedAt)` rows require a sort (incremental sort at best) and the
  `AvailableAt` filter is the last key. Determinism is preserved; only the plan is slightly worse
  for large equal-priority bands.
- Remediation: `("ProjectId", "Priority", "CreatedAt", "Id")` partial on Ready with `AvailableAt`
  as an included column, if the planner shows the sort is material. Do not reorder `AvailableAt`
  ahead of `CreatedAt`.

### F7 — Attempt-counter spec drift: SPEC §10 still claims `Attempts < MaxAttempts` (minor)

- Evidence: `SPEC.md:315` (the §10 table omits `AgentAttempts`/`InfrastructureAttempts`) and
  `SPEC.md:338` (`"Attempts" < "MaxAttempts"`); implementation `DapperTaskQueue.cs:61`
  (`"AgentAttempts" < "MaxAttempts"`); schema `Entities.cs:152-167`,
  `InfrastructureAttemptBudget.cs:13-41`.
- Spec: §10 data model and claim SQL.
- Detail: the schema is ahead of the spec. A future reader implementing the spec literally would
  spend the agent budget on infrastructure retries, which the product explicitly forbids.
- Remediation: update SPEC §10's table and claim SQL in a documentation change (out of scope for
  this review file). No schema change is needed.

### F8 — Enum status columns have no CHECK constraints, and the partial unique index relies on exact strings (minor)

- Evidence: `AtriumDbContext.cs:102,195,244,164,178` (string conversions), no `CHECK` in any
  migration except `ck_task_items_attempt_counters_non_negative`
  (`InfrastructureAttemptBudget.cs:36-41`); `ux_runs_active_task` predicate
  `M2QueueAndRuns.cs:283`.
- Spec: §10 "Enums are stored as their names" (`SPEC.md:393`).
- Detail: a legacy or hand-written `'running'` (lowercase) escapes the active-run uniqueness and
  the claim predicate; an unknown status also breaks `RunStateMachine`. EF writes are safe; direct
  SQL is not. The same applies to `Approval.Status` and `WorkerCommand.Status`.
- Remediation: add `CHECK` constraints listing the legal names for `Runs.Status`,
  `TaskItems.Status`, `Agents.State`, `Approvals.Status`, `WorkerCommand.Status`,
  `ProjectLoops.Status`, matching the enums, or accept EF-only writes and state that constraint
  in the operator runbook.

### F9 — `Projects.ReviewerRoleName` is a free-text name with no referential integrity (minor)

- Evidence: `Entities.cs:43-44`, `DbContext.cs:39`; the name is resolved against the global role
  library at review time, with a fallback to supervisor options.
- Spec: §10 Projects row (`SPEC.md:312`) specifies `ReviewerRoleName` as a name, so the schema
  matches the spec.
- Detail: renaming or deleting the reviewer role leaves a dangling name; review then falls back or
  errors, and no constraint or validation column records which role was intended.
- Remediation: keep the name for display but add `ReviewerRoleId` (nullable FK, Restrict/SetNull)
  and resolve by id, or validate on save and on role rename. A schema change, not a bug fix.

### F10 — The SupervisorSettings singleton was removed (closed)

- Evidence: `20261207120000_RosterCapacityAndAgentLook.cs:14-15` drops the table; capacity is now
  the persisted agent roster (`Agents`, `TaskItems.ClaimedAgentId`), read at the start of each
  pool pass and before every refill through `ISupervisorCapacity`.
- Spec: §10 no longer names a settings table; `ARCHITECTURE.md` and `SUPERVISOR_LOOP.md` describe
  the roster-derived capacity.
- Detail: the former `Id = 1` singleton and its 1..32 `MaxConcurrentRuns` check are gone, so the
  finding no longer applies. A future keyed settings table would need its own singleton/identity
  constraint.

### F11 — Database defaults are only partly represented in the EF model (minor)

- Evidence: DB defaults exist for `Projects.ReviewMode` ('Human', `M3ReviewAutonomy.cs:13-19`),
  `Projects.ReviewerRoleName` ('Reviewer', `M3ProjectSettings.cs:13-19`),
  `TaskItems.AgentAttempts`/`InfrastructureAttempts` (0,
  `InfrastructureAttemptBudget.cs:13-25`), `Workers.PathMappingsJson` (`M4WorkerBridge.cs:14-19`),
  but the snapshot omits them (`AtriumDbContextModelSnapshot.cs:164-172,445-446,472-473,616-618`).
  Conversely `BudgetUsd` (entity 25) and `MaxAttempts` (entity 3) have no DB default
  (`Initial.cs:24,94`).
- Spec: §10 defaults paragraph (`SPEC.md:393`).
- Detail: the snapshot is not a complete description of the physical schema. A future
  model-first regeneration or a table rebuild can silently drop those server defaults, and a raw
  INSERT behaves differently per table. It is not a correctness bug while EF always writes the
  values.
- Remediation: declare `HasDefaultValue` in the model for every server default the app relies on,
  or remove the untracked server defaults and rely on the entity; make the choice explicit in
  `AtriumDbContext` rather than migration-only.

### F12 — Worker deletion erases run provenance (minor)

- Evidence: `DbContext.cs:220-223` (Run.Worker SetNull), `M4WorkerBridge.cs:102-108`;
  `Workers.RevokedAt` already exists (`Entities.cs:268`) but there is no delete/revoke discipline
  in the schema.
- Spec: §10 Workers and Runs tables (`SPEC.md:316,321`); reviewer/human evidence must stay
  inspectable.
- Detail: after a worker row is deleted, a historical run still exists but no longer says which
  machine executed it. This is audit-evidence loss, not data loss; run cost and status remain.
- Remediation: denormalise the worker name (and maybe machine name) onto `Run` at start, or make
  worker deletion a soft revoke (`RevokedAt`) and forbid hard deletes with runs. The former is a
  schema change, the latter a policy change.

### F13 — `TaskItems.StopDetail` is unbounded while `ProjectLoops.StopDetail` is capped (nit)

- Evidence: `M2QueueAndRuns.cs:34-38` (`text`), `DbContext.cs:180` and `M2QueueAndRuns.cs:161`
  (`varchar(1000)`).
- Spec: §10 lists both fields without a length (`SPEC.md:315,318`).
- Detail: task stop detail can grow without limit (it is written from failure feedback), while the
  loop detail is capped. Inconsistent but harmless at current volume.
- Remediation: choose a cap (for example 4000) for both, or document why task detail is text.

### F14 — Recovered-run cost is not added to `CostToday` (documented gap, note)

- Evidence: `DapperTaskQueue.cs:240-266` (failure/requeue/block, no `CostToday` update);
  `SPEC.md:381`, `ARCHITECTURE.md:112`.
- Spec: §10 recovery.
- Detail: the run row keeps `CostUsd` and the project gate counts it, so the budget stays correct;
  only the agent display cache is stale after a crash. This is already documented as a known gap.
- Remediation: none for the schema. If `CostToday` is ever promoted to a gate input, add the
  recovered cost in the recovery transaction and backfill a test for the crash path.

### F15 — `Approvals` cannot be queried by verdict without parsing jsonb (nit)

- Evidence: `AtriumDbContext.cs:239-251` (only `Kind`, `Status` columns); `DashboardService.cs:123-134`
  loads `PayloadJson` and deserialises in memory.
- Spec: §10 approvals row explicitly reuses the payload (`SPEC.md:320`).
- Detail: the design is intentional and keeps the schema small; it costs payload reads on the
  board and makes "all approved reviews" a client-side filter. No correctness impact.
- Remediation: only if review reporting becomes a hot path; add a generated/derived
  `Verdict` column then. Do not add it just for symmetry.

### F16 — The global run history has no supporting index (minor)

- Evidence: `RunQueryService.cs:29-31` orders every persisted run by `StartedAt DESC, Id DESC`;
  the only time-ordered run index is `ix_runs_active` (`M2QueueAndRuns.cs:291-294`), which is
  partial on three active statuses and therefore unusable for the full history; with a project
  filter the query joins `TaskItems` and still sorts.
- Spec: §10 data model/index list (`SPEC.md:306-397`) and §11 runs history
  (`SPEC.md:437-440`).
- Detail: correct, but a full scan plus sort once the history grows. The table is append-only and
  small in M4, so this is a scheduled improvement, not a defect.
- Remediation: add `CREATE INDEX ix_runs_started_at ON "Runs" ("StartedAt" DESC, "Id" DESC);` or
  keyset-paginate `/runs` and measure before adding it.

## 8. Verification

Commands run in the worktree:

```text
dotnet build AgentAtrium.slnx
  Build succeeded. 0 errors, 4 warnings (pre-existing EF1002 in tests/Database/ProjectLifecycleTests.cs).

dotnet test AgentAtrium.slnx
  Passed. Failed: 0, Passed: 987, Skipped: 0, Total: 987, Duration: 5 m 8 s (AgentAtrium.Tests.dll, net10.0).
```

Database tests use Testcontainers PostgreSQL 17 (`tests/AgentAtrium.Tests/Database/PostgresFixture.cs`);
they need Docker. Docker was available during this review, and the cascade probe in §1 ran against
that PostgreSQL 17 instance in a disposable database. A read-only query against the local
`agentatrium-db` container (`information_schema.columns`) confirmed the 18,2/18,4 precisions and the
exact server defaults listed in F11: `ReviewMode`, `ReviewerRoleName`, `Runs.Attempt`,
`TaskItems.AgentAttempts`, `InfrastructureAttempts`, `AvailableAt`, `DependsOnTaskIds`, `Priority`
and `Workers.PathMappingsJson`.

## 9. Follow-ups (non-blocking, in suggested order)

- F1: keep the child-first delete as the only project-delete path and add a regression test that
  covers a project with runs, approvals and events.
- F2: add the work-scope index and measure the scoped claim plan.
- F3: decide whether reviewer spend counts against the budget; if yes, persist it as a queryable
  value and add it to the gate.
- F4/F5/F16: drop or repurpose `ix_runs_active`; project-scope `ix_tasks_lease`; index the global
  run history if `/runs` becomes slow.
- F7: refresh SPEC §10 (attempt counters and claim SQL) to match the implemented queue.
- F8/F11: add the status CHECKs and model the server defaults in `AtriumDbContext`.
- F12: snapshot the worker name on `Run` or make worker deletion a revoke.
- F13/F15: cap `StopDetail`; revisit a typed verdict column only when reporting needs it.

## 10. Verdict

The schema implements every table and column in SPEC §10, with the documented payload reuse for
reviews and a roster-derived concurrency model (the `SupervisorSettings` singleton is dropped); the
queue, lease, active-run and attempt
indexes exist with the predicates the spec names; the budget columns use the specified
decimal(18,2)/decimal(18,4) split and cannot contradict the equality/zero/negative rules; and the
supported delete path preserves run and review history. The majors are operational (a
referential-cycle hazard that the lifecycle service already works around, a missing work-scope
index, and reviewer spend outside the gate), not conformance failures, and each has a concrete,
non-schema-breaking remediation above. The minors are documentation and hardening debt that can
ship as scheduled follow-ups.

Rationale: the persisted model matches the specification's tables, columns, precisions, queue
invariants and cascade intent, and the one demonstrated cascade defect is closed by the only
supported delete path. No entity, migration, seed or `DbContext` change is required before the next
milestone; F1/F2/F3 should be scheduled as the first schema follow-ups because they affect project
deletion resilience, queue scaling and budget completeness.

VERDICT: APPROVE
