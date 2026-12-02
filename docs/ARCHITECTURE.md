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
2. The service asks `IOpenCodeClient` for health and active sessions.
3. It queries Postgres for the project, agent instances and tasks; the newest run per task is selected in SQL.
4. There is no demo fallback. A database failure or a cancelled read propagates to the page, which keeps the last good snapshot and reports `Paused`; a reachable database without a project returns `null` and the page shows the empty state.
5. The page renders board and office from the same snapshot.

The read path never mutates agent state and never invents one.

### 3.2 Supervisor loop (M2)

The supervisor is a deterministic tick, not a prompt. `SupervisorWorker` is a `BackgroundService` that waits on the poll interval (`Supervisor:PollIntervalSeconds`, 2 s by default) or on a `SupervisorSignal`, then calls `SupervisorLoop.ExecuteOnceAsync`. Start/Pause/Resume/Stop actions raise the signal after the row is durable, so they take effect on the next tick instead of after the interval. The worker projects each result into the in-memory `SupervisorState` (`IsAlive`, `WorkerId`, `Status`, `LastTick`, `ActiveTaskId`, `LastRecoveryAt`, `LastRecoveredCount`, `LastRecoveryError`) and raises `SupervisorEvents.Changed`; the board subscribes to that event and keeps a five-second poll as a fallback. A tick that throws is logged, reported as `error` and retried on the next poll or signal; shutdown marks the worker stopped.

Before its first tick the worker runs `SupervisorRecovery`, which resolves the same project and calls `ITaskQueue.RecoverExpiredAsync`. It then repeats on the independent `Supervisor:RecoveryIntervalSeconds` timer (60 s by default), whether the project loop is Running, Paused or Stopped. Recovery never claims work and never touches another project. Its `recovering` status, last count/time and latest error are process state in `SupervisorState`; a failed attempt is logged and retried on the next interval instead of stopping the worker. The recovery timer runs between ticks, so a long-running claim delays the next recovery pass but never blocks the startup reclaim.

One tick:

1. Resolve the project the dashboard shows (the oldest project, tie-broken by id; a project selector is still missing) and load its `ProjectLoops` row through `ProjectLoopStore.GetOrCreateAsync`. A project without a row gets a `Stopped` one first.
2. If the row is `Paused` or `Stopped`, return `Idle` without touching the queue. The human owns those states.
3. Evaluate the stop gates, before any claim and only for a Running loop, in this fixed order:
   - **Deadline.** `ProjectLoop.DeadlineAt` is set by Start and shifted by Resume. `now >= DeadlineAt` stops with `Deadline` and a detail carrying both times. A null deadline is not a stop; the loop never invents one.
   - **Budget.** Every terminal run (`Succeeded`, `Failed`, `TimedOut`, `Cancelled`) whose task belongs to the project is summed through `TaskItems.ProjectId`. The loop stops with `BudgetExhausted` when that total is at least `Project.BudgetUsd`, or when `Project.DailyBudgetUsd` is set and the terminal-run cost started in the current UTC day is at least that value. Equality is exhausted. Zero is a valid hard "no spend" budget and stops immediately; a negative project or daily limit is invalid and is treated as an exhausted budget stop with an explicit "invalid (negative)" detail (there is no settings UI yet). The arithmetic is the pure decimal `LoopBudgetCalculator`, never double; `AgentInstance.CostToday` is a cache and is not the source of truth.
   - **Repeated failure.** The newest `MaxConsecutiveFailures` terminal runs of the project **that started at or after `ProjectLoop.StartedAt`**, ordered by `EndedAt ?? StartedAt` descending and then id, are all failures (`Failed`, `TimedOut`, `Cancelled`). A `Succeeded` run resets the streak, non-terminal runs are skipped, and fewer terminal runs than the maximum are not yet a stop (unless the maximum is 1). The loop stops with `RepeatedFailure`. A human Start after such a stop moves `StartedAt` forward, so the old failures are history and the restarted loop can claim again; a null marker (legacy or hand-seeded rows) uses the whole terminal history. A non-positive maximum from a direct `Options.Create` disables the gate instead of stopping on an empty `Take(0)` streak; host options validation rejects it.

   The first gate that fires wins. It is persisted exactly once through `ProjectLoopStore.TryStopAsync` with the supervisor actor and a human-readable detail, and the tick returns `Stopped(reason, detail)`. If a human paused or stopped the row after it was read, the conditional update loses, the human's row wins and the tick returns `Idle`.
