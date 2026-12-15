# AgentAtrium — architecture

## 1. System context

```
┌─────────────────────────────┐         ┌──────────────────────────────┐
│  Browser                    │         │  OpenCode server             │
│  Blazor Server circuit      │         │  sessions, tools, models,    │
│  PixiJS office canvas       │         │  permissions, event stream   │
└──────────────┬──────────────┘         └──────────────┬───────────────┘
               │ SignalR / HTTP                          │ HTTP + SSE
               ▼                                         ▼
┌───────────────────────────────────────────────────────────────────────┐
│  AgentAtrium.Web (ASP.NET Core, Blazor Server)                        │
│  ├─ DashboardService        read model for board + office             │
│  ├─ SupervisorWorker        BackgroundService                         │
│  ├─ OpenCodeClient          typed HTTP + event adapter                │
│  └─ DatabaseInitializer     migrations + seed                         │
└──────────────┬────────────────────────────────────────────────────────┘
               │ EF Core / Dapper
               ▼
┌─────────────────────────────┐
│  PostgreSQL 17              │
│  projects, roles, agents    │
│  loops, tasks, leases       │
│  runs, evidence, events     │
│  approvals, budgets         │
│  knowledge, citations       │
└─────────────────────────────┘
```

## 2. Components

| Project | Responsibility | Must not |
|---|---|---|
| `AgentAtrium.Core` | Domain entities, enums, state machines, OpenCode contracts | Reference infrastructure or ASP.NET |
| `AgentAtrium.Infrastructure` | EF Core `DbContext`, migrations, seed, OpenCode HTTP client, git worktree service, database initializer | Contain UI or supervisor loop policy |
| `AgentAtrium.Supervisor` | Supervisor state, deterministic loop, queue work source, run executor, run lifecycle and background worker | Contain Razor components |
| `AgentAtrium.Web` | Blazor Server UI, dashboard read model, DI composition, HTTP endpoints | Bypass the domain state machines |
| `web/` | Tailwind input and PixiJS office | Contain business rules |

The first version is a modular monolith. The supervisor runs in the web process so the dashboard can observe it directly. M2 can split it into a separate worker without changing the domain or the database.

## 3. Runtime flow

### 3.1 Dashboard read

1. The Blazor page calls `DashboardService.GetSnapshotAsync`.
2. It queries Postgres for the project, agent instances and tasks; the newest run per task is selected in SQL.
3. When an active run belongs to a worker, the service reads that worker's own OpenCode through `WorkerOpenCodeLiveService` (the durable `opencode.live` bridge command). Only a project with no active worker run asks the server-local `IOpenCodeClient` for health and active sessions, so the app container's idle server can never answer for a worker run. A worker that does not answer is reported as unreachable, never substituted with the local server. A completed read is cached and an expired read is served immediately while the next bridge read runs in the background, so a wedged worker cannot hold the three-second board refresh; a stale read carries its fetch time and the card says `last seen … · refreshing` so it cannot read as freshly live. A worker with no cached answer is bounded by a short first-read window, after which the card shows an honest "not answered yet" state and the background read still fills in the live state. The probe itself has a 20 s worker deadline and a 25 s server ceiling; a missed deadline is a **live view delayed** card with the last known sessions, not an offline worker. Completed `opencode.live` receipts are pruned after five minutes (at most once a minute per worker), so an open board cannot grow the command table without bound.
4. There is no demo fallback. A database failure or a cancelled read propagates to the page, which keeps the last good snapshot and reports `Paused`; a reachable database without a project returns `null` and the page shows the empty state.
5. The page renders board and office from the same snapshot; `DashboardSnapshot.OpenCodeWorkerId`/`OpenCodeWorkerName` name the worker that owns the live state, and `OpenCodeWorkerFetchedAt`/`OpenCodeWorkerStale` describe a cached read that is still refreshing. With more than one active worker the summary is the weakest link: the stale flag is set when any worker's read is refreshing and the fetch time is the oldest stale read, so the card never pairs one worker's fresh timestamp with another worker's stale flag.

The read path never mutates agent state and never invents one.

### 3.2 Supervisor loop (M2)

> The authoritative, code-derived companion to this section is
> [`SUPERVISOR_LOOP.md`](SUPERVISOR_LOOP.md): task/run/loop/review transitions and owners, the
> claim -> run -> verify -> review pipeline and its durable artifacts, stop precedence, budgets
> and safety gates. Where this section and the implementation differ, that document wins.

The supervisor is a deterministic tick, not a prompt. `SupervisorWorker` is a `BackgroundService` that waits on the poll interval (`Supervisor:PollIntervalSeconds`, 2 s by default) or on a `SupervisorSignal`, then runs one bounded pool pass. On each pass it reads the persisted roster through `ISupervisorCapacity` at the start, again before every refill, and on a short refresh interval while the pool is busy, and opens one `SupervisorLoop.ExecuteOnceAsync` pipeline per agent. There is no global concurrency setting: the queue atomically enforces the stricter per-role and per-agent limit, so the roster is the only source of capacity. Start/Pause/Resume/Stop actions raise the signal after the row is durable, so they take effect on the next pass instead of after the interval. The worker projects each result into the in-memory `SupervisorState` (`IsAlive`, `WorkerId`, `Status`, `LastTick`, `ActiveTaskId`, `ActiveTaskIds`, `ActiveCount`, `Capacity`, `LastRecoveryAt`, `LastRecoveredCount`, `LastRecoveryError`) and raises `SupervisorEvents.Changed`; the board subscribes to that event and keeps a five-second poll as a fallback. A tick that throws is logged, reported as `error` and retried on the next poll or signal; shutdown marks the worker stopped.

Before its first tick the worker runs `SupervisorRecovery`, which calls `ITaskQueue.RecoverExpiredAsync` for every project. It then repeats on the independent `Supervisor:RecoveryIntervalSeconds` timer (60 s by default), whether a project loop is Running, Paused or Stopped. Recovery never claims work. Its `recovering` status, last count/time and latest error are process state in `SupervisorState`; a failed attempt is logged and retried on the next interval instead of stopping the worker. The recovery timer runs between ticks, so a long-running claim delays the next recovery pass but never blocks the startup reclaim.

One tick schedules every project whose loop is Running:

1. Resolve the Running projects (oldest project first) and load each `ProjectLoops` row through `ProjectLoopStore.GetOrCreateAsync`. A project without a row gets a `Stopped` one first, so a fresh project is idle until a human starts it. The default board still shows the oldest project; the board switcher selects any other one.
2. If the row is `Paused` or `Stopped`, return `Idle` without touching the queue. The human owns those states.
3. Evaluate the stop gates, before any claim and only for a Running loop, in this fixed order:
   - **Deadline.** `ProjectLoop.DeadlineAt` is set by Start and shifted by Resume. `now >= DeadlineAt` stops with `Deadline` and a detail carrying both times. A null deadline is not a stop; the loop never invents one.
   - **Budget.** Every terminal run (`Succeeded`, `Failed`, `TimedOut`, `Cancelled`) whose task belongs to the project is summed through `TaskItems.ProjectId`, together with the live `BudgetReservations` of in-flight builder runs. The loop stops with `BudgetExhausted` when terminal spend itself is at least `Project.BudgetUsd`, or when `Project.DailyBudgetUsd` is set and terminal spend started in the current UTC day is at least that value. Equality is exhausted. Zero is a valid hard "no spend" budget and stops immediately; a negative project or daily limit is invalid and is treated as an exhausted budget stop with an explicit "invalid (negative)" detail (there is no settings UI yet). The arithmetic is the pure decimal `LoopBudgetCalculator`, never double; `AgentInstance.CostToday` is a cache and is not the source of truth. The same calculator owns the optional per-task cap (`TaskItem.BudgetUsd`) and a combined decision whose precedence is task, project, daily.
   - **Budget reservation.** Before the loop asks the work source for a claim, `BudgetReservationStore.TryReserveAsync` takes a durable row under a per-project advisory lock. The amount is `Supervisor:BudgetReservationUsd` capped by the remaining project and daily headroom. The gate counts terminal spend plus live reservations for admission and for the live poll; when reservations consume the headroom the loop returns `NoWork` with a `Budget` wait (a temporary condition), while a true terminal-spend exhaustion is the durable `BudgetExhausted` stop. The lifecycle releases the exact `(TaskId, Attempt)` reservation on every terminal outcome and on a run-less budget block; lease recovery deletes a crashed run's reservation; an unbound ticket expires after two minutes. A reservation is an estimate, not a cap: the live poll raises it to the accrued cost and still interrupts the run at the real limit.
   - **Task cap.** Before the executor starts a claimed task, the loop sums that task's terminal-run cost and evaluates `TaskItem.BudgetUsd`. At or above the cap (or with an invalid negative value) the task is blocked with `TaskStopReason.BudgetExhausted` and a detail naming the spend and limit; no run row and no OpenCode session are created. The run's builder reservation is not added to the task cap because a task has at most one active run, so the estimate cannot race a second claim and counting it would block a run that fits. During a run, `RunExecutor.WaitAsync` polls `GetStatsAsync` on the lease-heartbeat cadence, persists the live cost on the run, raises its own reservation to that cost and re-evaluates the combined gate with the live cost plus the other active reservations. On exhaustion it cancels the wait, interrupts the session exactly once, keeps the partial cost and fails the run with `RunFailureReason.BudgetExhausted`. The lifecycle always blocks that outcome with `TaskStopReason.BudgetExhausted` (never a retry, which would keep spending), and the loop persists its own `BudgetExhausted` stop with the same limit/spend detail.
   - **Repeated failure.** The newest `MaxConsecutiveFailures` terminal runs of the project **that started at or after `ProjectLoop.StartedAt`**, ordered by `EndedAt ?? StartedAt` descending and then id, are all failures (`Failed`, `TimedOut`, `Cancelled`). A `Succeeded` run resets the streak, non-terminal runs are skipped, and fewer terminal runs than the maximum are not yet a stop (unless the maximum is 1). The loop stops with `RepeatedFailure`. A human Start after such a stop moves `StartedAt` forward, so the old failures are history and the restarted loop can claim again; a null marker (legacy or hand-seeded rows) uses the whole terminal history. A non-positive maximum from a direct `Options.Create` disables the gate instead of stopping on an empty `Take(0)` streak; host options validation rejects it.

   The first gate that fires wins. It is persisted exactly once through `ProjectLoopStore.TryStopAsync` with the supervisor actor and a human-readable detail, and the tick returns `Stopped(reason, detail)`. If a human paused or stopped the row after it was read, the conditional update loses, the human's row wins and the tick returns `Idle`.
4. Acquire the shared claim gate in `SupervisorRunCoordinator`, re-read the loop row and refuse to claim a builder when the in-flight builder count is already at the roster capacity (a due review has its own reserved lane). Ask `IWorkSource.TryGetNextAsync(projectId, workerId)`. The production registration is `QueueWorkSource`, which claims one eligible task through the PostgreSQL `FOR UPDATE SKIP LOCKED` queue and returns the exact `TaskClaim` (owner, attempt, lease). `EmptyWorkSource` remains for tests and host-only DI setups and is replaceable through a pre-registered `IWorkSource`. The project is part of the contract: a source must only return that project's tasks, and the loop rejects an item whose `ProjectId` differs (it logs, claims nothing and stops nothing). An item without a claim is also rejected: the executor and lifecycle must run against the durable attempt the queue granted.
5. A claim is registered in the coordinator's in-flight set while the claim gate is still held, then the gate is released and the pipeline runs outside it: `IRunExecutor.ExecuteAsync(claim)` (worktree → session → prompt → wait → diff → verify → commit → `Running -> Review`; the worktree is retained for review/merge, and the run's agent becomes `Working` with the task title when the prompt is accepted), then `IRunLifecycle.ApplyAsync(outcome, claim)` (review-pending marker, retry with backoff, block, the terminal agent state and cost), then `IReviewGate.ReviewAsync(outcome, claim)` when the lifecycle left the task in Review (read-only reviewer session, verdict and project review policy). `LoopOutcome.RanTask` carries the work item, the executor outcome, the lifecycle result and the review result. `SupervisorState` keeps every active task id while the pipelines run and removes each one as it completes.
6. No work but an active run (`Starting`, `Running`, `WaitingForApproval`): return `NoWork` and poll again. A no-work result also returns `NoWork` when another pipeline **for the same project** is in flight; the check is inside the claim gate, so it cannot race a registration. A pipeline running in another project is not this project's work and does not delay its queue-empty decision.
7. No work, no in-flight pipeline, no active run and a Ready task held back by a retry backoff: `ITaskQueue.GetNextReadyAtAsync` returns the earliest `AvailableAt` among the project's **claimable** Ready rows (status Ready, `AgentAttempts < MaxAttempts`, every dependency `Done` and no earlier same-scope task in `Ready`/`Running`/`Review`, matching the claim exactly). A future time is not an empty queue: the loop returns `NoWork` with a "waiting for retry backoff until <UTC>" detail and leaves the row Running. A Ready row that is already due but was not claimed means another claimant or a race, which is also `NoWork`. An exhausted Ready row is first blocked by `AttemptBudgetWatchdog` with `TaskStopReason.MaxAttempts` and a Needs Attention Retry; a legacy row that appears between watchdog passes is unclaimable but never holds the loop in a wait forever. A Ready row blocked by an unfinished dependency or by an earlier same-scope task is also unclaimable and does not appear in the wait time, so it cannot make the loop spin; if it is the only remaining work, the normal queue-empty decision applies. A task in `Review` is not an empty queue: the loop first advances missing verdicts, reviewer rejects/errors and autonomous approvals, then waits for a human only on reviewer-approved work in Human mode. Only when the project has no claimable Ready row, no active run, no retry backoff, no Review task waiting for a human and **no pipeline for that project in flight** does `ProjectLoopStore.TryStopAsync` write `Stopped`, `QueueEmpty`, the detail and the supervisor actor in one conditional UPDATE (`WHERE "Status" = 'Running'`), and the tick returns `Stopped(QueueEmpty)`.
8. The worker owns the cross-project split through `SupervisorFairShare` and allocates a freed slot on **every** completion inside the pass, not only after `RanTask`. Each scheduling decision gives every eligible running project one guaranteed slot before any project may take a second, distributes spare slots in rotation order, and then moves the rotation just past the project served last, so the next freed slot goes to the next project in line. When more projects are ready than there are slots, that cursor walks the waiting projects one completion at a time, so two projects cannot renew both slots while the others stay at zero. An equal deficit is broken by rotation position, not by the oldest-first caller order. A project with zero slots (more ready projects than free slots) is reported as waiting; a project still finishing more runs than its current share (it filled the pool before another project became ready) is reported as over share and starts nothing new, so the next freed slot goes to the waiting project. Slots still held by a project that is no longer eligible (a paused/stopped project with a run in flight) are reserved before the split, so a draining run cannot let the oldest ready project take every remaining slot. A `NoWork`, `Idle` or `Stopped` result excludes that project for the rest of the pass and releases its share on the next decision; a `RanTask` clears the exclusions because a finished task can release dependent or same-scope work in another project. Pausing or stopping a project removes it from the next allocation without cancelling its in-flight run. The roster is re-read on the short capacity-refresh interval while the pool waits, so a durable hire (a new `AgentInstance`) opens the new slot on the next decision rather than after the long run ends. The worker waits for the remaining in-flight pipelines before the pass returns; it does not spin on an empty pool. `SupervisorWorker.MaxTicksPerWake` (32) is the minimum wake budget; a larger roster raises it to `capacity + 1` (the reviewer lane). The poll timer and the control signal stay armed across the pass.

