# AgentAtrium — scheduled autonomy

Status: design, decided 2026-12-06. No product code is implemented by this document.

This document is the contract for **scheduled autonomous sessions**: a bounded, timezone-aware
window in which a project's normal supervisor loop may run work, report what happened, and propose
follow-up work for a human to approve. It defines the domain model, the session state machine, the
occurrence calculator (including DST), the API and UI surfaces, the stable `autonomy-report/v1`
payload, the safety invariants and the requirement-to-test plan.

The feature is deliberately conservative. It adds a scheduler and a report; it does **not** add a
second supervisor, a second merge path, an auto-approval path or a new model provider. A scheduled
session runs inside the existing deterministic loop and ends at the existing human review gate.

## 1. The four decisions of 2026-12-06

These are product decisions, not implementation suggestions. Every later section is constrained by
them.

| ID | Decision | Consequence |
|---|---|---|
| **D-1** | **Approval is always manual from the report.** | A session may propose work and may leave reviewer-approved runs waiting, but it never approves its own output. Proposal approval is a human action on the session report. Run review approval stays the existing human review decision, reached from the report with the same component and endpoint. No autonomy code calls `IReviewDecisionCoordinator.DecideAsync` with a non-human actor. |
| **D-2** | **Proposals only when the human queue is empty.** | A session executes the queue, but it generates new proposals only when the project has no human-origin `Ready`, `Running` or `Review` task. If a human already queued work, the session runs that work and reports on it instead of inventing more. The suppression reason is recorded in the report. |
| **D-3** | **One-off and recurring schedules.** | `AutonomySchedule` supports a single occurrence and recurring cadence: interval minutes, daily local time and weekly local weekdays. All recurring forms are timezone-aware and DST-correct. |
| **D-4** | **Human review mode is required, with a blocking message in Autonomous mode.** | Creating, enabling or starting an autonomy schedule is refused while `Project.ReviewMode = Autonomous`. The UI shows one exact blocking message and disables the action; the API returns `409 autonomy_requires_human_review` with the same message. A change to Autonomous mode mid-session stops the session, and an autonomy-linked run is never auto-merged even if the mode changed. |

### Why Human review mode is required

`Autonomous` review mode already exists and is a different feature: it lets the **supervisor merge a
reviewer-approved run without a human**. An autonomy schedule on top of that would create exactly
the auto-merge path this feature forbids. The two features are therefore mutually exclusive at the
project level:

- A normal task in `Autonomous` review mode keeps the existing behaviour. Nothing changes for
  existing tasks.
- A task linked to an autonomy session (`TaskItem.AutonomySessionId IS NOT NULL`) is never
  auto-approved, even if the project mode is Autonomous. It blocks with
  `TaskStopReason.AutonomyRequiresHumanReview` and the blocking message. This is defence in depth
  for a mode change that races a session.

The blocking message is normative. Use it verbatim in the UI, the API message and the report
warning:

> **Autonomy is blocked in Autonomous review mode.** This project is set to Autonomous review,
> where reviewer-approved work merges without a human. Autonomy schedules require Human review mode
> so every merge waits for you. Switch Review mode to Human in Settings, or cancel this schedule.

## 2. Non-goals

- No autonomous merge into `main`/`master`. The only merge remains the existing human review
  decision, which refuses protected branches.
- No new model provider, SDK, sidecar or in-process model. Autonomy uses the project's existing
  OpenCode runtime, roles, agents and model overrides.
- No unbounded session. Every session has a required duration and a required finite budget cap;
  every occurrence is a separate bounded row.
- No auto-approval of proposals, reviews or merges. Approval is manual (D-1).
- No change to existing human review semantics: `ReviewMode`, `ReviewPolicyGate`,
  `ReviewDecisionCoordinator`, reviewer retries, merge/prune and the review API keep their current
  contracts. The only addition is the narrow autonomy-linked guard in D-4.
- No push, no force push, no remote merge, no branch-protection change and no release action from
  an autonomy session.
- No new task-lifecycle states and no forked queue predicate. Autonomy work is ordinary
  `TaskItem` work.
- No cron expressions in v1. Cadence is the four explicit forms in D-3.
- No multi-project or cross-project session. One session belongs to one project.
- No autonomy for archived projects.

## 3. Terms and where this hooks in

| Term | Meaning |
|---|---|
| **Autonomy schedule** | The durable recurrence rule: one-off, interval, daily or weekly, with a timezone, a session duration, a budget cap and a proposal cap. |
| **Occurrence** | One scheduled instant generated by a schedule. Identified by `(ScheduleId, OccurrenceAtUtc)`. |
| **Autonomy session** | One persisted row per occurrence. It is the bounded execution/report envelope. |
| **Session window** | `[StartedAt, EndsAt]`; no new claim after `EndsAt`, in-flight runs finish under the existing supervisor semantics. |
| **Human queue** | Human-origin tasks in `Ready`, `Running` or `Review`. Defined exactly in §7.4. |
| **Autonomy-origin task** | A task created by approving an `AutonomyProposal`; it carries `AutonomySessionId`, `AutonomyProposalId` and `AutonomyScope`. |
| **Autonomy-linked run** | A run of a task whose `AutonomySessionId` is not null. |
| **Report** | The immutable `autonomy-report/v1` handoff produced at the end of a session. |
| **Decision record** | An `AutonomyDecision` row for a human or supervisor decision, with actor, time, feedback and an idempotency key. |

References and ownership:

- `docs/SPEC.md` — product concepts, task lifecycle, supervisor gates, review gate, budgets and
  the safety section. Autonomy must not contradict it.
- `docs/ARCHITECTURE.md` — supervisor tick, queue claim, run executor/lifecycle, review gate and
  dashboard projection. Autonomy composes these; it does not replace them.
- `docs/DEVELOPMENT_LOOP.md` — roles, worktrees, review verdicts and the rule that `main` merges
  need an explicit human yes. An autonomy session is a Builder-like actor, never an approver.
- `SupervisorLoop` (`src/AgentAtrium.Supervisor/SupervisorLoop.cs`) — the only outer loop. It gains
  a deterministic session gate that reads the active session and applies the end-time, budget and
  failure stop conditions. It still claims through `IWorkSource`, executes through
  `IRunExecutor`, applies `IRunLifecycle` and runs `IReviewGate`. Autonomy adds no prompt loop.
- `ReviewDecisionCoordinator` (`src/AgentAtrium.Supervisor/ReviewDecisionCoordinator.cs`) — the
  only owner of review decisions, merges and prunes. Autonomy never merges. A human approval from
  the report calls the same `DecideAsync` path and the same `POST /api/runs/{runId}/review/decision`
  endpoint. The coordinator gains one guard: an autonomy-linked run is not auto-approved.
- `TaskIntakeService` (`src/AgentAtrium.Web/Services/TaskIntakeService.cs`) — the existing
  task-creation invariants (bounded text, project role resolution, `Ready` state, title cap).
  Proposal approval reuses those invariants through a shared task factory; it does not go through
  the chat composer and does not invent a second intake path.
- `DashboardService` (`src/AgentAtrium.Web/Services/DashboardService.cs`) — the board read model.
  It projects the active session into `DashboardSnapshot` in the same query. No session means
  `null`, never a placeholder badge.

## 4. Domain model

### 4.1 Entity map

```
Project 1 ── * AutonomySchedule 1 ── * AutonomySession 1 ── * AutonomyProposal
   │                                        │                      │
   │                                        └── * AutonomyDecision  │
   │                                                               │
   └── * TaskItem ── AutonomySessionId / AutonomyProposalId / AutonomyScope
                 └── * Run
ProjectLoop.ActiveAutonomySessionId ──────────┘  (nullable, one active session)
```

- One project may have many schedules; a schedule has many sessions; a session has many proposals
  and decisions.
- At most one session per project may be `Starting`, `Running` or `Finalizing` at a time. A second
  schedule that becomes due while a session is active is `Skipped` with `SupervisorBusy`; the next
  occurrence is scheduled normally (§7.1, §7.6).
- A task created from a proposal links back to exactly one proposal and one session. The links are
  provenance and reporting; they are **not** a queue predicate.

### 4.2 `AutonomySchedule`

| Field | Type | Required | Rule |
|---|---|---|---|
| `Id` | uuid | yes | UUIDv7, server-generated. |
| `ProjectId` | uuid | yes | FK `Projects`; restrict delete. |
| `Name` | varchar(120) | yes | Trimmed, 1–120 characters. |
| `State` | enum | yes | `Draft`, `Enabled`, `Paused`, `Completed`, `Cancelled`. Stored as the name. |
| `Cadence` | enum | yes | `Once`, `Interval`, `Daily`, `Weekly`. |
| `TimeZoneId` | varchar(100) | yes | Canonical IANA id (for example `Europe/Prague`). A Windows id is converted on write; an unresolvable id is rejected. |
| `StartsAtUtc` | timestamptz | yes | The first occurrence. For local cadences it is the resolved UTC instant of the first local occurrence. |
| `LocalStartTime` | `time` | daily/weekly | `HH:mm`, no seconds. |
| `DaysOfWeek` | jsonb int[] | weekly | ISO weekdays 1=Monday … 7=Sunday, non-empty, unique, ascending after normalization. |
| `IntervalMinutes` | int | interval | 15–10080 (one week). |
| `DurationMinutes` | int | yes | 5–480. The session window length. |
| `BudgetCapUsd` | numeric(18,4) | yes | `>= 0` and `<= Autonomy:MaxSessionBudgetUsd` (default 100). Zero means observe/report only, no model calls. |
| `MaxProposals` | int | yes | 0–10, default 3. `0` disables the proposal pass. |
| `EndsAtUtc` | timestamptz | no | Optional recurring terminator. A session that would start after it is not created. |
| `MaxOccurrences` | int | no | Optional 1–10000. Counts consumed occurrences: +1 per created session, +`MissedCount` for an expired catch-up row. |
| `OccurrenceCount` | int | yes | Incremented in the same transaction that creates a session; a missed catch-up row adds `MissedCount`. |
| `ConsecutiveSkipped` | int | yes | Reset on a started session; incremented on a preflight skip. At 3 the schedule auto-pauses (§7.6). |
| `NextOccurrenceAtUtc` | timestamptz | no | Null when the schedule is not `Enabled` or is exhausted. The scheduler's due index. |
| `CreatedAt` | timestamptz | yes | UTC. |
| `CreatedBy` | varchar(80) | yes | `human` for every API-created schedule. |
| `UpdatedAt` | timestamptz | yes | UTC. |
| `UpdatedBy` | varchar(80) | yes | `human` or `supervisor` (auto-pause/completion). |
| `Version` | int | yes | Optimistic concurrency; every accepted write increments it. |

Validation, rejected with a typed message before any write:

- `Once`: no `LocalStartTime`, `DaysOfWeek`, `IntervalMinutes`, `EndsAtUtc` or `MaxOccurrences`.
- `Interval`: `IntervalMinutes` present; no local time or weekdays.
- `Daily`: `LocalStartTime` present; no weekdays or interval.
- `Weekly`: `LocalStartTime` and 1–7 unique ISO weekdays; no interval.
- `EndsAtUtc` must be strictly after `StartsAtUtc`.
- `MaxOccurrences` must be at least 1 and is only allowed on recurring cadences.
- `Project.DefaultBranch` must not be `main` or `master`; autonomy cannot be enabled on a project
  whose default branch the review merge would refuse (`protected_branch`).
- The project must have a non-empty `VerifyCommand`; autonomy does not run unverified work.
- `ReviewMode` must be `Human` at create, enable and every occurrence (D-4).

Schedule state machine:

| From | Allowed next | Trigger |
|---|---|---|
| `Draft` | `Enabled`, `Cancelled` | Human enables or cancels. |
| `Enabled` | `Paused`, `Completed`, `Cancelled` | Human pause/cancel; exhaustion or one-off completion. |
| `Paused` | `Enabled`, `Cancelled` | Human resumes or cancels. Resume recomputes the next occurrence strictly after now. |
| `Completed` | — | Terminal. |
| `Cancelled` | — | Terminal; sessions and reports are kept. |

Enabling in Autonomous review mode is refused with `autonomy_requires_human_review`; it is not a
silent no-op. A schedule that is already `Enabled` when the mode changes is auto-paused after the
third consecutive skipped occurrence (§7.6) and records a decision.

### 4.3 `AutonomySession`

| Field | Type | Required | Rule |
|---|---|---|---|
| `Id` | uuid | yes | UUIDv7. |
| `ScheduleId` | uuid | yes | FK `AutonomySchedules`; restrict delete. |
| `ProjectId` | uuid | yes | Denormalized for the active-session index and the report. |
| `OccurrenceAtUtc` | timestamptz | yes | The scheduled instant, after DST resolution. Immutable. |
| `OccurrenceAtLocal` | varchar(40) | yes | ISO 8601 with offset, rendered for humans; immutable snapshot. |
| `TimeZoneId` | varchar(100) | yes | Snapshot of the schedule's zone at creation. |
| `DstAdjustment` | enum | yes | `None`, `GapShiftForward`, `OverlapFirst`. |
| `RequestedLocalTime` | varchar(12) | no | For example `02:30`, before DST resolution. |
| `EffectiveLocalTime` | varchar(12) | no | For example `03:00`, after DST resolution. |
| `IdempotencyKey` | varchar(160) | yes | Unique; see §8.3. |
| `State` | enum | yes | `Scheduled`, `Starting`, `Running`, `Finalizing`, `Completed`, `Stopped`, `Failed`, `Skipped`, `Cancelled`, `Expired`. |
| `StopReason` | enum | no | `AutonomyStopReason`; required for every terminal state. |
| `StopDetail` | varchar(2000) | no | Human-readable; no secrets. |
| `StartedAt` | timestamptz | no | Set on `Starting`. |
| `EndsAtUtc` | timestamptz | no | `OccurrenceAtUtc + DurationMinutes`, clamped by `Autonomy:MaxSessionMinutes`; a late start does not extend the window. |
| `FinalizedAt` | timestamptz | no | When the report was written. |
| `EndedAt` | timestamptz | no | Terminal timestamp. |
| `BudgetCapUsd` | numeric(18,4) | yes | Snapshot of the effective cap (min of schedule cap and host cap). |
| `SpendUsd` | numeric(18,4) | yes | Terminal-run cost started in the window, snapshotted at finalization. A run that ends after the report is listed as in-flight and is not added retroactively. |
| `ProposalSpendUsd` | numeric(18,4) | yes | Proposal-pass model cost. |
| `ProposalTokens` | int | yes | Proposal-pass token count; `0` when the pass did not run. |
| `LoopStartedBySession` | bool | yes | True only when this session started a stopped loop. |
| `LoopStatusAtStart` | varchar(20) | yes | `Stopped`, `Running` or `Paused`. |
| `LoopStatusAtEnd` | varchar(20) | no | Observed at finalization. |
| `ReportSchema` | varchar(40) | no | `autonomy-report/v1` when a report exists. |
| `ReportVersion` | int | no | Starts at 1; stored with the report. |
| `ReportJson` | jsonb | no | Immutable report. Null only while non-terminal or after a report failure. |
| `ReportGeneratedAt` | timestamptz | no | UTC. |
| `ReportError` | varchar(1000) | no | Set if report generation failed; the session still becomes terminal. |
| `CreatedAt` | timestamptz | yes | UTC. |