4. Ask `IWorkSource.TryGetNextAsync(projectId, workerId)`. The production registration is `QueueWorkSource`, which claims one eligible task through the PostgreSQL `FOR UPDATE SKIP LOCKED` queue and returns the exact `TaskClaim` (owner, attempt, lease). `EmptyWorkSource` remains for tests and host-only DI setups and is replaceable through a pre-registered `IWorkSource`. The project is part of the contract: a source must only return that project's tasks, and the loop rejects an item whose `ProjectId` differs (it logs, claims nothing and stops nothing). An item without a claim is also rejected: the executor and lifecycle must run against the durable attempt the queue granted.
5. A claim runs the pipeline in order: `IRunExecutor.ExecuteAsync(claim)` (worktree → session → prompt → wait → diff → verify → commit → `Running -> Review`; the worktree is retained for review/merge, and the run's agent becomes `Working` with the task title when the prompt is accepted), then `IRunLifecycle.ApplyAsync(outcome, claim)` (review-pending marker, retry with backoff, block, the terminal agent state and cost), then `IReviewGate.ReviewAsync(outcome, claim)` when the lifecycle left the task in Review (read-only reviewer session and verdict). `LoopOutcome.RanTask` carries the work item, the executor outcome, the lifecycle result and the review result. While the pipeline runs, `SupervisorState` reports the task as the active task and `running`; the id is cleared when the tick returns.
6. No work but an active run (`Starting`, `Running`, `WaitingForApproval`): return `NoWork` and poll again.
7. No work, no active run and a Ready task held back by a retry backoff: `ITaskQueue.GetNextReadyAtAsync` returns the earliest `AvailableAt` among the project's **claimable** Ready rows (status Ready and `Attempts < MaxAttempts`, matching the claim). A future time is not an empty queue: the loop returns `NoWork` with a "waiting for retry backoff until <UTC>" detail and leaves the row Running. A Ready row that is already due but was not claimed means another claimant or a race, which is also `NoWork`. An exhausted Ready row (legacy/hand-repaired data at `Attempts >= MaxAttempts`) is unclaimable and is ignored, so it cannot hold the loop in a wait forever. A task in `Review` is work waiting for a human: the loop returns `NoWork` with a review wait detail and stays Running, so a rejection can wake the retry. Only when the project has no claimable Ready row, no active run, no retry backoff and no Review task does `ProjectLoopStore.TryStopAsync` write `Stopped`, `QueueEmpty`, the detail and the supervisor actor in one conditional UPDATE (`WHERE "Status" = 'Running'`), and the tick returns `Stopped(QueueEmpty)`.
8. The worker follows a `RanTask` tick with another tick immediately, up to `SupervisorWorker.MaxTicksPerWake` (32) consecutive ticks per poll or signal, yielding between ticks. The queue claim is finite, but the bound keeps a broken work source from spinning the host. The poll timer and the control signal stay armed across the burst.

The work source is consulted before the active-run check on purpose. Concurrency is limited per task by the unique active-run index (`ux_runs_active_task`), not per project, so a project may write several tasks at once; the active-run check only chooses between `NoWork` and a stop when nothing is claimable. It is not a claim gate.

`LoopOutcome` is one of `Idle`, `RanTask(work, outcome, lifecycle)`, `NoWork` (with an optional wait detail) and `Stopped(reason, detail)`. Stopping is idempotent: a human transition committed first is never overwritten, because the supervisor only updates a row that is still `Running`. A race returns `Idle` instead.

The queue-empty and stop decisions are snapshots, not reservations. With more than one supervisor on the same project, another claimant can take or requeue the last Ready row between `GetNextReadyAtAsync` and `TryStopAsync`, so a `QueueEmpty` stop can be written while a Ready task remains. The queue invariants stay intact: the task stays Ready and the next Start claims it. Budget and deadline checks are likewise per tick and not atomic with a claim, so concurrent supervisors can slightly overshoot a just-under-budget check; the intended deployment is one worker per project.

All supervisor time comes from `TimeProvider`, so tests drive the loop with a manual clock. The queue claim, its `AvailableAt` eligibility and `CountReadyAsync` use the same clock, which lets the pipeline test advance past a real 30-second default backoff without sleeping. `MaxLoopHours`, `MaxConsecutiveFailures`, `RetryBackoffSeconds` and `RecoveryIntervalSeconds` are all enforced; the defaults remain 8 hours, 3 failures, 30 seconds and 60 seconds.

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

- `TaskItems` owns the queue. `AvailableAt` gates eligibility, `LeaseOwner`/`LeaseUntil` make a claim recoverable after a crash, and `StopReason`/`StopDetail` explain why a task left the queue. `CountReadyAsync` counts claimable rows and `GetNextReadyAtAsync` returns the earliest `AvailableAt` across claimable Ready rows (status Ready, `Attempts < MaxAttempts`), so the supervisor can wait for a retry backoff instead of treating it as an empty queue and cannot hang on an exhausted legacy row. The partial indexes `ix_tasks_claim` and `ix_tasks_lease` are created by raw SQL in the M2 migration; they are intentionally not duplicated in the EF model.
- `RecoverExpiredAsync` fails the orphaned active run and requeues or blocks an expired `Running` task. The whole recovery is one transaction: it records a `run.failed` event for each orphan run, fails the run with `LeaseExpired`, expires its pending approvals, then requeues or blocks the task and returns every recovered agent to the matching terminal state (`Idle` on a retry, `Error` on a block, `CurrentTask = null`, `StateChangedAt = now`). The reset set includes the task's latest-run agent even when that run is already `Failed`, `TimedOut`, `Cancelled` or `Succeeded`, because a crash can land between the executor's terminal run write and the lifecycle's agent update. The agent update is skipped while that agent still has another active run. It first checks the latest run: if that run is `Succeeded`, success wins over expiry, the task moves `Running -> Review`, its lease is cleared, the latest agent becomes `Idle`, and it is never requeued. This is the queue-side mirror of the executor's lease-guarded success transaction. The unique active-run index makes "latest run Succeeded plus an older active run" unrepresentable in the schema; if a manual repair or legacy import ever creates it, recovery still prefers the Succeeded run, does not requeue and leaves the inconsistent active rows for an operator to reconcile rather than fabricating a second success. Recovery does **not** add the recovered run's `CostUsd` to `AgentInstance.CostToday`; the run row keeps the cost (and the project budget counts it), but the agent's display cache is not updated on this crash path. That is a known gap, not a silent success.
- `Runs` is one attempt. `Attempt` is unique per task, `WorktreePath`/`BranchName`/`CommitSha` point at the checkout, `PromptText` records what the agent was asked, `UsageJson` stores the provider usage payload, and the `Verify*` columns plus `FailureReason`/`Feedback` are the evidence for the next decision. `FailureReason` stores the name of a `RunFailureReason` (`VerifyFailed`, `LeaseLost`, `EmptyDiff`, `Timeout`, `OpenCodeFailed`, `SessionDirectory`, `WorktreeFailed`, `PromptFailed`, `Unexpected`, …); `None`/null means the run succeeded or has not failed.
- `ProjectLoops` is one row per project. `Status`, `StopReason`, `DeadlineAt`, `UpdatedAt`/`UpdatedBy` and `LastHeartbeatAt` are the outer loop's own state; a restart reads this row before doing anything else. Migration `M2QueueAndRuns` backfills one `Stopped` row per existing project, and `ProjectLoopStore.GetOrCreateAsync` creates it idempotently for later projects. The store always returns a detached entity. The loop stops a running project through `ProjectLoopStore.TryStopAsync`, a single conditional UPDATE that records the reason, detail, time and supervisor actor and is idempotent; a pause or stop written by a human first is never overwritten. Human transitions are `StartAsync` (Stopped → Running; sets `StartedAt`, `DeadlineAt = now + MaxLoopHours`, clears the stop and heartbeat), `PauseAsync` (Running → Paused; keeps the deadline and records `PausedByHuman`), `ResumeAsync` (Paused → Running; clears the stop and shifts the deadline forward by the paused duration) and `StopAsync` (Running/Paused → Stopped; records `StoppedByHuman` and the detail). Each one reads the row, checks the expected status, and runs a conditional UPDATE keyed by that status; a lost race returns `Conflict` with the winner's row instead of overwriting it.

- Migration `M2QueueAndRuns` repairs legacy rows before creating the unique indexes: it renumbers attempts per task, lifts `TaskItems.Attempts` to the highest run attempt, expires pending approvals on runs it supersedes, and closes all but the newest active run on a task (`StartedAt DESC`, then `Id DESC`) as `Failed` (`SupersededByMigration`) with a summary. It never deletes run, event or approval rows. `Down` reverses only the schema; the data repair is not undone.
- Raw indexes, kept out of the EF model by design, enforce the queue invariants: at most one active run per task (`ux_runs_active_task`), unique attempt numbers within a task (`ux_runs_task_attempt`), and the active-run lookup (`ix_runs_active`).
- `RunEvents.Id` is a UUIDv7 and `RunEvents.CreatedAt` is made strictly increasing at microsecond precision by the singleton event store, so same-millisecond events keep their emission order within one process. This is a best-effort timeline, not a transaction with the `Run` row; a failed event write is logged and the run's terminal row remains the primary evidence.

### 3.5 Worktree service (M2.6)

Every run gets one linked worktree. The contract is `IWorktreeService` in Core; `GitWorktreeService` in `Infrastructure/Git` is the only implementation.

- Branch `atrium/<task-id:N>`, path `{WorktreeRoot}/<task-id:N>`. A null `Project.WorktreeRoot` means `<RepoPath>/.atrium/worktrees`; a relative root resolves against the repository. The default `.atrium` directory is self-ignoring (`<repo>/.atrium/.gitignore` contains `*`, written once), and AgentAtrium's own `.gitignore` also contains `.atrium/`, so creating a run worktree never dirties the main checkout.
- The worktree root must not be inside the repository's git directory; that is a typed `InvalidWorktreeRoot`. Invalid roots and path failures are wrapped as `WorktreeException` instead of leaking `ArgumentException`, `IOException` or `UnauthorizedAccessException`.
- Base ref is `origin/<DefaultBranch>` when that remote-tracking ref exists, otherwise the local default branch. The exact ref (`refs/remotes/origin/<branch>` or `refs/heads/<branch>`) is passed to git so a same-named tag cannot shadow it.
- `ResolveHandleAsync` computes the deterministic path, branch and base ref without creating a worktree. The executor persists that handle before `EnsureWithResultAsync` so a crash between git and PostgreSQL leaves recoverable evidence.
- `EnsureWithResultAsync` is the retry-safe operation and returns `Created`, `Adopted` or `Recreated` for accurate events. It first asks the project repository's `git worktree list --porcelain` for a checkout on the task branch, so a worktree under an old `WorktreeRoot` is adopted and its run evidence is updated. The main checkout is always excluded, even when it is on the task branch; only a linked worktree (its `--git-dir` differs from its `--git-common-dir`) can be adopted. Stale registrations are pruned; a locked stale registration is a typed `LockedWorktree` failure with an unlock/remove instruction. It then adopts the deterministic path when it is a real worktree, recreates a kept branch when the path is gone, and creates only when neither exists. A worktree whose `--git-common-dir` is a different repository is rejected with `InvalidRepository`; this comparison uses the project's common dir, so a project path that is itself a linked worktree still works. A path on another branch, a file, or an unrelated non-empty directory is a typed `DuplicatePath`.
- `EnsureAsync` is the handle-only alias; `CreateAsync` remains the first-attempt operation and refuses any existing branch or path.
- `git worktree add -b <branch> <path> <base>` runs once for a new branch. The exception keeps git's stderr whenever git ran. A pre-existing empty directory is rejected by `CreateAsync`; `EnsureAsync` may remove its own deterministic empty directory before creating.
- The resolved worktree path is capped at the `Run.WorktreePath` limit (1024 characters) and the branch at the `Run.BranchName` limit (255) before any side effect.
- `CreateAsync` is a first-attempt operation. A failed run keeps its worktree and branch, so a retry must use `EnsureAsync`/`EnsureWithResultAsync`, never `CreateAsync`. If the worktree was removed but the branch was kept, the ensure path recreates it from that branch instead of wedging on `DuplicateBranch`.
- Dirty means `git status --porcelain` is non-empty. `CommitAllAsync` runs `git add -A` and `git commit -m`; a clean worktree is `WorktreeFailureReason.NothingToCommit`, never a fabricated sha.
- `DiffStatAsync` defines the run-diff basis as `git add -A` followed by `git diff --cached --stat`, so untracked and staged files are included. The supervisor records it **before** `CommitAllAsync`; after a commit the index matches `HEAD` and the stat is intentionally empty. The staging is a documented side effect.
- `RemoveAsync` checks dirtiness before removing and refuses a dirty worktree unless forced. A lock or permission failure on a clean worktree is reported as `CommandFailed` with git's own stderr, never misclassified as dirty. Removal keeps the branch. The M2.10 executor never calls it: worktrees are retained as review artifacts, and M3's post-merge pruner is the caller.
- Every git call uses `ProcessStartInfo.ArgumentList` with captured stdout/stderr, a two-minute timeout, `GIT_TERMINAL_PROMPT=0` and `LC_ALL=C`/`LANG=C` for stable diagnostics. No shell string is composed, so paths with spaces and shell metacharacters stay single arguments. A timeout kills the process tree, drains its output and reports `Timeout`. Failures carry a `WorktreeFailureReason` plus git stderr.
- `DiffStatAgainstBaseAsync` compares the merge base with `HEAD` (`git diff --stat <BaseRef>...HEAD`) after the working-tree stat is empty, so an agent that committed its own work still has visible run evidence. `ResolveHandleAsync` resolves the real base: `origin/<DefaultBranch>` when that remote-tracking ref exists, otherwise the local default. A retry therefore never falls back to a missing local branch or counts the base branch's own commits as run work. `ResolveHeadAsync` records `HEAD` when there is nothing left to commit.
- The service is stateless and registered as a singleton in `AddAtriumInfrastructure`.

### 3.6 Loop control surface (M2.12a)

The board controls the loop through one scoped `LoopControlService`, which owns both reads and actions. `GetStatusAsync` returns the durable row, the claimable queue depth, the active run/task and the in-memory worker snapshot. `StartAsync`, `PauseAsync`, `ResumeAsync` and `StopAsync` validate the project, persist through `ProjectLoopStore`, raise `SupervisorSignal`, publish `SupervisorEvents.Changed` and re-read the row; a rejected action returns a typed `LoopControlError` (`InvalidState` or `Conflict`) and a human-readable message, never a fabricated status.

`LoopPanel.razor` renders the state pill, stop reason/detail, queue depth, active task, last tick, last lease recovery count/time or error, and worker-alive dot. It renders only the buttons valid for the current state (Start for Stopped; Pause/Stop for Running; Resume/Stop for Paused), re-reads after every action, and shows the typed error when a race makes the click invalid. Live updates come from `SupervisorEvents` with a five-second `PeriodicTimer` fallback.

The HTTP surface mirrors the service: `GET /api/loop/{projectId}` and `POST /api/loop/{projectId}/start|pause|resume|stop`, with 404 for an unknown project and 409 for an invalid or conflicting transition. M2 has no authentication; these endpoints and the board are a local/LAN control surface until the M5 auth boundary.
### 3.7 Run executor (M2.10)

`RunExecutor.ExecuteAsync(TaskClaim)` owns exactly one attempt. It is registered transient, uses `IDbContextFactory` and keeps no mutable state between calls; the singleton loop holds the instance it was given and reuses it across claims. It returns a `RunOutcome` (run id, terminal status, failure reason, feedback, summary, commit, worktree and branch). It never reviews or merges. Its only task transition is the successful `Running -> Review` inside the lease-guarded success transaction; it also publishes the live start state on the run's agent (`Working` + task title) once the run is actually `Running`. M2.11 consumes the outcome and owns review, failure, retry, blocking and the terminal agent state (`Idle`/`Error`).

1. **Resolve** the project, task, role and agent. The agent is the first `AgentInstance` of the task's project and role ordered by `DeskIndex`, then id; explicit task-to-agent assignment is a follow-up. A missing project or agent, a blank title, description or acceptance criterion, a blank `Role.AgentName`, an invalid `Role.Model` or a blank `Project.VerifyCommand` returns a typed outcome without a run row (the run requires `AgentInstanceId`, and M2 never reports success without verification). The selection rule is deliberately documented so M2.11 can replace it without changing the run contract.
2. **Insert** the run as `Starting` with one `INSERT ... SELECT` from `TaskItems`: it matches `Status = Running`, the exact `Attempts`/`LeaseOwner` and `LeaseUntil > now`. A stale claim after Review/Ready or a lost lease creates no run and returns `LeaseLost`, so it cannot adopt a worktree. The unique active-run index (`ux_runs_active_task`) is translated to `RunFailureReason.ActiveRunExists` and nothing else is started; a duplicate attempt is an inconsistent durable state and returns `Unexpected` without a run. Other PostgreSQL data violations are also returned without a run, while a connection/store outage still escapes. `ActiveRunExists` is not a terminal task failure: M2.11 should release/requeue or back off, not block the task. `run.started` is emitted before the first external call.
3. **Worktree.** The executor resolves the deterministic handle, persists `WorktreePath`/`BranchName` with `CancellationToken.None`, then calls `EnsureWithResultAsync`. That looks up the project repository's registered worktrees first (including an old `WorktreeRoot`), prunes stale registrations, adopts a real checkout, recreates a kept branch, or creates a new branch/worktree. It emits `worktree.reused` for an adopted checkout, `worktree.recreated` for a checkout recreated from a kept branch, and `worktree.created` for a new branch. A worktree from another repository, a path on another branch, or an unrelated non-empty directory is a typed `WorktreeFailed`; the deterministic handle remains persisted for the next attempt.
4. **Lease.** `RenewAsync(claim, now + LeaseSeconds)` runs after the worktree exists; a `false` result is `LeaseLost`. A `LeaseHeartbeat` then renews every `LeaseSeconds / 2` through `TimeProvider`, so tests advance a manual clock instead of sleeping. Losing the lease cancels every external call and produces `LeaseLost`, never a clean success or a timeout.
5. **Prompt.** `TaskPromptRenderer` receives the project, task, worktree, attempt, verify command and the latest failed/timed-out attempt's failure reason and feedback. The full prompt is persisted before the session call and `prompt.rendered` is emitted. Rendering failure is `PromptFailed`.
6. **Session and interrupt ownership.** OpenCode creates the session in the worktree directory with the task title. The returned id is persisted immediately (create has no idempotency key) and `session.created` is emitted; an id longer than the 200-character column is rejected as `OpenCodeFailed` instead of being truncated, so later interrupt calls always have the exact id. `WaitAsync` never interrupts implicitly. Once a session exists, every terminal failure path calls `InterruptAsync` exactly once through the executor, records `session.interrupt { attempted, succeeded, error }`, and proceeds with the original failure even when the interrupt fails. A directory mismatch fails `SessionDirectory` before any prompt is sent.
7. **Agent and model.** `Role.AgentName` and the parsed `Role.Model` (`provider/id`, optional `#variant`) were validated before the run row; the prompt is sent and the run moves `Starting -> Running` through `RunStateMachine`; `prompt.sent` is emitted. Once that transition succeeds, one conditional agent update (keyed by the run's agent id and guarded by the run still being `Running`) publishes `AgentState.Working`, `CurrentTask` = the task title (capped at the 500-character column) and `StateChangedAt = now`. Nothing is written to the agent during resolution, worktree creation, prompt rendering or session creation, so a failure before the prompt cannot leave it Working. The lifecycle later replaces this live state with the terminal `Idle`/`Error` state.
8. **Wait.** The executor owns a `RunTimeoutSeconds` token and passes a later backstop deadline to `WaitAsync`. On timeout it makes its one interrupt attempt, collects partial messages/stats/diff/working-tree evidence and ends `TimedOut`/`Timeout`. A wait failure such as a 503 while the agent may still run also interrupts once and collects partial evidence before `OpenCodeFailed`. A lease loss during the wait is `Failed`/`LeaseLost`, not a timeout.
9. **Idle result.** 204 only proves idle. The latest idle message's `outcome`/`error` and `Session.Info.outcome` are both inspected; a failed or interrupted outcome, a missing idle message or an attached idle error is `OpenCodeFailed`. Summary, cost, tokens and a JSON usage payload are persisted from `GetStatsAsync`; message, stats and diff collection is best effort only on timeout/lease loss.
10. **Diff.** `DiffStatAsync` stages and reports the working-tree diff. When it is empty, `DiffStatAgainstBaseAsync` reports work the agent committed itself, using the real `origin/<default>` or local base resolved for this project. `RequireNonEmptyDiff` turns a still-empty result into `EmptyDiff` and keeps the checkout.
11. **Verify.** `Project.VerifyCommand` was required before the run; it runs through `ICommandRunner` in the worktree with `VerifyTimeoutSeconds`. Command, exit code, capped stdout/stderr and duration are persisted, and `verify.completed`/`verify.failed` is emitted. A non-zero or timed-out command is `VerifyFailed` with capped stderr as feedback.
12. **Lease-guarded success, retained worktree.** Leftover changes are committed with `CommitAllAsync`; if the worktree is already clean, `ResolveHeadAsync` records `HEAD` anyway. The executor then opens one database transaction: it updates the task `Running -> Review` only while `LeaseOwner`/`Attempts` match the claim and `LeaseUntil > now`, and updates the run `Running -> Succeeded` only while the run is still Running, clearing `FailureReason`. If either update matches zero rows the transaction rolls back, no Succeeded row exists, and the executor records `LeaseLost` (or returns the stored terminal outcome) after its one interrupt. The transaction runs through `Database.CreateExecutionStrategy()` so it stays retriable under production's `EnableRetryOnFailure`; the post-commit run read is outside the retried unit. On success it emits `worktree.retained` and leaves the checkout and branch in place. The executor never removes a worktree on success or failure; the worktree and commit are the review artifact until the human approve path prunes them after a successful merge. This removes the check-then-act cleanup race entirely.
13. **Evidence.** `IRunEventSink` persists UUIDv7 `RunEvent` rows with strictly increasing `TimeProvider` timestamps and JSON payloads: `run.started`, `worktree.created`/`worktree.reused`/`worktree.recreated`, `prompt.rendered`, `session.created`, `session.interrupt`, `prompt.sent`, `verify.completed`/`verify.failed`, `run.succeeded`, `worktree.retained`, `run.failed` and `run.timeout`. This is a **best-effort timeline**, not a transaction with the run row: event writes are awaited, but a failed event write is logged and never changes the run's real outcome. The `Run` row remains the primary durable evidence.
14. **Conditional terminal writes and failure bounds.** `Failed`, `TimedOut` and `Succeeded` are written with `ExecuteUpdate` conditioned on id plus the expected active status; zero rows means another writer already made the run terminal, so the executor reloads and returns that outcome. If the success CAS re-runs after its own transaction committed and the stored run is already `Succeeded`, the executor returns that stored success directly: no session interrupt, no `LeaseLost` rewrite and no `run.failed`. A failed row never gets `FailureReason = None` resurrected. Feedback is capped at 4 KB, verify streams at 64 KB and the stored diff stat at 4000 characters; worktree/session identifiers are capped before persistence. Unexpected exceptions become `Failed`/`Unexpected` with the worktree kept, and only a connection/store outage escapes the executor.

Known M2.10 limitations: `Role.Model` and `Role.AgentName` are validated before the run and cannot be changed mid-run; the executor does not run `SetupCommand`; OpenCode or worktree collection failures are retried only by the next task attempt, not inside the executor; and `RunEvents` is best effort rather than an outbox.

### 3.8 Run lifecycle (M2.11)

`RunLifecycle.ApplyAsync(RunOutcome, TaskClaim)` consumes the executor's value and owns every later task and agent decision. It is registered transient, uses `IDbContextFactory` and keeps no mutable state, and it never writes the run row or changes the queue schema. `AddAtriumSupervisor` registers it next to `RunExecutor`; the loop runs the pair in order for each claim.

- **Agent projection.** The live start state is the executor's: `Working`, `CurrentTask` = task title and `StateChangedAt = now`, written only while the run is `Running`. The lifecycle and lease recovery own the terminal projection. On a normal completion the lifecycle is the writer: success (Review, Done or auto-complete) sets `Idle`, a retry sets `Idle`, a block sets `Error`; all clear `CurrentTask` and stamp `StateChangedAt`. A configuration failure with no run never touches the agent, so it cannot publish a Working state. The queue schema enforces one active run per task, not per agent, so a terminal lifecycle update adds its run cost but leaves the live state alone while another run for the same agent is active; `UpdateAgentAsync` makes that decision in the same statement as the cost. Lease recovery writes the same terminal state for an orphaned task even when its latest run is already `Failed`/`TimedOut`/`Cancelled`/`Succeeded` and the lifecycle never applied it. The board and office read these persisted columns through `DashboardService`, so the active run is visible without a second state machine.

- **Success.** The executor already moved the task `Running -> Review` and cleared the lease. With the M3 default (`Supervisor:AutoCompleteReview=false`) the lifecycle leaves the task in `Review` and records a durable `review.pending` marker with the agent cost; the reviewer gate then runs and the task still waits for a human. The `AutoCompleteReview=true` emergency policy keeps the M2 behavior: a conditional `Review -> Done` update with the agent cost in one transaction, `task.transitioned` and `Completed`. The agent is set `Idle`, `CurrentTask = null`, `StateChangedAt = now`, `CostToday += Run.CostUsd` exactly once. When the gate is on, the agent update and marker are one execution-strategy transaction: a failed marker insert rolls the cost back and a committed marker always has its cost. The reviewer verdict never changes the task status.
- **Failure** (`Failed`, `TimedOut`, `Cancelled`, and a run-less `LeaseLost`/`LeaseExpired`). A configuration failure (`AgentMissing`, `ProjectMissing`, `PromptFailed`) always blocks with `HumanBlocked`, because retrying cannot fix missing configuration. Otherwise `claim.Attempt >= task.MaxAttempts` blocks with the mapped `TaskStopReason` (`VerifyFailed`, `Timeout`, `WorktreeFailed`, `OpenCodeFailed`, `EmptyDiff`, `SessionDirectory`, otherwise `MaxAttempts`; a cancelled run without a reason is `Cancelled`); a younger attempt is requeued to `Ready` at `now + RetryBackoffSeconds`. The queue's lease/attempt guard decides first: a stale claim is a logged no-op with no agent change. On a successful requeue/block the agent becomes `Idle` (retry) or `Error` (blocked), clears `CurrentTask`, records `StateChangedAt` and adds the persisted `Run.CostUsd`; `task.transitioned` carries from/to/actor/reason/stop reason/detail.
- **ActiveRunExists** is not a task failure: with no run row, the task is requeued with the backoff and no agent is touched. An exhausted attempt budget is left to lease recovery, so this path never blocks.
- **Idempotency.** The task CAS or the queue guard runs before any agent write: a second application sees `Done`/`Ready`/`Blocked` (or the committed `review.pending` marker) and returns `NoOp`, so cost is never double-added. The run's agent is found through the persisted `Run.AgentInstanceId`; a missing run or agent skips the agent update and keeps the task decision.
- **Execution strategy and the transactional marker.** Production `AddAtriumInfrastructure` enables `EnableRetryOnFailure(3, 2s, null)`, so a plain `BeginTransactionAsync` followed by an EF query throws `NpgsqlRetryingExecutionStrategy does not support user-initiated transactions`. Both lifecycle transactions (`Review -> Done` with the agent cost, and the review-pending advisory-lock/marker unit) and the executor's success CAS run through `Database.CreateExecutionStrategy().ExecuteAsync(...)`, which retries the whole conditional unit. The review-pending marker is built by `IRunEventSink.CreateEvent` and inserted through the same `AtriumDbContext` and transaction as the advisory lock and the agent cost: a failed marker insert rolls the cost back, and a committed marker always has its cost. The `task.transitioned` success event remains a best-effort post-commit event outside the strategy, so a retry after a committed-but-unacknowledged success cannot turn the success into a loss or duplicate the transition. Regression tests run the success paths against the fixture's retrying factory, which mirrors the production Npgsql options.
- **Evidence.** `IRunEventSink` receives `task.transitioned` or `review.pending` with the run id. The payload records from, to, actor `supervisor`, attempt, run id, cost and detail; the task row has no actor column, so the event is the actor evidence until M3 adds the transition table. `review.pending` is transactional with the agent cost; `task.transitioned` is best-effort like the executor's timeline, and the task row plus the run row are primary.
- Known M2.11 limits: the failure-path cost update follows the queue mutation on a separate context, so a crash between them loses that run's cost (the guard prevents a double add); the review-pending marker and the agent cost are atomic, so neither a marker without cost nor a cost without marker is possible, but the separate `task.transitioned` timeline event remains best-effort and can be missing if its post-commit write fails; `AutoCompleteReview` is an explicit emergency policy, not a reviewer. M3 adds the reviewer gate and the human decision as separate services; it does not add a task-transition table, so the `Approval` payload and the `task.transitioned` event remain the actor evidence.

### 3.11 Review gate and human decision (M3)

`ReviewGate` (Supervisor) runs one read-only reviewer session after a review-pending success. `ReviewService` (Web) owns the human approve/reject decision, the local merge and the worktree/branch prune. The task, run and agent rows are untouched by the reviewer.

- **Reviewer selection and read-only intent.** The role is `Supervisor:ReviewerRoleName` (default `Reviewer`), seeded with `edit:"deny"`/`shell:"deny"`. The prompt forbids writes and the gate snapshots `HEAD` and the dirty state before and after the session; a changed checkout is `ReviewerModifiedWorktree` and the verdict is discarded. A missing role, blank `AgentName`, invalid model, dirty worktree, commit mismatch or unavailable checkout is a typed error before any approval row.
- **Prompt and verdict.** `ReviewPromptRenderer` is deterministic and bounded (task text 8 KB, diff 4 KB, verify output 2 KB per stream, summary 2 KB) and carries the task, acceptance criteria, commit/branch/worktree, diff stat, verify evidence and one JSON schema. `ReviewVerdictParser` accepts a raw object or one fenced block, requires `verdict`/`summary`, validates each finding (`file`, positive `line`, `severity` in blocker/major/minor/nit, `message`), caps 100 findings and 64 KB input, and returns a typed failure. A malformed, oversized, timed-out or failed reviewer is an `error` verdict with `ApprovalStatus.Pending`; it is never an approval.
- **Durable evidence.** One `Approvals` row with `Kind="review"` and a `review/v1` payload stores the verdict, summary, findings, feedback, reviewer role/agent/model/session, commit/branch/worktree, diff stat, verify excerpt, error code/message, raw output on error, cost/tokens, and times. `review.completed` is emitted on the run and is best effort; the approval row is the durable marker. The existing `Approvals.PayloadJson` jsonb column is reused; there is no migration. A human decision is blocked while no review approval exists (API 409 `review_pending`, no UI controls); a typed reviewer error is durable and unlocks the human decision.
- **Human decision.** `ReviewService.DecideAsync(runId, decision, actor, feedback)` loads the run/task/project and the latest approvals. Existing identical decisions are idempotent; a different decision, a pending reviewer verdict, a non-Review task, a non-Succeeded run, a missing merge artifact or a run that is no longer the newest attempt is a typed conflict. Approve merges the approved run commit into `Project.DefaultBranch` with `IWorktreeService.MergeIntoDefaultBranchAsync`, then conditionally moves `Review -> Done` and inserts the `review.decision` approval in one execution-strategy transaction. Reject conditionally moves `Review -> Ready` at `now + RetryBackoffSeconds` (or `Blocked` at the attempt budget) and inserts the rejection row; it signals `SupervisorSignal` and `SupervisorEvents` after commit. The task row has no actor column, so the `review.decision/v1` payload carries the human actor and time and `task.transitioned` mirrors it.
- **Merge policy.** The merge runs in the project's main checkout with `--no-ff` and merges the verified commit SHA, not the mutable branch name; it refuses `main`/`master` (`ProtectedBranch`), a checkout on another branch (`WrongBranch`), a dirty checkout (`DirtyRepository`), a missing branch (`BranchNotFound`) and a tip that no longer equals the approved commit (`StaleCommit`). The merge command is non-cancellable with its own bounded timeout. A conflict, timeout or cancellation runs a non-cancellable `git merge --abort`, then resets/cleans only when the killed merge left a staged tree and `MERGE_HEAD` is absent; the checkout was verified clean before the merge, so this cannot discard human work. There is no force push and no remote merge; this is a local merge, documented as a residual risk. Only a successful merge authorizes pruning.
- **Prune.** After the task is `Done`, the service removes the worktree (`RemoveAsync`, refuses dirty) and deletes the merged branch (`DeleteBranchAsync`, `git branch -d`). A worktree that is already gone counts as pruned. A prune failure is recorded in the decision payload (`worktreePruned=false`, `branchDeleted=false`, `pruneError`) and emitted as `review.prune_failed`; the task stays `Done` because the merge is the truth. A repeated approve or the panel's Retry prune action retries only the prune, uses `CancellationToken.None`, never merges again, and emits `review.pruned` when it completes.
- **Rejection feedback.** Human feedback is capped at 4 KB. It is required after a reviewer approve or error; only a reviewer reject may fall back to the reviewer feedback/summary for the transition detail, and that fallback is stored and labelled as reviewer evidence, never as `Human feedback`. `RunExecutor.LoadPreviousReviewFeedbackAsync` reads the latest rejected `review.decision` payload for the task and formats the reviewer verdict/summary/findings, reviewer feedback and human feedback as separate lines in the previous-attempt block; no new run or task column is needed.
- **Loop behaviour and recovery.** A `Review` task is not an empty queue. `SupervisorLoop` first looks for a succeeded latest run with no review approval and runs the idempotent gate again (a crash during the reviewer session is recovered), then returns `LoopOutcome.WaitingForReview` (`NoWork` + detail) and leaves the project loop `Running` while any task waits for a human decision. A rejection's signal wakes the worker, which can claim the retried `Ready` task; the deadline, budget and repeated-failure gates still apply.
- **HTTP and UI.** `GET /api/runs/{runId}/review` and `POST /api/runs/{runId}/review/decision` return the persisted view, 404 for an unknown run and 409 for a pending reviewer, invalid/stale/conflicting/merge-failed decision; there is no auth in M3 (local/LAN only). `RunQueryService` and `DashboardService` project the latest review and decision approvals into `RunDetail`, the run history, `TaskCard.LatestRun` and the office sidebar. `ReviewPanel` renders the verdict, findings, reviewer verify/diff evidence, the human decision, merge/prune evidence, and the approve/reject/Retry prune controls; it re-reads after every action, clears its draft state when the selected run changes and never invents a success. The board card and run history show the same persisted verdict/decision badges.
- **Known M3 limits.** Local merge, no PR/CI gate; no `main`/`master` merge; a merge that commits before its decision row is written can leave merged code with the task still in `Review` (a retry observes `AlreadyMerged` and completes the decision); a crash after the merge/transition but before the prune leaves the worktree for a retried approve/Retry prune; reviewer session cost is in the approval payload but not in the project budget (the gate sums terminal runs); reviewer permissions depend on the OpenCode role configuration and the post-session worktree check is the fallback, not an OS sandbox. The preview maps every role to `build`, so the reviewer may attempt edits; the worktree check fails the review and the human decides.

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
- The office layout is `flex-col` below `lg` and `lg:flex-row` above it. The canvas panel keeps at least 52 vh when stacked; the sidebar panel is 48 vh stacked, 360 px at `lg` and 400 px at `xl`, so the real panel is never hidden or narrower than the board's detail panel. The panel uses the same `rounded-2xl` card language and type scale as the board (`docs/UI_POLISH.md`).
- The state payload is only the project name, selected agent id, `liveState`, `snapshotAt` and each agent's id/name/role/state/task/deskIndex/color/initials. There is no demo fallback and no invented activity. The canvas draws the snapshot; the HTML sidebar and toolbar render the same values.
- `OfficeSidebar` is a rounded-2xl panel containing the read-state badge, counts, agents, project, the real latest-task/run Activity section (status, attempt, verify badge, branch, short commit, failure reason, link to `/runs/{id}`), OpenCode/supervisor cards and the real `LoopPanel`. The read badge takes `live`/`paused`/`unknown`, so a paused board never shows a live office. Activity is derived only from `TaskCard.LatestRun`, not a generated feed.
- `web/src/office-pixel.ts` is bundled by esbuild to `wwwroot/js/office-pixel.js`. The scene is original procedural pixel art on a 1600x900, 4 px grid: light gray tiled floor, dark slate wall, three labelled rooms, two desk pods with eight interactive desks, two pod rugs, a few plants and state-driven characters. It uses `antialias: false`, integer camera placement, and no copied assets. Decorative clutter (vending machine, bookshelf, empty-desk row) was removed in the polish pass.
- `Components/Layout/AppNavigation.razor` owns Board / Office / Runs on every page. Home passes in-place callbacks; the runs header renders links to `/`, `/office` and `/runs` with `aria-current="page"` on the active item. The runs header still carries the read-only / review-gate badge.
- `/office-preview` renders the same component with the same `IDashboardService` policy (first-failure screen, empty state, last-good paused snapshot). The old `OfficeView`/`office.js` implementation and its tests were removed so there is one office path.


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

## 5. Failure modes

| Failure | Behaviour |
|---|---|
| PostgreSQL down | App starts; the board shows the last good snapshot as `Paused` with the read error, or the read-failed screen when the first read fails. No demo data is substituted. |
| OpenCode down | Dashboard shows offline; supervisor refuses to claim work |
| SSE disconnect | Reconnect with backoff; resync sessions from the API; no duplicate runs |
| Session timeout | Run marked `TimedOut`; task returns to `Ready` or `Blocked` |
| Background child outlives the shell | Contained by M2.7b. The shell runs in a Unix session/process group (`setsid`) or a Windows Job Object; timeout, caller cancellation and (by default) normal completion kill the group/job. Windows assigns the job just after `CreateProcess`, so a descendant created in that tiny window is outside the guarantee; Unix falls back to a live-tree kill when `setsid` is unavailable; a Unix child that calls `setsid()` itself escapes. |
| Permission denied | Run waits; approval card is surfaced; no silent retry |
| Reviewer rejects | Task returns to `Ready` with feedback; the next prompt carries it; a third failure at the attempt limit blocks the task |
| Reviewer malformed or unavailable | Typed `review` error with `ApprovalStatus.Pending`; no approval; the human still decides |
| Merge conflict | Typed `MergeConflict`, merge aborted, task stays in Review, worktree/branch kept, checkout clean |
| Merge timeout/cancellation | Non-cancellable abort/reset/clean; typed `Timeout`/`MergeFailed`, no `MERGE_HEAD`, checkout clean, task stays in Review |
| Prune failure | Task is Done after the successful merge; the decision payload and `review.prune_failed` show the error; a repeated approve retries the prune |
| Reviewer edits the worktree | The post-session HEAD/dirty check fails the review; the verdict is discarded and the task stays in Review |
| Budget exhausted | Supervisor stops; reason persisted; UI shows the stop reason |
| Agent edits outside the worktree | Permission policy and sandbox deny it; incident logged |

## 6. Security boundaries

- The app controls shell-capable agents. Treat it as an admin surface.
- No public exposure without authentication. First deployment is local/LAN behind a reverse proxy with auth.
- OpenCode may require HTTP Basic auth. `OpenCode__Username` and `OpenCode__Password` configure all three HTTP clients (health, event stream, run API); an empty password sends no `Authorization` header. The password comes from the environment or a secret store, never from committed `appsettings`. `OpenCodeOptions.ToString()` masks it.
- The preview deployment under `deploy/preview/` is deliberately unauthenticated and LAN/VPN-only. It is temporary: the M5 auth boundary must exist before the route is exposed publicly. It is not production-ready.
- The loop control API (`/api/loop/...`) and the review API (`/api/runs/{runId}/review...`) are unauthenticated local/LAN control surfaces in M3. They must not be exposed publicly before the M5 auth boundary.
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
(`agent-atrium.ibolya.cz`, `websecure`, `cloudflare`, port 8080) is LAN/VPN-only and has no
application auth. The real deployment is a Komodo stack; the compose file is a template and a
rollback reference. See `deploy/preview/README.md` and `deploy/preview/komodo.md`.

## 8. What is intentionally missing

- Authentication and multi-user roles.
- A separate worker process.
- Per-task budget caps, budget alerts and the Settings UI; the project and daily hard stops are enforced by M2.12b.
- Replay of a finished run and a remote PR/CI merge gate; M3's review decision uses a local merge.
- The live OpenCode event pump and permission approvals.
- A container or cgroup per run; command containment today is a Unix process group and a Windows job object, not an OS sandbox.
- 3D, office editor, furniture catalog and pets.