The work source is consulted before the active-run check on purpose. Concurrency is limited per task by the unique active-run index (`ux_runs_active_task`) and per role/agent by the claim, not per project, so a project may run one task per idle agent of each role; the active-run check only chooses between `NoWork` and a stop when nothing is claimable. It is not a claim gate.

`SupervisorRunCoordinator` owns the claim gate and the in-flight set. A claim is registered before the gate is released, so a concurrent no-work tick for the same project cannot observe an empty queue and write a QueueEmpty stop while the pipeline runs. The in-flight entry carries its project id, so another project's long run never delays this project's queue-empty stop, while the global active count remains the pool/status view. The gate covers the stop gates, the one `IWorkSource` call and the registration; the executor, lifecycle and reviewer are outside it and execute concurrently. `SupervisorState` exposes every active task id (`ActiveTaskIds`), the active count and the roster capacity, while `ActiveTaskId` remains the first active id for older readers. Pause/Stop does not cancel in-flight pipelines; they finish their claim and the worker starts no new one.

The pool and the queue ordering compose: the pool fills its free slots with independent work, while a dependent task or a later same-scope task is not claimable until its predecessor is `Done`. A freed slot therefore waits for the next eligible task instead of skipping the ordering, and the per-task unique active-run index (`ux_runs_active_task`) remains the final guard that one task never gets a second active run.

`LoopOutcome` is one of `Idle`, `RanTask(work, outcome, lifecycle)`, `NoWork` (with an optional wait detail) and `Stopped(reason, detail)`. Stopping is idempotent: a human transition committed first is never overwritten, because the supervisor only updates a row that is still `Running`. A race returns `Idle` instead.

A Ready task whose role has no agent is not claimable, so `CountReadyAsync` and `GetNextReadyAtAsync` count only staffed work. The loop asks `GetUnstaffedReadyAsync`: when such work exists it stays Running with a `waiting for role` status that names the missing role, instead of treating the row as an empty queue or a claim race. A hire raises the signal and the next pass claims the work.

The queue-empty and stop decisions are snapshots, not reservations. With more than one supervisor on the same project, another claimant can take or requeue the last Ready row between `GetNextReadyAtAsync` and `TryStopAsync`, so a `QueueEmpty` stop can be written while a Ready task remains. The queue invariants stay intact: the task stays Ready and the next Start claims it. The deadline check is likewise per tick. The budget claim is the exception: `BudgetReservationStore` takes a durable row under a per-project advisory lock before the work source is asked for work, and the gate counts terminal spend plus live reservations, so two processes cannot both consume the same headroom. A residual window remains between the reservation and the terminal cost write: a run can exceed its estimate, which the live poll catches at the real limit.

Cross-process scheduling is fenced by the durable single-supervisor lease (`SupervisorLeases`, one row). `SupervisorLeaseService` takes it with one `INSERT ... ON CONFLICT DO UPDATE` on the PostgreSQL clock, renews it on its own hosted timer, and releases it on graceful shutdown. Only the owner runs the `SupervisorWorker` pool, recovery/keep-alive/review scheduling, or the checkout mutation gate; a second app instance serves the web UI and API but stays passive, and an expired row lets it take over after a crash. The lease projection is part of `SupervisorSnapshot` (`Lease`) and the MCP supervisor read. The deployment is therefore still one scheduler, but the database now enforces it.

All supervisor time comes from `TimeProvider`, so tests drive the loop with a manual clock. The queue claim, its `AvailableAt` eligibility and `CountReadyAsync` use the same clock, which lets the pipeline test advance past a real 30-second default backoff without sleeping. `MaxLoopHours`, `MaxConsecutiveFailures`, `RetryBackoffSeconds` and `RecoveryIntervalSeconds` are all enforced; the defaults remain 8 hours, 3 failures, 30 seconds and 60 seconds. Capacity has no scalar default: it is the number of agents on the active roster.

**Per-project working hours.** `ProjectSupervisorSchedules` stores one optional row per project: enabled, IANA time zone (default `Europe/Prague`), a jsonb `WindowsJson` list of up to 14 Mon-Sun masked local `HH:mm` windows, `FinishInProgress = true`, and a bounded `ManualOverrideUntil`. `SupervisorScheduleCalculator` is pure and merges overlapping windows; boundaries are end-exclusive and DST uses the same policy as autonomy schedules (nonexistent local time shifts forward, ambiguous time takes the earlier instant). The hosted `SupervisorScheduleService` polls (`SupervisorSchedule:PollSeconds`, default 45 s) and uses the existing conditional loop transitions: inside a window it starts a `QueueEmpty` loop with progressable work or resumes a `PausedBySchedule` loop; outside every window it pauses a Running loop with `PausedBySchedule`. It never cancels in-flight runs or reviewers and never overrides a human/deploy pause, budget, deadline, repeated-failure or no-progress stop. The keep-alive and maintenance paths do not restart a `PausedBySchedule` row. A human Start/Resume outside the windows or a Run now writes `ManualOverrideUntil = now + SupervisorSchedule:ManualOverrideMinutes` (default 60); Run now also resumes a schedule-paused loop as the human. Disabling the schedule releases only its own pause. See [`SUPERVISOR_LOOP.md`](SUPERVISOR_LOOP.md) §4.3.1.

### 3.3 Event projection

OpenCode events are normalized into a small vocabulary:

| OpenCode signal | AgentAtrium state |
|---|---|
| session created | `Starting` |
| execution started / text streaming | `Working` |
| reasoning / thinking part | `Thinking` |
| tool start | `Working` + current tool |
| permission requested | `WaitingForApproval` + `Approval` row |
| execution idle with success | `Done` (run `Succeeded`) |
| execution idle with error | `Error` (run `Failed`) |
| usage update | cost/token counters |
| stream disconnected | `Offline` until resync |

Unknown events are stored raw and ignored by the projection. This keeps a new OpenCode release from breaking the dashboard.

### 3.4 Queue, loop and run evidence

The supervisor's durable state is ordinary tables, not process memory:

- `TaskItems` owns the queue. `AvailableAt` gates eligibility, `LeaseOwner`/`LeaseUntil` make a claim recoverable after a crash, and `StopReason`/`StopDetail` explain why a task left the queue. `DependsOnTaskIds` (jsonb array of task ids) holds the task's dependencies: a Ready task is claimable only when every dependency is `Done`, and a missing dependency is never satisfied. `WorkScope` serializes same-scope work in the project: a task is not claimable while an earlier same-scope task (`CreatedAt`, then `Id`) is `Ready`, `Running` or `Review`; `Done`, `Blocked` and `Cancelled` release the next task, and a null scope is independent. `CountReadyAsync` counts claimable rows and `GetNextReadyAtAsync` returns the earliest `AvailableAt` across claimable Ready rows, both embedding the exact claim predicate (status Ready, `AgentAttempts < MaxAttempts`, dependencies done, no earlier same-scope task in `Ready`/`Running`/`Review`), so the supervisor can wait for a retry backoff instead of treating it as an empty queue and cannot hang on an exhausted or dependency/scope-blocked row. `EnforceAttemptBudgetAsync` blocks exhausted Ready and stale Running rows with `TaskStopReason.MaxAttempts`; it never compares the monotonic `Attempts` sequence, so infrastructure retries do not spend the agent budget. The partial indexes `ix_tasks_claim` and `ix_tasks_lease` are created by raw SQL in the M2 migration; they are intentionally not duplicated in the EF model. Migration `AddTaskDependenciesAndWorkScope` adds the two columns with `'[]'::jsonb` and `NULL` for existing rows.
- `RecoverExpiredAsync` fails the orphaned active run and requeues or blocks an expired `Running` task. The whole recovery is one transaction: it records a `run.failed` event for each orphan run, fails the run with `LeaseExpired`, expires its pending approvals, then requeues or blocks the task and returns every recovered agent to `Idle` (`CurrentTask = null`, `StateChangedAt = now`); a blocked task keeps its stop reason on the task row, not on the agent. The reset set includes the task's latest-run agent even when that run is already `Failed`, `TimedOut`, `Cancelled` or `Succeeded`, because a crash can land between the executor's terminal run write and the lifecycle's agent update. The agent update is skipped while that agent still has another active run. It first checks the latest run: if that run is `Succeeded`, success wins over expiry, the task moves `Running -> Review`, its lease is cleared, the latest agent becomes `Idle`, and it is never requeued. This is the queue-side mirror of the executor's lease-guarded success transaction. The unique active-run index makes "latest run Succeeded plus an older active run" unrepresentable in the schema; if a manual repair or legacy import ever creates it, recovery still prefers the Succeeded run, does not requeue and leaves the inconsistent active rows for an operator to reconcile rather than fabricating a second success. Recovery does **not** add the recovered run's `CostUsd` to `AgentInstance.CostToday`; the run row keeps the cost (and the project budget counts it), but the agent's display cache is not updated on this crash path. That is a known gap, not a silent success.
- `Runs` is one attempt. `Attempt` is unique per task, `WorktreePath`/`BranchName`/`CommitSha` point at the checkout, `PromptText` records what the agent was asked, `UsageJson` stores the provider usage payload, and the `Verify*` columns plus `FailureReason`/`Feedback` are the evidence for the next decision. `FailureReason` stores the name of a `RunFailureReason` (`VerifyFailed`, `LeaseLost`, `EmptyDiff`, `Timeout`, `OpenCodeFailed`, `SessionDirectory`, `WorktreeFailed`, `PromptFailed`, `Unexpected`, …); `None`/null means the run succeeded or has not failed.
- `ProjectLoops` is one row per project. `Status`, `StopReason`, `DeadlineAt`, `UpdatedAt`/`UpdatedBy` and `LastHeartbeatAt` are the outer loop's own state; a restart reads this row before doing anything else. Migration `M2QueueAndRuns` backfills one `Stopped` row per existing project, and `ProjectLoopStore.GetOrCreateAsync` creates it idempotently for later projects. The store always returns a detached entity. The loop stops a running project through `ProjectLoopStore.TryStopAsync`, a single conditional UPDATE that records the reason, detail, time and supervisor actor and is idempotent; a pause or stop written by a human first is never overwritten. Human transitions are `StartAsync` (Stopped → Running; sets `StartedAt`, `DeadlineAt = now + MaxLoopHours`, clears the stop and heartbeat), `PauseAsync` (Running → Paused; keeps the deadline and records `PausedByHuman`), `ResumeAsync` (Paused → Running; clears the stop and shifts the deadline forward by the paused duration) and `StopAsync` (Running/Paused → Stopped; records `StoppedByHuman` and the detail). Each one reads the row, checks the expected status, and runs a conditional UPDATE keyed by that status; a lost race returns `Conflict` with the winner's row instead of overwriting it.
- Capacity is the persisted roster. `ISupervisorCapacity` counts the agents of active projects and the worker applies that count to `SupervisorRunCoordinator` at the start of a pool pass and before every refill, so a hire applies inside the running pass without a restart. `TaskItems.ClaimedAgentId` reserves the agent chosen by the claim. The claim joins `Agents` on the task's role, rejects an agent that already holds a Running task (`ClaimedAgentId`) or an active run (`Starting`/`Running`/`WaitingForApproval`), orders by desk then id, and locks the task and agent with `FOR UPDATE OF t, a SKIP LOCKED`. N agents of a role therefore allow N concurrent tasks; a busy agent is never reused while an idle same-role agent exists, and when every agent is busy the task waits. `AgentInstance.Avatar` persists the chosen pixel look for the office canvas; a legacy/unknown id resolves to the first look.

- Migration `M2QueueAndRuns` repairs legacy rows before creating the unique indexes: it renumbers attempts per task, lifts `TaskItems.Attempts` to the highest run attempt, expires pending approvals on runs it supersedes, and closes all but the newest active run on a task (`StartedAt DESC`, then `Id DESC`) as `Failed` (`SupersededByMigration`) with a summary. It never deletes run, event or approval rows. `Down` reverses only the schema; the data repair is not undone.
- Raw indexes, kept out of the EF model by design, enforce the queue invariants: at most one active run per task (`ux_runs_active_task`), unique attempt numbers within a task (`ux_runs_task_attempt`), and the active-run lookup (`ix_runs_active`).
- `RunEvents.Id` is a UUIDv7 and `RunEvents.CreatedAt` is made strictly increasing at microsecond precision by the singleton event store, so same-millisecond events keep their emission order within one process. This is a best-effort timeline, not a transaction with the `Run` row; a failed event write is logged and the run's terminal row remains the primary evidence.

