# AgentAtrium — supervisor loop specification

> **Status:** authoritative for the current implementation. This document is derived from
> `src/AgentAtrium.Supervisor`, the queue and worktree implementations in
> `src/AgentAtrium.Infrastructure`, and the domain state machines in `src/AgentAtrium.Core/Domain`.
> It is not a new design. Where an older summary in `docs/SPEC.md` or `docs/ARCHITECTURE.md` is
> shorter or predates a migration, this document records the code and marks the difference; both
> of those documents link here.
>
> The loop is a deterministic supervisor. No model output decides whether the loop continues.
> OpenCode models produce a builder result, a reviewer verdict and (for goals) a delegation plan;
> the supervisor treats all three as bounded data.

### 0.1 Reconciliation notes

The product summaries in `SPEC.md` and `ARCHITECTURE.md` remain useful, but a few implementation
details moved after they were written. The code and this document are the authority for those
details:

- `SPEC.md` §8/§10 use `Attempts` as shorthand for the attempt budget. The current schema splits
  the monotonic claim sequence (`TaskItems.Attempts`) from the user-visible agent budget
  (`TaskItems.AgentAttempts`) and adds a separate `InfrastructureAttempts` budget. This document
  names all three (§5.1). A Ready or stale Running row that reaches the agent budget is now blocked
  by `AttemptBudgetWatchdog` with `TaskStopReason.MaxAttempts`; it is never left in a silently
  unclaimable state.
- `ARCHITECTURE.md` §3.2 describes lease recovery as requeue-or-block at the attempt limit. The
  current queue gives the agent attempt back and spends `InfrastructureAttempts`; it blocks at
  `Supervisor:MaxInfrastructureFailures` (§4.5, §7).
- `SPEC.md` §12 calls Stop a run-cancelling kill switch. The implemented bounded pool stops new
  claims and lets in-flight pipelines finish; it does not cancel an executing run (§4.3, §8 item 8).
- `SPEC.md` says recovery runs for every project. The current selector and recovery path exclude
  archived projects, which are read-only history (§4.5).
- `SPEC.md` says a fresh project is idle until a human starts it. A fresh row with `StopReason =
  null` is eligible for the keep-alive restart if it already contains Ready/Review work; an empty
  project stays idle (§2.3, §8 item 17).

## 1. Scope and actors

### 1.1 What the outer loop is

`SupervisorWorker` is an ASP.NET Core `BackgroundService`. On a poll timer
(`Supervisor:PollIntervalSeconds`, default 2 s), a recovery timer
(`Supervisor:RecoveryIntervalSeconds`, default 60 s) or a `SupervisorSignal` raised by a human
control action, it runs a bounded pool pass. A pass never asks a model to keep going; it reads
durable rows, claims at most one task per `SupervisorLoop.ExecuteOnceAsync` call, and applies the
result.

The single-claim unit is:

```text
IWorkSource.TryGetNextAsync(projectId, workerId)
  -> QueueWorkSource -> ITaskQueue.TryClaimAsync (FOR UPDATE SKIP LOCKED)
  -> RunExecutor.ExecuteAsync(claim)
  -> RunLifecycle.ApplyAsync(outcome, claim)
  -> IReviewGate.ReviewAsync(outcome, claim)          (ReviewPending only)
       -> ReviewGate (read-only reviewer, evidence only)
       -> ReviewPolicyGate -> IReviewDecisionCoordinator.ApplyGateResultAsync
```

`SupervisorLoop.ExecuteOnceAsync` is the unit that owns the stop gates, the claim, the in-flight
registration and the one claim's pipeline. `SupervisorRunCoordinator` serialises only the claim
decision. The executor, lifecycle, reviewer and review policy run outside the claim gate and may
run concurrently with other pipelines.

### 1.2 Actors and owners

| Actor | Owns | Does not own |
|---|---|---|
| `SupervisorWorker` | poll/recovery timers, bounded pool, `SupervisorState`, fair-share allocation of every freed builder slot | task/run transitions, merge decisions |
| `SupervisorLoop` | stop-gate evaluation, one claim, pipeline invocation, `TryStopAsync` | the executor's run writes, reviewer verdict, merge |
| `SupervisorRunCoordinator` | claim gate, in-flight set, roster-derived pool width, reserved reviewer lane | execution or review |
| `ITaskQueue` / `DapperTaskQueue` | durable claim, lease, requeue, block, dependency/scope predicate, expired-lease recovery | prompt, worktree, reviewer |
| `IWorkSource` / `QueueWorkSource` | the project-scoped claim seam | any other mutation |
| `RunExecutor` | one run row, worktree lifecycle, prompt/session, wait, evidence, verify, commit, `Running -> Review` success CAS | review, merge, retry/block |
| `RunLifecycle` | `review.pending`, failure retry/block, terminal agent state and agent cost, delegation completion | run row, reviewer verdict, merge |
| `ReviewGate` | read-only reviewer session, verdict parsing, `review/v1` approval row | task/run/agent state |
| `ReviewPolicyGate` + `ReviewDecisionCoordinator` | reject/error retry, autonomous approval, human decision, merge, prune, `review.decision/v1` | builder execution |
| Human | Start/Pause/Resume/Stop, human approve/reject, project configuration | reviewer verdict |
| `SupervisorScheduleService` | start/resume inside working hours, pause with `PausedBySchedule` at window end | run cancellation, safety stops, human/deploy pauses |

### 1.3 Bounded pipeline pool

The pool width is the persisted roster, measured per project:

- `SupervisorWorker` reads the roster at the start of every pool pass and before every refill
  through `ISupervisorCapacity`. `RosterSupervisorCapacity.GetProjectCapacitiesAsync` reports the
  usable agents of every non-archived project (expired temporary agents excluded, a project with no
  agents reported as zero). The worker sums only the projects whose loop is Running in the current
  pass, so a Stopped, Paused or archived project contributes no slots and cannot inflate another
  project's share. The per-project counts are passed to `SupervisorFairShare`, which caps each
  project at its own agents. While the pool is busy it re-reads the roster on a short refresh
  interval, so a hire, a temporary boost expiry, a pause or a resume opens or closes the slot inside
  the running pass without a process restart. `GetCapacityAsync` remains the whole non-archived
  roster total for callers that need it, and an empty roster is clamped to one internal lane so the
  loop can still observe and stop an empty queue. There is no durable concurrency row, no
  `Supervisor:MaxConcurrentRuns` option and no `/api/loop/settings` endpoint.
- A wake opens up to the usable capacity number of builder pipelines, and one extra pipeline only
  when a running project has a due review and no reviewer pipeline is already running. The reviewer
  pipeline is not a builder slot: the worker counts builder pipelines separately, so a finished
  builder is refilled even while a review session is in flight.
- **Cross-project fairness.** Each builder pipeline is bound to one project. The worker allocates
  the free slots with `SupervisorFairShare` before starting a pipeline. The policy first reserves
  the builder slots still held by projects that are no longer eligible (a paused/stopped project
  or one excluded for this pass whose run is still draining); the remaining budget is split so
  every eligible running project receives `budget / projectCount` slots and the first
  `budget % projectCount` projects in **rotation order** receive one extra, never past a project's
  own usable agents. A project that reaches its cap drops out and any spare is redistributed to a
  project with headroom; when no eligible project can claim the rest, those slots stay unused
  instead of being displayed as phantom capacity. The rotation offset starts at the oldest project
  and is then moved just past the project that received the last slot in the plan that was just
  filled, so the next freed slot goes to the next project in line instead of staying with the
  project that just finished. That step matters when there are more ready projects than slots: a
  rotation window can contain two projects while only one slot is free, so a cursor pinned to the
  window head would serve the same two projects forever while the window tail stayed at zero.
  Stepping past the served project walks the waiting projects one completion at a time, so with
  four ready projects and two slots each project receives its turn rather than two projects renewing
  both slots. An equal deficit between two projects is broken by that same rotation position, not by
  the oldest-first caller order. The same order, offset and caps always produce the same shares, so
  the policy is deterministic rather than random. A scheduling decision therefore never hands every
  free slot to one project while another eligible project waits, even when a paused project's long
  run occupies part of the pool. With more projects than usable slots the first projects in
  rotation order receive the slots, and a project with zero slots is reported as waiting; a lone
  project may use every slot its own agents can staff. A project that already holds more runs than
  its current share (it was alone and filled the pool before another project became ready) is
  **over share**: it finishes those runs but starts nothing new, and the next freed slot goes to the
  waiting project, so the monopoly drains instead of renewing itself. A project that returns
  `NoWork` or `Idle` (paused/stopped) is excluded for the rest of the pass and its share is
  released to the remaining projects; a `RanTask` completion clears the exclusions because it may
  release a dependency or the next same-scope task. When the draining project's run ends, its
  reserved slot joins the next allocation. The policy is a pure function of the ordered project
  ids, the in-flight counts, the capacity, the rotation offset and the project caps, so it is
  deterministic and covered by `SupervisorFairShareTests`.
- A capacity change (a hire, a temporary boost ending, a project pause or a resume) is re-read while
  the pool is busy on `SupervisorWorker.CapacityRefreshInterval` (1 s). The next scheduling decision
  allocates the new slot to the project that owns the agent; runs already in flight are not
  cancelled or restarted. Pausing or stopping a project likewise removes its agents from the next
  allocation without touching its in-flight run. A deployment drain follows the same rule: the pool
  pass returns before reconciliation or keep-alive writes and reports `draining`; in-flight runs are
  left to finish, not killed.
- The status surfaces the share plan: `SupervisorSnapshot.ProjectLoads` (and the loop API's
  `Worker.ProjectShares`) lists each eligible project's slots, active pipelines and waiting flag,
  plus a row for an ineligible project whose run still holds a slot (`Eligible: false`,
  `Slots: 0`, the held `Active` count). `SupervisorSnapshot.WaitingProjects` names the projects
  that want a pipeline they do not hold, including a ready project that received zero slots
  because there are more ready projects than free slots. The loop panel renders the same plan under
  **Pool shares**, with the project names resolved in one query by `LoopControlService`, so a human
  can see which project holds a slot, which one is `waiting · no slot`, which one is still finishing
  runs `over share` from a wider moment (and therefore starts nothing new) and which one is
  `draining` after a pause/stop. The panel's total is the sum of the eligible projects' real slots,
  not the process-wide roster, so a slot no project can claim is never shown as usable. The plan is
  the last scheduling decision, not a durable reservation.
- The queue enforces the stricter per-role and per-agent limit atomically. A role with N agents can
  run N tasks of that role concurrently, each claimed task reserves one idle agent
  (`TaskItems.ClaimedAgentId`), and an agent never holds two active runs (queue predicate plus
  `ux_runs_active_task`). When every eligible agent of the role is busy, the task stays Ready.
- A task whose assigned worker is at its effective session capacity also stays Ready. The claim
  joins the agent's worker (or the project default), takes a transaction-scoped advisory lock for
  that worker and refuses while its `Running` tasks already fill the cap. The loop reports
  `LoopWaitKind.WorkerCapacity` (`waiting for worker lane`) with the worker name and cap instead of
  starting a `createSession` that would queue and time out. The reviewer and live lanes reserve
  their own worker slots, so a review is not blocked by a full builder lane.
- `SupervisorLoop.ExecuteOnceAsync` claims at most one task per call. It evaluates the stop gates,
  then reserves the reviewer slot when a review is due; only when no review was found does it
  consult the work source. A full builder pool never prevents a due review from starting, and a
  busy reviewer never prevents a builder claim.
- A freed builder slot is re-allocated after a completion. `NoWork`, `Idle` and `Stopped` results
  exclude that project for the rest of the pass and release its share; the next eligible project
  receives the slot. The started-pipeline budget still waits for the next poll once it is
  exhausted, so an empty queue cannot spin the worker. `SupervisorWorker.MaxTicksPerWake` (32) is a
  floor; the wake budget is `max(32, capacity + 1)` so a larger roster is not silently capped.
- A `QueueEmpty` stop only stops the project that wrote it; the pass keeps the other projects
  running. A human Pause/Stop stops new claim attempts for that project (a freed slot may still run
  a tick that observes the stop and returns `Idle`) and releases its share; it does not abort the
  pipelines already running (see §4.3).
- `SupervisorState` projects `IsAlive`, `WorkerId`, `Status`, `LastTick`, `ActiveTaskIds`,
  `ActiveTaskId`, `ActiveCount`, `Capacity`, `LastRecoveryAt`, `LastRecoveredCount` and
  `LastRecoveryError`; the board/office read it through `SupervisorEvents.Changed`. The reviewer
  lane is tracked separately (`SupervisorRunCoordinator.ReviewInFlight`) and is not part of
  `ActiveCount`.

Source: `src/AgentAtrium.Supervisor/SupervisorWorker.cs`, `SupervisorRunCoordinator.cs`,
`SupervisorFairShare.cs`, `SupervisorCapacity.cs`,
`src/AgentAtrium.Infrastructure/Data/Queue/DapperTaskQueue.cs`,
`src/AgentAtrium.Supervisor/DependencyInjection.cs`.

### 1.4 In-process platform maintenance

The app owns the three duties a local watchdog used to perform. `PlatformMaintenanceService`
(`src/AgentAtrium.Web/Services/PlatformMaintenanceService.cs`) is a hosted `BackgroundService` on a
bounded timer (`PlatformMaintenance:IntervalSeconds`, default 60 s, with a short startup delay).
`PlatformMaintenanceCoordinator` runs one pass over every non-archived project that has a default
worker or a non-expired agent-level worker override; a project with no worker is left untouched.
The policy is the pure `LoopMaintenancePolicy` in the supervisor assembly.

| Loop state | Maintenance action |
|---|---|
| `Running` | nothing |
| `Paused`, `PausedByHuman`, `PausedForDeploy` | never resumed; a human/deploy owns the pause |
| `Stopped` with `QueueEmpty` (or no reason) and claimable Ready/Review work | restart with the supervisor actor |
| `Stopped` with `OpenCodeUnavailable`, `UnexpectedError`, `MaxAttempts` or another infrastructure-shaped reason, and the project's last terminal runs (up to `MaxConsecutiveFailures`) are all `Failed`/`TimedOut` with `LeaseExpired`/`Infrastructure` | restart with the supervisor actor |
| `Stopped` with `RepeatedFailure`, `NoProgress`, `BudgetExhausted` or `Deadline` | stays stopped; reported as Needs Attention with the typed reason |
| `Stopped` with `StoppedByHuman` | stays stopped; reported as the neutral `Stopped by human` state with the typed reason, no attention banner and no audit row |
| `Stopped` with a blocked `ReviewMergeFailed` task and no other claimable work | stays stopped; reported as `ReviewMergeFailed` |
| `Stopped` with any other reason, or an infrastructure-shaped reason whose last terminal runs include a success or a non-infrastructure failure | stays stopped; reported with the typed reason |