Session-state invariants:

- `OccurrenceAtUtc` and the timezone snapshot never change.
- `EndsAtUtc` is derived from the occurrence, not from a late `StartedAt`, so a late start shortens
  the window instead of overlapping the next occurrence.
- `EndsAtUtc - StartedAt <= Autonomy:MaxSessionMinutes` (default 480).
- A terminal session has `EndedAt`, a non-null `StopReason`, and a report (or `ReportError`).
- `SpendUsd + ProposalSpendUsd <= BudgetCapUsd + overshoot`; overshoot is bounded by one in-flight
  run's cost and is reported (§7.6).
- Only one non-terminal session per project (partial unique index, §4.8).

### 4.4 `AutonomyProposal`

| Field | Type | Required | Rule |
|---|---|---|---|
| `Id` | uuid | yes | UUIDv7. |
| `SessionId` | uuid | yes | FK `AutonomySessions`; restrict delete. |
| `ProjectId` | uuid | yes | Denormalized. |
| `Title` | varchar(160) | yes | Same cap as `TaskIntakeService.BuildTitle`. |
| `Description` | varchar(8000) | yes | Bounded like an intake message. |
| `AcceptanceCriteria` | varchar(4000) | yes | Required. |
| `Rationale` | varchar(2000) | yes | Why the session proposes this work. |
| `SuggestedRoleId` | uuid | yes | Must resolve to an assignable role in the project; never `Reviewer`. |
| `Priority` | int | yes | 1–5. |
| `EstimatedBudgetUsd` | numeric(18,4) | yes | Informational only; it never authorizes spend. |
| `State` | enum | yes | `Proposed`, `Promoted`, `Rejected`, `Expired`. |
| `Ordinal` | int | yes | 1-based within the session; unique with `SessionId`. |
| `TaskId` | uuid | no | Set exactly when `Promoted`; unique when not null. |
| `CreatedAt` | timestamptz | yes | UTC. |
| `DecidedAt` | timestamptz | no | Set when the proposal leaves `Proposed` (human decision or supervisor expiry). |

Proposal state machine:

| From | Allowed next | Trigger |
|---|---|---|
| `Proposed` | `Promoted` | Human approves from the report; one task is created in the same transaction. |
| `Proposed` | `Rejected` | Human rejects with feedback (required, max 4 KB). |
| `Proposed` | `Expired` | Session or project removed/archived before a decision, or the proposal passed `Autonomy:ProposalTtlDays` (default 30). Audit kept. |
| `Promoted` | — | Terminal. |
| `Rejected` | — | Terminal. |
| `Expired` | — | Terminal. |

Approving twice returns the same task (idempotent). Rejecting after approving, or approving after
rejecting, is `409 proposal_already_decided`. A proposal is never promoted by a supervisor.

### 4.5 `AutonomyReport`

`AutonomyReport` is an immutable value object built by the pure `AutonomyReportBuilder` from
persisted rows (session, schedule, runs, tasks, proposals, decisions). It is serialized as
`autonomy-report/v1` into `AutonomySessions.ReportJson`. There is no mutable report row and no
second source of truth. One session has one report; `reportId` is the session id.