### 3.5 Worktree service (M2.6)

Every run gets one linked worktree. The contract is `IWorktreeService` in Core; `GitWorktreeService` in `Infrastructure/Git` is the only implementation.

- Branch `atrium/<task-id:N>`, path `{WorktreeRoot}/<task-id:N>`. A null `Project.WorktreeRoot` means `<RepoPath>/.atrium/worktrees`; a relative root resolves against the repository. The default `.atrium` directory is self-ignoring (`<repo>/.atrium/.gitignore` contains `*`, written once), and AgentAtrium's own `.gitignore` also contains `.atrium/`, so creating a run worktree never dirties the main checkout.
- The worktree root must not be inside the repository's git directory; that is a typed `InvalidWorktreeRoot`. Invalid roots and path failures are wrapped as `WorktreeException` instead of leaking `ArgumentException`, `IOException` or `UnauthorizedAccessException`.
- Base ref is the local default branch (`refs/heads/<DefaultBranch>`) because that is the checkout the reviewer merges into. `origin/<DefaultBranch>` is used only when the local branch is missing. The exact ref is passed to git so a same-named tag cannot shadow it. Basing runs on origin while the integration checkout was ahead made every review integrate a diverged tree.
- `ResolveHandleAsync` computes the deterministic path, branch and base ref without creating a worktree. The executor persists that handle before `EnsureWithResultAsync` so a crash between git and PostgreSQL leaves recoverable evidence.
- `EnsureWithResultAsync` is the retry-safe operation and returns `Created`, `Adopted` or `Recreated` for accurate events. It first asks the project repository's `git worktree list --porcelain` for a checkout on the task branch, so a worktree under an old `WorktreeRoot` is adopted and its run evidence is updated. The main checkout is always excluded, even when it is on the task branch; only a linked worktree (its `--git-dir` differs from its `--git-common-dir`) can be adopted. A stale `active task <id>` lock owned by this task is released before recovery touches the checkout (including a missing-directory registration before prune); a lock owned by another active task is never unlocked and is a typed `LockedWorktree` failure. An unqualified/human stale registration remains a typed `LockedWorktree` failure with an unlock/remove instruction. Stale registrations are pruned. It then adopts the deterministic path when it is a real worktree, recreates a kept branch when the path is gone, and creates only when neither exists. When the deterministic path exists but is not a usable worktree (for example an orphan directory whose `.git/worktrees` metadata is missing or broken), the orphan directory is moved aside for inspection, stale registrations are pruned, and the kept task branch is checked out fresh so its commits are preserved; `Recreated` is reported. A worktree whose `--git-common-dir` is a different repository is rejected with `InvalidRepository`; this comparison uses the project's common dir, so a project path that is itself a linked worktree still works. A path on another branch is repaired in place, and a file at the path is a typed `DuplicatePath`.
- `EnsureAsync` is the handle-only alias; `CreateAsync` remains the first-attempt operation and refuses any existing branch or path.
- `git worktree add -b <branch> <path> <base>` runs once for a new branch. The exception keeps git's stderr whenever git ran. A pre-existing empty directory is rejected by `CreateAsync`; `EnsureAsync` may remove its own deterministic empty directory before creating.
- The resolved worktree path is capped at the `Run.WorktreePath` limit (1024 characters) and the branch at the `Run.BranchName` limit (255) before any side effect.
- `CreateAsync` is a first-attempt operation. A failed run keeps its worktree and branch, so a retry must use `EnsureAsync`/`EnsureWithResultAsync`, never `CreateAsync`. If the worktree was removed but the branch was kept, the ensure path recreates it from that branch instead of wedging on `DuplicateBranch`.
- Dirty means `git status --porcelain` is non-empty. `CommitAllAsync` runs `git add -A` and `git commit -m`; a clean worktree is `WorktreeFailureReason.NothingToCommit`, never a fabricated sha.
- `DiffStatAsync` defines the run-diff basis as `git add -A` followed by `git diff --cached --stat`, so untracked and staged files are included. The supervisor records it **before** `CommitAllAsync`; after a commit the index matches `HEAD` and the stat is intentionally empty. The staging is a documented side effect.
- `RemoveAsync` releases this task's own stale `active task <id>` lock before checking dirtiness or removing, so automatic unsafe-worktree recovery and failed removals do not leave the lock behind; another active task's lock is refused as `LockedWorktree` and never unlocked. It checks dirtiness before removing and refuses a dirty worktree unless forced. An unknown lock or permission failure on a clean worktree is reported as `CommandFailed` with git's own stderr, never misclassified as dirty. Removal keeps the branch. The M2.10 executor never calls it: worktrees are retained as review artifacts, and M3's post-merge pruner is the caller.
- Every git call uses `ProcessStartInfo.ArgumentList` with captured stdout/stderr, a two-minute timeout, `GIT_TERMINAL_PROMPT=0` and `LC_ALL=C`/`LANG=C` for stable diagnostics. No shell string is composed, so paths with spaces and shell metacharacters stay single arguments. A timeout kills the process tree, drains its output and reports `Timeout`. Failures carry a `WorktreeFailureReason` plus git stderr.
- `DiffStatAgainstBaseAsync` compares the merge base with `HEAD` (`git diff --stat <BaseRef>...HEAD`) after the working-tree stat is empty, so an agent that committed its own work still has visible run evidence. `ResolveHandleAsync` resolves the real base: the local default branch, or `origin/<DefaultBranch>` when the local branch is missing. A retry therefore never falls back to a missing local branch or counts the base branch's own commits as run work. `ResolveHeadAsync` records `HEAD` when there is nothing left to commit.
- The service is stateless and registered as a singleton in `AddAtriumInfrastructure`.

### 3.6 Loop control surface (M2.12a)

The board controls the loop through one scoped `LoopControlService`, which owns both reads and actions. `GetStatusAsync` returns the durable row, the claimable queue depth, the active run/task, the per-role roster capacity and the in-memory worker snapshot. `StartAsync`, `PauseAsync`, `ResumeAsync` and `StopAsync` validate the project, persist through `ProjectLoopStore`, raise `SupervisorSignal`, publish `SupervisorEvents.Changed` and re-read the row; a rejected action returns a typed `LoopControlError` (`InvalidState` or `Conflict`) and a human-readable message, never a fabricated status. There is no settings write: `ProjectRoleCapacity` derives each role's agent/busy/available counts from the persisted agents, claimed tasks and active runs.

`LoopPanel.razor` renders the state pill, stop reason/detail, queue depth, active task, the live `active / capacity` count for the rendered project's own roster (the process-wide pool can span several projects), a read-only per-role roster breakdown, last tick, last lease recovery count/time or error, and worker-alive dot. There is no concurrency input: hiring an agent is the only way to raise a role's capacity. It renders only the buttons valid for the current state (Start for Stopped; Pause/Stop for Running; Resume/Stop for Paused), re-reads after every action, and shows the typed error when a race makes the click invalid. Live updates come from `SupervisorEvents` with a five-second `PeriodicTimer` fallback.

The HTTP surface mirrors the service: `GET /api/loop/{projectId}` and `POST /api/loop/{projectId}/start|pause|resume|stop`, with 404 for an unknown project and 409 for an invalid or conflicting transition. The status payload reports the process-wide `capacity`, the rendered project's `projectCapacity`, and a `roles` array (`role`, `agents`, `busy`, `available`) read from the roster. The old `/api/loop/settings` endpoint is removed. The HTTP boundary now requires a first-party cookie session: an anonymous `/api/loop` request returns `401`, and the board redirects to `/login`. See `docs/AUTH.md`.

### 3.6b Temporary capacity boosts

A boost is project-scoped and targets one team (`docs/TEAMS.md` §7.4); it never edits the permanent
roster. `TemporaryBoost` has two modes:
`Duration` ends at `ExpiresAt`; `TaskSet` stores an immutable task-id snapshot and ends when every
snapshot task is `Done`, `Blocked` or `Cancelled`, or when a human stops it. Temporary externalists
are ordinary `AgentInstances` with `TemporaryBoostId`, `TemporaryUntil`, a team and a
role/avatar/desk;
every permanent-roster read (hiring projection, metrics, project directory, desk allocation)
excludes them, while the queue still counts active ones as real capacity.

`TemporaryBoostPlanner` is the pure capacity policy. It reserves the reviewer lane, subtracts the
worker's reported `OpenCodeLaneCapacity` (run + review + live) and the permanent/active temporary
agents from the remaining work lanes, applies the per-boost and per-project caps, and applies a fair
share when another project has claimable work. The preview API and the start path use the same plan;
a capped request starts the safe maximum with a visible warning instead of opening more sessions
than the worker can serve. The PostgreSQL claim and `RunExecutor` both reject a temporary agent for a
task outside its task-set snapshot, and the claim also checks the boost status/`ExpiresAt`, so a
stopped or expired boost stops new claims immediately while in-flight runs finish.

The durable auto scheduler (`TemporaryBoostAutoScheduler`, backed by
`TemporaryBoostService.ReconcileAutoAsync`) runs on every supervisor/worker wake and on the reaper's
bounded interval under `pg_advisory_xact_lock('temporary-boost-auto')`. It reads the project's
claimable demand once per pass, subtracts the idle agents of each role, and hands that deficit to the
active auto boosts in creation order, capped by each boost's remaining `Ceiling`. The worker lane,
per-project temporary and fair-share counters are updated in memory after every creation, so two
active boosts in one project can never spend the same free lane. An auto boost stops creating at its
deadline or human stop; in-flight runs may finish, and cleanup removes the expired/stopped
externalists from capacity and the office.

`TemporaryBoostReaper` evaluates persisted rows at startup and every 15 seconds. Ending a boost
writes its status and audit events, deletes temporary agents with no run history (releasing desks),
and retains agents with run history by deactivating them and moving them to a reserved high desk
range. `docs/TEMPORARY_BOOSTS.md` is the design note; `GET /api/boost/{projectId}/preview`,
`POST /api/boost/{projectId}` and `POST /api/boost/{projectId}/stop` are the local/LAN surface until
the auth boundary lands.

### 3.6a Deployment drain (app restart safety)

`MaintenanceCoordinator` implements `POST /api/maintenance/drain`, `GET /api/maintenance/status`, `POST /api/maintenance/resume` and `POST /api/maintenance/abort`. The drain is app-wide: it closes an in-memory `MaintenanceGate` before writing rows, pauses every Running project loop with `LoopStopReason.PausedForDeploy`, and waits for five live-work counts — runs in `Starting/ Running/ WaitingForApproval`, in-memory supervisor claims registered before their Run row exists, `Review` tasks whose latest run succeeded with no reviewer verdict and either a Running loop or a live `ReviewAttempt` (the reviewer session in flight), live `DecisionClaimToken`s and non-terminal `WorkerCommand`s. A reviewer-approved run waiting for a human decision is durable and does not hold the deploy, and a residual `Review` row in a stopped or paused loop has no scheduler to advance it, so it does not hold the drain either. `BeginDrainAsync` takes the supervisor claim gate around the count read, so a claim cannot register between the read and the gate close. A repeated drain request renews a still-`Draining` row's deadline to at least the requested budget (a longer existing budget is never shortened) and records the new actor and reason, so a stranded deadline cannot deny the retry; a `Ready` row is reused only while every count is still zero. `Ready` requires every count to be zero; the deadline records `TimedOut` with the remaining work and keeps the loops paused. `MaintenanceDrains` persists the instance id, paused project ids and the report, so the next app process resumes exactly the deploy-paused loops at startup and marks the row `Resumed`; a human pause is never overridden. A status read with a closed claim gate but no active drain row reports the typed `Blocked` state, never `Idle`; only an open gate can report Idle. A finished `Resumed`/`Aborted` row whose process gate is still shut also reports `Blocked` while keeping the drain metadata, so the deployer sees that claims remain closed. The supervisor loop, worker tick and autonomy scheduler consult the gate, so no claim, review advance or proposal is created while a drain is active. CI builds and publishes the image after its tests and does not call the internal API. The production restart is owned by `deploy/komodo/holly-deploy-gate.sh` on Holly: on every pass it disables and verifies the Komodo Global Auto Update schedule (`komodo-schedule.sh`), polls GHCR, drains with wait, pulls/restarts only on `Ready`, and polls the status for the whole verify window until the new process reports `Resumed` with `resumedBy=startup` and `claimsBlocked=false` (a compose restart is briefly unreachable; the drain row's `instanceId` is its creator and is not a restart proof), then records the digest. A denied drain and a failed deploy with the old container still reachable leave the old app running and release the drain, so a failed deploy cannot leave the loops paused while the old process is alive; an unreachable app is reported and left for an explicit abort. The gate disables the live Komodo schedule itself and refuses to deploy when it cannot verify that state (`status=single-deployer-unverified`, exit `64`), so it is the only deployer; the stack template keeps `auto_update = false`. `deploy/komodo/holly-deploy-gate.md` documents the wiring, the single-deployer guard, the lock and the failure table, and `deploy/komodo/drain-before-deploy.md` documents the API, timeout/abort rule and bootstrap.

### 3.6b Platform checkout sync

`ProjectSyncService` is a hosted background service (`ProjectSync:PollIntervalSeconds`, 60 s by
default). It iterates active projects with a `DefaultWorkerId`, skips a project while an active run
or an in-flight supervisor claim belongs to it, and inspects the worker-local integration checkout
through `git.inspectCheckout`. It merges the remote default through `git.syncCheckout`. Publication
is controlled by the durable project `PublishPolicy`:

- `Stable` (default) keeps the per-task behavior: it reuses or creates one fresh
  `chore/auto-sync-*` branch at the local head, pushes it through `forge.publishAutoSync`, and opens
  the PR with the worker's authenticated `gh`; a stale `origin/chore/auto-sync-*` PR is backed up as
  `atrium-backup/*`, closed, and its remote branch deleted before a fresh branch and PR replace it.
- `Rapid` still fetches/syncs the local default and records pending commits every tick, but does not
  create, replace or close a PR until a batch trigger fires: `PublishBatchMinCommits` (default 5,
  bounds 1–100), `PublishBatchMaxAgeMinutes` of the oldest pending commit (default 60, bounds
  1–1440), deterministic idle flush (no active run/in-flight claim and no `Ready` queue), or an
  explicit `Publish now` from the API/panel/settings. At that boundary only, it runs the same
  supersede/backup and same auto-sync branch/PR path.

Every result is a typed `ProjectSyncReport`, persisted durably in `ProjectSyncStates` with the batch
state (policy, pending count, oldest commit time, waiting reason/next trigger, manual request and
open PR refs); `ProjectSyncStateStore` is the in-memory fast path and reloads the durable row after
restart. The API exposes `GET /api/projects/{id}/sync-state` and `POST /api/projects/{id}/publish-now`;
the shared project panel/settings show the state, batch details and Publish now control, while the
settings service validates and persists policy/thresholds. Local review, the reviewer gate, verify,
autonomous local merge, CI/deploy gates, no-force-push and protected `main`/`master` rules are never
changed by this policy. A skipped, blocked or failed step is reported honestly and the checkout is
never force-pushed or deleted without a backup. See `docs/CHECKOUT_SYNC.md`.

### 3.7 Run executor (M2.10)

`RunExecutor.ExecuteAsync(TaskClaim)` owns exactly one attempt. It is registered transient, uses `IDbContextFactory` and keeps no mutable state between calls; the singleton loop holds the instance it was given and reuses it across claims. It returns a `RunOutcome` (run id, terminal status, failure reason, feedback, summary, commit, worktree and branch). It never reviews or merges. Its only task transition is the successful `Running -> Review` inside the lease-guarded success transaction; it also publishes the live start state on the run's agent (`Working` + task title) once the run is actually `Running`. M2.11 consumes the outcome and owns review, failure, retry, blocking and the terminal agent state (`Idle`; a blocked task keeps its stop reason on the task row).