Every restart is a normal `ProjectLoopStore.StartWithAuditAsync` transition: it runs the same
conditional `Stopped → Running` UPDATE and inserts the `loop.recovered` audit row in one database
transaction, so a crash can never leave a Running loop without its recovery evidence and a failed
audit insert rolls the start back. A human start, budget/deadline/failure gate or a concurrent
actor wins and the maintenance write is skipped. The
queue-empty branch is the same rule the supervisor's keep-alive uses; the maintenance timer covers
it for worker-owned projects even when the supervisor poll is idle.

The coordinator also fails stale worker commands through `WorkerCommandService`: a pending command
whose worker has not heartbeated for `WorkerCommandTimeouts.WorkerOfflineAfter` (180 s) is failed
with `WorkerCommandFailureReason.WorkerOffline`, and a running command whose lease is older than
`WorkerCommandTimeouts.CommandLease` (10 min) is failed with `CommandLeaseExpired`. The command row
keeps the typed reason and error, and the server waiter sees a normal failed command instead of
blocking the queue. The audit row is written through `PlatformMaintenanceAuditStore`, whose unique
idempotency key makes a second app instance recording the same stale command a no-op instead of a
unique violation that would abort the tick.

Every action writes a `PlatformMaintenanceActions` audit row (`loop.recovered`,
`loop.needs-attention` or `worker-command.stale`) with a deterministic idempotency key. The unique
key and the durable loop/command status make a repeated or overlapping tick a no-op. The same
coordinator exposes the read-only `GetProjectHealthAsync`: the loop disposition, the typed reason
and each assigned worker's build commit, heartbeat age and
`Online`/`Stale`/`Offline`/`NeverSeen`/`Revoked` state. Only
`LoopMaintenanceDisposition.NeedsAttention` is an attention state: a human/deploy pause, a
deliberate human stop and an idle `QueueEmpty` wait keep their typed reason internally but are not
surfaced as attention and carry no API attention reason. Both the health read and the board status
read (`LoopControlService.GetStatusAsync`) use `ProjectLoopStore.GetAsync` and treat a missing loop
row as `Stopped`, so rendering the board never inserts loop state; only the supervisor, the
maintenance tick or a human action creates it. A missing row leaves the update timestamp and actor
null, and the loop panel says no row is recorded instead of showing a write that never happened. The loop API
(`GET /api/loop/{projectId}`) and the loop panel render that view, so an offline or stale worker is
visible instead of being restarted by a hidden script. The panel labels the health state, the typed
reason and the heartbeat age from the UI catalog, so the Czech board never falls back to English
chrome. No local watchdog is a prerequisite for these three duties.

Source: `PlatformMaintenanceService.cs`, `PlatformMaintenanceCoordinator.cs`,
`LoopMaintenancePolicy.cs`, `PlatformMaintenanceAuditStore.cs`, `WorkerHealth.cs`.

## 2. State machines

The task and run enums have explicit state machines in `src/AgentAtrium.Core/Domain`. The project
loop, reviewer verdict and review decision are stateful through their durable rows and the
`ReviewDecisionCoordinator`. A transition is only ever written by its owner.

### 2.1 Task state machine

`WorkItemStatus` is stored as its enum name on `TaskItems.Status`. The allowed transitions are
exactly those in `TaskStateMachine`:

| From | Allowed next | Owner / writer | Durable evidence |
|---|---|---|---|
| `Backlog` | `Ready`, `Cancelled` | human/task service | `TaskItems.Status` |
| `Ready` | `Running`, `Backlog`, `Cancelled` | queue claim (`Ready -> Running`); human/task service for the rest | `TaskItems.Status`; claim writes lease/attempts |
| `Running` | `Review`, `Ready`, `Blocked`, `Cancelled` | executor (`Running -> Review` success CAS); lifecycle (`Running -> Ready` retry, `Running -> Blocked` failure, `Running -> Backlog` for a multi-task goal's derived parent state); human/task service (`Cancelled`) | task row, run row, `task.transitioned` |
| `Review` | `Done`, `Ready`, `Blocked`, `Cancelled` | review policy (`Review -> Done` merge/legacy auto-complete, `Review -> Ready` reject/error, `Review -> Blocked` budget/merge failure); human/task service (`Cancelled`) | task row, `review.decision` approval, `task.transitioned` |
| `Blocked` | `Ready`, `Cancelled` | human/task service | task row |
| `Done` | — | terminal | task row |
| `Cancelled` | — | terminal | task row |

**Single-transition rule.** The executor's only task transition is
`Running -> Review` inside the lease-guarded success transaction. It never writes `Done`,
`Ready` or `Blocked`. After a successful run, `RunLifecycle` leaves the task in `Review` (the
normal path) and the review policy owns every later transition. The only exceptions are the
explicit legacy `Supervisor:AutoCompleteReview=true` path (`Review -> Done` without a reviewer)
and delegation (`Running -> Backlog` or `Running -> Ready`), both of which are owned by
`RunLifecycle` and are not the review path.

**Review is not terminal.** A task in `Review` is not "done" and is not an empty queue. It either
has actionable reviewer evidence waiting for the policy/human or it is a stale row whose latest run
did not succeed; only the latter can be ignored by the queue-empty decision (§4.4).

**Actor evidence.** `TaskItems` has no actor column. A transition is evidenced by the durable
`Approval` payload (`review.decision/v1`) and/or the best-effort `task.transitioned` run event.
The task row plus the run/approval row remain primary.

**Task stop reasons.** When a task leaves the queue for a reason other than success,
`TaskItems.StopReason` (`TaskStopReason`) and `StopDetail` are written. The current reasons are
`MaxAttempts`, `VerifyFailed`, `WorktreeFailed`, `OpenCodeFailed`, `Timeout`, `Cancelled`,
`HumanBlocked`, `EmptyDiff`, `SessionDirectory`, `InfrastructureFailed`,
`ReviewMergeFailed`, `ReviewCheckoutNotReady`, `ReviewerConfigFailed`,
`AutonomyMultiTaskRejected`, `AutonomySessionEnded`, `BudgetExhausted`,
`ReviewFeedbackSplit` and `ReviewFeedbackStalled`; `None` means no stop reason. The detail is
capped at 4 KB by the lifecycle and review policy.

#### Goal delegation and the `Delegated` projection

A task whose role is the project's `Orchestrator` is a **goal**, not a code change. Its run still
has a normal lease-guarded run row and a planning worktree, but it asks for one fenced JSON plan
instead of code. `TaskDelegationParser` validates 1–8 tasks, project roles, required fields,
priority 1–5, max attempts 1–10, unique titles and no `Reviewer` role. The lifecycle then:

| Plan shape | Transition | Result |
|---|---|---|
| one task | `Running -> Ready` | the goal row itself is reassigned to the specialist: role/title/description/criteria/priority/`MaxAttempts` change, lease is cleared, same worktree/branch is reused; `task.reassigned` |
| two to eight tasks | `Running -> Backlog` | the goal is open while its children run; children are inserted as `Ready` with `ParentTaskId = goal`; `task.delegated`; the last child Done/Cancelled reconciles the goal to `Done` |
| invalid plan | no task change | the orchestrator run fails with `DelegationPlanInvalid`; the normal failure path retries or blocks; no task is created |

`Delegated` is **not** a `WorkItemStatus`. It is retired as a board projection. A goal's persisted
status is derived from its children by `ParentGoalStatusRule` / `IGoalStatusReconciler`: while any
child is open the goal is `Backlog`, and when the last child is Done or Cancelled the goal is
`Done` with `CompletedAt`. The board renders that persisted status, and the `Goal n/m` badge still
shows child progress. The goal's planning worktree is retained as evidence and is never merged or
reviewed.

Source: `TaskStateMachine.cs`, `RunLifecycle.cs` (`CompleteDelegationAsync`,
`ReassignGoalAsync`), `TaskDelegation.cs`, `src/AgentAtrium.Web/Components/Dashboard/TaskRowView.razor`.

### 2.2 Run state machine

`RunStatus` is stored as its enum name on `Runs.Status`. `RunStateMachine` defines:

| From | Allowed next | Owner / writer |
|---|---|---|
| `Starting` | `Running`, `Failed`, `Cancelled` | executor |
| `Running` | `WaitingForApproval`, `Succeeded`, `Failed`, `TimedOut`, `Cancelled` | executor (the wait/terminal paths); `WaitingForApproval` is modeled for permission waits |
| `WaitingForApproval` | `Running`, `Failed`, `Cancelled` | permission projection (modeled; the current M2 executor does not itself write this transition) |
| `Succeeded` | — | executor's lease-guarded success CAS |
| `Failed` | `Starting` | executor/lease recovery; the supervisor never mutates the old row back to `Starting` |
| `TimedOut` | `Starting` | executor; a retry is a **new** run row |
| `Cancelled` | — | modeled for a human/kill-switch path; no current supervisor writer (seed/legacy rows may exist) |

A retry never reuses a terminal run row. `Runs.Id` is new, `Runs.Attempt` is the next number, and
`ux_runs_task_attempt` makes `("TaskId", "Attempt")` unique. `ux_runs_active_task` allows at most
one `Starting`/`Running`/`WaitingForApproval` run per task. The executor's terminal writes are
conditional on the expected active status, so a recovery writer or a late executor cannot
resurrect a run that another writer already ended. `Failed` and `TimedOut` are ended rows
(`EndedAt` set) that may be followed by a new run; `Succeeded` and `Cancelled` are terminal for the
state machine.

Source: `RunStateMachine.cs`, `RunExecutor.cs` (`TrySetSucceededAsync`, `TrySetFailedAsync`,
`TrySetTimedOutAsync`), `src/AgentAtrium.Infrastructure/Data/Migrations/*`.

### 2.3 Project loop state machine

`ProjectLoops` has exactly one row per project (`ProjectLoops.ProjectId` unique). The row is the
durable outer-loop state; a restart reads it before doing anything. `LoopStatus` is `Stopped`,
`Running` or `Paused`. Human transitions are conditional and durable:

| From | Action | To | StopReason written | Other writes |
|---|---|---|---|---|
| `Stopped` | Start | `Running` | cleared | `StartedAt = now`, `DeadlineAt = now + MaxLoopHours`, heartbeat cleared, actor/time |
| `Running` | Pause | `Paused` | `PausedByHuman` | deadline kept, actor/time |
| `Paused` | Resume | `Running` | cleared | deadline shifted forward by the paused duration (`now - UpdatedAt`), actor/time |
| `Running` or `Paused` | Stop | `Stopped` | `StoppedByHuman` | deadline kept as history, actor/time |
| `Running` | schedule window end | `Paused` | `PausedBySchedule` | deadline kept, actor `scheduler`, in-flight pipelines finish |
| `Paused` | schedule window start | `Running` | cleared | deadline shifted by the paused duration, actor `scheduler` |
| `Running` | supervisor gate | `Stopped` | `QueueEmpty`, `BudgetExhausted`, `Deadline` or `RepeatedFailure` | `TryStopAsync` conditional UPDATE, supervisor actor/time |
| `Running` | automatic QueueEmpty restart | `Running` | cleared by Start | `StartedAt`/deadline are replaced by the new Start |

`TryStopAsync` is one conditional UPDATE (`WHERE "Status" = 'Running'`). It is idempotent and
never overwrites a human Pause/Stop; a lost race returns `false` and the loop returns `Idle`.
Every human transition also reads the row, checks the expected status and uses a conditional
UPDATE keyed by that status; a lost race is `Conflict`, not an overwrite.

`LoopStopReason` values written by the current supervisor are `QueueEmpty`, `BudgetExhausted`,
`Deadline` and `RepeatedFailure`; the working-hours scheduler writes `PausedBySchedule`; humans
write `PausedByHuman` and `StoppedByHuman`; `None` is the fresh/cleared state.
`OpenCodeUnavailable`, `MaxAttempts` and `UnexpectedError` exist in the enum
but are not written by the current loop. `StopDetail` is human-readable and persisted with every
stop.

**Automatic restart.** Before each `TickAsync`, `SupervisorKeepAlive` looks for a project that has
a `Ready` row with attempts left (`AgentAttempts < MaxAttempts`; this query does not apply the
dependency/scope predicate) or any `Review` row, and whose loop is `Stopped`/`Paused` with
`StopReason` `null` or `QueueEmpty`. It calls `ProjectLoopStore.StartAsync` with the supervisor
actor. A human stop, a budget stop, a deadline stop and a repeated-failure
stop are never restarted. A newly created project row is `Stopped` with `StopReason = null`, so if
it already contains Ready/Review work it can be started by this path without a human; an empty
project stays idle. A `PausedBySchedule` row is not eligible: the working-hours scheduler owns that
pause and resumes it at the next window.

Source: `ProjectLoopStore.cs`, `SupervisorKeepAlive.cs`, `SupervisorLoop.cs` (`StopAsync`),
`src/AgentAtrium.Web/Services/LoopControlService.cs`.

### 2.4 Reviewer verdict state

The reviewer is evidence, not a decision. `ReviewGate` writes one `Approvals` row with
`Kind = "review"` and a `review/v1` payload per reviewer pass. The payload uses
`ReviewVerdict` `Approve`, `Reject` or `Error`; the `ApprovalStatus` is `Approved` for approve,
`Rejected` for reject and `Pending` for error.

| State | Durable representation | Next possible state | Owner |
|---|---|---|---|
| No verdict | no `review` approval for the run | reviewer pass starts | `ReviewGate` |
| In progress | reviewer session exists; no approval yet | approve / reject / error | `ReviewGate` |
| `Approve` | `review` approval, `Status = Approved` | review policy: human wait or autonomous merge | `ReviewGate` -> policy |
| `Reject` | `review` approval, `Status = Rejected` | policy auto-retry/block; never a human decision | `ReviewGate` -> policy |
| `Error` (non-infrastructure) | `review` approval, `Status = Pending`, `Verdict = Error`, `ErrorCode` | policy auto-retry/block; never an approval | `ReviewGate` -> policy |
| `Error` (infrastructure) | same, with `ReviewErrorCodes` infrastructure code | reviewer retry on the infrastructure budget; block after `MaxInfrastructureFailures` | policy |

The reviewer is idempotent **per run by read-then-return**: an existing `review` approval is
returned instead of starting a second session, except for a retryable infrastructure error below
the infrastructure budget. There is no unique database index on `(RunId, Kind)`, so two processes
that both observe "no verdict" can still start two reviewer sessions; the latest approval wins.
That is a residual risk, not a guarantee.

A malformed, empty, oversized, timed-out or failed reviewer answer is never converted to an
approval. `ReviewVerdictParser` returns a typed error code (`EmptyVerdict`, `VerdictTooLarge`,
`MalformedVerdict`, field errors, etc.); `ReviewGate.RecordErrorAsync` persists
`Verdict = Error`, `Status = Pending`, a capped raw output and the error code/message. The
`review.completed` event is best effort; the approval row is the durable marker.

Source: `ReviewGate.cs`, `ReviewGateResult.cs`, `ReviewVerdictParser.cs`, `ReviewErrorCodes.cs`,
`ReviewModels.cs`.

### 2.5 Review decision state

A decision is a second `Approvals` row, `Kind = "review.decision"`, with a
`review.decision/v1` payload. It is written by `ReviewDecisionCoordinator`; the actor is
`human` or `supervisor`. A decision is terminal for the run: repeated identical decisions are
idempotent, a different decision is a conflict, and only one decision row is expected.

| From | Trigger | To | Task transition | Durable artifact |
|---|---|---|---|---|
| no decision | reviewer `Approve` + `Human` mode | no decision, waits | remains `Review` | `review.pending`/existing review approval |
| no decision | reviewer `Approve` + `Autonomous` mode | `Approved` | `Review -> Done` after merge | `review.decision`, merge, prune evidence |
| no decision | reviewer `Reject` with a new/changed feedback signature | `Rejected` | `Review -> Ready` or `Review -> Blocked` at the agent budget | `review.decision` with the signature/repeat counters, `review.auto_retry` |
| no decision | reviewer `Reject`/output `Error` with the same signature beyond the limit, or two independent blockers | `Rejected` | `Review -> Blocked` (`ReviewFeedbackSplit`) | `review.decision` with the signature/repeat and goal id, `task.split` (`goal_created`), one Ready Orchestrator remediation goal |
| no decision | the same stall but a safe split cannot be created | `Rejected` | `Review -> Blocked` (`ReviewFeedbackStalled`) | `review.decision` with the typed stalled error, `review.feedback_stalled`; no goal, no loop |
| no decision | reviewer `Error` (configuration: role/model/worktree/branch/commit) | no decision | `Review -> Blocked` | `TaskStopReason.ReviewerConfigFailed`, `review.configuration_failed`; attempts unchanged |
| no decision | stored `review` approval payload unreadable | no decision | `Review -> Blocked` | `TaskStopReason.ReviewerConfigFailed`, `MalformedApprovalPayload` in `StopDetail`, `review.payload_unreadable`; attempts unchanged |
| no decision | reviewer `Error` (output, new/changed signature) | `Rejected` | `Review -> Ready` or `Review -> Blocked` at the agent budget | `review.decision`, reviewer error snapshot |
| no decision | reviewer `Error` (infrastructure) | no decision | remains `Review` | infrastructure counter/backoff, `review.infrastructure_failure` |
| no decision | autonomous merge/verify failure, repairable and under the auto-repair limits | no decision | `Review -> Ready` with merge guidance | `review.auto_repair` (repair key, attempt/limits, error summary, conflicts, verify exit code); next builder run reuses the branch/worktree |
| no decision | autonomous merge exhausted or not repairable | `Rejected` with `ErrorCode = AutoMergeFailed`/typed code | `Review -> Blocked` | `review.decision`, `review.auto_merge_failed` (or `review.preflight_failed`); `StopDetail` names the repeated signature or the backstop |
| one decision | same decision repeated | unchanged | none | idempotent success; an approved decision may retry only the prune |
| one decision | different decision | unchanged | none | `Conflict` |

**Human decision preconditions** (`ReviewDecisionCoordinator.DecideAsync`): the run exists; no
decision exists yet; the task is `Review`; the run is the latest run for the task; the run is
`Succeeded`; a `review` approval exists; its payload is readable and its verdict is `Approve`; the
run has a commit, branch and worktree. A human reject requires explicit feedback (trimmed, capped
at 4 KB). A human cannot approve a reviewer reject/error, a pending review, a stale run or a
non-`Review` task.

**Action ownership.** The reviewer never writes the task/run/agent. `ReviewPolicyGate` applies the
reviewer outcome through the coordinator. A crash before the policy step leaves the task in
`Review`; the loop's review-advance path retries the idempotent policy step on the next tick.

Source: `ReviewDecisionCoordinator.cs`, `ReviewPolicyGate.cs`, `ReviewModels.cs`,
`src/AgentAtrium.Web/Services/ReviewService.cs`.

### 2.6 Reviewer feedback signature and automatic split

A reviewer reject or output error is retried only while the feedback is actually changing.
`ReviewFeedbackSignature` computes a lower-case SHA-256 over the verdict, typed error code/message,
the reviewer summary and feedback, and the blocker/major findings sorted by severity, file, line
and message. Timestamps, approval/run ids and the model's finding order are excluded; whitespace is
normalized. The signature is written to the `review.decision/v1` payload and every
`review.auto_retry`, `review.feedback_stalled`, `task.split` and `task.transitioned` payload. Prior
automatic reject decisions for the task are read newest first; a human decision is a boundary, and
an older payload without the field is re-hashed from its reviewer snapshot.

`ReviewFeedbackPolicy.Decide` is pure and deterministic. Its inputs are the signature, the
consecutive repeat count, the number of distinct signatures, the number of blocker findings on
distinct files, the hard `AgentAttempts >= MaxAttempts` state and the configured limits. The action
order is: multiple independent blockers -> split; repeat beyond the same-signature limit -> split;
distinct signatures beyond the cap -> split; hard budget -> block; otherwise retry.

| Option | Default | Meaning |
|---|---|---|
| `Supervisor:ReviewFeedbackSameSignatureLimit` | `1` | One repeated signature is tolerated; the next identical one stalls and splits. `0` splits on the first occurrence, negative disables the guard. |
| `Supervisor:ReviewFeedbackMaxDistinctAttempts` | `4` | Maximum distinct signatures before the task is split. Non-positive disables the cap. The hard `AgentAttempts` budget still applies when it is smaller. |
| `Supervisor:ReviewFeedbackMultipleBlockerLimit` | `2` | Blocker findings on distinct files that split immediately. `0` disables this trigger. |
| `Supervisor:ReviewFeedbackMaxSplitDepth` | `1` | Maximum split depth. A normal task is depth 0; its remediation goal is depth 1. At the limit the stalled task blocks instead of splitting again. `0` disables splitting. |

A split is one transaction that CAS-stops the original task (`Review -> Blocked`,
`TaskStopReason.ReviewFeedbackSplit`, lease/claim cleared), inserts the `review.decision` row with
the signature/repeat/distinct counters, goal id and reason, inserts one `Ready` Orchestrator
remediation goal, and writes `task.split` with `stage = "goal_created"`. The goal description
carries the original task id/title/description/acceptance criteria, the latest run/commit/branch/
worktree, every reviewer finding/feedback, the signature/repeat count and a
`[atrium:review-split source=... depth=... signature=...]` marker. The goal is a top-level Ready
task (`ParentTaskId` is null) so the parent-goal projection cannot later mark the blocked original
`Done`. The existing delegation lifecycle creates the `Ready` children with
`ParentTaskId = goal`; it emits `task.split` with `stage = "children_created"` and the child ids,
and the normal `task.delegated` event remains the goal's plan evidence.

A stalled task that cannot be split safely (depth at the limit, splitting disabled, no eligible
Orchestrator agent, an autonomy-session feature, or an invalid plan returned by the split goal)
becomes `Blocked` with `TaskStopReason.ReviewFeedbackStalled`, a typed `review.feedback_stalled`
event and no goal. The branch, worktree, reviewed run and reviewer evidence are kept in every case.
The hard agent budget, S10 review attempts, R4 configuration classification, S9 review cost, budget
reservation, protected-branch, merge/verify auto-repair and human review rules are unchanged.

The Resolve read model (`TaskFailureExplanation`) exposes the signature/repeat/distinct counters,
the split reason, the goal and its current child tasks. The dialog shows the reviewer requirement
that kept repeating, the child work and the retained original branch; it does not offer a
"let the orchestrator repair" action.

Source: `ReviewFeedbackSignature.cs`, `ReviewFeedbackPolicy.cs`, `ReviewSplitMarker.cs`,
`ReviewDecisionCoordinator.cs` (`SplitOrBlockStalledAsync`, `SplitAfterReviewAsync`),
`RunLifecycle.cs` (`CompleteDelegationAsync`), `TaskFailureExplanationService.cs`.

## 3. Claim -> run -> verify -> review pipeline

The pipeline is sequential for one claim. The worktree is retained from the first successful run
through review and merge; a retry keeps it. The executor writes checkpoints before the next
external call, so a crash leaves recoverable evidence.

### 3.1 Claim

**What happens.** `SupervisorLoop.ExecuteOnceAsync` re-reads the loop row under the claim gate and
refuses to claim unless it is `Running` and the in-flight builder count is below the roster
capacity (a due review reserves its own lane first). Before this, the worker's pool pass runs the
attempt-budget watchdog (`ITaskQueue.EnforceAttemptBudgetAsync`), so an exhausted Ready row has
already become a visible Blocked row instead of being skipped by the claim predicate. The loop then
evaluates the stop gates, then calls `IWorkSource.TryGetNextAsync(projectId, workerId)`.
`QueueWorkSource` calls `ITaskQueue.TryClaimAsync`, which is one statement in a transaction:

- `UPDATE "TaskItems" ... WHERE "Id" = (SELECT ... FOR UPDATE SKIP LOCKED LIMIT 1) RETURNING *`.
- Predicate: `Status = 'Ready'`, `AvailableAt <= now`, `AgentAttempts < MaxAttempts`, every
  `DependsOnTaskIds` entry resolves to a `Done` task (a missing id is never satisfied), and no
  earlier same-`WorkScope` task (`CreatedAt`, then `Id`) is `Ready`/`Running`/`Review`. A null
  scope is independent. The project must not be archived.
- Ordering: `Priority` ascending (1 is highest), then `CreatedAt`, then `Id`.
- The claim increments `Attempts` **and** `AgentAttempts`, sets `LeaseOwner`, `LeaseUntil` and
  `StartedAt`.
- The loop rejects a work item whose `ProjectId` differs, or whose `Claim` is null; it logs and
  returns `Idle` without claiming or stopping. The exact `TaskClaim` (owner, attempt, lease) is
  the only thing the executor may run against.

**Durable artifacts.** `TaskItems.Status = Running`, `Attempts + 1`, `AgentAttempts + 1`,
`LeaseOwner`, `LeaseUntil`, `StartedAt`; the in-memory `TaskClaim`. No run row or event is
written by the claim itself.

Source: `SupervisorLoop.cs`, `QueueWorkSource.cs`, `DapperTaskQueue.cs` (`ClaimSql`,
`ClaimablePredicateSql`), `ITaskQueue.cs`.

### 3.2 Insert the run and checkpoint the worktree

**What happens.** `RunExecutor.ResolveAsync` resolves the project, task, role and agent; a missing
project/agent, blank title/description/criteria, blank role agent name, invalid model or (for a
non-orchestrator run) missing verify command returns a typed outcome without a run. `InsertRunAsync` inserts the run as
`Starting` through an `INSERT ... SELECT` that requires the task to still be `Running` with the
exact `Attempts`/`LeaseOwner` and a live `LeaseUntil`. A stale claim creates no run and returns
`LeaseLost`; `ux_runs_active_task` is translated to `ActiveRunExists`; a duplicate attempt is
`Unexpected`. `run.started` is emitted before the first external call.

The executor then resolves the deterministic worktree handle and persists `WorktreePath` and
`BranchName` with `CancellationToken.None` before git runs. The worktree is
`atrium/<task-id:N>` at `{WorktreeRoot}/<task-id:N>`. `EnsureWithResultAsync` adopts an existing
checkout on that branch, recreates a kept branch, or creates a new one; it repairs a checkout on
another branch, moves an orphan non-worktree directory aside and checks out the kept branch again,
and refuses a checkout from another repository. Events are `worktree.created`, `worktree.reused`
or `worktree.recreated`.

**Durable artifacts.** `Runs` row (`Starting`, task, agent, worker, attempt, prompt, worktree/
branch), `run.started`, `worktree.*`.

Source: `RunExecutor.cs` (`ExecuteAsync`, `InsertRunAsync`, `EnsureWorktreeAsync`),
`GitWorktreeService.cs`, `ARCHITECTURE.md` §3.5.

### 3.3 Lease, prompt and OpenCode session

**What happens.** `queue.RenewAsync` extends the lease; a `LeaseHeartbeat` renews at half the lease
interval through `TimeProvider`. A lost lease cancels the external calls and becomes `LeaseLost`,
never a clean success. `TaskPromptRenderer` renders the deterministic builder prompt (task,
acceptance criteria, worktree, attempt, verify command and the previous failed/timed-out
attempt's reason/feedback plus reviewer evidence). The prompt is persisted before the session
call; `prompt.rendered` is emitted. OpenCode creates the session in the worktree directory, with
the task title; the session id is persisted immediately (`session.created`). A directory mismatch
is `SessionDirectory`. `SetAgentAsync` and `PromptAsync` use the role's agent name and model;
`prompt.sent` is emitted; the run moves `Starting -> Running`; one conditional agent update sets
`AgentState.Working`, `CurrentTask` = title (capped at 500 characters) and `StateChangedAt`. No
agent state is written before this point.

**Durable artifacts.** `Runs.OpenCodeSessionId`, `Runs.PromptText`, `prompt.rendered`,
`session.created`, `prompt.sent`, `Runs.Status = Running`, `Agents.State = Working` and
`CurrentTask`.

Source: `RunExecutor.cs` (`ExecuteRunAsync`, `CreateSessionAsync`, `MarkAgentWorkingAsync`),
`LeaseHeartbeat.cs`, `TaskPromptRenderer.cs`.

### 3.4 Wait with timeout and collect the result

**What happens.** The executor waits for the OpenCode session with `RunTimeoutSeconds` (option
default 1800 s; the shipped appsettings sets 3600) and a later backstop deadline. On timeout it
interrupts exactly once, collects partial messages/stats/diff/working-tree evidence and ends
`TimedOut`/`Timeout`. A wait failure such as a 503, when the agent may still be running, also
interrupts once and records partial evidence, then ends `Failed`/`OpenCodeFailed` (or
`Infrastructure` for an unavailable/timed-out worker/OpenCode lane). A lost lease is
`Failed`/`LeaseLost`.

A 204 idle response is not success by itself. The latest idle message's outcome/error and the
session info outcome are checked; a failed/interrupted outcome, a missing idle message or an
attached idle error is `OpenCodeFailed`. Summary, cost, tokens and the JSON usage payload are
persisted from stats. The diff is collected from the working tree (staged with `git add -A`,
`git diff --cached --stat`); if empty, `DiffStatAgainstBaseAsync` compares the merge base with
`HEAD`, so an agent that committed its own work still has evidence. `RequireNonEmptyDiff` turns a
still-empty diff into `EmptyDiff` with the worktree kept.

**Durable artifacts.** `Runs.Summary`, `CostUsd`, `Tokens`, `UsageJson`, `DiffStat`;
`session.interrupt` when interrupted; `run.failed`/`run.timeout` on terminal failure.

Source: `RunExecutor.cs` (`WaitForIdleAsync`, `CollectEvidenceAsync`, `PersistEvidenceAsync`),
`GitWorktreeService.cs` (`DiffStatAsync`, `DiffStatAgainstBaseAsync`).

### 3.5 Run the verify command and commit remaining work

**What happens.** `Project.VerifyCommand` was required before the run. `ICommandRunner` runs it in
the worktree with `VerifyTimeoutSeconds`; the command, exit code, normalized/redacted capped
stdout/stderr (64 KB per stream) and duration are persisted. A non-zero command is `VerifyFailed`
(and a timeout emits `verify.timed_out` and is `Infrastructure`), with bounded, prioritized,
redacted stdout/stderr evidence and the failure metadata as feedback. On success, `CommitAllAsync` runs `git add -A` and
`git commit -m "chore: record remaining changes for task <id>"`; if the worktree is already clean,
`ResolveHeadAsync` records `HEAD`. The commit is the reviewed artifact.

**Durable artifacts.** `Runs.VerifyCommand`, `VerifyExitCode`, `VerifyStdout`, `VerifyStderr`,
`VerifyDurationMs`, `verify.completed`/`verify.failed`/`verify.timed_out`, `Runs.CommitSha`.

Source: `RunExecutor.cs` (`RunVerifyAsync`), `GitWorktreeService.cs` (`CommitAllAsync`).

### 3.6 `Running -> Review` (the executor's only task transition)

**What happens.** The executor opens one retriable transaction. It updates the task
`Running -> Review` only while `LeaseOwner`, `Attempts` and a live `LeaseUntil` still match the
claim and clears the lease. In the same transaction it updates the run `Running -> Succeeded` only
while the run is still `Running`, setting `CommitSha`, `EndedAt` and clearing `FailureReason`. If
either update matches zero rows, the transaction rolls back and the executor does not invent a
success. The worktree and branch are retained.

**Durable artifacts.** `TaskItems.Status = Review`; `Runs.Status = Succeeded`, `CommitSha`,
`EndedAt`; `run.succeeded`, `worktree.retained`. The executor does **not** write the agent's
terminal state or cost.

Source: `RunExecutor.cs` (`TrySetSucceededAsync`), `ARCHITECTURE.md` §3.7.

### 3.7 Lifecycle: review-pending marker and agent cost

**What happens.** `RunLifecycle.ApplyAsync` receives the executor outcome. With the normal
`Supervisor:AutoCompleteReview=false`, a successful run is left in `Review`; the lifecycle writes
a transactional `review.pending` event and moves the run's agent to `Idle`, clears
`CurrentTask`, stamps `StateChangedAt` and adds `Run.CostUsd` to `AgentInstance.CostToday` exactly
once. The advisory lock, marker check, agent update and marker insert are one execution-strategy
transaction: a failed marker rolls the cost back, and a committed marker always has the cost. A
second application sees the marker and returns `NoOp`, so cost is not double-added.

The legacy/emergency `AutoCompleteReview=true` path instead performs `Review -> Done` in one
transaction with the agent cost. It is an explicit gated-test/unattended-deployment switch, not
the product path.

**Durable artifacts.** `review.pending` run event (the durable idempotency marker),
`Agents.State = Idle`, `Agents.CurrentTask = null`, `StateChangedAt`, `Agents.CostToday += cost`.
On a failure, the lifecycle writes the retry/block transition and a best-effort
`task.transitioned`.

Source: `RunLifecycle.cs` (`LeaveReviewPendingAsync`, `ApplyFailureAsync`,
`ApplyInfrastructureFailureAsync`), `ARCHITECTURE.md` §3.8.

### 3.8 Read-only reviewer pass

**What happens.** After the lifecycle returns `ReviewPending` for a succeeded run,
`ReviewPolicyGate.ReviewAsync` calls `ReviewGate.ReviewAsync`:

1. Load the run/task/project and the latest `review` approval. If an existing approval is present
   and is not a retryable infrastructure error, return it; no second session.
2. Validate worktree, branch, commit, reviewer role and reviewer `AgentName`; a missing role or
   invalid model is a typed review error, not an approval.
3. Capture visual evidence from the builder's `.agentatrium/evidence` into the project's
   `.atrium/evidence/<runId>` store before the reviewer starts. A capture failure is a visible
   notice, not a review failure.
4. Check the worktree is clean and `HEAD` equals `Run.CommitSha`; a dirty worktree is
   `WorktreeDirty` and a mismatch is `CommitMismatch`.
5. Create an OpenCode session in the retained worktree, set the reviewer role/model and send a
   deterministic bounded prompt (task 8 KB, diff 4 KB, verify output 2 KB per stream, summary
   2 KB). The prompt includes the task, acceptance criteria, attempt, commit, branch, worktree,
   diff stat, verify evidence, evidence path and the JSON verdict schema.
6. Wait with `ReviewTimeoutSeconds` (default 900 s); timeout/interrupt/failed collection is a
   typed `ReviewTimeout`/`ReviewOpenCodeFailed`/`ReviewEvidenceFailed` error.
7. Re-read `HEAD` and dirty state. A changed worktree or `HEAD` is `ReviewerModifiedWorktree`; the
   verdict is discarded and no approval is fabricated.
8. Parse one JSON object: `verdict` (`approve`/`reject`), `summary`,
   `findings[{file,line,severity,message}]` and `feedback`. `severity` is
   `blocker`/`major`/`minor`/`nit`; findings are capped at 100; input is capped at 64 KB.
9. Persist one `Approvals` row with `Kind = "review"` and `review/v1`:
   verdict, summary, findings, feedback, reviewer role/agent/model/session, commit/branch/
   worktree, diff stat, verify evidence, evidence notice, error code/message, raw output on
   error, cost/tokens and times. Emit `review.completed` best effort.

The task, run and agent are never changed by the reviewer gate. The task stays in `Review`.

**Durable artifacts.** `Approvals` row `Kind="review"`, `PayloadJson` `review/v1`,
`Status = Approved|Rejected|Pending`; `review.completed` best effort. The reviewer session's
`CostUsd`/`Tokens` live only in this payload.

Source: `ReviewGate.cs`, `ReviewModels.cs`, `ReviewVerdictParser.cs`,
`ReviewPromptRenderer.cs`, `ReviewEvidenceStore.cs`.

### 3.9 Review policy

`ReviewPolicyGate` applies `Project.ReviewMode` after the reviewer pass. The task transition is
always conditional on `Review`; a stale/non-`Review` task is a no-op.

| Reviewer result | Mode | Action | Task | Durable artifact |
|---|---|---|---|---|
| `Approve` | `Human` | wait for a human; no decision, no merge | remains `Review` | review approval; loop reports "waiting for a human review decision" |
| `Approve` | `Autonomous` | merge the reviewed commit into `Project.DefaultBranch`, then prune | `Review -> Done` | `review.decision` approved, `review.merged`/`review.auto_approved`, prune evidence |
| `Reject` | either | automatic retry with the reviewer evidence and backoff, or block at the agent attempt budget | `Review -> Ready` or `Review -> Blocked` | `review.decision` rejected, `review.auto_retry`, `task.transitioned` |
| `Error` (configuration: missing/invalid role or model, missing worktree/branch/commit) | either | block for a human; the reviewer never ran and a builder retry cannot repair the cause | `Review -> Blocked` | `review.configuration_failed`, `TaskStopReason.ReviewerConfigFailed`, reviewer error code in `StopDetail`; attempts unchanged |
| unreadable stored `review` payload | either | block for a human; no reviewer retry can read the same corrupt row, and the blocked task leaves `Review` so later candidates are not starved | `Review -> Blocked` | `review.payload_unreadable`, `TaskStopReason.ReviewerConfigFailed`, `MalformedApprovalPayload` in `StopDetail`; attempts unchanged |
| `Error` (output: malformed verdict, OpenCode failure, worktree modification) | either | retry with the reviewer evidence and backoff, or block at the agent attempt budget | `Review -> Ready` or `Review -> Blocked` | `review.decision` rejected with reviewer error snapshot |
| `Error` (infrastructure: worker/OpenCode lane, timeout, evidence) | either | keep the completed run in `Review`, increment `InfrastructureAttempts`, set `AvailableAt = now + RetryBackoffSeconds`, retry the reviewer; block after `MaxInfrastructureFailures` | remains `Review`, or `Review -> Blocked` | `review.infrastructure_failure`, `task.transitioned` on block |

The reject/output-error path never waits for a human. It writes a `review.decision` with actor
`supervisor`, `Decision=Reject`, the reviewer verdict/findings/feedback/error, and no human
feedback. Below the attempt budget the task returns to `Ready` at
`now + Supervisor:RetryBackoffSeconds` with the lease cleared; at
`AgentAttempts >= MaxAttempts` it becomes `Blocked` with `TaskStopReason.MaxAttempts`. The next
builder prompt loads the latest decision payload, so reviewer findings/feedback and the typed
error are present as reviewer evidence, never as human feedback. A reviewer configuration or
run-evidence failure is the exception: the reviewer never ran, so the policy blocks immediately
with `TaskStopReason.ReviewerConfigFailed`, keeps the completed run and spends no builder attempt.
An unreadable stored `review` payload is the same terminal attention state, not a retry: the row
can never become a verdict, so the policy blocks with `MalformedApprovalPayload` in `StopDetail`
and `review.payload_unreadable`, keeping the run and approval for a human to repair or replace.

In `Human` mode, the human can approve or reject only a reviewer-approved, latest, succeeded run
in `Review`. Approve merges and prunes; reject requires feedback and returns `Review -> Ready`/
`Blocked`. A second identical decision is idempotent; a different decision is a conflict. A human
reject after a reviewer approve is recorded as human feedback; a reviewer reject/error is recorded
as reviewer evidence and never offered as a human decision.

**Review rounds.** The runtime has no separate "review round" counter. The bound is the task's
agent attempt budget: with the default `MaxAttempts = 3`, the first attempt plus two review
rounds is allowed and the third failure/rejection blocks. The human development loop's rule
"max review rounds: 2; the third failure escalates" (`docs/DEVELOPMENT_LOOP.md` §4 and
`docs/loop/TEMPLATE.md`) maps to this default. Because task creation allows `MaxAttempts` 1–10,
the runtime cap is per task, not a global two. There is no hidden third-round escalation other
than `AgentAttempts >= MaxAttempts`.

Source: `ReviewPolicyGate.cs`, `ReviewDecisionCoordinator.cs` (`ApplyGateResultAsync`,
`RejectCoreAsync`), `docs/DEVELOPMENT_LOOP.md`.

### 3.10 Approve path: merge, decision and prune

**Order of operations for an approve** (human or autonomous):

1. `MergeOnceAsync` acquires the shared process-wide `ProjectCheckoutMutationGate`, then calls
   `IWorktreeService.MergeIntoDefaultBranchAsync(project, run.BranchName, run.CommitSha, ...)`.
   The same gate serializes the explicit `SyncCheckoutAsync` repair, so the two writers never
   overlap in the shared checkout. The git merge is non-cancellable and has its own bounded
   timeout.
2. The merge refuses `main`/`master`, a missing run branch, and a branch tip that is not the
   approved commit. It merges the **approved commit SHA** with `--no-ff`, not the mutable branch
   name. If the run tip is already an ancestor of the checkout `HEAD`, it returns
   `AlreadyMerged` (a successful no-op, used by the merge-before-decision recovery).
2a. Before touching the checkout, the merge runs a **review preflight**
   (`InspectCheckoutAsync`): the checkout must be on `Project.DefaultBranch`, clean, and not
   behind (or diverged from) its remote-tracking default branch. The typed results are
   `WrongBranch`, `DirtyRepository`, `BehindRemote` and `DivergedFromRemote`; the remote relation
   comes from `@{upstream}` or `branch.<default>.remote`/`merge`, falling back to
   `origin/<default>`. A checkout without a remote-tracking ref is `Ready`: it cannot be behind a
   remote that was never fetched. A behind or diverged checkout would integrate reviewed work
   into a stale base, so the merge is refused instead of producing a commit that then fails to
   build.
3. On `MergeConflict`, `ReviewDecisionCoordinator.TryRecoverConflictAsync` may integrate the
   default branch into the run branch, verify it, and retry the main merge with the integration
   commit. This is bounded by `Supervisor:IntegrationAttempts` (default 2; zero disables) and never
   touches `TaskItems.Attempts`/`AgentAttempts`.
4. Only after a successful merge, one execution-strategy transaction moves the task
   `Review -> Done` (`CompletedAt`, cleared stop/lease) and inserts the `review.decision` approval
   (`review.decision/v1`, `Decision=Approve`, actor, commit/branch/worktree, default branch,
   merge commit, reviewer snapshot, integration fields).
5. Only after that transaction, `PruneAsync` removes the run worktree (`RemoveAsync(force:false)`,
   which refuses a dirty worktree) and deletes the merged branch (`DeleteBranchAsync(force:true)`;
   a missing branch counts as deleted). The decision payload is updated with
   `WorktreePruned`/`BranchDeleted`/`PruneError`, and `review.pruned` or `review.prune_failed` is
   emitted.
6. A repeated approve or the panel's **Retry prune** retries only the prune with a
   non-cancellable token and never merges again. A prune failure does not undo the merge; the
   task stays `Done` because the merge is the truth.

**Failure handling.** A merge conflict that is not recovered:
- in `Human` mode returns a typed `MergeFailed`, leaves the task in `Review`, keeps the worktree/
  branch and leaves the main checkout clean;
- in `Autonomous` mode returns the task to `Ready` for one bounded remediation carrying the
  reviewer findings and integration output when the resolver cannot resolve an integration
  conflict; a repeated failure blocks with `TaskStopReason.ReviewMergeFailed` and a decision
  payload with `ErrorCode="AutoMergeFailed"`. `Supervisor:MaxIntegrationRemediations` (default 1,
  zero disables) bounds it. A verify failure after a successful integration, or a repeated
  stale-base merge failure, runs the deterministic auto-repair policy: a repairable
  `AutoMergeFailed`/`RepeatedMergeFailure` under the limits returns the task to `Ready` with
  builder guidance and a `review.auto_repair` event. Only an exhausted signature/backstop, a spent
  remediation or a non-repairable failure blocks with `TaskStopReason.ReviewMergeFailed` and a
  decision payload with `ErrorCode="AutoMergeFailed"` (or the typed preflight reason), keeping the
  worktree/branch for inspection.

**Auto-repair policy.** `AutoRepairPolicy` computes a deterministic failure signature: a SHA-256
hex prefix over the error code, the default-branch name and head, the verify exit code, the
normalized verify error lines and the conflict file set. Evidence comes from the latest
`review.merge_failed`, `review.integration_attempt` and `review.auto_merge_failed` events for the
run: conflict paths from `gitStderr`/`gitStdout`, verify output/exit code, `strategy` and
`attemptKey`; the block error is the fallback when no event exists. Backslashes, the run
worktree/repository prefixes (`<worktree>`), timestamps, GUIDs and duplicate whitespace are
normalized before hashing. The same failure after a repair therefore keeps the same key; a new
default head, conflict file set or verify error produces a different key and may repair again.
When the policy repairs, one transaction CAS-updates `TaskItems` from `Review` to `Ready` under the
same run/attempt/claim guards as the block path, resets `AgentAttempts=0`, normalizes
`MaxAttempts`, sets `AvailableAt=now`, clears the lease/start/completion/stop/decision claim, and
inserts the durable `review.auto_repair` row. The description receives one bounded
(<=1000-character) `Supervisor auto-repair guidance:` section: merge the current default branch into
the worktree, keep both the task and default-branch changes, resolve every conflict, run the project
verify command and commit the merge. A best-effort `task.transitioned` mirrors `Review -> Ready`.
`Supervisor:AutoRepairSameFailureLimit` (default 2) bounds repairs for one signature;
`Supervisor:AutoRepairMaxAttempts` (default 8) is the hard per-task backstop across signatures; zero
on either disables auto-repair and restores block-immediately. Checkout preflight, reviewer
configuration, budget and protected-branch failures never auto-repair.

A checkout preflight failure is a separate typed refusal:
- in `Human` mode returns a typed `PreflightFailed`, a `409`/`review.preflight_failed` on the API,
  leaves the task in `Review`, and keeps the worktree/branch. The panel shows the reason
  (`WrongBranch`, `DirtyRepository`, `BehindRemote` or `DivergedFromRemote`);
- in `Autonomous` mode blocks with `TaskStopReason.ReviewCheckoutNotReady`, an approval payload
  `ErrorCode` set to the preflight reason and a `review.preflight_failed` event. Nothing is
  requeued and the same stale branch is not merged again.

**No silent retry of a stale integration.** Every automatic merge attempt records an
`attemptKey` = `"<default branch>@<default head>#<reviewed commit>"`. Before a retry, the
coordinator counts earlier `review.merge_failed`, `review.auto_merge_failed` and
`review.integration_exhausted` events with the same key. At
`Supervisor:MaxRepeatedMergeFailures` (default 1, zero disables) the retry is refused and the
task blocks with `ReviewMergeFailed`/`RepeatedMergeFailure`. Because the key contains the
default-branch head, a repaired default branch (merged with its remote, a resolved auto-sync
branch, a fresh commit) produces a new key and the reviewed commit may be retried deliberately.
On a worker-backed project the head comes from that worker's own checkout through
`git.resolveBranchHead`; the server never reads a local clone. If the worker cannot return the
head, the decision fails closed with `DefaultBranchHeadUnavailable` and a
`ReviewCheckoutNotReady` stop instead of merging without the cap.
`review.preflight_failed` is deliberately excluded from that count: cleaning a dirty checkout or
checking out the default branch repairs the merge target without moving its head, and the
preflight failure already blocks the task instead of requeueing it. A checkout preflight, a merge
conflict and a failed integration verify (build failure) are not requeued by the watchdog; an
unresolved conflict uses the separate, bounded `MaxIntegrationRemediations` path described above,
and a verify or repeated merge failure uses the explicit `AutoRepairPolicy` step, each only while
its own limits allow it.

A timeout/cancellation aborts the merge with a non-cancellable `git merge --abort`. If the
checkout is still dirty afterwards (a killed merge can leave a staged tree without `MERGE_HEAD`),
it resets/cleans and verifies clean; the checkout was verified clean before the merge, so this
cannot discard human work that existed before the merge.

Source: `ReviewDecisionCoordinator.cs` (`ApproveCoreAsync`, `MergeOnceAsync`,
`TryRecoverConflictAsync`, `PruneAsync`, `RepeatDecisionAsync`), `GitWorktreeService.cs`.

## 4. Stop conditions and precedence

### 4.1 Evaluation order

For a loop that is `Running`, the checks run in this fixed order:

1. **Human state.** If the loop row is `Paused` or `Stopped`, return `Idle` and touch nothing.
   A human Pause/Stop is checked before and after the claim gate.
2. **Deadline.** If `DeadlineAt` is set and `now >= DeadlineAt`, stop with `Deadline`. A null
   deadline is not a stop.
3. **Project budget**, then **daily budget.** Sum the persisted cost of terminal runs
   (`Succeeded`, `Failed`, `TimedOut`, `Cancelled`) joined through `TaskItems.ProjectId` plus the
   live builder `BudgetReservations`; the daily gate uses terminal runs and reservations whose
   `StartedAt` is in the current UTC day. Stop with `BudgetExhausted` only when terminal spend
   itself is at or above the limit; when live reservations consume the remaining headroom the loop
   waits with `NoWork` / `Budget` instead of persisting a stop. The project gate is checked before
   the daily gate, so a loop that exhausts both reports the project reason.
4. **Repeated failure.** Consider the newest `MaxConsecutiveFailures` task-attributable terminal
   runs that started at or after `ProjectLoop.StartedAt`, ordered by `EndedAt ?? StartedAt`
   descending then id. If the full set is failures (`Failed`, `TimedOut`, `Cancelled`), stop with
   `RepeatedFailure`. Infrastructure-shaped failures are excluded from this streak: `Infrastructure`
   (worker/OpenCode offline or unavailable), `Timeout`, `LeaseExpired`, `LeaseLost`,
   `WorktreeFailed` (worktree repair) and legacy `VerifyFailed` rows whose feedback names a locked
   worktree DLL (`MSB3026`/`MSB3027`). A real `VerifyFailed` compile/test failure or other
   task-attributable failure still counts; a `Succeeded` run breaks the streak; fewer than the
   maximum is not yet a stop (unless the maximum is 1).
5. **No progress.** If the loop has been running for `Supervisor:NoProgressWindowMinutes`
   (default 240, zero/negative disables) and no task reached `Done` inside that window, yet
   work is waiting (a `Ready`/`Running` task, an active run, or a review the policy could
   advance), stop with `NoProgress`. The detail names the counts and the last Done timestamp.
   A recent `Done` clears the gate. The guard stops automatic retry churn; it never hides the
   cause, and the loop stays `Stopped` until a human repairs it and presses Start (keep-alive
   only restarts `QueueEmpty`). It is independent of `MaxConsecutiveFailures`: when that gate is
   disabled with a non-positive value, the no-progress guard still runs.
6. **Claim / no-work checks.** Under the claim gate, advance a due review first (it has its own
   reserved lane); otherwise refuse a builder claim when the builder pool is full; take a durable
   budget reservation (bind it to the exact claim or return it when the work source finds nothing);
   call the work source; if nothing is claimable, distinguish in-flight work, an active run, a
   retry backoff, a due-but-unclaimed race, reserved budget and Review work (§4.4).
7. **QueueEmpty.** Only when there is no claimable Ready row, no active run, no in-flight pipeline,
   no retry backoff, no actionable Review task and no reviewer-approved work waiting for a human:
   `TryStopAsync` writes `Stopped`, `QueueEmpty`, a detail and the supervisor actor in one
   conditional UPDATE.

The first stop gate that fires wins. It is attempted once through `TryStopAsync`, which persists
the reason, detail, tick time and supervisor actor only if the row is still `Running`. If a human
Pause/Stop or another writer changed the row after the gate read, the update matches zero rows and
the tick returns `Idle`; the human's row wins. A race is never retried as an overwrite.

**Stop detail.** `ProjectLoops.StopReason` and `StopDetail` are durable. The detail includes the
deadline, the exhausted limit and spend, or the failure count, and a stable UTC timestamp where
relevant. `TryStopAsync` only matches `Status = 'Running'`; it cannot stop a Paused or already
Stopped loop.

### 4.2 Stop-condition summary

| Condition | Type | Durable result | Can be auto-restarted? |
|---|---|---|---|
| Claimable work exists | no stop | loop stays `Running` | n/a |
| Human Pause | human | `Paused`, `PausedByHuman` | no |
| Human Stop | human | `Stopped`, `StoppedByHuman` | no |
| Deadline | supervisor | `Stopped`, `Deadline` | no |
| Project/daily budget | supervisor | `Stopped`, `BudgetExhausted` | no |
| Repeated failure streak | supervisor | `Stopped`, `RepeatedFailure` | no |
| No task reached Done inside the no-progress window while work waits | supervisor | `Stopped`, `NoProgress` with counts and last-Done timestamp | no; a human repairs the cause and Starts |
| Empty queue | supervisor | `Stopped`, `QueueEmpty` | yes, when a Ready row with attempts left or a Review row appears (the keep-alive query does not check deps/scope; see §4.4) |
| Working-hours window end | scheduler | `Paused`, `PausedBySchedule` | yes, at the next window by the same scheduler; in-flight runs finish |
| Reviewer-approved work in `Human` mode | no stop | loop stays `Running`, `NoWork` + detail | n/a (waits for human) |

`SupervisorKeepAlive` restarts only a loop whose `StopReason` is `null` or `QueueEmpty`. Every
other stop is a deliberate safety gate and is never overridden by a supervisor stop or by the
keep-alive path. The automatic restart uses `StartAsync`, which sets a fresh `StartedAt` and
`DeadlineAt`; a QueueEmpty restart therefore also resets the repeated-failure window and the
wall-clock deadline. This is a known behavioural consequence, not an accident of the keep-alive
query.

### 4.3 Human Pause/Stop and the no-override rule

- A human Pause/Stop is a loop-state transition, not a cancellation of the bounded pool. The
  worker stops starting new claims; every pipeline already in flight finishes its claim,
  executor, lifecycle and reviewer before the loop row is observed again. This avoids dropping a
  lease or duplicating a claim.
- A human Pause/Stop is never overwritten by a supervisor gate: `TryStopAsync` only updates a
  still-`Running` row; `KeepAlive` refuses `PausedByHuman`/`StoppedByHuman`; the loop checks the
  row before and after the claim gate.
- A `PausedBySchedule` pause is likewise never overwritten by `TryStopAsync` (it only matches
  `Running`), keep-alive or platform maintenance. Only the schedule service's conditional
  `ResumeByScheduleAsync` (or a human Resume/Run now) can clear it.
- **Known gap:** because in-flight pipelines are not cancelled, a pipeline already running when a
  human presses Pause/Stop can still complete its review policy; in `Autonomous` mode that means
  it can still merge an approved run after the human stop. Stop is a loop gate, not a run-kill
  switch. The README/`SPEC.md` "Kill switch" wording is not the current bounded-pool behaviour.
  A separate run cancellation/kill switch is future work.

### 4.3.1 Working hours and `PausedBySchedule`

A project can store one optional `ProjectSupervisorSchedules` row: an enable flag, an IANA time
zone (default `Europe/Prague`), up to 14 local windows, and `FinishInProgress = true`.
`WindowsJson` is a jsonb array; each window has a Mon-Sun day mask and `HH:mm` start/end. Windows
do not cross midnight in this phase, start must be earlier than end, and overlapping or touching
windows are merged by the pure `SupervisorScheduleCalculator`. A disabled schedule may have no
windows; an enabled one needs at least one. `FinishInProgress = false` is rejected with the typed
`HardStopNotSupported` error because there is no run cancellation/kill switch in this phase.

The hosted `SupervisorScheduleService` (`SupervisorSchedule:PollSeconds`, default 45 s) is a
deterministic database poll, not a model call. It skips entirely while the deployment drain blocks
claims or while this app instance is a passive supervisor. For each configured non-archived project:

- **Inside a window** (or an active manual override): a `Stopped` loop with `StopReason` `null` or
  `QueueEmpty` starts with actor `scheduler` only when `ProjectWorkAvailability` proves the next
  tick can progress; a `PausedBySchedule` loop resumes with actor `scheduler`; a `Running` loop is
  a no-op.
- **Outside every window**: a `Running` loop pauses with `PausedBySchedule` and actor `scheduler`;
  a `PausedBySchedule` loop is a no-op. In-flight runs, leases and reviewer sessions are not
  cancelled or interrupted. The pause blocks new claims only, so "finish in progress" is the
  same bounded-pool pause semantics as a human Pause (§4.3). The window is also a **start gate**:
  keep-alive and platform maintenance ask `SupervisorScheduleStore.IsWithinEffectiveWindowAsync`
  before restarting a `Stopped`/`QueueEmpty` loop, so work that arrives outside the hours waits for
  the next window instead of starting and being paused 45 seconds later.
- **Disabled**: only a `PausedBySchedule` loop resumes. Turning the schedule off cannot strand a
  project, and a human/deploy pause or any safety stop stays untouched.

The schedule never starts or resumes a `StoppedByHuman`, `PausedByHuman`, `PausedForDeploy`,
`BudgetExhausted`, `Deadline`, `RepeatedFailure`, `NoProgress`, `OpenCodeUnavailable`,
`UnexpectedError` or `MaxAttempts` loop. Only the safe `null`/`QueueEmpty` stop is startable. The
keep-alive path refuses `PausedBySchedule`, and maintenance classifies every `Paused` loop as owned
by its pause, so neither restarts it. Both paths also refuse the `QueueEmpty` restart outside the
effective window (or an active override); the schedule poll is not their only fence.

**Manual override.** A human Start/Resume outside the windows, or a task-level Run now by an actor
with `ManageLoop`, writes `ManualOverrideUntil = now +
SupervisorSchedule:ManualOverrideMinutes` (default 60) on the schedule row. While it is in the
future the schedule treats the project as inside a window and does not pause the loop. A Run now on
a `PausedBySchedule` loop resumes it as the human actor, so the existing Run now/task flow is not
weakened. A member with only `SubmitTask` can still promote the task to Ready, but Run now does not
create the override or resume a schedule pause; that would let the member extend the administrator's
working-hours policy. An explicit human Pause/Stop clears the override. Disabling the schedule also
clears it. The settings panel shows the active override, the schedule-pause state and the next
start/stop.

Source: `ProjectSupervisorSchedule`, `SupervisorScheduleCalculator`, `SupervisorScheduleStore`,
`SupervisorScheduleService`, `ProjectLoopStore.PauseByScheduleAsync`/`ResumeByScheduleAsync`.

### 4.4 QueueEmpty: what is and is not an empty queue

The queue-empty decision is a snapshot, not a reservation. `GetNextReadyAtAsync` embeds the exact
claim predicate (Ready, due, `AgentAttempts < MaxAttempts`, dependencies Done, no earlier same-
scope task in Ready/Running/Review). The loop uses it to distinguish these cases:

| Situation | Outcome | Loop |
|---|---|---|
| No claimable Ready row, no active run, no in-flight pipeline, no Review work | `Stopped(QueueEmpty)` | stop |
| A Ready row exists but `AvailableAt` is in the future | `WaitingForRetry`/`NoWork` with the backoff | stays `Running` |
| A Ready row is due but the work source returned nothing (another claimant/race) | `NoWork` | stays `Running`; a later tick retries |
| A Ready row is at or above `MaxAttempts` | the watchdog first blocks it with `TaskStopReason.MaxAttempts`; a legacy row that appears between passes is unclaimable but never hidden | the block is visible in Needs Attention; a row found only by the claim path can still reach `QueueEmpty` until the next watchdog pass |
| A Ready row is blocked by an unfinished dependency | unclaimable; not queued work | can still reach `QueueEmpty`; the claim loop itself does not spin (but see the keep-alive caveat below) |
| A Ready row is blocked by an earlier same-scope `Ready`/`Running`/`Review` task | unclaimable; not queued work | can still reach `QueueEmpty`; the claim loop itself does not spin (but see the keep-alive caveat below) |
| An active run (`Starting`/`Running`/`WaitingForApproval`) exists | `NoWork` | stays `Running` |
| Another pipeline of this project is in flight | `NoWork` | stays `Running` |
| A `Review` task has an actionable latest succeeded run (missing verdict, reviewer reject/error, autonomous approve) and is not held by an infrastructure backoff | `NoWork`; the loop advances the review gate | stays `Running` |
| A `Review` task is held by an infrastructure backoff (`AvailableAt` in the future) | `NoWork`; the reviewer is not retried until the backoff | stays `Running` |
| A `Review` task is reviewer-approved and waiting for a human (`Human` mode) | `NoWork` with "waiting for a human review decision" | stays `Running` |
| A `Review` task has a stale/non-succeeded latest run | not actionable; ignored | can reach `QueueEmpty` |
| The project is archived | not selected/claimed | no work |

**The non-empty signals.** A retry backoff, an active run (`Starting`/`Running`/
`WaitingForApproval`), another in-flight pipeline and a Review task are all reasons to keep the
loop `Running`; none of them is an empty queue. A Ready row that is already due but was not
claimed is a one-tick race, also a wait rather than a stop. In the product's shorthand, an
`AvailableAt`-held Ready row and a due-but-unclaimed Ready row are **"blocked Ready rows" that are
not an empty queue**: they keep the loop alive and are retried. A Ready row blocked by a
dependency or work scope is a different state and is handled below.

The phrase "blocked Ready rows" has two distinct meanings in the implementation: a row held back
by `AvailableAt` (retry backoff) is a **wait**, while a row blocked by a dependency or work scope
is **structurally unclaimable** and is not counted as queued work. The latter is not one of the
non-empty signals: it cannot be claimed until another task changes state, so if it is the only
remaining work the normal `QueueEmpty` stop applies. Neither path can make the claim loop spin.

**Keep-alive caveat.** `SupervisorKeepAlive` uses a broader query than the claim predicate: it
looks for any `Ready` row with `AgentAttempts < MaxAttempts` or any `Review` row, without checking
dependencies or work scope. A stopped `QueueEmpty` loop that has only a structurally blocked Ready
row (or a stale `Review` row) can therefore be started and immediately stopped again on each poll.
The claim loop itself does not spin, but this restart churn is a known residual risk (§8 item 16).

A `Review` task is not an empty queue. The loop stays `Running` for reviewer-approved work in
`Human` mode so a human decision wakes it instead of silently stopping the project. The deadline,
budget and repeated-failure gates still apply while waiting.

### 4.5 Lease recovery

Lease recovery is part of the supervisor, not a manual repair:

- `SupervisorWorker` runs `SupervisorRecovery.RecoverAsync` once before the first claim, then on
  the independent `Supervisor:RecoveryIntervalSeconds` timer. The timer runs while a loop is
  `Running`, `Paused` or `Stopped`, because an expired lease left by a crashed worker must not keep
  a task `Running` forever just because a human stopped the loop.
- It iterates every non-archived project, calls `ITaskQueue.RecoverExpiredAsync(projectId, now)`
  and never claims work. A failure is logged, reported in `SupervisorState` as the latest recovery
  error and retried on the next interval; it does not stop the worker or the host.
- The queue transaction takes expired leases with `FOR UPDATE SKIP LOCKED` only for tasks that are
  still `Running` with `LeaseOwner IS NOT NULL` and `LeaseUntil < now`. Rows without a lease
  (including seeded/demo `Running` rows) are untouched.
- If the task's latest run is already `Succeeded`, success wins over expiry: the task moves
  `Running -> Review`, the lease is cleared, the latest agent becomes `Idle`, and the task is never
  requeued.
- Otherwise the orphan active runs become `Failed` with `FailureReason = 'LeaseExpired'`, a
  `run.failed` event is written, and the run's pending approvals are expired. The task is requeued
  with `RecoveryBackoff` (30 seconds) on the infrastructure budget: `AgentAttempts` is given back
  and `InfrastructureAttempts` advances. Only after the queue's `MaxInfrastructureFailures` is the
  task blocked with `TaskStopReason.InfrastructureFailed`. The recovered run's agent is set `Idle`
  (retry) or `Error` (block), `CurrentTask = null`, `StateChangedAt = now`, including a latest run
  that was already terminal before recovery; an agent with another active run is left alone.
- Recovery does **not** add the recovered run's `CostUsd` to `AgentInstance.CostToday`; the run row
  keeps the cost and the project budget counts it. This is a documented cost-cache gap.

Source: `SupervisorRecovery.cs`, `SupervisorWorker.cs`, `DapperTaskQueue.cs`
(`RecoverExpiredAsync`), `ITaskQueue.cs`.

## 5. Budgets and limits

### 5.1 Attempt budgets

`TaskItems` carries three counters; they are not interchangeable:

| Field | Meaning | Changed by | Bound |
|---|---|---|---|
| `Attempts` | monotonic claim sequence and `Runs.Attempt` number | `+1` on every claim, including an infrastructure retry | no agent-budget comparison; the lease guard uses `LeaseOwner` + `Attempts`; `ux_runs_task_attempt` keeps run attempts unique |
| `AgentAttempts` | user-visible normal agent attempts | `+1` on claim; `-1` (floor 0) on an infrastructure requeue | blocks when `>= MaxAttempts` |
| `InfrastructureAttempts` | consecutive infrastructure failures | `+1` on an infrastructure failure or expired lease | blocks when the incremented count reaches `MaxInfrastructureFailures` (default 5) |
| `MaxAttempts` | per-task agent attempt budget | set on task creation/reassignment | default 3; task creation and delegated plans validate 1–10 |

**Normal failure.** A failed/timed-out/cancelled run or a non-infrastructure review reject checks
`claim.Task.AgentAttempts >= claim.Task.MaxAttempts`. Below the limit the task returns to `Ready`
at `now + RetryBackoffSeconds` (default 30 s) with the lease cleared and the agent `Idle`. At
equality it blocks with the mapped `TaskStopReason` (`VerifyFailed`, `Timeout`, `WorktreeFailed`,
`OpenCodeFailed`, `EmptyDiff`, `SessionDirectory`, otherwise `MaxAttempts`; a review reject uses
`MaxAttempts`). The claim that reaches `MaxAttempts` is allowed to run; its failure is what blocks,
so the task gets exactly `MaxAttempts` normal attempts. The attempt limit is also part of the
claim predicate (`AgentAttempts < MaxAttempts`); a `Ready` row at the limit is unclaimable and is
ignored by the queue-empty wait.

**Watchdog invariant.** A Ready row at the limit must not stay Ready just because the claim skips
it. `AttemptBudgetWatchdog` runs on startup, after every lease-recovery pass and on every pool
pass, independently of the loop status (a stopped project cannot hide it). It calls
`ITaskQueue.EnforceAttemptBudgetAsync`, one statement that blocks every Ready row with
`AgentAttempts >= MaxAttempts` and every stale Running row with the same budget, no active run and
no live lease. The row gets `TaskStopReason.MaxAttempts` and a detail naming the agent attempts,
`MaxAttempts` and the claim sequence. It never compares `Attempts`, so a task whose claim sequence
is above the maximum because of infrastructure retries but whose `AgentAttempts` is still low stays
Ready and claimable. A live Running row is never touched: the final allowed attempt may finish and
its own failure applies the block.

**Automatic unblocking.** The watchdog and the keep-alive may only make a task Ready again when the
agent budget is actually available. Keep-alive already requires `AgentAttempts < MaxAttempts`; the
watchdog only blocks. The automatic reviewer retry returns to Ready only below the budget and
blocks at it. The only path that raises the budget is an explicit human Retry, which sets
`AgentAttempts = 0` (and repairs a non-positive `MaxAttempts` to the default) and records the old
and new counters in `task.retried`. A direct retry therefore always produces a claimable row.

**Infrastructure failure.** A worker/OpenCode lane timeout/unavailability or an expired lease is
handled on the separate infrastructure budget: the claim's `AgentAttempts` is given back, the task
is requeued with the backoff and the agent returns to `Idle`. The task blocks with
`TaskStopReason.InfrastructureFailed` only when the incremented `InfrastructureAttempts` reaches
`Supervisor:MaxInfrastructureFailures` (default 5, validated positive). This is why a dead worker
does not consume the agent's normal attempt budget. A zero/negative infrastructure maximum is
invalid; direct construction clamps it to at least 1, while options validation rejects it.

**`ActiveRunExists`.** Another active run for the same task is not a normal task failure: there is
no run row and no agent is touched. The task is requeued with the backoff. If it also has no agent
attempts left, it is left for lease recovery rather than blocked here.

**Zero/negative `MaxAttempts`.** The UI/API and delegated-plan parser never produce a value
outside 1–10. A hand-repaired `MaxAttempts <= 0` is treated as exhausted
(`AgentAttempts >= MaxAttempts`), so the watchdog blocks it as `MaxAttempts` and Needs Attention
offers Retry. Retry repairs the maximum to `TaskAttemptBudget.DefaultMaxAttempts` and clears the
agent budget, so the row is claimable instead of silently unclaimable. It is still not a supported
budget; the repair exists so bad data cannot hide work.

**Review rounds vs attempts.** The reviewer does not have its own round counter. A reviewer
reject/error writes a decision and returns the task to `Ready` (or blocks at the agent budget).
With `MaxAttempts = 3`, the initial builder attempt and two review rounds are allowed, and the
third failed attempt blocks — matching the development loop's "max 2 review rounds, third
escalates". A task configured with a higher `MaxAttempts` gets more rounds.

Source: `Entities.cs`, `DapperTaskQueue.cs` (`ClaimSql`, `RequeueInfrastructureSql`,
`RejectCoreAsync` caller), `RunLifecycle.cs`, `ReviewDecisionCoordinator.cs`
(`RejectCoreAsync`), `TaskService.cs`, `TaskDelegation.cs`.

### 5.2 Time budget

- `Supervisor:MaxLoopHours` (default 8) is applied by `ProjectLoopStore.StartAsync` as
  `DeadlineAt = now + MaxLoopHours`. Start also writes `StartedAt`, which scopes the repeated-
  failure gate.
- Pause keeps the deadline; Resume shifts it forward by `now - UpdatedAt` (the paused duration),
  so paused time does not consume the wall-clock budget. A row without a deadline gets
  `now + MaxLoopHours` on Resume.
- The deadline gate stops when `now >= DeadlineAt`. A null deadline is not a stop; the loop never
  invents one.
- A QueueEmpty automatic restart calls Start, which replaces `StartedAt` and `DeadlineAt`; a new
  wall-clock budget and a fresh failure window begin. Budget/deadline/repeated-failure stops are
  not auto-restarted.
- `MaxLoopHours` must be positive. Options validation rejects zero/negative; the infrastructure DI
  falls back to 8 hours for a non-positive value; `ProjectLoopStore` throws for a non-positive
  duration passed directly.
- Run/verify/reviewer timeouts are separate operating limits, not part of `MaxLoopHours`:
  `RunTimeoutSeconds` (default 1800; shipped appsettings 3600), `VerifyTimeoutSeconds` (900),
  `ReviewTimeoutSeconds` (900), `OpenCodeCommandTimeoutSeconds` (600).

Source: `SupervisorOptions.cs`, `ProjectLoopStore.cs`, `SupervisorLoop.cs`,
`src/AgentAtrium.Infrastructure/DependencyInjection.cs`, `appsettings.json`.

### 5.3 Roster capacity (there is no global concurrency setting)

- Capacity is the number of agents on the active roster, read at the start of every pool pass and
  before every refill through `ISupervisorCapacity` and applied to `SupervisorRunCoordinator`. A
  busy pool re-reads the roster on a short refresh interval, so a hire raises the capacity inside
  the running pass without a process restart; deleting/archiving an agent or project lowers it.
- Within that width the queue is the real limit: a role with N agents allows N concurrent tasks of
  that role, and each agent runs at most one task. The claim joins `Agents` on the task's role,
  rejects a busy agent (`TaskItems.ClaimedAgentId` or an active run), and prefers an idle agent
  ordered by desk then id; a busy agent is reused only when every eligible agent is busy.
- `MaxTicksPerWake` (32) is a floor, not a cap: the wake budget is `max(32, capacity + 1)` so a
  roster larger than 32 still fills. The extra `+1` is the reserved reviewer lane.
- Zero agents is clamped to one pool slot so an empty roster can still observe and stop an empty
  queue; it does not make any task claimable because the per-role claim still needs an agent.
- There is no durable `SupervisorSettings` row, no `Supervisor:MaxConcurrentRuns` option, no
  board control and no `/api/loop/settings` endpoint. The loop status payload reports the
  process-wide `capacity`, the project's `projectCapacity` and a read-only per-role
  `roles` array (`role`, `agents`, `busy`, `available`).

Source: `SupervisorWorker.cs`, `SupervisorRunCoordinator.cs`, `SupervisorCapacity.cs`,
`DapperTaskQueue.cs`, `LoopApi.cs`, `LoopControlService.cs`.

### 5.4 Project and daily USD budgets

- **Spend basis.** The project gate sums `Runs.CostUsd + Runs.ReviewCostUsd` for terminal
  runs (`Succeeded`, `Failed`, `TimedOut`, `Cancelled`) whose task belongs to the project, plus the
  live `BudgetReservations` of in-flight builder runs. The daily gate does the same for terminal
  runs and reservations whose `StartedAt` is in the current UTC day
  (`[dayStart, dayStart + 1 day)`). The sums are decimal throughout (`LoopBudgetCalculator`),
  never `double`.
- **Equality is exhausted.** The gate stops when `spent + reserved >= limit`, not only when
  strictly above.
- **Zero is valid.** A project or daily budget of `0` is a hard "no spend" limit and stops
  immediately (even with zero spend). A daily budget of `null` disables the daily gate.
- **Negative is invalid and exhausted.** A negative project or daily limit is treated as an
  exhausted budget stop with an explicit "invalid (negative)" detail. No work may start under a
  nonsensical limit.
- **Precedence.** Project is evaluated before daily; a loop that exhausts both reports the project
  reason. The first terminal-spend budget decision is persisted as `BudgetExhausted` with the limit
  and spend. A fully reserved project waits with `NoWork` / `Budget` instead of persisting a stop;
  only terminal spend itself is a durable stop.
- **Reserved at claim time.** `BudgetReservationStore.TryReserveAsync` takes a row under a
  per-project advisory lock before the work source is asked for work; the amount is
  `Supervisor:BudgetReservationUsd` capped by the remaining project and daily headroom. The row is
  bound to the exact `(TaskId, Attempt)` claim before the pipeline registers. The lifecycle
  releases it on success, failure, timeout, cancellation and a run-less budget block; lease
  recovery deletes a crashed run's row; an unbound ticket expires after two minutes. A reservation
  is an estimate, not a cap: the live poll raises its own row to the accrued cost and still
  interrupts at the real limit.
- **Not the source of truth.** `AgentInstance.CostToday` is a display cache and is not used for
  the gate. It is not updated by lease recovery and is not a daily rollover ledger.
- **Reviewer cost is budgeted.** A reviewer session's cost is written to
  `Runs.ReviewCostUsd` and to the per-session `RunReviewCosts` ledger with the approval payload
  as evidence. The unique `(RunId, SessionId)` ledger key makes a repeated write idempotent;
  distinct reviewer attempts accumulate. The claim-time task cap, the live run check and the
  project/daily gates all add `ReviewCostUsd` to the builder's own `CostUsd`, never instead of
  it. A review is not started when the builder already exhausted a budget; the loop stops or the
  task blocks exactly as the corresponding gate would.
- **Per-task budget.** A task's own `BudgetUsd` is a hard cap on its terminal-run spend,
  including reviewer cost. It is evaluated before a claim, during a live run and before an inline
  reviewer; a task-only cap blocks that task and leaves the project loop Running. It does not
  raise a separate alert.

Source: `LoopBudgetCalculator.cs`, `BudgetReservationStore.cs`, `LoopBudgetCalculatorTests.cs`,
`SupervisorLoopTests.cs` (reservation admission), `RunExecutorTests.cs` (live poll),
`SupervisorLoop.cs` (`EvaluateStopConditionsAsync`), `RunLifecycle.cs` (release),
`ReviewModels.cs` (`ReviewApprovalPayload.CostUsd`), `ReviewGate.cs`
(`PersistReviewCostAsync`).

### 5.5 Repeated-failure streak

`MaxConsecutiveFailures` (default 3) is a project-level stop gate, tied to the current Start:

- Only terminal runs that started at or after `ProjectLoop.StartedAt` are considered. A human Start
  moves `StartedAt` forward, so a `RepeatedFailure` stop followed by Start begins a fresh streak;
  old failures remain durable history but cannot re-trigger the stop before the loop claims again.
- A null `StartedAt` (legacy/hand-seeded row) falls back to the whole terminal history.
- Order is `EndedAt ?? StartedAt` descending, then id descending; at most
  `MaxConsecutiveFailures` rows are inspected.
- A `Succeeded` run breaks the streak. Infrastructure-shaped failure reasons (`Infrastructure`,
  `Timeout`, `LeaseExpired`, `LeaseLost`, `WorktreeFailed`) and legacy `VerifyFailed` rows with a
  locked worktree DLL marker (`MSB3026`/`MSB3027`) are excluded so a dead worker/OpenCode lane,
  worktree repair or file lock is handled by `InfrastructureAttempts`, not by stopping the whole
  project. A real `VerifyFailed` compile/test failure still counts. Fewer terminal runs than the
  maximum is not yet a stop, unless the maximum is 1.
- A non-positive maximum from a direct `Options.Create` disables the gate with a warning rather
  than treating an empty streak as "all failed"; host options validation rejects it.
- A QueueEmpty automatic restart calls Start and resets `StartedAt`, so it also resets the streak.
  A budget/deadline/repeated-failure stop does not auto-restart and keeps the streak/history.

Source: `SupervisorLoop.cs` (`EvaluateStopConditionsAsync`), `ProjectLoopStore.cs`,
`SupervisorKeepAlive.cs`.

### 5.6 No-progress window

`Supervisor:NoProgressWindowMinutes` (default 240, `0`/negative disables) is a churn guard, not a
second failure classifier:

- It only fires after the loop has been running for a full window (`now - StartedAt >= window`).
- A task whose `CompletedAt` is inside the window clears it. The most recent `Done` timestamp is
  the baseline; if there is none, `StartedAt` is shown.
- Work must still be waiting: at least one `Ready` or `Running` task, at least one active run
  (`Starting`/`Running`/`WaitingForApproval`), or a review the policy could advance. A loop that
  is merely idle with no work falls through to `QueueEmpty` instead.
- The typed result is `Stopped`/`NoProgress`; `StopDetail` lists the `Ready`/`Running`/active-run
  counts, whether a review was due, and the last `Done` timestamp or `StartedAt`. A stale project
  checkout, a failing verify command or an unresolved merge is a typical cause; the detail points
  at those.
- Stopping is deliberate: `SupervisorKeepAlive` only restarts `QueueEmpty`, so a `NoProgress` stop
  waits for a human. The cause is visible in the loop panel and the persisted row; it is not
  hidden by another automatic retry.

**Watchdog cooperation.** Only reviewer infrastructure failures
(`ReviewErrorCodes.IsInfrastructure`: worker/OpenCode lane, timeout, evidence) are retried on the
reviewer's infrastructure budget. `ReviewMergeFailed`, `ReviewCheckoutNotReady`, merge conflicts,
integration/build failures and `PreflightFailed` never auto-requeue a builder attempt; an
unresolved integration conflict may use the single bounded `MaxIntegrationRemediations` return, and
a repairable verify/repeated merge failure is returned to the builder only by the deterministic
`AutoRepairPolicy` described in §3.10, with its own signature and per-task limits. Configuration,
budget and protected-branch failures never auto-requeue a builder attempt. An external watchdog may
reopen the same reviewed run. A merge/integration/build failure is refused by the `attemptKey` guard
until the default-branch head changes; a checkout preflight failure blocks the task again when the
checkout is still dirty or on the wrong branch, but once the checkout is cleaned or checked out to
the default branch the same reviewed commit may retry without moving the head.

Source: `SupervisorLoop.cs` (`EvaluateNoProgressAsync`), `SupervisorOptions.cs`,
`ReviewDecisionCoordinator.cs`, `RunFailureClassifier.cs`.

## 6. Safety gates

| Gate | Enforcement | Failure / typed result | Source |
|---|---|---|---|
| Reviewer is read-only (role) | The seeded `Reviewer` role has `edit:"deny"`, `shell:"deny"`, `subagent:"deny"`; the prompt forbids editing, committing, merging, rebasing, tagging, pushing and write commands | missing role/blank `AgentName`/invalid model is a typed review error; no approval | `AtriumSeeder.cs`, `ReviewGate.cs` |
| Reviewer is read-only (worktree) | Before the session: clean worktree and `HEAD == Run.CommitSha`; after the session: clean worktree and unchanged `HEAD` | `WorktreeDirty`, `CommitMismatch`, `ReviewerModifiedWorktree`; verdict discarded; no approval | `ReviewGate.cs` |
| Reviewer session location | The created session directory must equal the retained run worktree | `ReviewSessionDirectory`; interrupt and typed error | `ReviewGate.cs` |
| Reviewer cannot change task/run/agent | `ReviewGate` writes only the `review` approval, the best-effort `review.completed` event and the evidence copy; it never writes task/run/agent state | task/run/agent unchanged | `ReviewGate.cs` |
| No merge to a protected branch | `MergeIntoDefaultBranchAsync` refuses `main`/`master` regardless of `Project.DefaultBranch` | `ProtectedBranch` | `GitWorktreeService.cs` |
| Merge checkout must be on the default branch | Review preflight `InspectCheckoutAsync`: `git rev-parse --abbrev-ref HEAD` must equal `Project.DefaultBranch` (a detached HEAD is refused) | `WrongBranch` / `ReviewCheckoutNotReady` | `GitWorktreeService.cs` |
| Merge checkout must be clean | `git status --porcelain` must be empty | `DirtyRepository` / `ReviewCheckoutNotReady`; merge not attempted | `GitWorktreeService.cs` |
| Merge checkout must not be behind or diverged | Compare `HEAD` with the remote-tracking default (`@{upstream}`, `branch.<default>.remote`/`merge`, or `origin/<default>`) via `git rev-list --left-right --count` | `BehindRemote`/`DivergedFromRemote`; merge not attempted; a checkout with no remote-tracking ref is `Ready` | `GitWorktreeService.cs` |
| The same stale merge must not loop | Automatic merge/integration/build failures record `attemptKey = <default>@<head>#<reviewed commit>`; at `MaxRepeatedMergeFailures` the retry blocks with `ReviewMergeFailed`/`RepeatedMergeFailure`; a repaired default head makes a new key. The separate `AutoRepairPolicy` may first return the task to `Ready` with guidance while its signature/backstop limits allow. Checkout preflight failures are excluded because cleaning/wrong-branch repairs do not move the head and already block the task | `ReviewMergeFailed`; branch/worktree kept; no automatic replay of the stale base | `ReviewDecisionCoordinator.cs`, `AutoRepairPolicy.cs` |
| A stale auto-sync branch or PR must not block sync | `SyncCheckoutAsync` merges the remote default into a clean local default, backs up every stale `chore/auto-sync-*` branch as `atrium-backup/*`, deletes it, and creates a fresh branch from the current local default when it is ahead; a matching `origin/chore/auto-sync-*` — including a remote-only leftover whose local branch is already gone — is reported as a typed `AutoSyncPullRequestOpen` blocker naming it instead of claiming a clean replacement; dirty/wrong-branch/conflict/timeout returns a typed blocker and changes no branch without a backup | `ProjectSyncOutcome`/`ProjectSyncBlocker`; nothing is deleted without a backup; local dev is never left behind silently | `GitWorktreeService.cs`, `ProjectSyncApi.cs` |
| No-progress churn guard | `Supervisor:NoProgressWindowMinutes` with waiting work and no recent `Done` | `Stopped`/`NoProgress` with counts and last-Done detail; not auto-restarted | `SupervisorLoop.cs` |
| Review retries are infrastructure-only | `ReviewErrorCodes.IsInfrastructure` gates the reviewer infrastructure budget; a merge/verify failure may use the separate deterministic auto-repair budget (bounded by `AutoRepairSameFailureLimit`/`AutoRepairMaxAttempts`), while `ReviewMergeFailed`/`ReviewCheckoutNotReady`/configuration/protected-branch failures still block instead of requeueing when exhausted or non-repairable | typed task stop; no unbounded builder requeue | `ReviewDecisionCoordinator.cs`, `AutoRepairPolicy.cs`, `RunFailureClassifier.cs`, `ReviewErrorCodes.cs` |
| Merge source must exist and be the approved commit | Branch must resolve; its tip must equal `Run.CommitSha`; the merge uses that exact SHA | `BranchNotFound`, `StaleCommit` | `GitWorktreeService.cs` |
| Merge must be serialized and non-cancellable | The shared `ProjectCheckoutMutationGate` `SemaphoreSlim` serializes the review merge and `SyncCheckoutAsync`; `git merge --no-ff` runs with `CancellationToken.None` and a bounded command timeout; cleanup on failure is non-cancellable | timeout/cancel is `MergeFailed`/`MergeConflict`/`MergeTimeout`; checkout restored | `ProjectCheckoutMutationGate.cs`, `ReviewDecisionCoordinator.cs`, `GitWorktreeService.cs` |
| Merge must not discard human work | The checkout was verified clean before the merge; cleanup aborts `MERGE_HEAD`, resets/cleans a still-dirty tree left by the killed merge, and verifies clean afterwards | cleanup diagnostics are surfaced, not hidden | `GitWorktreeService.cs` (`CleanupFailedMergeAsync`) |
| Conflict integration is bounded | `Supervisor:IntegrationAttempts` (default 2, zero disables) merges the default branch into the run branch with `-X ours` then `-X theirs`, verifies, and retries the main merge; never increments agent attempts. `Supervisor:MaxIntegrationRemediations` (default 1) bounds the return to the programmer for an unresolved conflict | exhausted: `MergeFailed` in Human mode; in Autonomous an unresolved conflict first returns `Ready` with reviewer findings + integration output, a repeated exhaustion or spent remediation blocks `ReviewMergeFailed`/`AutoMergeFailed`; a verify failure after integration uses `AutoRepairPolicy` while its limits allow; worktree/branch kept | `ReviewDecisionCoordinator.cs`, `AutoRepairPolicy.cs`, `GitWorktreeService.cs` |
| Prune only after a successful merge | `PruneAsync` runs only after the merge and the `Review -> Done` + decision transaction; `RemoveAsync(force:false)` refuses a dirty worktree; branch delete only after merge | prune failure is recorded (`worktreePruned=false`, `pruneError`), task stays `Done`; retry prune | `ReviewDecisionCoordinator.cs` |
| Human approve only for a reviewer-approved latest succeeded `Review` run | `DecideAsync` checks task `Review`, latest run, `Succeeded`, reviewer `Approve`, commit/branch/worktree present, no existing decision; in `Human` mode this is the normal path, while `Autonomous` normally merges first but still accepts a human decision if the run is still in `Review` | `InvalidState`, `Conflict`, `ReviewPending`, `Validation`; no transition | `ReviewDecisionCoordinator.cs` |
| Human reject requires feedback | Human rejection with empty feedback is rejected before any write | `Validation`; max 4 KB | `ReviewDecisionCoordinator.cs` |
| Human/autonomous decisions are idempotent | Same decision repeated is a successful no-op; different decision is a conflict; approved decision may retry only the prune | `Conflict`; no second merge | `ReviewDecisionCoordinator.cs` |
| Cookie boundary | `/api/loop/...`, `/api/runs/{id}/review[/decision]`, `/api/runs/{id}/evidence[/file]` and the board/run pages require a first-party cookie session | anonymous API calls return `401`; pages redirect to `/login`; see `docs/AUTH.md` | `LoopApi.cs`, `ReviewApi.cs`, `ReviewEvidenceApi.cs`, `README.md` |

**Read-only is not an OS sandbox.** The reviewer's permissions come from the OpenCode role config;
the worktree/HEAD check is the fallback. A malicious or misconfigured role that can write outside
the worktree is not contained by this gate. This is a residual risk, not a claimed sandbox.

**Merge-before-decision window.** The merge is a local git commit that happens before the
`Review -> Done` + `review.decision` transaction. A crash in that window leaves the merge in the
default branch and the task in `Review`. A repeated approve re-checks `AlreadyMerged` and then
completes the decision; a human reject in that window is possible and would return the task to
`Ready` while the merge remains. This is documented as a residual risk in §8.

## 7. Failure and crash recovery

| Failure/crash point | What survives | Recovery |
|---|---|---|
| Crash before the run row is inserted | `TaskItems` is `Running` with a lease and `Attempts` | lease expiry -> `RecoverExpiredAsync`: no orphan run, task requeued/blocks on infrastructure budget; agent reset |
| Crash after `Starting`/`Running` run row | run row, task lease, `run.started` | orphan run -> `Failed`/`LeaseExpired`, `run.failed`, pending approvals expired, task requeued (30 s) or blocked at `MaxInfrastructureFailures`; agent `Idle`/`Error` |
| Crash leaves the run `Succeeded` with a commit but the task still `Running` when its lease expires | run `Succeeded` + commit, task `Running`, no `review.pending` | `RecoverExpiredAsync` moves `Running -> Review` and writes the `review.pending` marker and the run's agent cost in the same recovery transaction; a repeated recovery or a late lifecycle finds the marker and adds no second cost |
| Crash after the executor's success transaction but before `RunLifecycle`, with the task already `Review` | task `Review`, run `Succeeded`, commit/worktree, `run.succeeded`/`worktree.retained`; no `review.pending` | the loop's review-advance path runs the reviewer for the succeeded run; this shape is already past lease recovery, so the lifecycle cost marker is still not replayed and `AgentInstance.CostToday` can miss this cost (run row/project budget still count it) |
| Crash after `review.pending` but before the reviewer | `review.pending` marker, agent cost, task `Review` | next tick sees no `review` approval and starts the reviewer; the marker makes lifecycle idempotency safe |
| Reviewer crashes/times out before a durable approval | task `Review`, run `Succeeded`, no approval or an infrastructure error | next tick retries the reviewer; an infrastructure error is retried on `InfrastructureAttempts` and blocks after `MaxInfrastructureFailures`; a reviewer configuration or run-evidence failure blocks with `ReviewerConfigFailed` and does not spend a builder attempt; an output error is recorded and the policy returns the task to `Ready`/`Blocked` |
| Missing reviewer role or invalid reviewer model | typed `ReviewerRoleMissing`/`ReviewerRoleInvalid`/`ReviewerModelInvalid`, `ApprovalStatus.Pending` review approval, no reviewer session | the policy blocks the task with `ReviewerConfigFailed`, keeps the completed run/worktree and writes `review.configuration_failed`; no builder rerun and no new agent attempt |
| Malformed reviewer output | typed `Error`/`Pending` approval with `ErrorCode`/`Error`, no approval fabricated | policy writes `review.decision` reject; task `Ready` with backoff or `Blocked` at the agent budget; the next prompt carries the typed reviewer error |
| Crash after reviewer approval but before policy | `review` approval, task `Review` | `FindReviewToAdvance`/`ApplyGateResultAsync` retries the idempotent policy: Human waits, Autonomous merges, reject/error requeues |
| Project checkout is stale at approve time | task `Review` (Human) or `Blocked` with `ReviewCheckoutNotReady` (Autonomous), run `Succeeded`, worktree/branch intact; `review.preflight_failed` or a typed `PreflightFailed` response | repair via `POST /api/projects/{id}/sync` (merge remote, replace a stale auto-sync branch with a backup) or check out/clean the default branch by hand. In Human mode approve the same run again; in Autonomous mode use Retry (`Blocked -> Ready`, a new run) after checking the branch. `GET /api/projects/{id}/checkout` shows the typed state |
| The same automatic merge failed after an auto-repair or a spent remediation | `review.auto_repair` events with the same `repairKey`, or `review.remediation_requested`, task `Ready`; after the limit, `Blocked` with a `StopDetail` naming the repeated signature | an unresolved conflict first returns `Ready`/`IntegrationRemediation` with the reviewer findings and integration output; a verify or repeated merge failure returns `Ready` with merge guidance (auto-repair). Only the exhausted signature/per-task backstop or a spent remediation blocks. A new default head/conflict set/verify error is a new key and may repair again. The branch/worktree are never deleted for a failed merge |
| Crash after merge but before `Review -> Done` + decision | merge commit in the default branch, task `Review`, no decision | a repeated approve sees `AlreadyMerged`, writes the decision and moves `Review -> Done`; a human reject in this window is a residual risk |
| Crash after `Done` + decision but before prune | task `Done`, decision payload with `worktreePruned=false` | repeated approve/Retry prune removes the worktree/branch and updates the payload; a missing worktree/branch counts as pruned/deleted |
| Crash after prune but before payload update | task `Done`, decision payload stale | repeated approve retries prune; missing worktree/branch are treated as success; payload is corrected |
| Policy/reviewer throws unexpectedly | reviewer approval (if any) remains durable; task `Review` | the loop logs and the next tick retries; a review policy exception never invents a transition |
| Existing review approval payload unreadable | `review` approval row exists | `ReviewGate` returns `MalformedApprovalPayload`; the policy blocks `Review -> Blocked` with `TaskStopReason.ReviewerConfigFailed`, the typed code in `StopDetail` and `review.payload_unreadable`; the task leaves `Review`, so the next tick can advance a healthy review and the same corrupt row is not retried forever |
| Duplicate reviewer sessions (two processes) | both may append `review` approvals | latest approval wins; there is no unique `(RunId, Kind)` index; residual risk |
| Expired lease while the loop is Paused/Stopped | task `Running`, lease expires | the independent recovery timer reclaims it; it never claims work and does not restart the loop |
| Project archived during a run | run/approval/task rows remain | the project is not selected/claimed; recovery only considers non-archived projects; an in-flight pipeline can still finish |

**Cost-cache gaps.** Two paths deliberately keep the run row as the source of truth and do not
update the display cache:

1. For a failed/requeued orphan run, `RecoverExpiredAsync` does not add the recovered run's
   `CostUsd` to `AgentInstance.CostToday`; the run row and project budget count it. The
   committed-success path that recovery moves to `Review` is the exception: it writes the
   `review.pending` marker and the run's agent cost together, exactly once per run.
2. A crash after the executor success transaction but before `RunLifecycle`, with the task already
   back in `Review`, means no `review.pending` marker is written; the review-advance path starts
   the reviewer but does not replay the lifecycle cost, so `CostToday` can miss that run's cost.
   The run row/project budget still count it. The `Running` shape of the same crash is covered by
   lease recovery above.

In addition, the reviewer session cost is written to `Runs.ReviewCostUsd` and the
`RunReviewCosts` ledger, so the project/daily/task gates count it. The approval payload remains
the per-session evidence. A process crash after the reviewer session ends but before that write
can still lose the last session's cost; the next reviewer attempt is a new session and is
counted normally.

## 8. Open questions and residual risks

1. **Open question — one supervisor per project?** The queue-empty and budget checks are
   snapshots, not reservations. With more than one supervisor on the same project, another
   claimant can take/requeue the last Ready row between `GetNextReadyAtAsync` and `TryStopAsync`;
   a `QueueEmpty` stop can be written while a Ready task remains (it waits for the next Start) and
   a just-under-budget check can overshoot. The intended deployment is one worker per project.
2. **Residual risk — local merge, not a PR/CI gate.** The approve path is a local `git merge` in
   the project's main checkout. There is no remote merge, no force push, no PR and no CI gate.
3. **Residual risk — reviewer read-only is not an OS sandbox.** The role permissions, prompt and
   worktree/HEAD check are the enforcement. A misconfigured role with write access outside the
   worktree is not contained.
4. **Residual risk — a crashed reviewer write can lose its cost.** The reviewer cost is written
   only after the session ends. A process crash before that write loses the last session's cost
   from the ledger; the approval payload may also be absent. The next attempt is counted normally.
5. **Residual risk — `CostToday` can miss costs.** Lease recovery and the crash-before-lifecycle
   path do not update `AgentInstance.CostToday`; it is a display cache, not the budget source.
6. **Residual risk — merge-before-decision.** A crash between the merge commit and the decision
   transaction leaves merged code with the task in `Review`; a retry approve completes it, but a
   human reject in that window would return the task to `Ready` while the merge remains.
7. **Residual risk — duplicate reviewer sessions.** The read-then-return idempotency is not backed
   by a unique `(RunId, Kind)` index; two supervisors can both start a reviewer and append
   approvals. The latest approval wins.
8. **Residual risk — a human Stop does not cancel an in-flight pipeline.** The pipeline can finish
   its reviewer/policy; in Autonomous mode it can still merge after the stop. A true run-kill
   switch is future work.
9. **Residual risk — QueueEmpty restart resets the deadline/streak.** The keep-alive Start gives a
   fresh `StartedAt`/`DeadlineAt`; a project that keeps emptying and receiving work can run past
   the original wall-clock budget in cycles.
10. **Known gap — no separate review-round counter.** The code bounds rounds with
    `AgentAttempts`/`MaxAttempts`, so the development loop's fixed two-round cap only holds at the
    default `MaxAttempts = 3`; a task configured with more attempts gets more rounds.
11. **Resolved — unreadable approval payload is a typed block.** The task leaves `Review` and is
    blocked with `TaskStopReason.ReviewerConfigFailed` and `MalformedApprovalPayload` in
    `StopDetail`; a malformed reviewer *verdict* is still a readable `Error` payload and keeps its
    automatic retry.
12. **Known gap — the goal planning worktree has no prune path.** A multi-task goal's planning
    worktree is retained for inspection and is never merged or pruned; a one-task goal reuses the
    worktree for the specialist and follows the normal review/prune path.
13. **Open question — `WaitingForApproval`.** The run state machine models it and the active-run
    checks include it, but the current M2 executor has no supervisor write that moves a run into
    it; permission events are surfaced through the OpenCode/client projection. A future permission
    bridge may make this a first-class executor state.
14. **Known gap — no per-task budget.** Only the project and daily budgets exist; per-task caps
    and alerts are later work.
15. **Resolved — hand-repaired attempt limits.** A `MaxAttempts <= 0` row is treated as exhausted
    by the watchdog and blocked with `TaskStopReason.MaxAttempts`. The human Retry repairs the
    maximum to `TaskAttemptBudget.DefaultMaxAttempts` while granting a fresh agent budget, so the
    retried row is claimable instead of recreating the same silent skip.
16. **Residual risk — keep-alive restart churn.** The keep-alive query is broader than the claim
    predicate. A stopped loop with only a dependency/scope-blocked Ready row, or a stale Review
    row, can be restarted and QueueEmpty-stopped on every poll. The claim loop itself does not
    spin, but the start/stop churn and its extra writes are a known inefficiency.
17. **Open question — fresh-project auto-start.** A fresh `Stopped` row has `StopReason = null`;
    if it already has Ready/Review work, the keep-alive path can start it without a human. An
    empty project stays idle. The product wording "a fresh project is idle until a human starts
    it" should be made explicit for a project seeded with ready work.

## 9. Source map and tests

| Path | Responsibility |
|---|---|
| `src/AgentAtrium.Supervisor/SupervisorWorker.cs` | `BackgroundService`, timers, bounded pool, recovery timer, `MaxTicksPerWake` |
| `SupervisorLoop.cs` | stop gates, one claim, pipeline invocation, `TryStopAsync` |
| `SupervisorRunCoordinator.cs` | roster-derived pool width, claim gate, in-flight set, reserved reviewer lane |
| `SupervisorKeepAlive.cs` | QueueEmpty auto-restart only |
| `SupervisorRecovery.cs` | expired-lease recovery across non-archived projects |
| `AttemptBudgetWatchdog.cs` | blocks exhausted Ready/stale Running rows with `MaxAttempts` independently of loop status |
| `SupervisorCapacity.cs` | roster-derived pool width and per-role capacity read model |
| `RunExecutor.cs` | run row, worktree, prompt/session, wait, verify, commit, success CAS |
| `RunLifecycle.cs` | `review.pending`, retry/block, terminal agent state/cost, delegation |
| `ReviewGate.cs` | read-only reviewer, evidence, typed verdict |
| `ReviewPolicyGate.cs` | applies project review mode |
| `ReviewDecisionCoordinator.cs` | human/autonomous decision, merge, integration, prune |
| `ReviewGateResult.cs`, `ReviewModels.cs`, `ReviewVerdictParser.cs`, `ReviewErrorCodes.cs` | verdict/decision schema and parsing |
| `src/AgentAtrium.Core/Domain/TaskStateMachine.cs` | task transitions |
| `src/AgentAtrium.Core/Domain/RunStateMachine.cs` | run transitions |
| `src/AgentAtrium.Core/Domain/LoopBudgetCalculator.cs` | decimal project/daily budget math |
| `src/AgentAtrium.Core/Domain/Entities.cs` | `TaskItem`, `Run`, `ProjectLoop`, `Approval` fields |
| `src/AgentAtrium.Core/Queue/TaskAttemptBudget.cs` | the single definition of agent-budget exhaustion and its detail |
| `src/AgentAtrium.Core/Domain/Enums.cs` | statuses, stop reasons, review mode |
| `src/AgentAtrium.Infrastructure/Data/Queue/DapperTaskQueue.cs` | `FOR UPDATE SKIP LOCKED` claim, lease, requeue, recovery |
| `src/AgentAtrium.Infrastructure/Data/ProjectLoopStore.cs` | human loop transitions and `TryStopAsync` |
| `src/AgentAtrium.Infrastructure/Git/GitWorktreeService.cs` | worktree, commit, merge, integration, prune |
| `src/AgentAtrium.Web/Api/LoopApi.cs`, `ReviewApi.cs`, `ReviewEvidenceApi.cs` | cookie-protected control surface (`docs/AUTH.md`) |
| `src/AgentAtrium.Web/Services/LoopControlService.cs`, `Components/Dashboard/LoopPanel.razor` | loop status view, resolved project names for the pool-share plan and the rendered **Pool shares** section |

Relevant tests: `tests/AgentAtrium.Tests/Supervisor/SupervisorLoopTests.cs` (gates, queue-empty,
budgets, repeated failure), `SupervisorPipelineTests.cs`, `SupervisorPoolTests.cs`,
`SupervisorPoolQueueOrderingTests.cs`, `SupervisorRecoveryTests.cs`, `AttemptBudgetWatchdogTests.cs`,
`TaskQueueTests.cs` (enforce/claim), `TaskRetryServiceTests.cs`, `ReviewGateTests.cs`,
`RunLifecycleTests.cs`, `RunExecutorTests.cs`, `SupervisorKeepAliveTests.cs`,
`LoopBudgetCalculatorTests.cs`, `TaskStateMachineTests.cs`, `RunStateMachineTests.cs`,
`Worktrees/GitWorktreeServiceTests.cs` and `Web/ReviewDecisionServiceTests.cs`.