The report is deterministic: the same persisted rows and the same schema version produce the same
bytes, apart from `generatedAt` (which is the session's `FinalizedAt`). Optional narrative text from
the proposal pass is capped at 2 KB and is omitted when the pass did not run. The full contract is
§11.

### 4.6 `AutonomyDecision`

Every human or supervisor decision that is not already a review decision gets one durable row. This
is the audit trail for schedules, sessions and proposals.

| Field | Type | Required | Rule |
|---|---|---|---|
| `Id` | uuid | yes | UUIDv7. |
| `ProjectId` | uuid | yes | FK `Projects`. |
| `ScheduleId` | uuid | no | Set for schedule decisions and for session/proposal decisions when known. |
| `SessionId` | uuid | no | Set for session and proposal decisions. |
| `ProposalId` | uuid | no | Set for proposal decisions. |
| `Kind` | enum | yes | `schedule.created`, `schedule.updated`, `schedule.enabled`, `schedule.paused`, `schedule.resumed`, `schedule.cancelled`, `schedule.auto_paused`, `schedule.completed`, `session.started`, `session.stopped`, `session.skipped`, `session.reported`, `proposal.approved`, `proposal.rejected`, `proposal.expired`, `report.reviewed`. |
| `Actor` | varchar(40) | yes | `human` or `supervisor`. `supervisor` is allowed only for automatic lifecycle/report decisions, never for proposal approval or review approval. |
| `Feedback` | varchar(4000) | no | Required for `proposal.rejected`; optional otherwise. |
| `PayloadJson` | jsonb | yes | `autonomy-decision/v1`; bounded before/after snapshots, never secrets. |
| `IdempotencyKey` | varchar(200) | yes | Unique; see §8.3. |
| `CreatedAt` | timestamptz | yes | UTC. |

`autonomy-decision/v1`:

```json
{
  "schema": "autonomy-decision/v1",
  "decisionId": "0193a5f0-7c1e-7c3a-9f0e-2b6f5a1d8c44",
  "kind": "proposal.approved",
  "actor": "human",
  "at": "2026-12-07T08:12:44Z",
  "target": { "type": "proposal", "id": "0193a5e2-1f5d-7b3e-8a1c-4d2f6e9b0c11" },
  "scheduleId": "0193a5d1-4e6f-7a2b-8c3d-5e7f9a1b2c44",
  "sessionId": "0193a5e0-9b7a-7c2d-8f41-1a6e3d5c7b22",
  "proposalId": "0193a5e2-1f5d-7b3e-8a1c-4d2f6e9b0c11",
  "taskId": "0193a5f1-3d2c-7e4f-9a6b-8c0d2e4f6a88",
  "feedback": "Approved with a narrower title.",
  "before": { "state": "Proposed" },
  "after": { "state": "Promoted", "taskState": "Ready" },
  "idempotencyKey": "autonomy:decision:proposal.approved:0193a5e2-1f5d-7b3e-8a1c-4d2f6e9b0c11"
}
```

### 4.7 Task and loop links

`TaskItem` gains three nullable columns. Existing rows stay `NULL`; the queue claim predicate is
unchanged.

| Column | Type | Meaning |
|---|---|---|
| `AutonomySessionId` | uuid | The session whose report introduced the task. `NULL` for human and orchestrator tasks. |
| `AutonomyProposalId` | uuid | The proposal that was approved. Unique when not null. |
| `AutonomyScope` | varchar(120) | `autonomy:<scheduleId:N>`, the provenance/reporting scope. It is **not** `WorkScope` and must not enter the claim predicate. |

Why `AutonomyScope` is not `WorkScope`: `WorkScope` is an existing queue-serialization contract.
Reusing it would change claim ordering and could starve human work. `AutonomyScope` is immutable
provenance used for report aggregation and the "human queue" classification only. If a human wants
the approved tasks serialized, they can set `WorkScope` explicitly during approval (advanced field).

If an autonomy-linked task is an Orchestrator goal, its delegated child tasks inherit
`AutonomySessionId`, `AutonomyProposalId` and `AutonomyScope` from the goal. They stay
autonomy-origin for the human-queue gate and the report; they are still normal queue work and are
never auto-approved.

`ProjectLoop` gains one nullable column:

| Column | Type | Meaning |
|---|---|---|
| `ActiveAutonomySessionId` | uuid | The session currently allowed to run. Set by the scheduler, cleared on finalization or by a human Pause/Stop. It is a projection/control pointer, not the session state. |

`LoopStopReason` gains one member, `AutonomyEnded`, used only when a session stops a loop **it
started** at the end of the window. A loop that was already Running for human work is never stopped
by the session. `ProjectLoopActors` gains `Autonomy` (`"autonomy"`) so a session-started loop is
distinguishable from a human start in the loop row and its audit.

### 4.8 Persistence, indexes and migration

One migration, `AddAutonomySchedules`:

- `AutonomySchedules`, `AutonomySessions`, `AutonomyProposals`, `AutonomyDecisions` (new tables).
- `TaskItems.AutonomySessionId`, `TaskItems.AutonomyProposalId`, `TaskItems.AutonomyScope`
  (nullable, no rewrite).
- `ProjectLoops.ActiveAutonomySessionId` (nullable, no rewrite).
- Enums stored as their names, matching the existing schema.

Constraints and indexes:

- `ux_autonomy_sessions_idempotency` — unique `("IdempotencyKey")`.
- `ux_autonomy_sessions_occurrence` — unique `("ScheduleId", "OccurrenceAtUtc")`.
- `ux_autonomy_sessions_active_project` — unique `("ProjectId")` where `"State" IN ('Starting',
  'Running', 'Finalizing')`.
- `ix_autonomy_schedules_due` — `("NextOccurrenceAtUtc")` where `"State" = 'Enabled'`.
- `ix_autonomy_sessions_schedule_time` — `("ScheduleId", "OccurrenceAtUtc" DESC)`.
- `ix_autonomy_proposals_session_state` — `("SessionId", "State", "Ordinal")`.
- `ux_autonomy_proposals_task` — unique `("TaskId")` where `"TaskId" IS NOT NULL`.
- `ix_autonomy_decisions_project_time` — `("ProjectId", "CreatedAt" DESC)`.
- `ix_tasks_autonomy_session` — `("AutonomySessionId")` where `"AutonomySessionId" IS NOT NULL`.
- Check constraints: `BudgetCapUsd >= 0`, `DurationMinutes BETWEEN 5 AND 480`,
  `MaxProposals BETWEEN 0 AND 10`, `IntervalMinutes BETWEEN 15 AND 10080` when the cadence is
  `Interval`, `EndsAtUtc > StartsAtUtc` when not null, and the cadence-field rules from §4.2.

Delete behaviour: schedules are cancelled, not deleted. Sessions, proposals, decisions and reports
are audit and are never cascaded away by a schedule or session delete. The existing project-delete
path removes autonomy rows child-first, together with every other project row, and records the
removal in its own audit. `TaskItems.AutonomySessionId`/`AutonomyProposalId` use restrict/no-action
on delete so an audit row cannot be orphaned silently.

## 5. Session state machine

### 5.1 States

| State | Meaning | Can end? |
|---|---|---|
| `Scheduled` | The occurrence row exists, no worker has claimed it yet. | Yes: `Cancelled`, `Expired`. |
| `Starting` | Preflight and lease hold. The session is checking project, review mode, loop, budgets and OpenCode. | Yes: `Running`, `Skipped`, `Stopped`, `Failed`. |
| `Running` | The work window is open. The supervisor may claim work; the session gate enforces end time, budget and failures. | Yes: `Finalizing`, `Stopped`, `Failed`. |
| `Finalizing` | No new claims. In-flight runs may finish within the grace; the proposal pass and report run. | Yes: `Completed`, `Stopped`, `Failed`. |
| `Completed` | Normal end: end time reached or the work drained. Report exists. | Terminal. |
| `Stopped` | A safety stop: human Stop, budget cap, repeated failure, supervisor pause/stop/deadline, review-mode change, policy violation, host shutdown. Report exists. | Terminal. |
| `Failed` | Internal error, lease loss or configuration failure that is not a preflight skip. Report exists or `ReportError` is set. | Terminal. |
| `Skipped` | Preflight refused: Autonomous review mode, project archived, supervisor busy/paused, OpenCode unavailable, configuration. Report exists. | Terminal. |
| `Cancelled` | A human cancelled the occurrence or the schedule before the work window. | Terminal. |
| `Expired` | The occurrence was missed beyond the grace window while no scheduler was running. | Terminal. |

### 5.2 Allowed transitions

Every transition is one conditional update `WHERE "Id" = @id AND "State" = @expected`, with
`EndedAt`/`FinalizedAt`/`StopReason` written in the same statement where applicable. A lost race is
a typed no-op, never an overwrite.

| From | To | Trigger | Evidence written |
|---|---|---|---|
| `Scheduled` | `Starting` | Scheduler claims the due occurrence; lease obtained. | `StartedAt`, `AutonomyDecision(session.started)` (actor `supervisor`). |
| `Scheduled` | `Cancelled` | Human cancels the occurrence or the schedule before it starts. | `StopReason=HumanStop` or `ScheduleCancelled`, `EndedAt`, decision (actor `human`). |
| `Scheduled` | `Expired` | Missed beyond `Autonomy:MissedGraceMinutes`. | `StopReason=MissedOccurrence`, `EndedAt`, report. |
| `Starting` | `Running` | Preflight passed; loop is Running or safely started; session gate installed. | `ProjectLoop.ActiveAutonomySessionId`, report draft. |
| `Starting` | `Skipped` | Review mode Autonomous, project archived, loop paused/busy, no budget, OpenCode unavailable. | `StopReason`, `EndedAt`, report. |
| `Starting` | `Stopped` | Human Stop during preflight. | `StopReason=HumanStop`, `EndedAt`, report. |
| `Starting` | `Failed` | Lease lost or internal error before the window. | `StopReason`, `EndedAt`, report/`ReportError`. |
| `Running` | `Finalizing` | End time reached, work drained, budget cap, repeated failure, human Stop, supervisor pause/stop, review-mode change, policy violation. | `EndsAtUtc` reached; `ProjectLoop.ActiveAutonomySessionId` cleared; no new claims. |
| `Running` | `Stopped` | A stop path that does not need a finalization grace (for example an immediate policy violation). | `StopReason`, `EndedAt`, report. |
| `Running` | `Failed` | Internal error, lease loss. | `StopReason`, `EndedAt`, report/`ReportError`. |
| `Finalizing` | `Completed` | Proposal pass finished (or was skipped) and report written. | `StopReason`, `EndedAt`, `ReportJson`, `FinalizedAt`, decision `session.reported`. |
| `Finalizing` | `Stopped` | Human Stop, budget/project stop or supervisor stop arrives during finalization. | `StopReason`, report is still written best-effort. |
| `Finalizing` | `Failed` | Report generation and finalization both fail. | `StopReason=InternalError`, `ReportError`, `EndedAt`. |

### 5.3 Forbidden transitions

These are rejected by the state machine and by the conditional update. They must have negative
tests.

- Any terminal state (`Completed`, `Stopped`, `Failed`, `Skipped`, `Cancelled`, `Expired`) to any
  other state. A terminal session is immutable; a new occurrence gets a new row.
- `Scheduled` → `Running`, `Finalizing`, `Completed`, `Stopped`, `Failed`, `Skipped`. A session must
  pass through `Starting`; a preflight refusal is `Starting` → `Skipped`.
- `Starting` → `Completed`, `Finalizing`, `Cancelled`, `Expired`. Cancellation before start is
  `Scheduled` → `Cancelled`; a failed preflight is `Skipped`.
- `Running` → `Scheduled`, `Starting`, `Skipped`, `Cancelled`, `Expired`, `Completed`. Normal work
  always goes through `Finalizing` so the report and proposal pass cannot be skipped.
- `Finalizing` → `Scheduled`, `Starting`, `Running`, `Skipped`, `Cancelled`, `Expired`.
- Any transition that would create a second `Starting`/`Running`/`Finalizing` session in the same
  project. The partial unique index is the final guard.
- Any transition to `Running` in Autonomous review mode; the guard returns `Skipped` (preflight) or
  `Stopped` (mid-session), never `Running`.
- Any transition caused by an unauthenticated actor other than `human` or `supervisor`; agents are
  not actors on this table.
- Any proposal `Proposed` → `Promoted` without a human actor and a task id in the same transaction.

### 5.4 Stop reasons

`AutonomyStopReason` is closed. Every terminal session has one value; `None` is not valid for a
terminal row.

| Stop reason | Terminal state | Meaning | Report/UI text |
|---|---|---|---|
| `EndTimeReached` | `Completed` | The session window ended normally. | “Session ended at its scheduled end time.” |
| `WorkDrained` | `Completed` | No claimable work remained and the proposal/report phase finished before the end time. | “Queue drained; session finished early.” |
| `HumanStop` | `Stopped` / `Cancelled` | A human pressed Stop on the session (or cancelled a `Scheduled` occurrence). | “Stopped by a human.” |
| `BudgetCap` | `Stopped` | Session spend reached the session cap. | “Session budget cap reached ($x of $y).” |
| `ProjectBudgetExhausted` | `Stopped` / `Skipped` | The existing project budget gate fired. | “Project budget exhausted.” |
| `DailyBudgetExhausted` | `Stopped` / `Skipped` | The existing daily budget gate fired. | “Daily budget exhausted.” |
| `RepeatedFailure` | `Stopped` / `Skipped` | The session's consecutive terminal failures reached the session limit (default 3), or the project gate already stopped the loop. | “Stopped after N consecutive failed runs.” |
| `SupervisorPaused` | `Stopped` / `Skipped` | A human paused the project loop (mid-session or preflight). | “Project supervisor is paused.” |
| `SupervisorStopped` | `Stopped` / `Skipped` | A human stopped the project loop (mid-session or preflight). | “Project supervisor was stopped by a human.” |
| `SupervisorDeadline` | `Stopped` | The project loop's own `DeadlineAt` fired during the session. | “Project loop deadline reached.” |
| `ReviewModeAutonomous` | `Skipped` / `Stopped` | The project is in Autonomous review mode (preflight or a mid-session change). | The D-4 blocking message. |
| `ProjectArchived` | `Skipped` / `Stopped` | The project was archived before or during the occurrence. | “Project is archived.” |
| `SupervisorBusy` | `Skipped` | Another session is active in the project. | “Another autonomy session is already active.” |
| `ConfigurationError` | `Skipped` / `Failed` | Missing verify command, protected default branch, invalid project state. | Typed configuration message. |
| `OpenCodeUnavailable` | `Skipped` | Preflight health check failed; no work can start. | “OpenCode is unavailable.” |
| `PolicyViolation` | `Stopped` | An autonomy run attempted a push, a merge or a protected-branch action. | “Autonomy policy violation; the session was stopped.” |
| `HostShutdown` | `Stopped` | The host stopped while the session was non-terminal; recovered on startup. | “Interrupted by a host restart.” |
| `MissedOccurrence` | `Expired` | The occurrence was due beyond the grace window. | “Occurrence missed while the scheduler was offline.” |
| `ScheduleCancelled` | `Cancelled` | The schedule was cancelled/disabled before the occurrence started. | “Schedule cancelled.” |
| `InternalError` | `Failed` | Unexpected failure, lease loss or report finalization failure. | Typed internal-error message. |

Phase rules:

- `ReviewModeAutonomous` is `Skipped` at preflight and `Stopped` if the mode changes mid-session.
- `SupervisorPaused` and `SupervisorStopped` are `Skipped` at preflight and `Stopped` mid-session.
- `ProjectBudgetExhausted`, `DailyBudgetExhausted`, `RepeatedFailure` and `ProjectArchived` are
  `Skipped` when detected at preflight and `Stopped` when they fire after the window opened.
- `ConfigurationError` is `Skipped` when no work can start; `Failed` when it happens after the
  window opened and blocks finalization.
- `HumanStop` is `Cancelled` only for a `Scheduled` row; otherwise `Stopped`.

## 6. Scheduling: time zones, recurrence and DST

### 6.1 Time model

- Every persisted instant is `timestamptz` in UTC. Every API instant is ISO 8601 with `Z`.
- A local wall-clock field is stored as a string (`HH:mm`) plus the canonical IANA `TimeZoneId`;
  the resolved instant is stored separately.
- A session stores the timezone snapshot and both local and UTC occurrence strings. A later
  government rule change cannot rewrite an existing session's local label.
- All calculation goes through one pure `AutonomyOccurrenceCalculator` with an injected
  `TimeProvider`. It has no database or OpenCode dependency and is the only place that computes an
  occurrence. The scheduler and the preview endpoint call the same method.
- .NET resolves IANA ids on Windows through ICU (`TimeZoneInfo.FindSystemTimeZoneById`). A Windows
  id (`Central Europe Standard Time`) is converted to IANA on write with
  `TimeZoneInfo.TryConvertWindowsIdToIanaId`; an unknown id is rejected. The canonical id is what
  the API returns.

The calculator contract:

```csharp
public sealed record AutonomyOccurrence(
    DateTimeOffset AtUtc,
    string LocalIso,
    AutonomyDstAdjustment DstAdjustment,
    string? RequestedLocalTime,
    string? EffectiveLocalTime);

public interface IAutonomyOccurrenceCalculator
{
    DateTimeOffset? NextAfter(AutonomySchedule schedule, DateTimeOffset afterUtc);
    IReadOnlyList<AutonomyOccurrence> Preview(AutonomySchedule schedule, DateTimeOffset fromUtc, int count);
}
```

`NextAfter` returns an instant strictly greater than `afterUtc`, or `null` when the schedule is
exhausted.

### 6.2 Cadence rules

**One-off (`Once`).** The occurrence is exactly `StartsAtUtc`. If the schedule was created from a
local time, `StartsAtUtc` is resolved once at creation with the DST rules below and both values are
stored. It never repeats. After the session is terminal, the schedule becomes `Completed`.

**Interval (`Interval`).** The occurrence is anchored to `StartsAtUtc` and advanced by absolute
elapsed minutes:

```
n = floor((afterUtc - StartsAtUtc) / IntervalMinutes) + 1
occurrence = StartsAtUtc + n * IntervalMinutes
```

Interval cadence is elapsed time, not wall-clock time. A 60-minute interval across a spring-forward
day produces 23 occurrences in that local day and a fall-back day produces 25; this is correct for
“every 60 real minutes” and is documented in the preview. Pausing does not create a backlog: on
resume, `NextAfter(now)` skips every occurrence that passed while paused.

**Daily (`Daily`).** For each local calendar date at `LocalStartTime` in `TimeZoneId`, resolve to
UTC. There is exactly one occurrence per local date, including 23-hour and 25-hour days. Never add
24 hours to a UTC instant to get the next daily occurrence.

**Weekly (`Weekly`).** For each local date whose ISO weekday is in `DaysOfWeek`, at
`LocalStartTime`, resolve to UTC. A DST change shifts the UTC instant but never the local weekday or
time. A weekly schedule with `[Monday, Thursday]` has two occurrences per local week.

**Exhaustion.** A recurring schedule stops generating occurrences when `EndsAtUtc` is in the past,
when `OccurrenceCount >= MaxOccurrences`, or when the schedule is paused/cancelled. It then becomes
`Completed` or `Paused` and `NextOccurrenceAtUtc` is null.

**First occurrence.** No occurrence before `StartsAtUtc` is ever generated. For local cadences the
first occurrence is the first resolved local time at or after `StartsAtUtc`; a schedule created
after today's local time starts tomorrow (or on the next selected weekday), never in the past.

### 6.3 DST resolution

Two cases must be handled explicitly; neither may throw, silently skip a day, or run twice.

**Spring-forward gap (a local time does not exist).** For example, `America/New_York` on
2027-03-14: 02:00–03:00 does not exist. Resolution is *shift forward to the first valid instant at
or after the requested local time*. 02:30 becomes 03:00 EDT (07:00Z). The calculator loops forward
in one-minute steps (bounded at 180 minutes) until `TimeZoneInfo.IsInvalidTime` is false, so a
30-minute or 2-hour gap works. `DstAdjustment=GapShiftForward`, `RequestedLocalTime=02:30`,
`EffectiveLocalTime=03:00`.

**Fall-back overlap (a local time exists twice).** For example, `America/New_York` on 2027-11-07:
01:00–02:00 occurs twice. Resolution is *the earlier instant* (the larger UTC offset, i.e. still
EDT). 01:30 becomes 05:30Z, not 06:30Z. `DstAdjustment=OverlapFirst`. The occurrence runs once; it
is never duplicated for the second pass.

Examples the implementation and tests must cover:

| Zone | Cadence | Local date/time | Result |
|---|---|---|---|
| `America/New_York` | Daily | 2027-03-14 02:30 | 2027-03-14 03:00 EDT = 07:00Z, `GapShiftForward` |
| `America/New_York` | Daily | 2027-03-15 02:30 | 2027-03-15 02:30 EDT = 06:30Z |
| `America/New_York` | Daily | 2027-11-07 01:30 | 2027-11-07 05:30Z, `OverlapFirst` |
| `America/New_York` | Weekly Mon 09:00 | 2027-03-08 and 2027-03-15 | 14:00Z and 13:00Z; both local Monday 09:00 |
| `America/New_York` | Interval 60 | Start 2027-03-14 01:30 EST | 06:30Z, 07:30Z (=03:30 EDT), 08:30Z; no 02:30 local |
| `Europe/Prague` | Daily | 2027-03-28 02:30 | 03:00 CEST = 01:00Z, `GapShiftForward` |
| `Europe/Prague` | Daily | 2027-10-31 02:30 | 02:30 CEST = 00:30Z, `OverlapFirst` |
| `Australia/Lord_Howe` | Daily | 2027-10-03 02:15 | 02:30 +11 = 15:30Z (previous day), 30-minute gap |
| `America/Santiago` | Daily | 2027-09-05 00:00 | Midnight gap shifts to 01:00; one occurrence, not zero |
| Any zone | Daily | 2027-02-29 | No such date; the next real local date only (never invented) |

The last row is a guard against constructing dates from arithmetic. Dates are iterated as
`DateOnly` local dates, so a non-leap year simply has no 29 February occurrence.

### 6.4 Occurrence identity and idempotency

The occurrence identity is `(ScheduleId, OccurrenceAtUtc)`, where `OccurrenceAtUtc` is the
post-DST-resolution instant. `OccurrenceAtUtc` is immutable once the session row exists.

The idempotency key is deterministic:

```
autonomy:session:{scheduleId:N}:{occurrenceAtUtc:yyyyMMddTHHmmssZ}
```

- Lower-case UUID `N` format; UTC second precision because schedules have minute precision.
- A unique index on `IdempotencyKey` and a unique index on `(ScheduleId, OccurrenceAtUtc)` make a
  duplicate insert impossible. A losing insert reads and returns the existing session; it never
  starts a second one.
- The scheduler advances `NextOccurrenceAtUtc` in the same transaction that inserts the session,
  with a CAS on the expected previous value. Two schedulers cannot both win.

### 6.5 Missed occurrences, late starts and pause

- The scheduler ticks every `Autonomy:TickSeconds` (default 30) and on a signal. A due occurrence
  within `Autonomy:MissedGraceMinutes` (default 10) starts late; the report records
  `startedLateSeconds`.
- A due occurrence older than the grace is **not** run. The scheduler writes one `Expired` session
  with `MissedOccurrence`, records `MissedCount` (capped at 1000) for the skipped occurrences,
  advances `OccurrenceCount` by that count, and advances `NextOccurrenceAtUtc` to the first
  occurrence strictly after now. One expired row, not a backlog. The report explains the miss.
- A paused schedule has no `NextOccurrenceAtUtc`; resuming recomputes it strictly after now. Paused
  time never creates catch-up sessions.
- `MaxOccurrences` counts consumed occurrences, including `Expired` and `Skipped`, so an offline
  host cannot extend a finite schedule forever; an expired catch-up row advances the count by its
  `MissedCount`.
- A one-off schedule whose occurrence is missed becomes `Expired` and `Completed`; it is not run
  late outside the grace.

### 6.6 Preview

`POST /api/autonomy/schedules/preview` accepts an unsaved cadence and returns the next five
occurrences with `atUtc`, `atLocal`, `dstAdjustment`, requested/effective local time. The schedule
form renders the preview before Save, including a warning label when a DST shift applies. The
preview is computed by the same calculator and is read-only; it writes nothing.

## 7. Execution model

Autonomy does not run its own agent loop. A session is a **control and reporting envelope** around
the existing `SupervisorLoop`:

```
AutonomyScheduler (deterministic BackgroundService, TimeProvider)
  -> create/claim occurrence row (idempotent)
  -> preflight
  -> set ProjectLoop.ActiveAutonomySessionId
  -> SupervisorLoop ticks as usual: claim -> executor -> lifecycle -> reviewer
  -> session gate at the top of each tick enforces end time, budget, failures
  -> finalize: wait for in-flight grace, proposal pass, report
  -> clear ActiveAutonomySessionId
```

The scheduler never claims a task, starts a run, calls OpenCode for task work, merges or approves.
It only writes the session/decision/report rows, the active-session pointer and the loop
start/stop it explicitly owns. The supervisor is still the only thing that runs work.

### 7.1 Preflight

The scheduler claims the occurrence (`Scheduled` → `Starting`) and checks, in this order:

1. The project exists and `ArchivedAt IS NULL`.
2. `Project.ReviewMode == Human`; otherwise `Skipped`/`ReviewModeAutonomous` with the D-4 message.
3. `Project.DefaultBranch` is not `main`/`master`; otherwise `Skipped`/`ConfigurationError` with
   the protected-branch message.
4. `Project.VerifyCommand` is non-empty; otherwise `Skipped`/`ConfigurationError`.
5. No other session in the project is `Starting`, `Running` or `Finalizing`; otherwise
   `Skipped`/`SupervisorBusy`.
6. The project loop is `Running` or `Stopped` with a safe stop reason. `Paused` is
   `Skipped`/`SupervisorPaused`.
7. The effective budget is valid and not negative. Zero is allowed: it is a report-only session
   that does not start the loop, does not call a model and writes a deterministic report.
8. The existing project/daily budget gates are not already exhausted; otherwise
   `Skipped`/`ProjectBudgetExhausted` or `DailyBudgetExhausted`.
9. `IOpenCodeClient` health is online; otherwise `Skipped`/`OpenCodeUnavailable`.

“Safe to start” for a stopped loop means the persisted `StopReason` is one of `QueueEmpty`,
`Deadline` or `AutonomyEnded`. A loop stopped by `StoppedByHuman`, `PausedByHuman`,
`BudgetExhausted` or `RepeatedFailure` is **never** restarted by autonomy; the occurrence is
`Skipped` with `SupervisorStopped`, `ProjectBudgetExhausted`, or `RepeatedFailure`. This is a hard
safety rule: autonomy cannot undo a human's stop or a budget/failure stop.

### 7.2 Starting the loop

- If the loop is `Running`, the session rides along. It does not own the loop; finalization leaves
  the loop Running.
- If the loop is `Stopped` and safe to start, the scheduler starts it with actor `autonomy` and
  records `LoopStartedBySession=true`. The session does not change the loop's deadline; its own
  `EndsAtUtc` is the session bound.
- If the loop is `Paused` or human-stopped, the session is skipped; it never resumes or restarts a
  loop a human owns.
- `ProjectLoop.ActiveAutonomySessionId` is set in the same conditional update that starts or joins
  the loop. A human Pause/Stop clears it. Only one session may hold it.

### 7.3 What a session runs

A session runs the project's normal queue. It does not filter by origin:

- Human-origin `Ready` tasks are executed under the normal claim/lifecycle/review path.
- Autonomy-origin tasks (approved proposals) are executed the same way.
- The report splits work by `origin` (`human` or `autonomy`) so the human sees what the window did.

Consequence: a session can finish human work. This is intentional; the human queued it, and a
scheduled window is a good time to run it. The safety property is that no work bypasses review and
no merge happens without a human.

A session never runs `Blocked`, `Backlog`, `Review`-waiting or `Cancelled` work. A `Review` task is
handled by the existing review policy; in Human mode it waits for the human, and the session report
lists it under `work.inReview`.

### 7.4 Proposal gate: “proposals only when the human queue is empty”

The **human queue** is the count of tasks in the project where all of these hold:

```
TaskItems.AutonomySessionId IS NULL
AND TaskItems.Status IN ('Ready', 'Running', 'Review')
```

`Ready` includes a task waiting on a retry backoff (`AvailableAt` in the future); it is still human
work. `Blocked` and `Backlog` are excluded because they are not claimable queue entries; they are
reported separately in `humanQueue.blocked` and `humanQueue.backlog` so the human still sees them.
An autonomy-origin task never suppresses proposals; the decision is about human work only.

The gate is evaluated immediately before the proposal pass, after the work window:

- `depth == 0` → the proposal pass may run, up to `MaxProposals`, the project open-proposal cap and
  the remaining budget.
- `depth > 0` → no proposal pass. `proposals.suppressionReason = "human_queue_not_empty"` and the
  report records the counts. The session still completes and reports the work it did.
- The check is a snapshot. A human task created while the proposal pass is running does not
  retroactively invalidate the proposals; the report records `depthAtProposalTime` and
  `depthAtReportTime`, and the human can reject any proposal.

This gate is deterministic and is covered by a dedicated unit test for every status combination.

### 7.5 Finalization and in-flight runs

When the session window ends (or a stop path fires), the session enters `Finalizing`:

1. Clear `ProjectLoop.ActiveAutonomySessionId` and stop new claims. Do not cancel in-flight runs;
   the existing Pause/Stop semantics let a claim finish.
2. Wait up to `Autonomy:FinalizeGraceMinutes` (default 15) for in-flight runs of this project. A run
   that outlives the grace is listed under `work.inFlightAtReport` with its persisted status and a
   warning; the session does not kill it.
3. If the session was started by autonomy and the loop is still Running with no human takeover,
   stop it with `LoopStopReason.AutonomyEnded` and the session id in the detail. If a human took
   over, leave the loop alone.
4. Run the proposal pass when D-2 allows and the budget remains.
5. Build and persist the report. `Finalizing` → `Completed`/`Stopped`/`Failed`.

The report is written even for `Stopped`, `Skipped`, `Cancelled` and `Expired` (a minimal report
with the reason and no work). If report generation throws, `ReportError` is set, the session still
becomes terminal, and the API serves `500 report_failed` with a link to the session, not a fake
report.

### 7.6 Supervisor-side session gate

`SupervisorLoop` gains one deterministic guard, evaluated before the existing claim, after the
existing deadline/budget/repeated-failure gates. It reads the active session by
`ProjectLoop.ActiveAutonomySessionId` and applies, in order:

| Condition | Action |
|---|---|
| No active session | Existing behaviour, unchanged. |
| `now >= session.EndsAtUtc` | End the session (`Finalizing`, `EndTimeReached`); no new claim. |
| `session.SpendUsd + session.ProposalSpendUsd >= session.BudgetCapUsd` | End the session (`Finalizing`, `BudgetCap`); no new claim. |
| The last `Autonomy:MaxConsecutiveFailures` terminal runs started in the window are all failures | End the session (`Finalizing`, `RepeatedFailure`); no new claim. |
| `Project.ReviewMode == Autonomous` | End the session (`Finalizing`, `ReviewModeAutonomous`); no new claim. |
| The project loop was paused/stopped by a human | End the session (`Finalizing`, `SupervisorPaused`/`SupervisorStopped`); do not restart the loop. |
| Otherwise | Continue to the existing claim. |

The gate is a read of durable rows plus `TimeProvider`; it never asks a model. It is per tick, not
atomic with a claim, so a run can start just before the end time; that run is bounded by the
existing run timeout and appears in the report. This is the same documented race as the existing
budget/deadline gates, not a new class of risk.

A session's own loop stop is conditional:
`WHERE "Id" = @loopId AND "Status" = 'Running' AND "ActiveAutonomySessionId" = @sessionId`. It never
overwrites a human transition. A human Pause/Stop clears `ActiveAutonomySessionId` in the same
conditional update; if the pointer is gone, the session finalizes with
`SupervisorPaused`/`SupervisorStopped` and leaves the loop alone.

If an **existing** gate stops the loop while a session is active (`BudgetExhausted`,
`RepeatedFailure` or `Deadline`), the scheduler observes the loop row on its next tick and finalizes
the session with the mapped reason (`ProjectBudgetExhausted`, `DailyBudgetExhausted`,
`RepeatedFailure` or `SupervisorDeadline`). It does not leave the session `Running` after its loop
has stopped, and it does not restart the loop.

The session budget counts terminal runs whose `StartedAt` is inside `[session.StartedAt,
session.EndsAt]` plus the proposal pass cost. In-flight runs are not counted until they end; the
report marks `pendingRuns` and an estimated remaining exposure. The cap therefore stops new claims
and can overshoot by at most one run; the report records the overshoot.

**Auto-pause after repeated skips.** A schedule that produces three consecutive `Skipped` sessions
for the same blocking reason (`ReviewModeAutonomous`, `SupervisorPaused`, `SupervisorStopped`,
`ProjectBudgetExhausted`, `DailyBudgetExhausted`, `ProjectArchived` or `OpenCodeUnavailable`)
transitions to `Paused` with `UpdatedBy=supervisor` and a `schedule.auto_paused` decision. This
prevents an occurrence log filled with the same refusal and makes the blocking message the visible
state. A started session resets `ConsecutiveSkipped` to zero; a human must re-enable a schedule that
auto-paused, so a transient skip cannot silently resume spending. The next occurrence is not
created while the schedule is `Paused`.

### 7.7 Failure streak

The session failure streak is narrower than the project gate:

- Consider terminal runs of the project that started at or after `session.StartedAt` and before
  `session.EndsAt`.
- Order by `EndedAt ?? StartedAt` descending, then id.
- A `Succeeded` run resets the streak. `Failed`, `TimedOut` and `Cancelled` count.
- At `Autonomy:MaxConsecutiveFailures` (default 3, minimum 1), the session ends with
  `RepeatedFailure` and no further claims. The next occurrence starts with a fresh streak; the
  streak does not leak across sessions.
- The existing project `RepeatedFailure` gate still applies independently and maps to
  `RepeatedFailure` in the session.

### 7.8 Proposal pass

The proposal pass is a read-only OpenCode session using the project's existing `Orchestrator`
agent/model. It is not a new provider and not a new role.

- It runs only in `Finalizing`, only when D-2 allows, only when `MaxProposals > 0`, and only when
  the remaining session budget is at least `Autonomy:ProposalPassBudgetUsd` (default 0.50). The pass
  is prompt- and timeout-bounded; its actual cost is recorded and an overshoot is reported.
- It runs in a read-only planning worktree (the existing orchestrator delegation pattern) and is
  prompted to return one fenced JSON array of proposals. It must not edit files, run write
  commands, merge, push or change settings.
- The parser validates 1–`MaxProposals` proposals, required fields, priority 1–5, an assignable
  role in the project, a non-`Reviewer` role, title/description/acceptance lengths, and no
  duplicate titles. Extra proposals are dropped and counted; malformed output is a warning, not a
  session failure.
- The pass cost and tokens are read from OpenCode stats and stored in `ProposalSpendUsd` and
  `ProposalTokens`; the report includes them. The cost is included in the session cap and in the
  project/daily budget.
- If the project has no Orchestrator agent, the pass is skipped with
  `proposals.suppressionReason = "no_orchestrator"` and a warning. Sessions still run work.
- Proposals are inserted in one transaction with their `Ordinal` and idempotency key. A retry
  returns the existing rows; it never duplicates.

## 8. Budgets, limits and idempotency

### 8.1 Budgets

| Budget | Scope | Enforcement |
|---|---|---|
| `AutonomySchedule.BudgetCapUsd` | One session | Required, finite, `0..Autonomy:MaxSessionBudgetUsd` (default 100). The effective cap is `min(schedule cap, host max)`. At equality the session stops claiming and finalizes with `BudgetCap`. |
| `Project.BudgetUsd` | Project lifetime | Existing supervisor gate, unchanged. A stop maps to `ProjectBudgetExhausted`. |
| `Project.DailyBudgetUsd` | UTC day | Existing supervisor gate, unchanged. A stop maps to `DailyBudgetExhausted`. |
| `Autonomy:MaxSessionMinutes` | One session | Host hard cap (default 480). A schedule `DurationMinutes` above it is rejected; a session end is clamped. |
| `Autonomy:MaxProposals` | One session | Hard ceiling 10; a schedule above it is rejected. |
| `Autonomy:MaxOpenProposalsPerProject` | Project | Default 20. New proposals beyond the cap are dropped and counted; the report explains. |

Rules:

- Zero is a valid session cap. A zero-cap session is report-only: it does not start the loop, does
  not run the proposal pass and writes a deterministic report with `budget.capUsd = "0.00"`.
- A negative cap is invalid and rejected at create/update; it never reaches a session row.
- Money is `decimal` end to end; no `double`. JSON money is a decimal string with at least two
  fraction digits (`"5.00"`), never a JSON number, so clients cannot lose precision.
- The session cap is a **window cap**, not an origin cap: it bounds all runs started in the window,
  human-origin and autonomy-origin alike. The report splits spend by origin. No new claim starts at
  or above the cap; the only excess is one in-flight run, which is reported.
- In-flight overshoot is bounded by one run and reported; the cap never cancels a run mid-write.
- Proposal-pass cost counts against the session cap. A pass whose remaining budget is below
  `Autonomy:ProposalPassBudgetUsd` is skipped with `budget_exhausted`, not run on credit.
- Proposal-pass cost is also part of the **project** and **daily** hard stops. The project gate sums
  terminal run cost plus `AutonomySessions.ProposalSpendUsd` for the project; the daily gate includes
  proposal spend for sessions whose `StartedAt` is in the current UTC day. This is an additive term
  to the existing budget query; per-run accounting, the equality rule and the invalid-negative rule
  are unchanged. Without it, the proposal pass would be outside the hard stop and could spend
  without bound.
- No budget is inferred from a missing row. A missing project budget falls back to the documented
  project default; a missing session cap makes the schedule invalid.

### 8.2 Limits

Host settings (all validated at startup; invalid values fail fast):

| Setting | Default | Meaning |
|---|---|---|
| `Autonomy:TickSeconds` | 30 | Scheduler poll. A signal also wakes it. |
| `Autonomy:MissedGraceMinutes` | 10 | A due occurrence starts late inside the grace; older is `Expired`. |
| `Autonomy:LeaseMinutes` | 5 | Stale `Scheduled`/`Starting` recovery window. |
| `Autonomy:FinalizeGraceMinutes` | 15 | Wait for in-flight runs before writing the report. |
| `Autonomy:MaxSessionMinutes` | 480 | Hard ceiling; a longer schedule is rejected and a session end is clamped. |
| `Autonomy:MaxSessionBudgetUsd` | 100 | Hard ceiling for a session cap. |
| `Autonomy:MaxConsecutiveFailures` | 3 | Session failure streak; minimum 1. |
| `Autonomy:ProposalPassBudgetUsd` | 0.50 | Minimum remaining budget required to start the pass. |
| `Autonomy:ProposalTtlDays` | 30 | A `Proposed` proposal expires after this age. |
| `Autonomy:MaxOpenProposalsPerProject` | 20 | Project-level open-proposal cap. |

Other limits:

- One active session per project; one session per occurrence; one report per session.
- `DurationMinutes` 5–480; `IntervalMinutes` 15–10080; `MaxProposals` 0–10; findings/proposals
  bounded; report size capped at 256 KB (truncation rules in §11.5).
- A schedule may be recurring indefinitely, but no **session** is unbounded: every occurrence has
  its own duration and cap, and cumulative spend is bounded by the project and daily budgets. A
  schedule with no end still stops when its budget or project budget is exhausted and auto-pauses
  after repeated budget skips.
- A proposal approval creates exactly one task. It does not create a schedule, a session or an
  agent.
- A `Proposed` proposal older than `Autonomy:ProposalTtlDays` (default 30) becomes `Expired` with a
  supervisor decision. Expiry is not an approval and does not create a task; it bounds the open
  proposal backlog.

### 8.3 Idempotency keys

| Operation | Key | Behaviour on duplicate |
|---|---|---|
| Create session for an occurrence | `autonomy:session:{scheduleId:N}:{occurrenceAtUtc:yyyyMMddTHHmmssZ}` | Return the existing session; never start a second. |
| Advance schedule after an occurrence | CAS on `NextOccurrenceAtUtc` plus `Version` | Losing writer sees 0 rows and no-ops. |
| Create a proposal | `autonomy:proposal:{sessionId:N}:{ordinal}` | Return the existing proposal. |
| Approve a proposal | `autonomy:decision:proposal.approved:{proposalId:N}` | Return the same task and decision; never create a second task. |
| Reject a proposal | `autonomy:decision:proposal.rejected:{proposalId:N}` | Same decision is a no-op; a different state is `409`. |
| Stop a session | `autonomy:decision:session.stopped:{sessionId:N}` | Same actor/reason is a no-op; a second human stop is idempotent. |
| Schedule update | `Version` optimistic concurrency | Stale `Version` is `409 stale_schedule`; no partial write. |
| Enable/pause/resume/cancel | State CAS plus decision key `autonomy:decision:schedule.{action}:{scheduleId:N}:{version}` | The second identical action is a no-op with the current row. |
| Report | `reportId = sessionId`, one per session | Re-read returns the stored report; regeneration never overwrites a successful report. |

Keys are stored as `varchar(200)` with a unique index; they are derived, never client-supplied. A
client-supplied `Idempotency-Key` header is accepted only for proposal decisions and is combined
with the server key; it cannot override the target.

## 9. API surface

All endpoints are under `/api/autonomy`, return JSON, use the app's existing error envelope and are
unauthenticated local/LAN control surfaces until the M5 auth boundary, like `/api/loop` and
`/api/runs/{id}/review`. They must not be exposed publicly before auth. Mutations require an
explicit actor; the API always records `human` for these endpoints. An agent token, worker token or
supervisor caller cannot call a decision endpoint.

### 9.1 Endpoints

| Method | Path | Purpose |
|---|---|---|
| `GET` | `/api/autonomy/schedules?projectId=` | List schedules for a project, newest first, with next occurrence and last session summary. |
| `POST` | `/api/autonomy/schedules` | Create a schedule. Defaults to `Enabled`; `draft: true` creates a `Draft` that must be enabled. `201` with the schedule; `400` validation; `409 autonomy_requires_human_review`. |
| `GET` | `/api/autonomy/schedules/{id}` | Schedule detail, next five occurrences, last sessions. |
| `PUT` | `/api/autonomy/schedules/{id}` | Update cadence/limits. Requires `version`; `409 stale_schedule`; refused while a session is active. |
| `DELETE` | `/api/autonomy/schedules/{id}` | Cancel (soft). Keeps sessions/reports/decisions. `409 schedule_busy` while active unless `?stop=true`. |
| `POST` | `/api/autonomy/schedules/{id}/enable` | `Draft`/`Paused` → `Enabled`. Re-checks D-4. |
| `POST` | `/api/autonomy/schedules/{id}/pause` | `Enabled` → `Paused`; no new occurrences. |
| `POST` | `/api/autonomy/schedules/{id}/resume` | `Paused` → `Enabled`; next occurrence strictly after now. |
| `POST` | `/api/autonomy/schedules/{id}/cancel` | `Draft`/`Enabled`/`Paused` → `Cancelled`. |
| `POST` | `/api/autonomy/schedules/preview` | Next five occurrences for an unsaved cadence; no write. |
| `GET` | `/api/autonomy/sessions?projectId=&scheduleId=&limit=` | Occurrence history, newest first. |
| `GET` | `/api/autonomy/sessions/{id}` | Session state, stop reason, budget, links, report availability. |
| `POST` | `/api/autonomy/sessions/{id}/stop` | Human Stop. `Scheduled` → `Cancelled`; `Starting`/`Running`/`Finalizing` → `Stopped`. Idempotent. |
| `GET` | `/api/autonomy/sessions/{id}/report` | `autonomy-report/v1` JSON. `404` if no session; `409 report_not_ready` while non-terminal; `500 report_failed` if generation failed. |
| `POST` | `/api/autonomy/sessions/{id}/reviewed` | Human acknowledges a terminal report; records `report.reviewed`; no state change; idempotent. |
| `GET` | `/api/autonomy/sessions/{id}/proposals` | Proposals for a session, ordered by `Ordinal`. |
| `POST` | `/api/autonomy/proposals/{id}/approve` | Human approval; creates one `TaskItem`; returns the task link and the decision. |
| `POST` | `/api/autonomy/proposals/{id}/reject` | Human rejection with required feedback; no task. |
| `GET` | `/api/autonomy/decisions?projectId=&sessionId=&limit=` | Decision history, newest first. |

Review decisions are **not** proxied here. The report links to `/runs/{runId}` and the existing
`POST /api/runs/{runId}/review/decision`; that endpoint and `ReviewDecisionCoordinator` remain the
only review path.

### 9.2 Request and response examples

Create a weekly schedule:

```http
POST /api/autonomy/schedules
Content-Type: application/json

{
  "projectId": "0193a5d0-2c4b-7a1f-9e8d-6b3c5a2f1d00",
  "name": "Weeknight maintenance",
  "cadence": "Weekly",
  "timeZoneId": "Europe/Prague",
  "startsAtUtc": "2026-12-07T00:30:00Z",
  "localStartTime": "01:30",
  "daysOfWeek": [1, 4],
  "durationMinutes": 60,
  "budgetCapUsd": "5.00",
  "maxProposals": 3
}
```

`201 Created`:

```json
{
  "id": "0193a5d1-4e6f-7a2b-8c3d-5e7f9a1b2c44",
  "projectId": "0193a5d0-2c4b-7a1f-9e8d-6b3c5a2f1d00",
  "name": "Weeknight maintenance",
  "state": "Enabled",
  "version": 1,
  "cadence": {
    "kind": "Weekly",
    "timeZoneId": "Europe/Prague",
    "timeZoneDisplayName": "(UTC+01:00) Prague",
    "startsAtUtc": "2026-12-07T00:30:00Z",
    "localStartTime": "01:30",
    "daysOfWeek": [1, 4],
    "intervalMinutes": null,
    "endsAtUtc": null,
    "maxOccurrences": null
  },
  "session": {
    "durationMinutes": 60,
    "budgetCapUsd": "5.00",
    "maxProposals": 3
  },
  "nextOccurrenceAtUtc": "2026-12-07T00:30:00Z",
  "nextOccurrences": [
    {
      "atUtc": "2026-12-07T00:30:00Z",
      "atLocal": "2026-12-07T01:30:00+01:00",
      "dstAdjustment": "None",
      "requestedLocalTime": "01:30",
      "effectiveLocalTime": "01:30"
    }
  ],
  "lastSession": null,
  "createdAt": "2026-12-06T18:00:00Z",
  "updatedAt": "2026-12-06T18:00:00Z"
}
```

Approve a proposal:

```http
POST /api/autonomy/proposals/0193a5e2-1f5d-7b3e-8a1c-4d2f6e9b0c11/approve
Content-Type: application/json

{
  "title": "Fix flaky queue test",
  "description": "Stabilise the retry backoff assertion.",
  "acceptanceCriteria": "The test passes 20 consecutive runs on CI.",
  "priority": 2,
  "roleId": "0193a4c0-1111-7222-8333-444455556666",
  "feedback": "Keep the existing test names."
}
```

`200 OK`:

```json
{
  "proposalId": "0193a5e2-1f5d-7b3e-8a1c-4d2f6e9b0c11",
  "state": "Promoted",
  "taskId": "0193a5f1-3d2c-7e4f-9a6b-8c0d2e4f6a88",
  "taskUrl": "/?task=0193a5f1-3d2c-7e4f-9a6b-8c0d2e4f6a88",
  "decisionId": "0193a5f2-5a6b-7c8d-9e0f-1a2b3c4d5e66",
  "decidedAt": "2026-12-07T08:12:44Z"
}
```

`taskUrl` is `/?task=<taskId>`; the board selects and scrolls to that task (A5 adds the deep
link). The report uses the same link.

Reject a proposal: same body with `feedback` required and no edits; `200` with
`state: "Rejected"` and the decision id.

Stop a session:

```http
POST /api/autonomy/sessions/0193a5e0-9b7a-7c2d-8f41-1a6e3d5c7b22/stop
Content-Type: application/json

{ "reason": "Stopping before the deploy window." }
```

`200` returns the re-read session with `state: "Stopped"`, `stopReason: "HumanStop"` and
`reportReady: true` (or `false` until finalization).

### 9.3 Error codes

| HTTP | Code | When |
|---|---|---|
| `400` | `invalid_schedule` | Cadence fields, duration, interval, weekdays, ends, max occurrences. |
| `400` | `invalid_timezone` | Unknown or ambiguous timezone id. |
| `400` | `invalid_budget` | Negative, above the host max, or non-finite cap. |
| `400` | `invalid_proposal` | Title/description/acceptance/priority/role invalid. |
| `400` | `invalid_decision` | Missing feedback on reject, unknown decision. |
| `404` | `schedule_not_found`, `session_not_found`, `proposal_not_found` | Unknown id, including a project-scoped id from another project. |
| `409` | `autonomy_requires_human_review` | D-4; includes the exact blocking message. |
| `409` | `protected_branch` | Project default branch is `main`/`master`. |
| `409` | `schedule_busy` | Update/delete while a session is active. |
| `409` | `stale_schedule` | `Version` conflict. |
| `409` | `session_not_running` | Stop on a terminal session. |
| `409` | `proposal_not_pending` | Approve/reject on a decided proposal. |
| `409` | `proposal_already_decided` | Opposite decision. |
| `409` | `report_not_ready` | Report requested on a non-terminal session. |
| `409` | `session_not_terminal` | Report acknowledgment requested before the session is terminal. |
| `409` | `schedule_not_editable` | Terminal schedule. |
| `500` | `report_failed` | Report generation failed; the session is terminal and the error is visible. |

An invalid request changes nothing. Every successful mutation re-reads the persisted row and returns
it; the API never returns an optimistic value.

### 9.4 Actor and concurrency rules

- Create/update/pause/resume/cancel/approve/reject/stop are `human`-actor endpoints. A worker
  bearer token or an agent cookie is rejected with `403 human_only` before any read.
- The API and the UI use the same service (`AutonomyService`), so an action has one validation
  path and one idempotency path.
- All writes use conditional updates or `Version` CAS. A concurrent duplicate is a successful
  no-op where the operation is idempotent, otherwise `409`.
- A schedule pause/cancel while a session is `Starting`/`Running`/`Finalizing` first stops that
  session with `HumanStop` (human actor), then transitions the schedule; a failed stop leaves the
  schedule unchanged. Updating a schedule that has an active session is `409 schedule_busy`; a
  delete needs `?stop=true`.
- A human Stop on one session does **not** pause or cancel the schedule. The schedule remains
  `Enabled` and its next occurrence starts normally; only a schedule pause/cancel changes the
  recurrence.
- No endpoint accepts a timezone offset without an id; no endpoint accepts a raw UTC occurrence for
  a local cadence. The calculator is the only resolver.

## 10. UI surface

### 10.1 Navigation and pages

Add **Autonomy** to the main navigation between Runs and Projects (`/autonomy`). The page follows
the existing board/settings visual language (`docs/UI_POLISH.md`), uses the same cards, type scale
and dark/light themes, and is server-rendered through Blazor with no optimistic state.

| Route | Page | Content |
|---|---|---|
| `/autonomy` | Schedule list | Cards: name, state pill, cadence summary (local time + zone), next occurrence (local with UTC tooltip), last session state/stop reason, spend/cap, `...` menu. Empty state with a **New schedule** button. A blocking banner appears when the project is in Autonomous review mode. |
| `/autonomy/new` (or modal) | Schedule form | Name, cadence selector (Once / Every N minutes / Daily / Weekly), timezone picker with search, local time, weekday toggles, duration, budget cap, max proposals, optional end/max occurrences. Live **next five occurrences** preview with DST labels. Save disabled in Autonomous review mode with the blocking message. |
| `/autonomy/{scheduleId}` | Schedule detail | Edit, pause/resume/cancel, occurrence table (newest first) with state, stop reason, spend, proposals, report link; decision history. A running session shows a live **Stop session** button with confirmation. |
| `/autonomy/sessions/{sessionId}` | Session report | The `autonomy-report/v1` view: headline, stop reason/detail, budget, work by origin, **Awaiting your review** cards (open the existing review panel), proposals with **Approve**/**Reject**, decisions, warnings, links. The raw JSON is downloadable. |

### 10.2 The report page is the approval surface

D-1 means the report is where a human acts:

- **Proposals.** Each `Proposed` proposal renders a card with title, rationale, acceptance criteria,
  suggested role/priority, estimated budget and two buttons. **Approve** opens a dialog with editable
  title, description, acceptance criteria, priority, role and optional feedback; the dialog shows
  the exact task that will be created. **Reject** requires feedback. Both call §9.1, then re-read and
  render the persisted state. On approve, the card becomes `Promoted` with a link to the created
  task; on reject it becomes `Rejected` with the feedback.
- **Review-pending runs.** Each reviewer-approved run in `Review` renders a compact card with the
  reviewer verdict, finding count, commit and verify badge, and an **Open review** button. The button
  opens the **existing** `ReviewPanel` in a drawer (same component, same `POST
  /api/runs/{runId}/review/decision`, same `ReviewDecisionCoordinator`). The report does not
  reimplement approve/reject and does not add a second decision path. After a decision the card
  re-reads and shows the persisted decision.
- **Reviewer rejects/errors.** The report lists them as automatic retries, not human decisions, and
  explains the next attempt. No approve button is shown; this preserves the existing review
  semantics.
- **Mark reviewed.** A terminal report has a **Mark reviewed** button. It records
  `report.reviewed` with the human actor and an optional note, and renders “Reviewed by … at …”.
  It changes no task, session or schedule state; it is the human's acknowledgment that the report
  was read, even when there are no proposals or review decisions.

### 10.3 Blocking message in Autonomous review mode

The banner is shown in the schedule list, the schedule form, the schedule detail and the session
report when the project mode is Autonomous. The exact text is the D-4 message; it is not
paraphrased. The form's **Enable**/**Save** actions are disabled with `aria-disabled="true"` and an
explicit explanation; the API would return `409`, so the UI never sends a doomed request. A session
that was skipped for this reason renders the same message in its report, with a **Go to Settings**
link.

The schedule list also shows a persistent badge **Human review required** on every enabled schedule
so the constraint is visible before an occurrence fails.

### 10.4 Board and office projection

`DashboardSnapshot` gains one optional member:

```csharp
public sealed record AutonomyStatus(
    Guid SessionId,
    Guid ScheduleId,
    string ScheduleName,
    string TimeZoneId,
    DateTimeOffset OccurrenceAtUtc,
    DateTimeOffset EndsAtUtc,
    decimal SpendUsd,
    decimal BudgetCapUsd,
    AutonomySessionState State);
```

- `DashboardService` reads the project's active session in the same snapshot query and returns
  `null` when there is none. No demo data and no inferred state.
- The board supervisor card shows `Autonomy · <schedule name> · ends HH:mm <zone>` with a link to
  the session report only when the row exists and is `Starting`/`Running`/`Finalizing`.
- The office sidebar shows the same badge and link. The office still invents nothing: no session
  row, no badge.
- A stop/finalize removes the badge on the next snapshot; the UI never keeps a stale “running”
  label after the persisted state changed.

### 10.5 UI behaviour rules

- No optimistic success. Every action re-reads the persisted row and shows the real state or the
  typed error.
- Loading disables the action; a double click sends one request and the second is an idempotent
  no-op.
- Empty states are explicit: “No autonomy schedules yet.”, “No occurrences yet.”, “No proposals
  were generated.”, “This session has no report yet.”
- Status is text plus colour, never colour alone. Focus is visible, the blocking banner is
  `role="alert"`, and the report headings form a correct hierarchy.
- The schedule form preview labels DST cases in words: “Shifted forward from 02:30 to 03:00 (DST
  gap)” and “Ambiguous time; the first occurrence is used”. A preview row shows local and UTC.
- The report is readable at 1024, 1280 and 1440 px; tables scroll horizontally rather than
  overflowing the card. The existing responsive shell and `lg` sidebar rules apply.
- No native file picker or File Explorer is opened by any autonomy surface.

## 11. `autonomy-report/v1`

### 11.1 Contract

`autonomy-report/v1` is a JSON object. It is immutable once written and is served by
`GET /api/autonomy/sessions/{id}/report`. The normative contract is this section: the field table,
the example and the schema rules. Unknown fields must be ignored by clients. Additive fields are
allowed within v1; removing, renaming or changing the type of a field requires `autonomy-report/v2`
and a new column/version, never an in-place rewrite.

Top-level fields (all are always present; `null` means “not available”, never a missing key):

| Field | Type | Required | Notes |
|---|---|---|---|
| `schema` | string const `autonomy-report/v1` | yes | Version marker. |
| `reportId` | uuid string | yes | Equal to the session id. |
| `reportVersion` | integer | yes | Starts at 1; a regenerated report never overwrites a successful one. |
| `generatedAt` | RFC 3339 UTC string | yes | Session `FinalizedAt`; ends with `Z`. |
| `schedule` | object | yes | `id`, `name`, `cadence`, `timeZoneId`, `timeZoneDisplayName`, `occurrenceAtUtc`, `occurrenceAtLocal`, `dstAdjustment`, `requestedLocalTime`, `effectiveLocalTime`. |
| `session` | object | yes | `id`, `state`, `stopReason`, `stopDetail`, `startedAt`, `endedAt`, `durationSeconds`, `startedLateSeconds`, `loopStartedBySession`. `durationSeconds` is the active window (`StartedAt` to `min(EndsAtUtc, terminal time)`), not the finalization latency. |
| `supervisor` | object | yes | `loopStatusAtStart`, `loopStatusAtEnd`, `loopStopReasonAtEnd`, `activeSessionIdAtEnd` (always `null` in a completed report). |
| `budget` | object | yes | `capUsd`, `spendUsd`, `proposalSpendUsd`, `totalSpendUsd`, `projectLimitUsd`, `dailyLimitUsd`, `projectSpendUsd`, `dailySpendUsd`, `stoppedAtCap`, `overshootUsd`. Money is a decimal string. |
| `humanQueue` | object | yes | `emptyAtProposalTime`, `depthAtProposalTime`, `ready`, `running`, `review`, `blocked`, `backlog`, `depthAtReportTime`. |
| `work` | object | yes | Counters and arrays; see §11.2. |
| `proposals` | object | yes | `allowed`, `suppressionReason`, `suppressionDetail`, `maxProposals`, `generated`, `droppedByMax`, `droppedByOpenCap`, `passCostUsd`, `items[]`; see §11.3. |
| `decisionsRequired` | array | yes | Zero or more `{ kind, targetId, title, url }`; `kind` is `proposal.approve` or `review.decide`. |
| `decisions` | array | yes | Recorded human/supervisor decisions relevant to the session; see §11.4. |
| `warnings` | array | yes | `{ code, message }`; stable codes, human-readable message, no secrets. |
| `links` | object | yes | `board`, `schedule`, `session`, `report` (relative app paths). |
| `metrics` | object | yes | `wallClockSeconds`, `runsStarted`, `runsSucceeded`, `runsFailed`, `runsTimedOut`, `tokens`, `costUsd`. |

Validation contract:

- Every key in the table above is required. A missing key is a producer bug, not an empty value.
- `schema` is the literal `autonomy-report/v1`; `reportId` is a UUID string equal to the session id;
  `reportVersion` is an integer `>= 1`.
- Every timestamp is RFC 3339 UTC ending in `Z`; every local occurrence is ISO 8601 with an offset.
- Every money value matches `^-?[0-9]+\.[0-9]{2,4}$` and is a JSON string. Counters are
  non-negative integers unless explicitly marked nullable.
- Enums are closed sets listed in this document. A new enum value is additive within v1 only when
  clients ignore unknown values; a removed or renamed value requires v2.
- Unknown fields are ignored by clients. A producer may add an optional field within v1; it may
  never remove, rename or change the type of an existing field in place.
- Arrays contain the object shapes in §11.2–§11.4. Empty arrays are `[]`, never `null`.
- A4 checks in a JSON Schema generated from the DTO and asserts the complete example below against
  it, so the doc and the serializer cannot drift.

Warning codes in v1 (the message is human-readable; the code is stable):
`autonomy_review_mode_blocked`, `human_queue_not_empty`, `proposal_pass_failed`,
`max_open_proposals`, `budget_exhausted`, `report_truncated`, `run_outlived_session`,
`review_mode_changed`, `policy_violation`, `missing_orchestrator`, `host_shutdown`.

### 11.2 `work`

```json
{
  "runsStarted": 3,
  "runsSucceeded": 2,
  "runsFailed": 1,
  "runsTimedOut": 0,
  "tasksCompleted": 2,
  "tasksBlocked": 1,
  "tasksInReview": 0,
  "byOrigin": {
    "human": { "runsStarted": 2, "runsSucceeded": 2, "runsFailed": 0, "costUsd": "0.94" },
    "autonomy": { "runsStarted": 1, "runsSucceeded": 0, "runsFailed": 1, "costUsd": "0.48" }
  },
  "completed": [
    {
      "taskId": "0193a4c1-1a2b-7c3d-8e4f-5a6b7c8d9e00",
      "title": "Fix flaky queue test",
      "origin": "human",
      "status": "Done",
      "runId": "0193a4d2-2b3c-7d4e-9f50-6a7b8c9d0e11",
      "runStatus": "Succeeded",
      "attempt": 1,
      "commitSha": "9f2c1ab",
      "branch": "atrium/0193a4c1",
      "verifyExitCode": 0,
      "costUsd": "0.47",
      "startedAt": "2026-12-06T23:31:00Z",
      "endedAt": "2026-12-06T23:52:00Z"
    }
  ],
  "blocked": [],
  "inReview": [
    {
      "taskId": "0193a4c3-3c4d-7e5f-8a61-7b8c9d0e1f22",
      "title": "Stabilise the retry backoff assertion",
      "origin": "autonomy",
      "runId": "0193a4d4-4d5e-7f60-9b72-8c9d0e1f2a33",
      "reviewVerdict": "approve",
      "reviewUrl": "/runs/0193a4d4-4d5e-7f60-9b72-8c9d0e1f2a33"
    }
  ],
  "inFlightAtReport": []
}
```

Work item fields: `taskId`, `title`, `origin` (`human`/`autonomy`), `status`, `runId`, `runStatus`,
`attempt`, `commitSha` (short), `branch`, `verifyExitCode`, `costUsd`, `startedAt`, `endedAt`.
`inReview` additionally carries `reviewVerdict` (nullable while the reviewer has not run) and
`reviewUrl`. `inFlightAtReport` carries `runId`, `taskId`, `runStatus`, `startedAt`,
`estimatedRemainingUsd` (nullable) and a warning.

A work item is a **run started inside the session window**. A task is grouped by that run, so a task
whose run started before the window is not session work even if it completes during the window.
`tasksCompleted`, `tasksBlocked` and `tasksInReview` are the lengths of the three arrays, and the
`byOrigin.costUsd` values sum to `budget.spendUsd` for terminal runs. This keeps the counters and
the arrays derived from one query.

### 11.3 `proposals`

```json
{
  "allowed": true,
  "suppressionReason": null,
  "suppressionDetail": null,
  "maxProposals": 3,
  "generated": 2,
  "droppedByMax": 0,
  "droppedByOpenCap": 0,
  "passCostUsd": "0.08",
  "items": [
    {
      "id": "0193a5e2-1f5d-7b3e-8a1c-4d2f6e9b0c11",
      "ordinal": 1,
      "title": "Fix flaky queue test",
      "description": "Stabilise the retry backoff assertion.",
      "acceptanceCriteria": "The test passes 20 consecutive runs on CI.",
      "rationale": "The last three sessions logged the same flaky failure.",
      "priority": 2,
      "role": "Programmer",
      "estimatedBudgetUsd": "1.00",
      "state": "Proposed",
      "taskId": null,
      "createdAt": "2026-12-07T01:00:00Z"
    }
  ]
}
```

`suppressionReason` is `null` or one of `human_queue_not_empty`, `max_proposals`,
`max_open_proposals`, `budget_exhausted`, `proposal_pass_failed`, `no_orchestrator`. `allowed`
is false exactly when the pass did not run for a policy/limit reason; `items` is then `[]`.
`max_proposals` is used when `MaxProposals` is zero (the pass is disabled); when the pass runs and
returns more than the cap, `allowed` stays true, `items` is capped and `droppedByMax` counts the
extras. `max_open_proposals` means the project cap left no room for a new proposal.

### 11.4 `decisions`

```json
{
  "decisionId": "0193a5f2-5a6b-7c8d-9e0f-1a2b3c4d5e66",
  "kind": "proposal.approved",
  "actor": "human",
  "at": "2026-12-07T08:12:44Z",
  "targetId": "0193a5e2-1f5d-7b3e-8a1c-4d2f6e9b0c11",
  "feedback": "Keep the existing test names.",
  "taskId": "0193a5f1-3d2c-7e4f-9a6b-8c0d2e4f6a88"
}
```

`decisions` is the projection of `AutonomyDecision` rows only. A review decision is an `Approvals`
row with a `review.decision` payload; it is projected into `work.inReview` and the embedded review
panel, not duplicated in this array. `decisionsRequired` is the list of actions the report is asking
a human to take; `decisions` is what was already decided.

### 11.5 Stability, ordering and size

- All timestamps are RFC 3339 UTC with `Z`; local occurrence strings are ISO 8601 with offset.
- Money fields are decimal strings (`"0.00"`), never JSON numbers; clients parse with a decimal
  type, not a float.
- Arrays are sorted deterministically: `work.completed` by `endedAt` then id; `work.blocked` by
  `endedAt` then id; `work.inReview` by `reviewVerdict` (`approve` first) then task id;
  `proposals.items` by `ordinal`; `decisions` by `at` then id; `warnings` by code then message.
- Counters are computed from the same query as the arrays, so `runsStarted` equals the number of
  work items plus in-flight runs.
- The report is capped at 256 KB. If it would exceed the cap: keep all counters and scalars, cap
  `work.completed`/`blocked`/`inReview` at 50 each, `proposals.items` at 20, `decisionsRequired` at
  20, `decisions` at 50 and `warnings` at 20; set `warnings` entries with code `report_truncated`
  and the dropped counts. Never truncate a JSON object mid-field.
- No secrets, tokens, absolute host paths, prompts or raw chain-of-thought. Worktree paths are
  omitted; branches and short commits are included.
- The report is derived from persisted rows only. It never calls OpenCode at read time.
- A `null` field means “not applicable/unknown”. An empty array means “none”. A string is never used
  for a numeric field.

### 11.6 Complete example

```json
{
  "schema": "autonomy-report/v1",
  "reportId": "0193a5e0-9b7a-7c2d-8f41-1a6e3d5c7b22",
  "reportVersion": 1,
  "generatedAt": "2026-12-07T02:05:12Z",
  "schedule": {
    "id": "0193a5d1-4e6f-7a2b-8c3d-5e7f9a1b2c44",
    "name": "Weeknight maintenance",
    "cadence": "Weekly",
    "timeZoneId": "Europe/Prague",
    "timeZoneDisplayName": "(UTC+01:00) Prague",
    "occurrenceAtUtc": "2026-12-07T00:30:00Z",
    "occurrenceAtLocal": "2026-12-07T01:30:00+01:00",
    "dstAdjustment": "None",
    "requestedLocalTime": "01:30",
    "effectiveLocalTime": "01:30"
  },
  "session": {
    "id": "0193a5e0-9b7a-7c2d-8f41-1a6e3d5c7b22",
    "state": "Completed",
    "stopReason": "EndTimeReached",
    "stopDetail": "Session window ended at 2026-12-07T01:30:00Z.",
    "startedAt": "2026-12-07T00:30:04Z",
    "endedAt": "2026-12-07T02:05:12Z",
    "durationSeconds": 3596,
    "startedLateSeconds": 4,
    "loopStartedBySession": true
  },
  "supervisor": {
    "loopStatusAtStart": "Stopped",
    "loopStatusAtEnd": "Stopped",
    "loopStopReasonAtEnd": "AutonomyEnded",
    "activeSessionIdAtEnd": null
  },
  "budget": {
    "capUsd": "5.00",
    "spendUsd": "1.42",
    "proposalSpendUsd": "0.08",
    "totalSpendUsd": "1.50",
    "projectLimitUsd": "25.00",
    "dailyLimitUsd": "10.00",
    "projectSpendUsd": "6.20",
    "dailySpendUsd": "2.10",
    "stoppedAtCap": false,
    "overshootUsd": "0.00"
  },
  "humanQueue": {
    "emptyAtProposalTime": true,
    "depthAtProposalTime": 0,
    "ready": 0,
    "running": 0,
    "review": 0,
    "blocked": 0,
    "backlog": 0,
    "depthAtReportTime": 0
  },
  "work": {
    "runsStarted": 3,
    "runsSucceeded": 2,
    "runsFailed": 1,
    "runsTimedOut": 0,
    "tasksCompleted": 2,
    "tasksBlocked": 1,
    "tasksInReview": 0,
    "byOrigin": {
      "human": { "runsStarted": 2, "runsSucceeded": 2, "runsFailed": 0, "costUsd": "0.94" },
      "autonomy": { "runsStarted": 1, "runsSucceeded": 0, "runsFailed": 1, "costUsd": "0.48" }
    },
    "completed": [
      {
        "taskId": "0193a4c1-1a2b-7c3d-8e4f-5a6b7c8d9e00",
        "title": "Fix flaky queue test",
        "origin": "human",
        "status": "Done",
        "runId": "0193a4d2-2b3c-7d4e-9f50-6a7b8c9d0e11",
        "runStatus": "Succeeded",
        "attempt": 1,
        "commitSha": "9f2c1ab",
        "branch": "atrium/0193a4c1",
        "verifyExitCode": 0,
        "costUsd": "0.47",
        "startedAt": "2026-12-07T00:31:00Z",
        "endedAt": "2026-12-07T00:52:00Z"
      },
      {
        "taskId": "0193a4c2-2b3c-7d4e-8f50-6a7b8c9d0e22",
        "title": "Regenerate the API client",
        "origin": "human",
        "status": "Done",
        "runId": "0193a4d3-3c4d-7e5f-9a61-7b8c9d0e1f33",
        "runStatus": "Succeeded",
        "attempt": 1,
        "commitSha": "b71e0d4",
        "branch": "atrium/0193a4c2",
        "verifyExitCode": 0,
        "costUsd": "0.47",
        "startedAt": "2026-12-07T00:53:00Z",
        "endedAt": "2026-12-07T01:09:00Z"
      }
    ],
    "blocked": [
      {
        "taskId": "0193a4c5-5e6f-7a71-8b83-9c0d1e2f3a44",
        "title": "Update the change log",
        "origin": "autonomy",
        "status": "Blocked",
        "runId": "0193a4d6-6f70-7b82-9c94-0d1e2f3a4b55",
        "runStatus": "Failed",
        "attempt": 3,
        "commitSha": null,
        "branch": "atrium/0193a4c5",
        "verifyExitCode": 1,
        "costUsd": "0.48",
        "startedAt": "2026-12-07T01:10:00Z",
        "endedAt": "2026-12-07T01:24:00Z"
      }
    ],
    "inReview": [],
    "inFlightAtReport": []
  },
  "proposals": {
    "allowed": true,
    "suppressionReason": null,
    "suppressionDetail": null,
    "maxProposals": 3,
    "generated": 2,
    "droppedByMax": 0,
    "droppedByOpenCap": 0,
    "passCostUsd": "0.08",
    "items": [
      {
        "id": "0193a5e2-1f5d-7b3e-8a1c-4d2f6e9b0c11",
        "ordinal": 1,
        "title": "Fix flaky queue test",
        "description": "Stabilise the retry backoff assertion.",
        "acceptanceCriteria": "The test passes 20 consecutive runs on CI.",
        "rationale": "The last three sessions logged the same flaky failure.",
        "priority": 2,
        "role": "Programmer",
        "estimatedBudgetUsd": "1.00",
        "state": "Proposed",
        "taskId": null,
        "createdAt": "2026-12-07T02:00:00Z"
      },
      {
        "id": "0193a5e3-2a6b-7c4d-9e0f-3b5c7d9e1f22",
        "ordinal": 2,
        "title": "Add a retry budget metric",
        "description": "Expose the retry count and backoff spend on the run page.",
        "acceptanceCriteria": "The run page shows the retry count and backoff spend from persisted rows.",
        "rationale": "Retry spend is currently only visible in the run log.",
        "priority": 3,
        "role": "Programmer",
        "estimatedBudgetUsd": "1.50",
        "state": "Proposed",
        "taskId": null,
        "createdAt": "2026-12-07T02:00:00Z"
      }
    ]
  },
  "decisionsRequired": [
    {
      "kind": "proposal.approve",
      "targetId": "0193a5e2-1f5d-7b3e-8a1c-4d2f6e9b0c11",
      "title": "Fix flaky queue test",
      "url": "/autonomy/sessions/0193a5e0-9b7a-7c2d-8f41-1a6e3d5c7b22"
    },
    {
      "kind": "proposal.approve",
      "targetId": "0193a5e3-2a6b-7c4d-9e0f-3b5c7d9e1f22",
      "title": "Add a retry budget metric",
      "url": "/autonomy/sessions/0193a5e0-9b7a-7c2d-8f41-1a6e3d5c7b22"
    }
  ],
  "decisions": [],
  "warnings": [],
  "links": {
    "board": "/",
    "schedule": "/autonomy/0193a5d1-4e6f-7a2b-8c3d-5e7f9a1b2c44",
    "session": "/autonomy/sessions/0193a5e0-9b7a-7c2d-8f41-1a6e3d5c7b22",
    "report": "/api/autonomy/sessions/0193a5e0-9b7a-7c2d-8f41-1a6e3d5c7b22/report"
  },
  "metrics": {
    "wallClockSeconds": 3596,
    "runsStarted": 3,
    "runsSucceeded": 2,
    "runsFailed": 1,
    "runsTimedOut": 0,
    "tokens": 48210,
    "costUsd": "1.50"
  }
}
```

## 12. Safety rules

These are invariants, not guidelines. Each has an enforcement point and a negative test.

| # | Rule | Enforcement |
|---|---|---|
| **S-1** | **Manual approval only.** No autonomy code approves a proposal, a review or a merge. | Autonomy services have no `IReviewDecisionCoordinator.DecideAsync` call. Proposal approval requires `actor=human` and a task id in one transaction. An architecture test scans the autonomy namespaces for forbidden calls and for `DecisionKind=Approve` with a non-human actor. |
| **S-2** | **Human review mode required.** | Create/enable/occurrence preflight and the supervisor session gate check `Project.ReviewMode == Human`. The API returns `409 autonomy_requires_human_review`; the UI disables the action and shows the exact message. |
| **S-3** | **Autonomy-linked work is never auto-approved.** | `ReviewPolicyGate`/`ReviewDecisionCoordinator` refuses an autonomy-linked run in Autonomous mode with `TaskStopReason.AutonomyRequiresHumanReview` and a `review.decision` with `ErrorCode="AutonomyRequiresHumanReview"`. It does not merge and does not wait silently. |
| **S-4** | **Never `main`/`master`.** | The existing merge refuses `ProtectedBranch`. Autonomy additionally refuses a project whose default branch is `main`/`master` at schedule create/enable. Autonomy has no merge method. |
| **S-5** | **No bypassing review.** | Every task goes `Running → Review → human decision → Done`. Autonomy cannot write `Done`, `Review`, `CommitSha` or a merge. The only task transition autonomy touches is the session's active pointer; the existing executor/lifecycle still owns the task transitions. |
| **S-6** | **Agents may fix their own failing tests or verification; they must not merge or push.** | The autonomy prompt adds a hard boundary: no `git push`, no `git merge`, no `git rebase`, no branch deletion, no tags, no remote configuration and no review-mode change. The run environment has `GIT_TERMINAL_PROMPT=0`, no askpass, and a managed pre-push hook that rejects every push from an autonomy worktree. A push/merge attempt is a `PolicyViolation`: the task blocks, the session stops, and a decision row records it. The only permitted recovery is fixing the failing test or verify command inside the run worktree. |
| **S-7** | **Bounded spend.** | Required finite `BudgetCapUsd`; a host ceiling; the existing project/daily gates unchanged; zero allowed; negative rejected; the cap stops new claims at equality; overshoot bounded by one in-flight run and reported. No schedule can authorize spend beyond the project budget. |
| **S-8** | **Bounded session.** | Required `DurationMinutes` 5–480; host max 480; no new claims after `EndsAtUtc`; one occurrence per row; no catch-up storm. |
| **S-9** | **One active session per project.** | Partial unique index plus the preflight check. A second due schedule is `Skipped`, not queued. |
| **S-10** | **No human-stop override.** | Autonomy never starts a loop stopped by `StoppedByHuman`, `PausedByHuman`, `BudgetExhausted` or `RepeatedFailure`. It never resumes a Paused loop. A human Pause/Stop clears the active session pointer. |
| **S-11** | **No fake state.** | `DashboardService` reads the persisted session row; no row means no badge. The report is built from persisted rows, never from a model's memory. |
| **S-12** | **No secrets.** | Reports, decisions, prompts and logs exclude tokens, passwords, absolute host paths and provider credentials. Provider keys remain in OpenCode configuration. |
| **S-13** | **No new provider.** | The proposal pass uses the project's existing Orchestrator role/model. Autonomy adds no provider, SDK, API key or sidecar. |
| **S-14** | **Audit is durable.** | Every human decision and every automatic skip/stop/report writes an `AutonomyDecision` row; terminal sessions keep their report; schedules are cancelled, not deleted. |

## 13. Failure modes

| Failure | Detection | Behaviour | Evidence |
|---|---|---|---|
| Invalid timezone at create | Resolver throws/returns false | `400 invalid_timezone`; nothing written. | API error, no row. |
| DST gap | `TimeZoneInfo.IsInvalidTime` | Shift forward to the first valid instant; one occurrence. | `DstAdjustment=GapShiftForward`; report local/effective times. |
| DST overlap | `TimeZoneInfo.IsAmbiguousTime` | Use the earlier instant; one occurrence. | `DstAdjustment=OverlapFirst`. |
| Scheduler offline for several occurrences | Due time older than grace | One `Expired` row with `MissedCount`; advance to the next future occurrence; no catch-up storm. | Session row + report `MissedOccurrence`. |
| Two schedulers or two ticks | Unique key / CAS | One session wins; the loser reads it and no-ops. | One session row; no duplicate run. |
| Crash after session insert, before start | Session `Scheduled`/`Starting` older than `Autonomy:LeaseMinutes` | Recovery marks it `Stopped`/`HostShutdown` or retries preflight once; never runs the work twice. | Session row, decision, report; idempotency key unchanged. |
| Host shutdown mid-session | Startup recovery scan | Non-terminal sessions older than the lease become `Stopped`/`HostShutdown`; in-flight runs are left to the existing supervisor lease recovery. | Session + run rows. |
| Database down | Scheduler tick throws | Logged and retried on the next tick; no partial session. The board shows its normal `Paused` read state. | Logs; no fabricated row. |
| OpenCode down at preflight | Health check | `Skipped`/`OpenCodeUnavailable`; report explains. | Report warning. |
| OpenCode fails mid-session | Existing run failures | Runs fail/retry through the existing lifecycle; the session failure streak stops at the limit. | Runs, report, `RepeatedFailure`. |
| Worker offline | Existing worker command failure | Existing infrastructure retry; the session stops at the failure limit with a typed reason. | Run failure reason, report. |
| Budget read failure | Existing store throws | Tick fails, retried; no claim without a budget decision. | Logs; loop unchanged. |
| Project archived mid-session | Session gate checks `ArchivedAt` | Stop `ProjectArchived`; no new claim; report. | Decision + report. |
| Review mode flips to Autonomous | Scheduler tick / review policy guard | Session stops `ReviewModeAutonomous`; autonomy-linked runs block instead of auto-merging (S-3). | Decision + review decision payload with `AutonomyRequiresHumanReview`. |
| Human Pause/Stop during session | Loop row `UpdatedBy=human` and pointer cleared | Session stops `SupervisorPaused`/`SupervisorStopped`; no restart. | Decision + report. |
| Human Stop races finalization | Conditional update | `Finalizing` → `Stopped`; report still written; idempotent second Stop. | Decision + report. |
| Proposal approval race | Two approves / approve+reject | Unique task link and state CAS; same approve returns the same task; opposite decision is `409`. | One proposal, one task, one decision. |
| Proposal pass malformed or timed out | Parser/limit | Warning `proposal_pass_failed`; no proposals; session still completes. | Report warning, cost recorded. |
| Max open proposals reached | Count before insert | Drop extras, count `droppedByOpenCap`, report. | Report. |
| Report generation fails | Builder exception | `ReportError` set; session terminal; API `500 report_failed`; no fake report. | Session row + error. |
| Report too large | Size cap | Truncate arrays as §11.5; counters and scalars kept; `report_truncated` warning. | Report. |
| Schedule deleted/cancelled with an active session | API/state guard | `409 schedule_busy` unless `stop=true`; stopping the session first is explicit. | Decision. |
| Migration on existing data | Migration | Nullable columns and new tables only; no rewrite; existing tasks/runs unaffected. | `AutonomySchemaMigrationTests`. |

## 14. Requirement → test plan

Every requirement is covered at three layers. “UI” means a real renderer/HTTP path
(`ComponentTestRenderer` or `WebApplicationFactory`), not “the handler ran”. E2E Playwright is a
later, optional fourth layer; the existing suite does not require a browser for these rows.

| ID | Requirement | Unit | Integration | UI |
|---|---|---|---|---|
| **R-01** | Schedule model and validation (cadence fields, duration, interval, weekdays, budget, ends, max occurrences) | `AutonomyScheduleValidationTests` — every valid/invalid combination, title and timezone normalization, protected branch, missing verify command | `AutonomyScheduleStoreTests` — persist/read round-trip, check constraints, version CAS, project isolation | `AutonomyScheduleFormTests` — validation text, Save disabled, timezone search, preview before save |
| **R-02** | Occurrence generation for one-off, interval, daily and weekly | `AutonomyOccurrenceCalculatorTests` — one-off; 15/60/90/1440-minute intervals; daily; multi-day weekly; strictly-after; leap day; month/year boundary; exhaustion | `AutonomySchedulerTests` — due schedule creates exactly one session and advances the next occurrence; a paused schedule creates none; max occurrences stops | `AutonomyPageRenderingTests` — list and detail show local + UTC next occurrence; form preview shows five rows |
| **R-03** | Timezone and DST correctness | `AutonomyTimeZoneTests` — New York gap/overlap, Prague, Lord Howe 30-minute gap, Santiago midnight, daily one-per-day, interval elapsed, invalid/ambiguous zone id | `AutonomySchedulerTests` — sessions persist the resolved UTC/local pair and `DstAdjustment`; zone snapshot survives a rule change | `AutonomyScheduleFormTests` — preview labels “Shifted forward…” and “Ambiguous; first occurrence”; text and classes |
| **R-04** | Occurrence identity, idempotency and missed occurrences | `AutonomyIdempotencyTests` — key stability, same instant/same key, different occurrence/different key, duplicate insert returns existing | `AutonomySchedulerTests` — two concurrent schedulers → one session; crash after insert → no duplicate; missed beyond grace → one `Expired` + next future; within grace starts late; `MissedCount` cap | `AutonomyPageRenderingTests` — occurrence table has one row per occurrence; `Expired` badge and reason |
| **R-05** | Session state machine (allowed and forbidden transitions) | `AutonomySessionStateMachineTests` — every allowed pair; every forbidden pair; terminal immutability; guard/CAS | `AutonomySessionStoreTests` — conditional update, stale transition no-op, one active session per project index | `AutonomySessionReportTests` — state pill; no action buttons on terminal; Stop only for `Scheduled`/`Starting`/`Running`/`Finalizing` |
| **R-06** | Every stop reason: end time, human Stop, budget cap, repeated failures, supervisor paused/stopped, deadline, review mode, missed, cancelled, host shutdown | `AutonomyStopReasonTests` — mapping to state; every enum value has a case; unknown value refused | `AutonomySupervisorGateTests` — end time, human stop, cap, failure streak, project/daily budget, supervisor pause/stop/deadline, mode change, archive | `AutonomySessionReportTests` — reason and detail text; board badge disappears after a stop |
| **R-07** | Approval is always manual; no auto-approval of proposals or reviews | `AutonomySafetyTests` — no `DecideAsync` call from autonomy services; actor guard; proposal approval requires human + task id | `AutonomyProposalServiceTests` — supervisor/workflow token denied; human approve creates one task; no automatic promotion | `AutonomySessionReportTests` — Approve/Reject visible only for `Proposed`; click persists and re-reads; no optimistic `Promoted` |
| **R-08** | Human review mode required with the exact blocking message; autonomy-linked runs never auto-merge | `AutonomyPolicyTests` + `ReviewPolicyGateTests` — D-4 message constant; Autonomous mode refuses create/enable/run; autonomy-linked run blocks | `AutonomySchedulerTests` — 409 on enable; occurrence `Skipped`; mode flip mid-session stops; `ReviewDecisionServiceTests` — autonomy-linked run in Autonomous mode is blocked, not merged | `AutonomyPageRenderingTests` — exact message in list/form/detail/report; Save disabled; `role="alert"`; no request sent |
| **R-09** | Proposals only when the human queue is empty | `AutonomyProposalGateTests` — matrix of `Ready` (including backoff), `Running`, `Review`, `Blocked`, `Backlog`, autonomy-origin, mixed | `AutonomySessionPipelineTests` — human work → no proposal pass, `human_queue_not_empty`; empty → proposals; snapshot counts recorded | `AutonomySessionReportTests` — suppressed state with counts, no Approve buttons; “Proposals suppressed…” text |
| **R-10** | Proposal creation, cap, approve/reject, task links (`AutonomySessionId`, `AutonomyProposalId`, `AutonomyScope`) | `AutonomyProposalParserTests` — 0/1/max/over-max, duplicate titles, invalid role/priority/length, malformed output; `AutonomyProposalServiceTests` — approve edits, reject feedback, idempotency, conflict | `AutonomyProposalStoreTests` — task + proposal state + decision in one transaction; unique task link; `TaskItem` links persisted; task claimable through the real queue; delegated children inherit the links | `AutonomySessionReportTests` — proposal card, approve dialog, error, link to the created task; board shows the new task |
| **R-11** | `autonomy-report/v1` schema, determinism, ordering, size | `AutonomyReportBuilderTests` — schema const, every required field, null vs empty, deterministic bytes, money strings, UTC timestamps, sort order, truncation, `ReportError` path | `AutonomyReportStoreTests` — persist/reload identical, immutable, one report per session, report after `Stopped`/`Skipped`, no overwrite | `AutonomySessionReportTests` — every section renders; JSON download has `schema`; missing report shows “no report yet” |
| **R-12** | API contract and typed errors | `AutonomyApiContractTests` — DTO validation, error mapping, actor rules, idempotency keys | `AutonomyApiTests` — CRUD, preview, enable/pause/resume/cancel, sessions, stop, report, proposals, 400/404/409, human-only, no auth (local/LAN) | `AutonomyPageRenderingTests` — handlers call the API; a failed save shows the exact error and re-reads the row |
| **R-13** | UI surfaces, accessibility, no optimistic state, responsive layout | `AutonomyUiStateTests` — loading/double-click/no optimistic state; focus and aria helpers | `AutonomyPageTests` — navigation entry, empty state, schedule form, occurrence table, report, decision history, blocking banner | `AutonomyUiFlowTests` — create → preview → enable → stop → approve/reject through the renderer; rendered text/classes at 1024/1280/1440 |
| **R-14** | Budgets: session cap, project/daily gates, zero, negative, decimal, overshoot, proposal spend in the hard stops | `AutonomyBudgetCalculatorTests` — min cap, equality, zero, negative, decimal, proposal cost, overshoot, missing limits | `AutonomySupervisorBudgetTests` — cap stops claims; project/daily gates include `ProposalSpendUsd`; spend from terminal runs; no cost double-count | `AutonomyScheduleFormTests` + `AutonomySessionReportTests` — cap validation and rendered spend/cap; `BudgetCap` reason |
| **R-15** | Safety: never `main`, no merge/push, no bypassing review | `AutonomySafetyTests` — protected branch refusal, no merge method, prompt boundary, policy-violation mapping | `ReviewDecisionServiceTests` — autonomy-linked run cannot auto-merge; `WorktreeMergePruneTests` — `main`/`master` refused; push hook rejects | `AutonomySessionReportTests` — “Human review required” badge; no approve-by-system state; policy-violation message |
| **R-16** | Crash recovery, lease, host restart, no duplicate work | `AutonomyRecoveryPlannerTests` — stale `Scheduled`/`Starting`/`Running`, lease age, finalize grace | `AutonomyRecoveryTests` — host restart stops non-terminal sessions, writes a report, keeps the loop; a recovered occurrence never starts twice | `AutonomySessionReportTests` — “Interrupted by a host restart” and no action buttons |
| **R-17** | Board/office projection from persisted state only | `AutonomySnapshotProjectionTests` — null when none, active session fields, archived project | `DashboardServiceTests` — one query, no fake badge, state change removes it | `BoardAutonomyBadgeTests` + `OfficeSidebarRenderingTests` — text, link, absent when none |
| **R-18** | Migration/backfill, existing rows untouched | `AutonomySchemaTests` — table/column contract | `AutonomySchemaMigrationTests` — fresh DB, existing tasks/runs preserved, nullable links, indexes/checks, Down | `AutonomyPageRenderingTests` — empty state after migration; an existing schedule renders correctly |
| **R-19** | Decision records and audit | `AutonomyDecisionTests` — `autonomy-decision/v1`, actor rules, feedback required, key format | `AutonomyDecisionStoreTests` — one row per decision, idempotent repeat, opposite decision conflict, survives schedule cancel | `AutonomySessionReportTests` + `AutonomyPageTests` — decision history actor/time/feedback; schedule history |
| **R-20** | No unbounded session, host limits, max proposals/open cap | `AutonomyLimitTests` — duration clamp, host max, max proposals, open cap, report cap | `AutonomySchedulerTests` — long window clamps, cap stops, proposal pass skipped at open cap | `AutonomyScheduleFormTests` — inputs clamped/rejected with messages; report shows suppressed counts |

Test-suite notes:

- Unit tests use `FakeTimeProvider` and fixed zones; no sleeps and no network.
- Integration tests use the existing `PostgresFixture` and a fake OpenCode server. Scheduler tests
  drive `AutonomyScheduler` directly with a manual clock, like `SupervisorLoop` tests.
- UI tests use `ComponentTestRenderer` with a fake `IDashboardService`/`AutonomyService`, and
  `WebApplicationFactory` for the API. Assertions check rendered text, classes, `aria-*` and the
  persisted row after a click, not just a handler invocation.
- The safety architecture test is a source scan plus behavior tests; a source scan alone is not
  enough. Both must pass.
- `docs/TESTING.md` gains a pointer to this section when the first implementation slice lands; the
  full inventory rows are added with the code, not by this document.

## 15. Implementation slices

Each slice is a separate task with its own worktree, tests and review. This document changes no
product code.

| Slice | Scope | Exit criteria |
|---|---|---|
| **A1 — Schema and domain** | `AutonomySchedule`, `AutonomySession`, `AutonomyProposal`, `AutonomyDecision`, enums, `TaskItem` links, `ProjectLoop.ActiveAutonomySessionId`, migration, validation. | Migration tests green; existing data untouched; CRUD store tests; no scheduler yet. |
| **A2 — Occurrence calculator and scheduler** | Pure calculator, DST tests, scheduler background service, idempotent occurrence creation, missed/expired handling, preview API. | No duplicate sessions under concurrency or replay; DST matrix green; preview matches the scheduler. |
| **A3 — Session lifecycle and supervisor gate** | State machine, preflight, active-session pointer, end/budget/failure gates, finalization grace, loop start/stop ownership, recovery. | Every allowed/forbidden transition tested; stop reasons; recovery; no human-stop override. |
| **A4 — Proposals, report and API** | Proposal gate, read-only proposal pass, parser, approval/rejection, `AutonomyReportBuilder`, report/decision stores, full API. | Report schema snapshot test; D-2 matrix; approve/reject idempotency; no auto-approval. |
| **A5 — UI** | `/autonomy` list, form with preview, detail, report page, proposal dialog, embedded review panel, blocking banner, board/office badge. | Renderer tests at 1024/1280/1440; exact message; no optimistic state; accessibility. |
| **A6 — Safety hardening and docs** | Review-policy guard for autonomy-linked runs, push/merge policy, architecture test, `docs/TESTING.md` inventory, runbook. | All safety rows have negative tests; no `main` merge; no non-human approval; full suite green. |

## 16. Deferred questions

These are intentionally out of scope for v1 and should be decided before A4/A5 if they become
necessary:

- Should an autonomy session be allowed to run only autonomy-origin work, or all project work? v1
  runs the whole queue (bounded by the window); the report splits origins.
- Should proposals support dependencies between each other? v1 creates independent tasks; a human
  can add `DependsOnTaskIds` during approval in a later slice.
- Should the schedule support cron or “last weekday of month”? v1 has the four explicit cadences.
- Should sessions notify a human (email/chat) when a report is ready? v1 surfaces the report in the
  UI; notifications are a later integration.
- Should a schedule be able to pin a worker or a model? v1 uses the project/agent configuration,
  like a normal run.
- Should an expired occurrence produce a proposal pass? v1 does not; an expired session is a
  report-only audit row.