1. **Resolve and assign** the project, task, role and agent. The run's agent is chosen inside the same advisory-locked transaction that inserts the run: among the task's project/role `AgentInstance`s, an agent with no active run (`Starting`, `Running` or `WaitingForApproval`) wins, ordered by `DeskIndex` then id; a busy agent is reused (least busy first) only when every eligible agent is busy. A transaction-scoped advisory lock on the project/role serialises concurrent claims, so two tasks that start together cannot both pick the same idle agent. Explicit task-to-agent assignment is a follow-up. A missing project or eligible agent, a blank title, description or acceptance criterion, a blank `Role.AgentName`, an invalid model reference or a blank `Project.VerifyCommand` returns a typed outcome without a run row (the run requires `AgentInstanceId`, and M2 never reports success without verification).
2. **Insert** the run as `Starting` with one `INSERT ... SELECT` from `TaskItems` inside that transaction: it matches `Status = Running`, the exact `Attempts`/`LeaseOwner` and `LeaseUntil > now`. A stale claim after Review/Ready or a lost lease creates no run and returns `LeaseLost`, so it cannot adopt a worktree. The unique active-run index (`ux_runs_active_task`) is translated to `RunFailureReason.ActiveRunExists` and nothing else is started; a duplicate attempt is an inconsistent durable state and returns `Unexpected` without a run. Other PostgreSQL data violations are also returned without a run, while a connection/store outage still escapes. The advisory lock is held until commit, so the next claim for the role sees this run as active. `ActiveRunExists` is not a terminal task failure: M2.11 should release/requeue or back off, not block the task. `run.started` is emitted before the first external call.
3. **Worktree.** The executor resolves the deterministic handle, persists `WorktreePath`/`BranchName` with `CancellationToken.None`, then calls `EnsureWithResultAsync`. That looks up the project repository's registered worktrees first (including an old `WorktreeRoot`), prunes stale registrations, adopts a real checkout, recreates a kept branch, or creates a new branch/worktree. It emits `worktree.reused` for an adopted checkout, `worktree.recreated` for a checkout recreated from a kept branch (including after an orphan directory at the deterministic path is moved aside), and `worktree.created` for a new branch. A worktree from another repository is a typed `WorktreeFailed`; the deterministic handle remains persisted for the next attempt.
4. **Lease.** `RenewAsync(claim, now + LeaseSeconds)` runs after the worktree exists; a `false` result is `LeaseLost`. A `LeaseHeartbeat` then renews every `LeaseSeconds / 2` through `TimeProvider`, so tests advance a manual clock instead of sleeping. Losing the lease cancels every external call and produces `LeaseLost`, never a clean success or a timeout.
5. **Prompt.** `TaskPromptRenderer` receives the project, task, worktree, attempt, verify command and the latest failed/timed-out attempt's failure reason and feedback. The full prompt is persisted before the session call and `prompt.rendered` is emitted. Rendering failure is `PromptFailed`.
6. **Session and interrupt ownership.** OpenCode creates the session in the worktree directory with the task title. The returned id is persisted immediately (create has no idempotency key) and `session.created` is emitted; an id longer than the 200-character column is rejected as `OpenCodeFailed` instead of being truncated, so later interrupt calls always have the exact id. `WaitAsync` never interrupts implicitly. Once a session exists, every terminal failure path calls `InterruptAsync` exactly once through the executor, records `session.interrupt { attempted, succeeded, error }`, and proceeds with the original failure even when the interrupt fails. A directory mismatch fails `SessionDirectory` before any prompt is sent.
7. **Agent and model.** `Role.AgentName` and the parsed `Role.Model` (`provider/id`, optional `#variant`) were validated before the run row; the prompt is sent and the run moves `Starting -> Running` through `RunStateMachine`; `prompt.sent` is emitted. Once that transition succeeds, one conditional agent update (keyed by the run's agent id and guarded by the run still being `Running`) publishes `AgentState.Working`, `CurrentTask` = the task title (capped at the 500-character column) and `StateChangedAt = now`. Nothing is written to the agent during resolution, worktree creation, prompt rendering or session creation, so a failure before the prompt cannot leave it Working. The lifecycle later replaces this live state with the terminal `Idle`/`Error` state.
8. **Wait.** The executor owns a `RunTimeoutSeconds` token and passes a later backstop deadline to `WaitAsync`. On timeout it makes its one interrupt attempt, collects partial messages/stats/diff/working-tree evidence and ends `TimedOut`/`Timeout`. A wait failure such as a 503 while the agent may still run also interrupts once and collects partial evidence before `OpenCodeFailed`. A lease loss during the wait is `Failed`/`LeaseLost`, not a timeout.
9. **Idle result.** 204 only proves idle. The latest idle message's `outcome`/`error` and `Session.Info.outcome` are both inspected; a failed or interrupted outcome, a missing idle message or an attached idle error is `OpenCodeFailed`. Summary, cost, tokens and a JSON usage payload are persisted from `GetStatsAsync`; message, stats and diff collection is best effort only on timeout/lease loss.
10. **Diff.** `DiffStatAsync` stages and reports the working-tree diff. When it is empty, `DiffStatAgainstBaseAsync` reports work the agent committed itself, using the real `origin/<default>` or local base resolved for this project. `RequireNonEmptyDiff` turns a still-empty result into `EmptyDiff` and keeps the checkout.
11. **Verify.** `Project.VerifyCommand` was required before the run; it runs through `ICommandRunner` in the worktree with `VerifyTimeoutSeconds`. Command, exit code, normalized/redacted capped stdout/stderr and duration are persisted, and `verify.completed`/`verify.failed` is emitted (a timeout also emits `verify.timed_out`). A non-zero command is `VerifyFailed`; timeout, worker-lane failure and a stale testhost lock are `Infrastructure`. The feedback and event carry exit code, duration, timeout flag and bounded, prioritized, redacted excerpts from both streams (failure sections, assertions and stack traces).
12. **Lease-guarded success, retained worktree.** Leftover changes are committed with `CommitAllAsync`; if the worktree is already clean, `ResolveHeadAsync` records `HEAD` anyway. The executor then opens one database transaction: it updates the task `Running -> Review` only while `LeaseOwner`/`Attempts` match the claim and `LeaseUntil > now`, and updates the run `Running -> Succeeded` only while the run is still Running, clearing `FailureReason`. If either update matches zero rows the transaction rolls back, no Succeeded row exists, and the executor records `LeaseLost` (or returns the stored terminal outcome) after its one interrupt. The transaction runs through `Database.CreateExecutionStrategy()` so it stays retriable under production's `EnableRetryOnFailure`; the post-commit run read is outside the retried unit. On success it emits `worktree.retained` and leaves the checkout and branch in place. The executor never removes a worktree on success or failure; the worktree and commit are the review artifact until the human approve path prunes them after a successful merge. This removes the check-then-act cleanup race entirely.
13. **Evidence.** `IRunEventSink` persists UUIDv7 `RunEvent` rows with strictly increasing `TimeProvider` timestamps and JSON payloads: `run.started`, `worktree.created`/`worktree.reused`/`worktree.recreated`, `prompt.rendered`, `session.created`, `session.interrupt`, `prompt.sent`, `verify.completed`/`verify.failed`/`verify.timed_out`, `run.succeeded`, `worktree.retained`, `run.failed` and `run.timeout`. This is a **best-effort timeline**, not a transaction with the run row: event writes are awaited, but a failed event write is logged and never changes the run's real outcome. The `Run` row remains the primary durable evidence.
14. **Conditional terminal writes and failure bounds.** `Failed`, `TimedOut` and `Succeeded` are written with `ExecuteUpdate` conditioned on id plus the expected active status; zero rows means another writer already made the run terminal, so the executor reloads and returns that outcome. If the success CAS re-runs after its own transaction committed and the stored run is already `Succeeded`, the executor returns that stored success directly: no session interrupt, no `LeaseLost` rewrite and no `run.failed`. A failed row never gets `FailureReason = None` resurrected. Feedback is capped at 4 KB, verify streams at 64 KB and the stored diff stat at 4000 characters; worktree/session identifiers are capped before persistence. Unexpected exceptions become `Failed`/`Unexpected` with the worktree kept, and only a connection/store outage escapes the executor.

Known M2.10 limitations: `Role.Model` and `Role.AgentName` are validated before the run and cannot be changed mid-run; the executor does not run `SetupCommand`; OpenCode or worktree collection failures are retried only by the next task attempt, not inside the executor; and `RunEvents` is best effort rather than an outbox.

### 3.7a Orchestrator delegation

A task whose role is `Orchestrator` takes a separate executor branch. It still creates a
lease-guarded run and a planning worktree, but it renders `OrchestratorPromptRenderer` (no verify,
no evidence, no commit) and asks OpenCode for one fenced JSON plan. `TaskDelegationParser`
validates the plan against the project's assignable roles and task limits. The run is marked
Succeeded without a task transition; `RunLifecycle.CompleteDelegationAsync` moves the goal
`Running -> Backlog` (the derived parent status while its new children are `Ready`), inserts the
child tasks as `Ready` with `ParentTaskId`, adds the run cost once and emits `task.delegated`.
Each child uses the normal builder/reviewer pipeline. When the last child reaches Done or
Cancelled, `IGoalStatusReconciler` sets the goal `Done` with `CompletedAt`; while any child is
open the goal persists as `Backlog`. The planning worktree is retained but never merged. A
malformed plan is a `PromptFailed` run and creates no task.

The same prompt can return a no-work decision: `disposition: already_done | duplicate | blocked`
with an `evidence` string and zero tasks. The lifecycle moves the goal `Running -> Done`
(already_done), `Running -> Cancelled` (duplicate) or `Running -> Blocked` (blocked) in the same
lease-guarded transaction, adds the run cost, emits `task.delegated`/`task.transitioned` with the
disposition and evidence, and creates no child task. The prompt includes the project's existing
task titles so the orchestrator can detect work that is already Done or already covered.

### 3.8 Run lifecycle (M2.11)

`RunLifecycle.ApplyAsync(RunOutcome, TaskClaim)` consumes the executor's value and owns every later task and agent decision. It is registered transient, uses `IDbContextFactory` and keeps no mutable state, and it never writes the run row or changes the queue schema. `AddAtriumSupervisor` registers it next to `RunExecutor`; the loop runs the pair in order for each claim.

- **Agent projection.** The live start state is the executor's: `Working`, `CurrentTask` = task title and `StateChangedAt = now`, written only while the run is `Running`. The lifecycle and lease recovery own the terminal projection. On a normal completion the lifecycle is the writer: success (Review, Done or auto-complete) sets `Idle`, a retry sets `Idle` and a block also sets `Idle` because the task, not the agent, carries the stop reason; all clear `CurrentTask` and stamp `StateChangedAt`. A configuration failure with no run never touches the agent, so it cannot publish a Working state. The queue schema enforces one active run per task, not per agent, so a terminal lifecycle update adds its run cost but leaves the live state alone while another run for the same agent is active; `UpdateAgentAsync` makes that decision in the same statement as the cost. Lease recovery writes the same terminal state for an orphaned task even when its latest run is already `Failed`/`TimedOut`/`Cancelled`/`Succeeded` and the lifecycle never applied it. The board and office read these persisted columns through `DashboardService`, so the active run is visible without a second state machine.

- **Success.** The executor already moved the task `Running -> Review` and cleared the lease. With the M3 default (`Supervisor:AutoCompleteReview=false`) the lifecycle leaves the task in `Review` and records a durable `review.pending` marker with the agent cost; the reviewer gate and `ReviewPolicyGate` then run. `Human` mode waits for a human only on an approved verdict; `Autonomous` mode merges an approved verdict; a reject/error returns to the queue. The `AutoCompleteReview=true` emergency policy keeps the M2 behavior: a conditional `Review -> Done` update with the agent cost in one transaction, `task.transitioned` and `Completed`. The agent is set `Idle`, `CurrentTask = null`, `StateChangedAt = now`, `CostToday += Run.CostUsd` exactly once. When the gate is on, the agent update and marker are one execution-strategy transaction: a failed marker insert rolls the cost back and a committed marker always has its cost.
- **Failure** (`Failed`, `TimedOut`, `Cancelled`, and a run-less `LeaseLost`/`LeaseExpired`). A configuration failure (`AgentMissing`, `ProjectMissing`, `PromptFailed`) always blocks with `HumanBlocked`, because retrying cannot fix missing configuration. Otherwise `claim.Attempt >= task.MaxAttempts` blocks with the mapped `TaskStopReason` (`VerifyFailed`, `Timeout`, `WorktreeFailed`, `OpenCodeFailed`, `EmptyDiff`, `SessionDirectory`, otherwise `MaxAttempts`; a cancelled run without a reason is `Cancelled`); a younger attempt is requeued to `Ready` at `now + RetryBackoffSeconds`. The queue's lease/attempt guard decides first: a stale claim is a logged no-op with no agent change. On a successful requeue or block the agent becomes `Idle` (a blocked task keeps its stop reason on the task row), clears `CurrentTask`, records `StateChangedAt` and adds the persisted `Run.CostUsd`; `task.transitioned` carries from/to/actor/reason/stop reason/detail.
- **ActiveRunExists** is not a task failure: with no run row, the task is requeued with the backoff and no agent is touched. An exhausted attempt budget is left to lease recovery, so this path never blocks.
- **Idempotency.** The task CAS or the queue guard runs before any agent write: a second application sees `Done`/`Ready`/`Blocked` (or the committed `review.pending` marker) and returns `NoOp`, so cost is never double-added. The run's agent is found through the persisted `Run.AgentInstanceId`; a missing run or agent skips the agent update and keeps the task decision.
- **Execution strategy and the transactional marker.** Production `AddAtriumInfrastructure` enables `EnableRetryOnFailure(3, 2s, null)`, so a plain `BeginTransactionAsync` followed by an EF query throws `NpgsqlRetryingExecutionStrategy does not support user-initiated transactions`. Both lifecycle transactions (`Review -> Done` with the agent cost, and the review-pending advisory-lock/marker unit) and the executor's success CAS run through `Database.CreateExecutionStrategy().ExecuteAsync(...)`, which retries the whole conditional unit. The review-pending marker is built by `IRunEventSink.CreateEvent` and inserted through the same `AtriumDbContext` and transaction as the advisory lock and the agent cost: a failed marker insert rolls the cost back, and a committed marker always has its cost. The `task.transitioned` success event remains a best-effort post-commit event outside the strategy, so a retry after a committed-but-unacknowledged success cannot turn the success into a loss or duplicate the transition. Regression tests run the success paths against the fixture's retrying factory, which mirrors the production Npgsql options.
- **Evidence.** `IRunEventSink` receives `task.transitioned` or `review.pending` with the run id. The payload records from, to, actor `supervisor`, attempt, run id, cost and detail; the task row has no actor column, so the event is the actor evidence until M3 adds the transition table. `review.pending` is transactional with the agent cost; `task.transitioned` is best-effort like the executor's timeline, and the task row plus the run row are primary.
- Known M2.11 limits: the failure-path cost update follows the queue mutation on a separate context, so a crash between them loses that run's cost (the guard prevents a double add); the review-pending marker and the agent cost are atomic, so neither a marker without cost nor a cost without marker is possible, but the separate `task.transitioned` timeline event remains best-effort and can be missing if its post-commit write fails; `AutoCompleteReview` is an explicit emergency policy, not a reviewer. M3 adds the reviewer gate, `ReviewPolicyGate` and `ReviewDecisionCoordinator`; it does not add a task-transition table, so the `Approval` payload and the `task.transitioned` event remain the actor evidence.

### 3.11 Review gate and human decision (M3)

`ReviewGate` (Supervisor) runs one read-only reviewer session after a review-pending success. `ReviewPolicyGate` wraps it and applies `Project.ReviewMode`: `Human` leaves an approved run for a human, `Autonomous` merges it. `ReviewDecisionCoordinator` (Supervisor) owns both the human and automatic decisions, the local merge and the worktree/branch prune; `ReviewService` (Web) is the read-model/HTTP adapter. The reviewer itself never changes the task, run or agent rows.

- **Reviewer selection and read-only intent.** The role is `Supervisor:ReviewerRoleName` (default `Reviewer`), seeded with `edit:"deny"`/`shell:"deny"`. The prompt forbids writes and the gate snapshots `HEAD` and the dirty state before and after the session; a changed checkout is `ReviewerModifiedWorktree` and the verdict is discarded. A missing role, blank `AgentName`, invalid model, dirty worktree, commit mismatch or unavailable checkout is a typed error before any approval row.
- **Prompt and verdict.** `ReviewPromptRenderer` is deterministic and bounded (task text 8 KB, diff 4 KB, verify output 2 KB per stream, summary 2 KB) and carries the task, acceptance criteria, commit/branch/worktree, diff stat, verify evidence, the optional screenshot evidence path and one JSON schema. `ReviewVerdictParser` accepts a raw object or one fenced block, requires `verdict`/`summary`, validates each finding (`file`, positive `line`, `severity` in blocker/major/minor/nit, `message`), caps 100 findings and 64 KB input, and returns a typed failure. A malformed, oversized, timed-out or failed reviewer is an `error` verdict with `ApprovalStatus.Pending`; it is never an approval.
- **Durable evidence.** One `Approvals` row with `Kind="review"` and a `review/v1` payload stores the verdict, summary, findings, feedback, reviewer role/agent/model/session, commit/branch/worktree, diff stat, verify excerpt, error code/message, raw output on error, cost/tokens, and times. `review.completed` is emitted on the run and is best effort; the approval row is the durable marker. The existing `Approvals.PayloadJson` jsonb column is reused; there is no migration. A human decision is blocked while no review approval exists (API 409 `review_pending`, no UI controls).
- **Visual evidence.** `IReviewEvidenceStore` prepares `<worktree>/.agentatrium/evidence` with a self-ignoring `.gitignore`. The builder writes images plus `manifest.json` (`file`, `title`, `caption`). Before the reviewer, the gate copies valid PNG/JPEG/WebP files to `<project repo>/.atrium/evidence/<runId>/` and normalizes the manifest. Caps: 20 images, 5 MB each, 25 MB total, flat files, no reparse points. `ReviewEvidenceStore` serves the gallery; `/api/runs/{runId}/evidence` lists it and `/api/runs/{runId}/evidence/{file}` streams a file after path validation. Missing evidence for a visible UI change is reviewer feedback.
- **Policy and automatic retry.** `ReviewPolicyGate` reads the persisted project mode. A reviewer reject or output error writes a `review.decision` with actor `supervisor`, `Decision=Reject`, the reviewer evidence and any typed error, then conditionally moves `Review -> Ready` at `now + RetryBackoffSeconds` (or `Blocked` at the attempt budget). It emits `review.auto_retry` and signals the loop. A reviewer configuration or run-evidence error never reaches that path: it blocks with `TaskStopReason.ReviewerConfigFailed` and `review.configuration_failed`, keeps the completed run and spends no builder attempt. An unreadable stored `review` payload is a terminal attention state too: `ApplyGateResultAsync` blocks with `MalformedApprovalPayload` in `StopDetail` and `review.payload_unreadable` instead of returning `Conflict` on every tick. The worktree and branch are kept. The executor's previous-attempt block labels the reviewer findings/feedback/error as reviewer evidence, never as human feedback.
- **Human decision.** `ReviewDecisionCoordinator.DecideAsync(runId, decision, actor, feedback)` loads the run/task/project and the latest approvals. Only a reviewer-approved, latest, Succeeded run in `Review` is decidable. Existing identical decisions are idempotent; a different decision, a pending reviewer verdict, a reviewer reject/error, a non-Review task, a non-Succeeded run, a missing merge artifact or a stale run is a typed conflict. A human reject requires explicit feedback (max 4 KB). Approve merges the approved run commit into `Project.DefaultBranch` with `IWorktreeService.MergeIntoDefaultBranchAsync`, then conditionally moves `Review -> Done` and inserts the `review.decision` approval in one execution-strategy transaction. Reject conditionally moves `Review -> Ready`/`Blocked` and inserts the rejection row. The `review.decision/v1` payload carries the actor and time; `task.transitioned` mirrors it.
- **Autonomous approve.** The same merge path runs with actor `supervisor`. A successful merge records `review.auto_approved`/`review.merged`, moves `Review -> Done` and prunes. A merge conflict first runs the automatic integration described under merge policy. An integration conflict the resolver cannot resolve returns the task to `Ready` once for a bounded remediation: the rejection payload keeps the reviewer findings and carries the integration output plus the rebase instruction (`ErrorCode="IntegrationRemediation"`, `RemediationDetail`), and `review.remediation_requested` is emitted. `Supervisor:MaxIntegrationRemediations` (default 1, zero disables) bounds that return. A verify failure after a successful integration, or a repeated stale-base merge failure, uses the deterministic auto-repair policy below while its signature/per-task limits allow it. Only an exhausted or non-repairable failure, a spent remediation or an exhausted agent budget blocks with `TaskStopReason.ReviewMergeFailed` and a decision payload with `ErrorCode="AutoMergeFailed"`. It never waits for a human approval and the worktree/branch are kept.
- **Automatic merge/verify recovery.** `AutoRepairPolicy` (Supervisor, pure and unit-tested) names a failure by a SHA-256 prefix over the error code, the default-branch name and head, the verify exit code, the normalized verify error lines and the conflict file set. The evidence is the latest `review.merge_failed`/`review.integration_attempt`/`review.auto_merge_failed` rows for the run: conflict paths from `gitStderr`/`gitStdout`, verify output and exit code, with the block error as the fallback. Backslashes, the run worktree/repository prefixes (`<worktree>`), timestamps, GUIDs and duplicate whitespace are normalized before hashing, so the same failure after a repair keeps the same key while a new default head, conflict file or verify error produces a new one. When the automatic failure is `AutoMergeFailed` or `RepeatedMergeFailure`, the coordinator counts the prior `review.auto_repair` events for the task (newest 64) and CAS-requeues the task from `Review` to `Ready` with the same claim/attempt/run guards as the block path, `AgentAttempts=0`, normalized `MaxAttempts`, `AvailableAt=now`, and cleared lease, start/completion, stop and decision claim. One transaction writes the task row and the durable `review.auto_repair` event (`repairKey`, `sameKeyAttempt`/`sameKeyLimit`, `globalAttempt`/`globalLimit`, error code, branch/default branch/head, conflict files, verify exit code); a best-effort `task.transitioned` (`Review -> Ready`, actor `supervisor`, reason `review.auto_repair`) mirrors it. The description receives one bounded (<=1000-character) `Supervisor auto-repair guidance:` section: merge the current default branch into the worktree, keep both sides, resolve every conflict, run the project verify command and commit the merge. The next builder run reuses the deterministic branch/worktree. `Supervisor:AutoRepairSameFailureLimit` (default 2) bounds repairs for one signature; `Supervisor:AutoRepairMaxAttempts` (default 8) is the per-task backstop across signatures; zero disables auto-repair and restores block-immediately. Only then does the task block, with `StopDetail` naming the repeated signature or the backstop. Checkout preflight, reviewer configuration, budget and protected-branch failures never auto-repair. Once a remediation has been requested for the task, a repeated failure blocks instead of entering auto-repair.
- **Automatic integration recovery.** A typed `MergeConflict` is recoverable. The coordinator merges `Project.DefaultBranch` into the run branch inside the run worktree, resolves content conflicts in favour of the reviewed work (first attempt) or the default branch (later attempts), runs `Project.VerifyCommand` in the worktree, and retries the merge with the integration commit. `Supervisor:IntegrationAttempts` (default 2, zero disables) bounds the attempts. A failed attempt is reset to the reviewed commit; a modify/delete or other conflict the `-X` strategy cannot resolve is left unresolved. These integration attempts never increment `TaskItem.Attempts` or consume the agent attempt budget. Each attempt emits `review.integration_attempt`; success emits `review.integration_succeeded`, exhaustion emits `review.integration_exhausted`. In Human mode an exhausted recovery returns the typed `MergeFailed` with the task in `Review`; in Autonomous mode an unresolved conflict returns the task to `Ready` for bounded remediation, a verify failure keeps the auto-repair path, and a repeated exhaustion blocks as above. The run branch, reviewed commit, worktree and main checkout are left clean and intact.
- **Merge policy.** The merge runs in the project's main checkout with `--no-ff` and merges the verified commit SHA, not the mutable branch name; it refuses `main`/`master` (`ProtectedBranch`), a checkout on another branch (`WrongBranch`), a dirty checkout (`DirtyRepository`), a missing branch (`BranchNotFound`) and a tip that no longer equals the approved commit (`StaleCommit`). A process-wide merge gate serializes merges into the shared main checkout; integration itself runs in each run's private worktree. The merge command is non-cancellable with its own bounded timeout. A conflict, timeout or cancellation runs a non-cancellable `git merge --abort`, then resets/cleans only when the killed merge left a staged tree and `MERGE_HEAD` is absent; the checkout was verified clean before the merge, so this cannot discard human work. There is no force push and no remote merge; this is a local merge, documented as a residual risk. Only a successful merge authorizes pruning.
- **Prune.** After the task is `Done`, the coordinator removes the worktree (`RemoveAsync`, refuses dirty) and deletes the merged branch (`DeleteBranchAsync`, `git branch -d`). A worktree that is already gone counts as pruned. A prune failure is recorded in the decision payload (`worktreePruned=false`, `branchDeleted=false`, `pruneError`) and emitted as `review.prune_failed`; the task stays `Done` because the merge is the truth. A repeated approve or the panel's Retry prune action retries only the prune, uses `CancellationToken.None`, never merges again, and emits `review.pruned` when it completes.
- **Loop behaviour and recovery.** A `Review` task is not an empty queue. `SupervisorLoop` advances a succeeded latest run when the reviewer verdict is missing (crash recovery), when a reviewer reject/error has no decision, or when an approved run is eligible for autonomous merge. What remains is a reviewer-approved run waiting for a human in Human mode; the loop returns `LoopOutcome.WaitingForReview` (`NoWork` + detail) and stays `Running`. A human decision or an automatic retry signals the worker; the deadline, budget and repeated-failure gates still apply.
- **HTTP and UI.** `GET /api/runs/{runId}/review` and `POST /api/runs/{runId}/review/decision` return the persisted view, 404 for an unknown run and 409 for a pending reviewer, invalid/stale/conflicting/merge-failed decision. `GET /api/runs/{runId}/evidence[/{file}]` lists/streams the gallery. The review and evidence endpoints follow the cookie boundary: anonymous API calls return `401` and the run pages redirect to `/login`. `RunQueryService` and `DashboardService` project the latest review and decision approvals into `RunDetail`, the run history, `TaskCard.LatestRun` and the board task card; the office body shows no review feed. `ReviewPanel` renders the verdict, findings, reviewer verify/diff evidence, the screenshot gallery with captions, the decision, merge/prune evidence, and approve/reject/Retry prune controls only for reviewer-approved runs; it re-reads after every action and never invents a success.
- **Known M3 limits.** Local merge, no PR/CI gate; no `main`/`master` merge; a merge that commits before its decision row is written can leave merged code with the task still in `Review` (a retry observes `AlreadyMerged` and completes the decision); a crash after the merge/transition but before the prune leaves the worktree for a retried approve/Retry prune; reviewer session cost is written to `Runs.ReviewCostUsd` and the per-session `RunReviewCosts` ledger and counted by the project/daily/task gates, but a crash after the session ends but before that write can lose the last session's cost; reviewer permissions depend on the OpenCode role configuration and the post-session worktree check is the fallback, not an OS sandbox.

### 3.9 Live board projection (M2.14)

- `Home` reads through `IDashboardService` (registered to `DashboardService`) and refreshes with a `PeriodicTimer` every `RefreshInterval` (default 3 s; zero or negative disables polling). The loop starts in `OnAfterRenderAsync`, so a static prerender never starts a timer and the interactive circuit starts exactly one.
- One read at a time. `_loadInProgress` drops a tick while a read is running and a load version prevents an older completion from replacing a newer result. A failed read keeps the last good `DashboardSnapshot`, sets `_refreshError`, and the header switches from `Live · updated HH:mm:ss` to `Paused · last update HH:mm:ss`; the banner shows the error. No failed read is ever reported as live.
- Selection is page state: `_selectedAgentId`, `_selectedTaskId` and `_view`. A refresh preserves all three and only prunes an id that disappeared (the agent falls back to the first working agent, otherwise the first agent; a vanished task clears the run panel). Switching to the office does not reset the board selection.
- `DashboardService.GetSnapshotAsync` is deliberately catch-free: a database failure or cancellation reaches the page, and a database without a project returns `null`. `Home` owns the policy: it keeps the last non-null snapshot on failure, shows `Paused · last update HH:mm:ss` plus the error, and shows the read-failed screen when the first read fails. `DemoDashboard` was deleted; the demo team in a fresh database is ordinary persisted seed data, never a fallback for a failed read.
- `DashboardService` projects each task with its newest run in one query, resolved in SQL with `ROW_NUMBER() OVER (PARTITION BY "TaskId" ORDER BY "StartedAt" DESC, "Id" DESC)` filtered to row 1 and scoped to the project. The app never receives the project's run history, and a task without a run carries `LatestRun = null`; the card renders `No run yet`.
- The sidebar run detail is `IRunQueryService.GetAsync(runId)`, the same read-only `RunQueryService` that serves `/runs/{id}`. It reloads only when the selected task's latest run id changes and renders persisted fields only: summary, diff stat, commit/branch/worktree, verify command/exit/stdout/stderr excerpt, failure/feedback and the `RunEvents` timeline. Empty states are explicit (`No run selected.`, `No run events recorded.`). The M0 `TimelineFor`/`ToolsFor` role scripts and the disabled Pause/Stop/Review controls are deleted.
### 3.10 Pixel office (M2.18)

- `Home` keeps one shared page state for both modes: snapshot, read state, selected agent, selected task and view. When `_view == "office"` it hides the board's project and run-detail sidebars and renders `PixelOfficeView` full-bleed under the header; Board remains the existing columns and detail panel. The `/office` route (`OfficePage`) renders the same `Home` with `InitialView="office"`, so the shared navigation has a stable entry point without a second implementation.
- `PixelOfficeView` owns the canvas host, toolbar and selection bridge. It imports `./js/office-pixel.js`, calls `init("pixel-office-canvas", state, dotNetRef)` once, `update(state)` when the snapshot, `liveState` or `snapshotAt` changes, and `setSelection(id)` for a selection-only change. An import/init guard prevents a second canvas; dispose during init destroys it after init returns; `JSDisconnectedException` marks the canvas offline.
- The office body is a single canvas column at every width. The old stacked 70 vh canvas + 50 vh sidebar and the 360/380 px right panel are removed; the shared 320 px project panel is the only office sidebar.
- The state payload is only the project name, selected agent id, `liveState`, `snapshotAt` and each agent's id/name/role/state/task/deskIndex/color/initials. There is no demo fallback and no invented activity. The canvas draws the snapshot; the HTML sidebar and toolbar render the same values.
- `OfficeSidebar` is a rounded-2xl panel containing the read-state badge, counts, agents, project, the real latest-task/run Activity section (status, attempt, verify badge, branch, short commit, failure reason, link to `/runs/{id}`), OpenCode/supervisor cards and the real `LoopPanel`. The read badge takes `live`/`paused`/`unknown`, so a paused board never shows a live office. Activity is derived only from `TaskCard.LatestRun`, not a generated feed.
- `web/src/office-pixel.ts` is bundled by esbuild to `wwwroot/js/office-pixel.js`. The scene is the licensed Cozy Office pack composed on a 1440x810 canvas: wall, windows, doors, lounge/kitchen/recreation/meeting furniture, machine sprites and the generated character sheet. Desks are drawn as 300 x 108 pods in 200 px rows, so a second-row character, marker or selection ring starts below the first-row plaque and pod shadow. It uses `antialias: false`, nearest-neighbour textures, integer camera placement and a 24 px fit padding. No raw pack folder or unused pack file is committed.
- `web/src/office-geometry.ts` is the pure geometry contract imported by the canvas and exercised by the Node test: design size, desk rows, plaque/character/selection rects, row-clamped desk hit rects, the fit scale and the PixiJS 8 fill-style helper. A hit rect is exactly one 200 px row tall, from the marker to the pod shadow, so neighbouring rows never overlap and a plaque click resolves to the desk it belongs to. Translucent fills use `fill({ color, alpha })`.
- `Components/Layout/AppNavigation.razor` owns Board / Office / Runs on every page. Home passes in-place callbacks; the runs header renders links to `/`, `/office` and `/runs` with `aria-current="page"` on the active item. The runs header still carries the read-only / review-gate badge.
- `/office-preview` renders the same component with the same `IDashboardService` policy (first-failure screen, empty state, last-good paused snapshot). The old `OfficeView`/`office.js` implementation and its tests were removed so there is one office path.

### 3.12 Project settings and agent roster

`ProjectSettingsService` (Web) is the read/write boundary for project configuration. It stores project name, repository, default branch, commands, budgets, `ReviewMode`, `ReviewerRoleName` and the agent roster in PostgreSQL. Project teams, the `TeamId` placement of agents/tasks/boosts and team-scoped roles extend this boundary and are specified in [`TEAMS.md`](TEAMS.md); this section remains authoritative for every field it already mentions. `AgentInstance.Model` is an optional per-project override; `RunExecutor` uses `agent.Model ?? role.Model`, so a project can point one agent at a different provider/model without changing the shared role. The same service adds, edits and removes agents (desk uniqueness, role existence, team membership and team-role compatibility, valid model references, no deletion of an agent with run history) and edits the role library (agent name, fallback model, prompt, permissions JSON); after the teams slice it also edits shared and team-scoped roles. The review gate resolves the project's reviewer role for the task's team first, then the shared role, then falls back to `Supervisor:ReviewerRoleName` in the same order (`docs/TEAMS.md` §6.5). The Blazor page `/settings` binds these forms directly; the service re-reads every write and never returns an optimistic value. `Settings` links are present in the board, runs, office and settings headers.

The role library also exposes `CreateRoleAsync` and a read-only `DraftRoleAsync`. The AI draft is produced by `RolePromptAssistantService` (Web) through the narrow `IRolePromptAssistantAgent` seam, which can only create a session, ask and stop; the production `OpenCodeRolePromptAssistantAgent` uses the existing `IOpenCodeRunApi` router and the `RoleAssistant` session lane with the neutral `atrium-role-assistant` agent (edit, shell, subagent, webfetch and websearch denied). The configured shared `RoleName` (default `Reviewer`) supplies the model and the deny-permission gate; its prompt is never sent, and the agent name must differ from every role's agent name. The session directory is `<project.RepoPath>/.atrium/role-assistant/<uuid>`, inside the checkout the app and its dedicated OpenCode service share, not the app container's temp directory. The draft is validated with the same role rules as the manual editor (name, agent-name pattern, model reference, non-empty bounded prompt, strict permissions JSON), the brief and context are redacted with `McpRedaction`, and nothing is persisted until the human presses Create role. Operational configuration lives in the `Atrium:RoleAssistant` section: `Enabled` (default true), `RoleName` (default `Reviewer`), `AgentName` (default `atrium-role-assistant`), `TimeoutSeconds` (60, clamped 10–300), `MaxBriefChars` (1,000, clamped 1–4,000), `MaxContextBytes` (4,096), `MaxPromptBytes` (16,384), `MaxDraftPromptChars` (16,384), `MaxResponseBytes` (32,768) and `MaxConcurrentDrafts` (1, clamped 1–4). Every OpenCode runtime must install `deploy/opencode/agents/atrium-role-assistant.md` in the system agent directory (`/etc/opencode/agents/` on Linux, `%ProgramData%\opencode\agents\` on Windows) before the assistant is enabled; the preview compose mounts `deploy/opencode/agents` there read-only. The service logs only the typed code and duration, never the brief, context, prompt or raw answer.

### 3.13 Worker registry (M4.0)

`WorkerRegistryService` (Web) and `WorkerNode` (PostgreSQL) add the control-plane half of the cluster fabric. A worker is a machine, not a human: it has a unique name, an optional machine/OS/version, a SHA-256 token hash, a JSON list of visible repositories, path mappings and `LastSeenAt`. The raw token is returned once by `POST /api/workers`; all worker-facing calls use `Authorization: Bearer`. A worker is online for 180 seconds after its last heartbeat. Revocation sets `RevokedAt` and the next heartbeat is 401. The `/workers` page creates/revokes tokens and shows the reported repositories; `AgentAtrium.Worker` is the Windows tray client. Every heartbeat carries the binary's `BuildCommit`; the app compares it with its own assembly build commit and exposes `WorkerBuildState.Current/Stale/Unknown` on the workers page and loop API. `POST /api/workers/{id}/update` queues the documented `worker.update` command only when the worker is idle and advertises the capability; the worker publishes into a staging workspace beside its install (same volume), and a detached copy of the staged build stops only the old worker process (never a process-tree kill that includes the child applier), swaps/restarts it, keeps the old build until the new heartbeat confirms and restores it on failure.

`Project.DefaultWorkerId` and the optional `AgentInstance.WorkerId` route a run to a worker; `Run.WorkerId` records the actual choice. `WorkerOpenCodeRouter` implements `IOpenCodeRunApi`: it looks up the run by worktree/session, enqueues an OpenCode command in `WorkerCommands`, waits for the worker's persisted result and falls back to the server-local OpenCode when no worker is assigned. The worker polls commands and calls its local OpenCode; its heartbeat extends the command lease. The command completion route accepts up to 64 MiB so the ~33 MiB base64 JSON of a maximum 25 MiB evidence capture fits instead of hitting Kestrel's 30,000,000-byte default; an oversize body or result maps to the typed `TooLarge` outcome. After a capture's waiting caller reads the transport payload, the completed row is compacted to a short summary because the durable bytes live in the evidence store; terminal non-live receipts age out after seven days, and project deletion removes terminal evidence/intake receipts for the project's runs. The OpenCode command lane starts at the configured width (`WorkerCommandRuntimeOptions.OpenCodeConcurrency`, eight by default) and then follows the roster total reported by each worker heartbeat, so the supervisor's per-agent pipelines are not serialized behind one worker session. The width is a worker-side echo of the roster: hiring an agent widens a running worker without a restart, lowering the roster or the operator session cap narrows it by retiring idle consumers (an executing command is never cancelled), and 64 is the per-worker ceiling. A second, reserved `OpenCodeReview` lane (`OpenCodeReviewConcurrency`, one slot) accepts only commands the router marks for a review session, so a completed run's reviewer never queues behind active-run commands and cannot starve into its create-session deadline. A third, bounded `OpenCodeChat` lane (`OpenCodeChatConcurrency`, one slot) accepts only commands the router marks with `chat: true`, which is how a task-scoped remediation conversation waits for its own slot instead of occupying a builder run slot or the reviewer lane. `RemediationChatService` owns the persisted conversation and the seed; `OpenCodeRemediationChatAgent` is the only seam it has to OpenCode (create session, prompt, wait, read, interrupt), so the chat cannot edit, run shell, retry or change task state. The board's live card uses the same bridge: `WorkerOpenCodeLiveService` sends `opencode.live` for every worker that owns an active run, and the worker runs `OpenCodeLiveProbe` against its own loopback server. The probe runs in its own `OpenCodeLive` worker lane so a run's long `opencode.wait` cannot starve it, and the app caches each answer briefly; an expired answer is served while a background read refreshes it, so a slow worker never stalls the board's render. The returned `WorkerOpenCodeLive` carries health, active sessions, current tools and the fetched time in the board's existing live shape. `WorkerPathMapper` converts the server worktree/repository/evidence paths to the worker-local paths for prompts; the worker applies the same mapping to the OpenCode session directory. Git worktree, verify, commit, reviewer read-only checks, merge and prune still run on the server, so a worker must see the shared worktree; a worker-owned worktree is the next slice documented in `docs/WORKERS.md`.

### 3.14 Read-only MCP surface

`AgentAtrium.Web/Mcp` hosts a read-only MCP server on the app's own Kestrel endpoint at `/mcp`
(Streamable HTTP, stateless). It is a composition layer, not a second data path: the tools call
`IDashboardService` for the board, `RunQueryService` for runs and events, the new `TaskQueryService`,
`AgentQueryService`, `QueueQueryService`, `LoopQueryService` for the remaining reads,
`IProjectDirectory` for projects and the existing `IMetricsService`/`MetricsDashboard` for metrics.
There is no second metrics implementation: `atrium_get_metrics` maps its window onto a
`MetricsQuery` and returns the dashboard read model. Every query is no-tracking and has no write
path.

The catalog is closed and generated from `AtriumMcpTools`; the read-only annotations and the
constructor's read-service allowlist are asserted by `McpCatalogTests`. `LoopQueryService` reads the
durable loop with `ProjectLoopStore.GetAsync` instead of `GetOrCreateAsync`, so an MCP read cannot
create a loop row; the test proves the table stays empty. The same read reports the rendered
project's roster capacity (`projectCapacity`, derived from `ProjectRoleCapacity` exactly like the
loop API) next to the process-wide supervisor pool (`poolCapacity`); the legacy
`maxConcurrentRuns` field keeps the pool value for existing clients. Authentication is a bearer token
(`Atrium:Mcp:Token`, 24+ characters) or, without a token, a direct loopback connection only; the
peer is captured before `UseForwardedHeaders`, so a proxied or forwarded request cannot spoof the
loopback boundary. The middleware refuses before the transport. Run detail omits prompts, provider session ids, raw verify streams and worktree
paths, and event payloads are scrubbed and bounded. Deployment, client configs and limits are in
`docs/MCP.md`; metric definitions stay in `docs/METRICS.md`.

### 3.15 Knowledge store (project and role)

Knowledge is durable, project-scoped state with two persisted lanes. The **injection spine**
(`KnowledgeDocuments`, `KnowledgeCitations`, `IKnowledgeService`/`KnowledgeService`, migration
`AddKnowledge`) is the only lane a prompt can read; it owns the 4 KiB/8 KiB caps, the
`[knowledge truncated]` marker, run citations and the optional embedding search.
`RunExecutor` and `ReviewGate` read it and persist citations. The **curation ledger**
(`KnowledgeEntries`, `KnowledgeEntryVersions`, `KnowledgeEntryAudits`,
`IKnowledgeCurationService`/`KnowledgeCurationService`, migration `AddKnowledgeCuration`) owns
dedupe, revision proposals, append-only versions/audits and the scope-dependent approval matrix. It
is written by `/api/knowledge/{projectId}/entries…`, MCP `knowledge.propose` and
`KnowledgeProposalExtractor`, and read by the curation API and `knowledge.list`/`search`/`get`.

The one deliberate non-human writer of the injection spine is the trusted **Orchestrator
auto-curator** (`IKnowledgeAutoCurator`/`KnowledgeAutoCurator`). It owns only the stable keys
`project-guidelines`, `role-guidelines-programmer`, `role-guidelines-reviewer` and
`role-guidelines-orchestrator`; it validates caps and secrets, writes active superseding rows with
the `orchestrator:auto-curator` actor, and never calls the human approval methods. The supervisor
triggers it on a reviewer rejection, a task reaching Done and an already-done orchestrated goal.

`AgentAtrium.Core.Knowledge` owns the entities, contracts, options, `KnowledgeSecretScanner`,
`KnowledgeContent`, `KnowledgeText`, caps and typed errors. `AgentAtrium.Infrastructure.Knowledge`
owns the EF services, the trusted auto-curator, the deterministic extractor and
`HttpEmbeddingProvider`. The Supervisor composes prompt reads, citations, post-run extraction and
the bounded auto-curation triggers; it never lets a model write arbitrary knowledge policy. The Web
project owns the HTTP/MCP composition, the human knowledge page (read/edit/disable) and the
run-detail citation render. Every query and mutation is filtered by the caller's project id;
another project's id is a 404, not a leaked row.

The general two lanes are **still not bridged**: an active curated entry is not copied into
`KnowledgeDocuments`, so general curation approval is not yet injection. The document API, the
design approval and the auto-curator are the writes that can later reach a prompt. This boundary,
the config keys, the retrieval rules and the known gaps are specified in
[KNOWLEDGE.md](KNOWLEDGE.md).

### 3.16 Project audits (read-only report and remediation)

A project audit is one `TaskItems` row with `Kind = Audit` plus one `ProjectAudits` report and its
`AuditFindings`. The task role is the project's Orchestrator, its run is read-only and it never
enters Review. `RunExecutor` dispatches `Kind == Audit` before the role-based orchestrator path,
prepares the existing planning worktree (or the worker's mapped path), renders one bounded
`AuditPromptRenderer` prompt with the scope checklist, active project/role knowledge and a bounded
persisted dossier, starts one OpenCode session and parses exactly one fenced/raw JSON report with
the pure Core `AuditReportParser`. The parser enforces the 50-finding cap, field bounds and
case-insensitive severity/role normalization, and redacts credential-shaped text with the shared
knowledge scanner. The app, never the agent, writes the report and creates tasks. The run is
marked Succeeded with no commit, verify, reviewer, merge or review.pending event;
`RunLifecycle` moves the audit task `Running -> Done` through the dedicated
`TaskStateMachine.CompleteAudit` path. A malformed/oversized report fails the run as
`AuditReportInvalid`, persists the typed error and blocks the task with `AuditFailed`; an
infrastructure/timeout failure uses the existing requeue path.

`AuditRemediationService` is shared by auto-create and the human report page. It resolves the
finding's suggested role case-insensitively against staffed project roles (fallback Programmer,
then Orchestrator), maps severity to priority, creates a normal Ready `Implementation` task with
the audit/finding ids, evidence, impact, fix and test gap in its description, and is idempotent per
finding. Report-only leaves findings `Open`; auto-create takes Open findings at or above the
persisted threshold, ordered by severity then report order, up to the persisted max, and marks the
report `Completed` when at least one task exists (otherwise `ReportReady`). Findings beyond the
max and no-role findings stay Open for manual selection. Manual creation/dismissal uses the same
service; dismissal is allowed only for Open findings and never deletes a created task. The
explicit finding->task transaction runs through the EF execution strategy with a fresh context per
attempt, matching the production `EnableRetryOnFailure` policy.

`AuditService`/`AuditApi` own start, history, report detail, selected-create and dismiss, with
project-scoped reads and `ManageProject` writes; a foreign audit is 404. The report page is the
human surface (findings table, selection, dismiss, task links); the raw agent summary is collapsed
and redacted. Audit findings are untrusted model output: the audit summary/findings are never
promoted into project/role knowledge. When a finding becomes a remediation task, the task title and
acceptance criteria are app-authored; the finding's title, evidence, impact, suggested fix and test
gap are placed only inside a fenced `UNTRUSTED AUDIT EVIDENCE` block in the description, with a
non-instruction banner. Scheduling, non-code dossiers, a dedicated Auditor role and MCP tools are
phase 2/3 and are not in this slice.
### 3.17 Design Studio render location

Design Studio validates and renders a design run where its worktree lives. The shared
`DesignRenderEngine` (Infrastructure) owns the ordered flow: allowed-path diff, adapter resolution,
manifest/path validation, temporary render, security validation and the exact failure text. The
server-local path (`Run.WorkerId == null`) reads the server worktree and calls the engine directly.
A worker-owned run (`Run.WorkerId` set) must never open the server path: `DesignRunService` sends a
typed `design.render` command with the project/study, server worktree path, adapter key, round,
variant count, base ref/commit and run/task ids. The worker maps the path through its
`WorkerPathMapper`, runs the same `DesignRenderEngine` against its local worktree, and returns the
parsed manifest and each variant's name, rationale, component path, HTML, CSS, byte counts and
SHA-256 hash. The result design rules stay in one place; the worker has no database or artifact
store.

The app remains the only artifact owner. It verifies the returned hash, persists the bytes through
`IDesignArtifactStore`, writes the `DesignVariants` rows, moves the study to `Review` and emits
`design.variants_ready`; preview, review and the approved-design handoff are unchanged. A worker
validation/render failure keeps the worker's exact message, restores `BriefApproved` and fails
through the normal run path; a transport/lease/timeout failure is an infrastructure failure that
requeues the task without spending an agent attempt. The design prompt, brief gate, study status
machine, artifact store and server-local sandbox are unchanged. `docs/WORKERS.md` covers the
command lane, deadline and deployment order.

### 3.18 Human accounts, roles and project ACL

AgentAtrium has two global account roles and one per-project membership relation. `AccountManager`
(Infrastructure) owns registration, PBKDF2 password verification, lockout and security-stamp
rotation; ASP.NET Core cookie authentication (`atrium.auth`) is the HTTP session boundary and
`AtriumAuthPaths` is the explicit anonymous allowlist. Every other page redirects to `/login` and
every other API returns `401`; the only other anonymous endpoints are `/api/health`, the static
asset allowlist and the machine surfaces (`/api/maintenance` with `Maintenance:ApiKey`,
`/api/worker` with a per-worker token, `/mcp` read-only with its own token/loopback guard). Auth
forms carry antiforgery tokens, and `AtriumApiCsrfGuard` refuses cross-origin cookie-authenticated
unsafe `/api` requests with typed `403 cross_origin`.

- **Roles.** `Admin` may read and write every project without membership. `User` sees only projects
  with a `ProjectMembership` row. Open registration always creates `User`; the first `Admin` comes
  only from the environment-gated `AdminBootstrapService` (or one-shot recovery for an existing
  account), and the last active administrator is protected in a transaction. Role changes and
  deactivation rotate the security stamp, so old cookies and live circuits stop validating.
- **Membership and review permission.** `ProjectMembership` is the unique `(ProjectId, AccountId)`
  row with audit timestamps/actors and the separate `CanReview` bit. `IProjectAccess` is the single
  authorization authority: a non-member or unknown project id returns `404`, a member missing a
  capability returns `403`, and only a member with `CanReview` (or an Admin) may approve, reject or
  request changes on reviewer-approved work. The same rule is enforced by `ProjectApiAuthorization`
  at the HTTP API guard, by every project-scoped service (`TaskService`, `ReviewService`,
  `ProjectSettingsService`, `ProjectDirectory`, `DashboardService`, `RunQueryService`,
  `LoopControlService`, `ProjectLifecycleService`, `WorkerRegistryService`, temporary boosts,
  autonomy and metrics), and by the Blazor pages' rendered state. Hiding a control is never the
  authority.
- **Navigation and admin boundary.** The primary navigation has no Projects, Workers or Settings
  tab. The header `ProjectSwitcher` lists only permitted projects and switches in place on Home
  (`OnSelect` -> `SelectProjectByIdAsync`, address bar updated with `history.replaceState`) or
  preserves the current path/route/query on other pages. `New project` and project settings are
  Admin-only. Instance-wide Workers and hiring thresholds live only under the account menu's
  Administration entry (`/admin/settings`, aliases `/workers` and `/administration`) behind the
  `InstanceAdmin` policy; a `User` opening the URL directly gets forbidden markup without instance
  data. The account menu carries profile/sign-out for both roles and Administration only for Admin.
- **Secrets and machine identity.** Passwords are stored only as hashes; password hashes, security
  stamps and cookie values are never returned in HTML/JSON or written to logs. The MCP machine
  principal is a read-only instance reader with `IsAdmin=false` and `CanReview=false`. The short
  operational summary lives in `docs/SECURITY.md`; the session/account contract is in
  `docs/AUTH.md` and the role/membership contract in `docs/PROJECT_ACCESS.md`.

## 4. Key decisions

### ADR-001: Blazor Server, not Blazor WASM

The supervisor and the UI share a process, a DI container and a live in-memory state. Blazor Server gives real-time updates over the existing circuit without building a second API. The cost is a persistent connection and sticky sessions at scale; that is acceptable for a self-hosted tool.

Revisit when the app needs a public multi-tenant deployment or a large number of concurrent viewers. The API surface can stay; a WASM or React client can be added later.

### ADR-002: PostgreSQL from day one

The supervisor needs a durable queue, leases, run history, event logs and budgets. `SELECT ... FOR UPDATE SKIP LOCKED` is the right primitive. SQLite would work for a single user but forces a migration exactly when concurrency appears.

### ADR-003: OpenCode is the runtime, not a dependency to wrap

AgentAtrium does not import the OpenCode SDK into .NET. It speaks HTTP and SSE. This keeps the runtime replaceable and avoids a Node sidecar. The trade-off is that API changes must be handled in one adapter.

### ADR-004: PixiJS island inside Blazor

The board is ordinary Razor components. The office is a TypeScript module that receives a JSON snapshot and draws it with PixiJS. Blazor owns navigation, selection and details; the canvas owns only pixels. This avoids a full SPA and keeps the canvas replaceable.

### ADR-005: One worktree per run

Coding agents write files. Two agents in one checkout corrupt each other. Every run gets `atrium/<task-id>` in a dedicated worktree. The worktree and branch are retained after success and failure: they are the review artifact, and M3's human approve path removes the checkout and deletes the merged branch only after a successful merge into the default branch. The executor never removes a worktree. `IWorktreeService.CreateAsync` refuses an unrelated existing branch or path, while `EnsureWithResultAsync` adopts registered worktrees (old roots included), recreates a kept branch, or creates a fresh one; it never adopts the main checkout. The default `.atrium` root is self-ignoring so the main checkout stays clean.

### ADR-006: The loop is not a prompt

A prompt like "keep going until the tasks are done" is not a loop. It cannot enforce budgets, recover from a crash, verify output or stop reliably. The outer loop lives in `SupervisorWorker`; the agent only owns the inner task.

### ADR-007: Shared, human-approved project and role knowledge

Agent memory is shared, durable and project-scoped, not private to an agent or a run. There are two scopes, `Project` and `Role`; role knowledge is per project and role, never global. An agent or MCP client may propose, but only a human activates, so no agent can bootstrap its own instruction layer. Knowledge is framed as untrusted reference data and is capped, cited and project-isolated. The merge has two persisted lanes (an injection spine and a curation ledger) with different guarantees; the boundary is recorded in `docs/KNOWLEDGE.md`, including the known gap that curation approval does not yet reach a prompt.

## 5. Failure modes

| Failure | Behaviour |
|---|---|
| PostgreSQL down | App starts; the board shows the last good snapshot as `Paused` with the read error, or the read-failed screen when the first read fails. No demo data is substituted. |
| OpenCode down | Dashboard shows offline; supervisor refuses to claim work |
| SSE disconnect | Reconnect with backoff; resync sessions from the API; no duplicate runs |
| Session timeout | Run marked `TimedOut`; task returns to `Ready` or `Blocked` |
| Background child outlives the shell | Contained by M2.7b. The shell runs in a Unix session/process group (`setsid`) or a Windows Job Object; timeout, caller cancellation and (by default) normal completion kill the group/job. Windows assigns the job just after `CreateProcess`, so a descendant created in that tiny window is outside the guarantee; Unix falls back to a live-tree kill when `setsid` is unavailable; a Unix child that calls `setsid()` itself escapes. |
| Permission denied | Run waits; approval card is surfaced; no silent retry |
| Reviewer rejects | Automatic retry: task returns to `Ready` with reviewer feedback; at the attempt limit it becomes `Blocked`. No human approval is offered. |
| Reviewer malformed or unavailable | Reviewer output errors (`MalformedVerdict`, an OpenCode failure or a timeout) retry automatically with a typed `review` error; the next prompt carries the error, and at the attempt limit the task becomes `Blocked`. Infrastructure errors use the separate reviewer infrastructure budget. |
| Reviewer configuration invalid | `ReviewerRoleMissing`, `ReviewerRoleInvalid`, `ReviewerModelInvalid`, `WorktreeMissing`, `BranchMissing` or `CommitMissing` blocks the task with `TaskStopReason.ReviewerConfigFailed` and the error code in `StopDetail`; the builder is not rerun and no normal agent attempt is spent. An unreadable stored `review` payload blocks the same way with `MalformedApprovalPayload` and `review.payload_unreadable`. |
| Reviewer approves, Human mode | Task stays in `Review`; only this state offers human approve/reject. |
| Reviewer approves, Autonomous mode | Coordinator merges the verified commit, moves to `Done`, prunes and records an `auto-approved` decision. |
| Merge conflict | The coordinator integrates the default branch into the run branch, resolves content conflicts, verifies and retries up to `Supervisor:IntegrationAttempts`; these attempts do not consume agent attempts. Human mode after exhaustion: typed `MergeConflict`, merge aborted, task stays in Review, worktree/branch kept, checkout clean. Autonomous mode after exhaustion: an unresolved conflict first returns the task to `Ready` with the reviewer findings and integration output for bounded remediation (`IntegrationRemediation`); a verify failure after a successful integration, or a repeated stale-base merge failure, uses the deterministic auto-repair policy while the same-signature/per-task limits allow; only an exhausted signature/backstop, a spent remediation or a non-repairable failure blocks with `ReviewMergeFailed` and an `AutoMergeFailed`/typed decision. |
| Merge timeout/cancellation | Non-cancellable abort/reset/clean; typed `Timeout`/`MergeFailed`, no `MERGE_HEAD`, checkout clean. |
| Prune failure | Task is Done after the successful merge; the decision payload and `review.prune_failed` show the error; a repeated approve retries the prune. |
| Reviewer edits the worktree | The post-session HEAD/dirty check fails the review; the verdict is discarded and the policy handles it as a reviewer error. |
| Budget exhausted | Supervisor stops; reason persisted; UI shows the stop reason |
| Agent edits outside the worktree | Permission policy and sandbox deny it; incident logged |

## 6. Security boundaries

- The app controls shell-capable agents. Treat it as an admin surface.
- First-party accounts and a cookie session are the application boundary. Passwords use ASP.NET Core Identity's PBKDF2 hasher; only the hash is stored. The documented policy, lockout, rate limiting, antiforgery, session lifetime, anonymous allowlist, administrator bootstrap and recovery runbook live in `docs/AUTH.md`; the roles/project-membership ACL, `CanReview`, the account-menu/navigation boundary and the worker/hiring admin surface are summarized in `docs/SECURITY.md` and specified in `docs/PROJECT_ACCESS.md`.
- The two global roles are `Admin` (every project, project creation/settings, instance-wide workers/hiring, account administration) and `User` (only projects with a `ProjectMembership` row). A member without `CanReview` can read and submit tasks but cannot decide reviews; non-members receive `404` and capability refusals receive `403`. The last active administrator cannot be demoted or deactivated. The primary navigation has no Projects/Workers/Settings entries; the header switcher changes project in place and preserves the current page/query, and Workers/instance settings are reachable only through profile -> Administration (`/admin/settings`) under the `InstanceAdmin` policy.
- Anonymous visitors can reach only sign-in, registration, health and static assets. Every other page redirects to `/login` with a safe local return URL; every app API returns `401`. The maintenance API and the worker API are machine surfaces with their own credentials and also return `401` without them.
- The first administrator is created by the environment-gated bootstrap only while the account table is empty. Open registration always creates a normal `User`. The bootstrap/recovery flags never appear on a web form, and the first admin owns the pre-auth projects and tasks.
- `atrium.auth` is `HttpOnly`, `SameSite=Lax`, `Secure` in production and sliding. Password changes and "sign out everywhere" rotate the security stamp, so every existing cookie is rejected on its next request. Open Blazor circuits revalidate the same account, stamp and role every two minutes and are revoked immediately by the auth endpoints' `AtriumCircuitAuthSignal`, so a live tab cannot keep its old claims. The maintenance API requires `Maintenance:ApiKey` in `X-Atrium-Maintenance-Key`.
- OpenCode may require HTTP Basic auth. `OpenCode__Username` and `OpenCode__Password` configure all three HTTP clients (health, event stream, run API); an empty password sends no `Authorization` header. The password comes from the environment or a secret store, never from committed `appsettings`. `OpenCodeOptions.ToString()` masks it.
- The preview deployment under `deploy/preview/` shares the cookie boundary. It must be bootstrapped with an administrator (see `docs/AUTH.md`) and stays LAN/VPN-only; application auth is not a reason to expose the preview publicly.
- The loop control API (`/api/loop/...`), the maintenance drain API (`/api/maintenance/...`) and the review API (`/api/runs/{runId}/review...`) are protected by the cookie boundary or, for maintenance, the deployment key. The read-only MCP endpoint (`/mcp`) checks `Atrium:Mcp:Token` (24+ characters) for remote callers and accepts loopback only when no token is configured; it has no mutation tools and no loop-control tool, and a deployment behind the proxy must set the token from `Atrium__Mcp__Token`, never a committed file. Do not add an anonymous endpoint or widen `AtriumAuthPaths` without a security review.
- The human review merge is a local `git merge --no-ff` in the project's main checkout. It refuses `main`/`master`, a wrong branch, a dirty checkout and a stale run commit; a conflict is aborted. It does not push, force, open a PR or run CI; a remote merge/PR policy is later work. Reviewer sessions are read-only by role permissions and prompt, and the gate checks the worktree after the session; that check is not an OS sandbox.
- The preview runs its own isolated OpenCode service with only the preview clone mounted. It must not use the shared OpenCode container (which mounts `/mnt/user` and the Docker socket) or the shared OpenCode network/config. The model auth file is mounted read-only; the shared config directory contains the shared server password and stays out of the stack.
- Forwarded headers (`X-Forwarded-For`, `X-Forwarded-Proto`) are trusted only from loopback and the configured Traefik network (`ForwardedHeaders:KnownNetworks`, Holly default `172.28.0.0/16`). The app publishes no host port, but other containers on the private stack network can still reach it; they are outside the trusted ranges and cannot spoof the scheme. `HttpsPort` is explicit (443) so direct HTTP redirects work behind the TLS-terminating proxy. Never expose the app directly.
- Provider credentials live in OpenCode. The app never reads or displays them.
- Run worktrees are isolated from the main checkout; the default root is self-ignoring so orchestration never dirties the project. A later milestone adds a container per run.
- Verify commands run as the app user. Environment allow-listing filters variables only; it is not a filesystem or network sandbox. Background children are contained by the M2.7b process group/job, with the residual Windows assignment race and Unix self-daemonizing escape documented in `docs/TESTING.md`; a fully hostile command needs a container or cgroup per run.
- Merge, deploy, delete and secret access require an explicit policy and, by default, a human approval.

## 7. Deployment

Local:

```bash
docker compose up -d --wait db
dotnet run --project src/AgentAtrium.Web
```

Holly preview (M2.17): `deploy/preview/compose.yaml` runs the ASP.NET Core image, PostgreSQL 17
and a dedicated, isolated OpenCode service (`opencode-dev:2.1.4`) in one compose project. The app
authenticates to OpenCode with HTTP Basic auth. Only the app joins `traefik_network`; the app,
OpenCode and PostgreSQL share the private stack network. Both app and OpenCode mount only the
preview clone at `/workspace`, so worktree session directories match. The OpenCode service has no
Docker socket, no whole-`/mnt/user` mount and no shared config directory; only the model auth file is
mounted read-only. The Traefik router is restricted to private ranges by an IP allowlist as
defense in depth, not application auth. The app uses a dedicated `AgentAtrium <agentatrium@local>`
git identity for supervisor commits, and seeds the project as `AgentAtrium Preview` to keep it
distinct from the local/real project. The optional `AgentAtrium:Seed` section points every role at
the server's built-in `build` agent and pins `anthropic/claude-sonnet-5-5` (the local Designer/QA
models are not on that server), and disables the demo tasks, runs and events so the preview starts
with an idle team and a stopped loop. Traefik
terminates TLS; the app
handles `X-Forwarded-Proto` before HTTPS redirection. The image carries the .NET SDK because the
preview verifies with `dotnet build` inside a run worktree; the app container has no Docker socket,
so a full `dotnet test` verify needs a Docker-enabled runner later. The preview is a UI and loop
smoke test, not a CI replacement. The route
(`agent-atrium.ibolya.cz`, `websecure`, `cloudflare`, port 8080) is LAN/VPN-only and now requires a
first-party account; bootstrap the administrator from the environment as described in
`docs/AUTH.md`. The real deployment is a Komodo stack; the compose file is a template and a
rollback reference. See `deploy/preview/README.md` and `deploy/preview/komodo.md`.

### 3.12 Operations metrics read model

`MetricsService` (Web) is a read-only projection over `TaskItems`, `Runs`, `RunEvents` (type
`task.transitioned`), `Approvals` (kind `review`), `Agents` and `Roles`. It resolves the selected
period in the browser timezone through the pure `MetricsPeriodResolver`/`MetricsBuckets` in Core,
filters by project and role, and computes counts, total versus agent-work durations, queue waits,
per-role utilization, cost and daily/weekly trends. `Run.CostUsd` is the cost source;
`AgentInstance.CostToday` is not used. Queue wait is the run start minus the later of the task's
creation, the previous run's end and the last persisted Ready transition; it includes retry
backoff. Capacity wait is the slice of that interval in which every agent of the role was already
busy, and only that slice feeds the hire trigger. Utilization is clipped to the elapsed part of the
range (an open run ends at now), and trend buckets that have not started are omitted. This is
documented on the page and in `docs/METRICS.md`.

`HiringRecommendationCalculator` is pure Core logic. It returns `Hire`, `NoHire` or
`NotEnoughData`; a hire needs the configured minimum completed sample and sustained overloaded days
inside the lookback, and no case ever defaults to a hire prompt. `MetricsSettings` is a singleton
row with validated thresholds, a configurable fixed agent cost and task value, and a singleton
`MetricsSettingsStore`; the values are edited on `/settings#metrics-thresholds`. A justified
recommendation links to `/settings/{projectId}?hireRole={roleId}` and the settings page opens the
add-agent form with that role preselected. Migration `AddMetricsDashboard` adds the settings table
and the metrics query indexes; `AddMetricsHiringEconomics` adds the two break-even assumptions.

## 8. What is intentionally missing

- Per-project and per-task permission grants; the account roles are the foundation, not the full
  project authorization model.
- Self-service password reset by email; recovery uses the environment-gated break-glass path.
- A separate worker process.
- Budget alerts and the Settings UI for per-task caps; the task, project and daily hard stops are enforced by the supervisor and run executor.
- Replay of a finished run and a remote PR/CI merge gate; M3's review decision uses a local merge.
- The live OpenCode event pump and permission approvals.
- A container or cgroup per run; command containment today is a Unix process group and a Windows job object, not an OS sandbox.
- Agent-private memory; knowledge is shared project/role state that a human must activate (`docs/KNOWLEDGE.md`).
- 3D, office editor, furniture catalog and pets.
