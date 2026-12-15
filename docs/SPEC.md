# AgentAtrium — product specification

Status: draft, walking skeleton implemented.

## 1. Problem

A single coding agent is easy to watch. A team of them is not. The human loses track of which agent is working on what, which task is blocked, which run is burning budget, and which result was actually verified. The handoff between tasks is manual: read the output, decide the next step, prompt the next agent.

AgentAtrium makes the handoff a first-class, deterministic process.

## 2. Vision

A self-hosted control room where:

- every agent has a role, a project and a desk;
- every task is visible on a board;
- every run is an OpenCode session with an event log;
- the supervisor drains the queue without a human typing "continue";
- the office view is a live, honest projection of the same state.

The product is not a new agent runtime. OpenCode owns sessions, tools, permissions, models and context. AgentAtrium owns the team, the queue, the loop, the verification and the view.

## 3. Non-goals

- Replacing OpenCode's agent loop, tool execution or provider configuration.
- A general-purpose workflow builder.
- A chat product. Chat exists as a detail view, not the primary interface.
- A public multi-tenant SaaS in the first version.
- 3D, office editor, furniture catalog or pets in the first version. Those are later polish.

## 4. Core concepts

| Concept | Meaning |
|---|---|
| **Project** | A repository, a default branch, a worktree root, a verify command and a budget. |
| **Team** | A project-scoped group of agents, tasks and roles. Every project has one default team. See `docs/TEAMS.md`. |
| **Role** | A reusable agent definition: prompt, model, permissions, allowed subagents. Shared globally (`TeamId` null) or scoped to one team. |
| **Agent instance** | A role assigned to a project and one team. This is the thing with a desk, a name and a state. |
| **Task** | A unit of work with acceptance criteria, a role, a team, a priority and a lifecycle. |
| **Run** | One attempt at a task by one agent instance. Maps to an OpenCode session. |
| **Run event** | A normalized event from OpenCode: tool call, message, reasoning summary, usage, permission. |
| **Approval** | A persisted decision that gates a run: a human decision, a reviewer verdict or an automatic review retry. |
| **Account** | A first-party human login with a global role (`Admin` or `User`), display name, email, password hash, security stamp and lockout/deactivation state. |
| **Project membership** | The unique `(Project, Account)` row that shares a project with a `User` and separately grants `CanReview`; administrators bypass membership. |

An agent instance is always `role × team × project`. Two programmers on two projects are two instances, two desks and two independent state machines; two programmers in two teams of one project are also two instances. A task likewise belongs to exactly one team, and a team belongs to exactly one project.

## 5. Roles

Initial role templates:

| Role | May edit | May run shell | May delegate | Purpose |
|---|---|---|---|---|
| Orchestrator | no | no | yes | Decompose a goal, write tasks, assign roles, report. |
| Programmer | yes | ask | no | Implement one task in a worktree, run tests, report. |
| Designer | yes | no | no | Produce interaction specs, layouts and visual direction. |
| Reviewer | no | no | no | Read the diff, check acceptance criteria, approve or reject. |
| QA | yes | yes | no | Write and run tests, reproduce failures, report evidence. |

Roles are stored as data, not hard-coded. The seed is a starting point, not a limit. The seeded
roles are shared across every project; projects may additionally create team-scoped roles inside
a team. Team scoping, the reviewer resolution and the role rules are specified in
[`TEAMS.md`](TEAMS.md).

## 6. Task lifecycle

```
Backlog -> Ready -> Running -> Review -> Done
              ^        |         |
              |        v         v
              +------ Blocked <-+
              |
           Cancelled
```

| From | Allowed next |
|---|---|
| Backlog | Ready, Cancelled |
| Ready | Running, Backlog, Cancelled |
| Running | Review, Ready (retry), Blocked, Cancelled |
| Review | Done, Ready (changes), Blocked, Cancelled |
| Blocked | Ready, Cancelled |
| Done | — |
| Cancelled | — |

Rules:

- A run cannot move a task directly to `Done`: the executor's only transition is `Running -> Review`.
- A successful run stays in `Review`. The supervisor starts a read-only reviewer session in the retained worktree and stores its structured verdict as evidence on an `Approval` row (`Kind="review"`).
- A reviewer reject or reviewer output error is **feedback-aware**: the supervisor hashes the verdict, typed error, reviewer summary/feedback and the blocker/major findings into a deterministic SHA-256 signature. A new signature returns the task to `Ready` with the reviewer evidence and a backoff; the same signature beyond `Supervisor:ReviewFeedbackSameSignatureLimit` (default 1), too many distinct signatures, or two or more blocker findings on distinct files splits the task through one Ready Orchestrator remediation goal and blocks the original with `TaskStopReason.ReviewFeedbackSplit`. A split that cannot be created safely blocks with `TaskStopReason.ReviewFeedbackStalled`. A reviewer infrastructure error keeps the completed run in `Review` and retries the reviewer on the separate infrastructure budget. A reviewer **configuration or run-evidence** failure (`ReviewerRoleMissing`, `ReviewerRoleInvalid`, `ReviewerModelInvalid`, `WorktreeMissing`, `BranchMissing`, `CommitMissing`) is not retried: the completed run is kept and the task is blocked with `TaskStopReason.ReviewerConfigFailed` and the reviewer error code in `StopDetail`, so a human can fix the configuration without spending another builder attempt. An unreadable stored `review` approval payload is the same terminal attention state: the task is blocked with `MalformedApprovalPayload` in `StopDetail` instead of retrying the same corrupt row forever.
- A stalled reviewer loop is split deterministically: the original task is stopped (never left claimable), one Orchestrator remediation goal carries the original title/description/acceptance criteria, latest run/commit/branch/worktree, reviewer findings/feedback and signature, and the existing delegation lifecycle creates its `Ready` child tasks. Split depth is bounded by `Supervisor:ReviewFeedbackMaxSplitDepth` (default 1) and a split goal that stalls again or returns an invalid plan blocks with `ReviewFeedbackStalled` instead of creating another goal. The original branch, worktree and review evidence are kept in every case.
- A reviewer approve is the only human-facing review. In `Human` mode the task waits for a human approve/reject; in `Autonomous` mode the supervisor merges the run branch, moves `Review -> Done`, and prunes the worktree/branch. A merge/verify failure is returned to the builder with repair guidance while the deterministic auto-repair limits allow; only an exhausted or non-repairable failure reaches a human. A human reject is available only for reviewer-approved work and requires feedback.
- A retry returns the task to `Ready` and records the attempt and feedback. The next prompt carries the previous review feedback, including a typed reviewer error.
- Visual changes carry a screenshot gallery with builder captions. The builder writes to the ignored `.agentatrium/evidence` folder; the review gate copies it to the project's durable `.atrium/evidence/<run>` store and the run page shows the gallery.
- The normal agent budget is `AgentAttempts`; `Attempts` is only the monotonic claim sequence
  (and the run attempt number). `AgentAttempts >= MaxAttempts` forces `Blocked` with
  `TaskStopReason.MaxAttempts` and requires a human. A task may never remain Ready or in a stale
  Running state with an exhausted agent budget: the claim predicate would skip it, the board would
  look idle, and there would be no Retry. A supervisor watchdog blocks such rows independently of
  the loop status; Retry explicitly grants a fresh agent budget and requeues the task. Infrastructure
  retries use their own budget and never spend `AgentAttempts`.
- Every transition is persisted with a timestamp and an actor (supervisor, human, runner). The task row has no actor column; the durable `Approval` payload and the `task.transitioned` event carry the actor.
- A task in `Review` is not an empty queue. The supervisor keeps the loop `Running` while any task waits for review, so a rejection can wake the retry instead of leaving the project stopped.

### Orchestration and delegation

A task assigned to the project's **Orchestrator** role is a goal, not a code change. The supervisor
runs the orchestrator in a read-only planning worktree with a dedicated prompt; the agent reads the
goal and returns one fenced JSON plan:

```json
{"summary":"...","tasks":[{"role":"Programmer","title":"...","description":"...","acceptanceCriteria":"...","priority":2,"maxAttempts":3}]}
```

Aria decides the smallest useful shape every time. **One task is the default:** the lifecycle
reassigns the goal itself to that specialist, clears the lease, returns it to `Ready` and keeps the
same worktree/branch; no child task and no extra goal row are created. **Two to eight tasks** are
only for genuinely separable work; they are inserted as `Ready` children with
`ParentTaskId = goal`, and the goal keeps its persisted reconciled status: `Backlog` while any child is open and `Done` once all children finish. A `Reviewer` task
is never assignable: the read-only reviewer runs automatically for every task. A QA task is
optional; Aria adds one when behaviour, UI or new tests need independent verification, while
docs/config/copy-only changes rely on the deterministic verify command and the automatic reviewer.

The plan is validated (1-8 tasks, a role with an agent in the project, required fields, priority
1-5, max attempts 1-10, no duplicate titles, no Reviewer role). The lifecycle then completes the
planning run and either reassigns the goal (one task) or completes it and inserts children (2-8
tasks), adds the orchestrator run cost once, and emits `task.reassigned` or `task.delegated`. The
board renders the persisted reconciled goal status: an open multi-task goal is `Backlog` on the
**Queued** tab until every non-cancelled child is Done/Cancelled; only then does it move to
**Done**. A blocked top-level goal lands on **Failed** (see `docs/BOARD_TABS.md`). Each child is a normal task: its own
worktree, run, reviewer verdict, human/autonomous decision and merge. An invalid plan fails the
orchestrator run with a typed error and never creates a task. The orchestrator cannot create a task
for itself; the goal's planning worktree is retained for inspection and is not merged.

## 7. Run lifecycle

```
Starting -> Running -> Succeeded
                |  \-> Failed
                |  \-> TimedOut
                |  \-> Cancelled
                \-> WaitingForApproval -> Running
```

A run is terminal when it is `Succeeded` or `Cancelled`. `Failed` and `TimedOut` may be retried with a new run.

## 8. Supervisor loop

> This section is the product summary. The authoritative, code-derived state machines, pipeline
> artifacts, stop-gate precedence, budget rules and safety gates are in
> [`SUPERVISOR_LOOP.md`](SUPERVISOR_LOOP.md); where this short summary and the implementation
> differ, that document wins.

The supervisor is a deterministic `BackgroundService`. It does not ask a model to keep going.

`SupervisorWorker` runs a bounded pool of pipelines. Each wake reads the persisted roster and opens one `SupervisorLoop.ExecuteOnceAsync` call per agent, allocating every freed builder slot with the deterministic `SupervisorFairShare` policy: each eligible running project gets a guaranteed share before any project takes a spare slot, the spare slots rotate, and a project that is alone may use the whole pool. There is no global concurrency setting: N agents of a role permit N concurrent tasks of that role, each agent holds at most one active run, and the claim prefers an idle same-role agent. Each `ExecuteOnceAsync` is still the single-claim unit: one claim through `IWorkSource`/`ITaskQueue` and one executor → lifecycle → reviewer pipeline. `SupervisorRunCoordinator` serialises only the claim decision, registers the claimed task in flight before releasing the gate, and lets all pipelines execute concurrently. That is what makes a QueueEmpty stop safe: it is never written while one of the worker's pipelines is in flight, and a Pause/Stop lets the in-flight runs finish instead of cancelling them. The claim itself still guarantees one active run per task, a distinct worktree per task and the normal lease heartbeat.

```
on startup: recover_expired_leases()          # before the first claim
every RecoveryIntervalSeconds: recover_expired_leases()  # even while Paused/Stopped

while not stopped:
  if now >= deadline: stop Deadline
  if project or daily budget exhausted: stop BudgetExhausted
  if last MaxConsecutiveFailures terminal runs since StartedAt all failed: stop RepeatedFailure

  task = claim_ready_task()                 # FOR UPDATE SKIP LOCKED
  if task is null:
    if a run is active or a ready task waits for retry backoff:
      wait for a run event or a short poll
      continue
    if no claimable ready task exists: stop QueueEmpty

  worktree = create_worktree(project, task)
  session = create_opencode_session(agent, worktree)
  run = start_run(task, agent, session)
  prompt(session, render_task_prompt(task))

  wait_for_idle(session) with timeout
  collect_result(run)                       # summary, diff, usage, todos
  verify = run_verify_command(project, worktree)
  commit = commit_remaining_work(worktree)
  mark_review(task)                         # Running -> Review, run Succeeded
  review = run_reviewer(task, worktree)     # read-only reviewer session + typed verdict
  record_review_evidence(review)            # Approval Kind="review", review.completed
  # Review policy:
  #   reject/error -> Ready with reviewer evidence, or Blocked at the attempt budget
  #   approve + Human -> Review waits for a human decision
  #   approve + Autonomous -> merge branch -> Done -> prune
```

### Stop conditions

- The project has no claimable Ready task at all, no run is active, and none of the worker's own pipelines is in flight.
- The project budget or the optional daily budget is exhausted.
- The loop deadline is reached.
- The last `MaxConsecutiveFailures` terminal runs that started since the current Start are all failures.
- A human presses Pause or Stop.
- A required approval is rejected.

A human Pause/Stop is not a cancellation of the bounded pool: the worker stops starting new pipelines, and every pipeline already in flight finishes its claim, executor, lifecycle and reviewer before the loop row is observed again. This avoids dropping a lease or duplicating a claim.

Capacity is the persisted roster, not a setting. The worker re-reads the agent count at the start of every pool pass and before every refill, and re-reads it on a short interval while the pool is busy, so a hire applies inside the running pass without a restart. Within that width the worker splits the builder slots fairly across the running projects: every eligible project gets a guaranteed share before any project receives a spare slot, spare slots rotate on each completion, and a paused/stopped project releases its share without cancelling its in-flight run. A project still finishing runs above its current share (it filled the pool before another project became ready) starts nothing new; the next freed slot goes to the waiting project and the status marks the over-share row. The claim reserves one idle agent of the task's role (`TaskItems.ClaimedAgentId`), prefers desk order, never reuses a busy agent while an idle same-role agent exists, and leaves the task Ready when every agent of the role is busy. The board shows the rendered project's live `active runs / roster capacity` count and a read-only per-role `busy/agents` breakdown; the process-wide pool can be wider when several projects are live. There is no concurrency input or settings endpoint. A Ready task whose role has no agent cannot be claimed: it is excluded from the ready count and the loop reports `waiting for role`, naming the role to hire, instead of stopping as an empty queue.

A ready task held back by a retry backoff is **not** an empty queue. The loop asks the queue for the earliest `AvailableAt` across claimable Ready rows (status Ready and `AgentAttempts < MaxAttempts`, with finished dependencies and no earlier same-scope task in `Ready`/`Running`/`Review` — the same predicate as the claim), returns `NoWork` while it is in the future and keeps polling; the next claim after the backoff runs the retry instead of stopping the project. A Ready row that is already due but was not claimed (another worker or a race) is also a wait, not a stop. The attempt watchdog first blocks every Ready row at or above its agent budget with `TaskStopReason.MaxAttempts`, so legacy or hand-repaired data becomes a visible Needs Attention row instead of being silently skipped. A Ready row that is waiting on an unfinished dependency or on an earlier task in its work scope is likewise not claimable and is not counted as queued work: it cannot make the loop spin, and when no other task is claimable the normal `QueueEmpty` stop applies.

A system **QueueEmpty** stop is not permanent. On every tick the supervisor checks for a stopped loop with no human stop and at least one claimable Ready task or a Review task; it restarts that loop as `Running` with the supervisor actor. A human Stop, a budget stop, a deadline stop and a repeated-failure stop are never overridden. This is what makes a project loop effectively continuous: a new task, a retry that becomes due, or a review that needs the gate starts the loop without a human pressing Start. The board keeps the Start button for a loop a human stopped deliberately.

**Working hours.** A project can define local working windows in its settings (multiple intervals per day, a Mon-Sun mask, an IANA time zone, default `Europe/Prague`). Inside a window the scheduler starts a `QueueEmpty` loop that has progressable work or resumes a loop it paused; outside every window it pauses a Running loop with `PausedBySchedule`. The pause stops new claims and lets in-flight runs and reviews finish (finish in progress); this phase has no run-cancellation or hard-stop switch, and `FinishInProgress = false` is rejected as unsupported. The scheduler is a deterministic database poll, not a model call, and it never overrides a human Pause/Stop, a deployment drain, a budget, deadline, repeated-failure or no-progress stop. A human Start/Resume or Run now outside the windows opens a bounded `SupervisorSchedule:ManualOverrideMinutes` override (default 60) so the loop is not immediately paused again; disabling the schedule releases only its own pause. See [`SUPERVISOR_LOOP.md`](SUPERVISOR_LOOP.md) §4.3.1.

Agent availability is reconciled independently of the loop. On worker startup (before the first claim) and on every tick, `AgentStateReconciler` resets an agent that is `Error` but has no active run (`Starting`, `Running` or `WaitingForApproval`) to `Idle`, clears `CurrentTask` and stamps `StateChangedAt`. A blocked task keeps its `TaskStopReason` and `StopDetail`; the agent is free to take the next task. An agent that still owns an active run is never touched, and a reconciliation failure is logged without stopping the worker.

The queue-empty decision is a snapshot, not a reservation. With more than one supervisor, another worker can claim or requeue the last Ready row between the `GetNextReadyAtAsync` read and `TryStopAsync`; the stop is still written and the Ready task waits for the next Start. Queue invariants are not violated, and the intended deployment is one worker per project. The deadline check is likewise per tick. The budget claim is not: a builder claim first takes a durable `BudgetReservations` row under a per-project advisory lock, and the gate counts terminal spend plus every live reservation, so concurrent claims cannot all pass the same terminal-spend snapshot.

A task in `Review` is also not an empty queue. When nothing is claimable, no run is active and no retry backoff is pending, the loop advances a missing reviewer verdict, a reviewer reject/error, or an approved run in `Autonomous` mode. What remains is reviewer-approved work waiting for a human in `Human` mode; the loop returns `NoWork` with a "waiting for a human review decision" detail and stays `Running`. An automatic retry or a human decision signals the worker. The loop stops `QueueEmpty` only when there is no claimable Ready task, no active run, no retry backoff and no Review task left to advance or wait on.

Lease recovery is part of the supervisor, not a manual repair. On worker startup, before the first claim, and then every `Supervisor:RecoveryIntervalSeconds` (default 60), the worker calls `ITaskQueue.RecoverExpiredAsync` for every project. The recovery timer is independent of `ProjectLoops`: it runs while a loop is Running, Paused or Stopped, because an expired lease left by a crashed worker must not keep a task Running forever just because a human stopped the loop. It never claims work. A failed attempt is logged, reported in `SupervisorState` as the latest recovery error and retried on the next interval; it does not stop the worker or the host. Recovery itself is the queue transaction in section 10: the orphan run becomes `Failed`/`LeaseExpired` with a `run.failed` event, its pending approvals expire, the task returns to `Ready` after the 30-second recovery backoff (or is blocked at the attempt limit), and the recovered run's agent becomes `Idle` with `CurrentTask = null` and `StateChangedAt = now`; the blocked task keeps its stop reason. The latest-run agent is reset even when that run was already terminal before recovery (the crash landed before the lifecycle applied it), and an agent that still has another active run is left alone. A live lease and a Running row without a lease are untouched. The recovered task is claimable on the next tick after its backoff, as a new attempt with no duplicate run. Recovery does not add the recovered run's cost to `AgentInstance.CostToday`; the run row keeps the cost and the project budget counts it, but the display cache is not updated on this crash path.

The gates run in a fixed order: deadline, budget, repeated failure. The first one that fires is persisted in `ProjectLoops.StopReason` (`LoopStopReason.Deadline`, `BudgetExhausted` or `RepeatedFailure`) with a human-readable `StopDetail`, the supervisor actor and the tick time, in one conditional update that never overwrites a human's pause or stop. A stop detail includes the deadline or the exhausted limit and spend.

Budget spend is the persisted cost of terminal runs (`Succeeded`, `Failed`, `TimedOut`, `Cancelled`) joined through the task's project, plus the live budget reservations of in-flight builder runs. The project gate compares that total with `Project.BudgetUsd`; the daily gate compares the terminal-run cost plus the reservations started in the current UTC day with `Project.DailyBudgetUsd` when it is set. Both use decimal arithmetic and stop at equality, not only above it. Zero is a valid hard "no spend" budget; a negative project or daily limit is invalid and is treated as an exhausted budget stop with an explicit "invalid (negative)" detail, because no work can safely start under it. `AgentInstance.CostToday` is a display cache and is not the source of truth. A task can also carry an optional `TaskItem.BudgetUsd`: before the executor starts a claimed task that cap is evaluated against the task's terminal-run spend and blocks it with `TaskStopReason.BudgetExhausted`; a builder reservation is not counted against the task cap because a task has at most one active run. While a run is active the executor polls OpenCode stats on the heartbeat cadence, raises its own reservation to the observed cost, adds the live cost and every other outstanding reservation to the project and daily totals, and on exhaustion interrupts the session once, keeps the partial cost, fails the run with `RunFailureReason.BudgetExhausted`, blocks the task with `TaskStopReason.BudgetExhausted` and persists the loop's `BudgetExhausted` stop. A budget stop is never retried.

A **budget reservation** is the durable fence against the concurrency window. Before the work source is asked for a claim, the loop takes a row keyed by project and later by the exact `(TaskId, Attempt)` claim under a per-project advisory lock, with `AmountUsd` = `Supervisor:BudgetReservationUsd` (default `$1.00`) capped by the remaining project and daily headroom. If the terminal spend plus live reservations leaves no positive headroom, the loop reports `NoWork` with a "waiting for budget" detail and writes no stop: the reservations are temporary. A durable `BudgetExhausted` stop is still written only when terminal spend itself reaches the limit. The lifecycle releases the reservation for every terminal outcome (success, failure, timeout, cancellation) and for a run-less budget block; lease recovery deletes it when it fails a crashed run. An unbound reservation expires after two minutes. Reviewer spend is added on the run's `ReviewCostUsd` as before and only builders reserve.

The repeated-failure gate orders terminal runs by `EndedAt ?? StartedAt` descending, then id, and considers at most `MaxConsecutiveFailures`. It only considers runs that started at or after `ProjectLoop.StartedAt`, the marker written by every human Start. A `RepeatedFailure` stop followed by Start therefore begins a fresh streak; the old failures remain durable history but cannot re-trigger the stop before the loop claims again. A `Succeeded` run resets the streak, non-terminal runs are skipped, and fewer terminal runs than the maximum are not yet a stop (unless the maximum is 1). A null start marker (legacy or hand-seeded row) falls back to the whole terminal history. A non-positive maximum from direct construction disables the gate; host options validation rejects it.

A task that leaves the queue for a reason other than success is persisted in `TaskItems.StopReason` (`TaskStopReason`) and `StopDetail`, so a retry prompt and the board can explain why.

Human loop transitions are durable and conditional: Start is allowed only from Stopped, Pause only from Running, Resume only from Paused, and Stop from Running or Paused. Start sets the deadline from `Supervisor:MaxLoopHours`; Pause keeps it; Resume shifts it forward by the paused duration so time spent paused does not consume the loop's wall-clock budget. Every transition records the actor and time, and a concurrent transition is reported as a conflict rather than overwritten.

### Review gate (M3)

After a verified, committed run, `RunLifecycle` leaves the task in `Review` and records the durable `review.pending` marker with the run's agent cost. `Supervisor:AutoCompleteReview` defaults to `false`; setting it to `true` is an explicit emergency/legacy auto-complete mode for gated tests, not the product path.

The supervisor then runs one reviewer pass in the run's retained worktree:

- **Role.** The reviewer role is the project role named `Supervisor:ReviewerRoleName` (default `Reviewer`). The seed ships it with `edit:"deny"` and `shell:"deny"`. A missing role, a blank `AgentName` or an invalid model is a typed review error; no session is started, no approval is fabricated.
- **Read-only intent.** The prompt forbids editing, committing, merging, rebasing, tagging, pushing and running write commands. The gate also records `HEAD` and the dirty state before the session and checks both after it. A changed worktree or `HEAD` is a typed `ReviewerModifiedWorktree` error and the verdict is discarded.
- **Evidence.** The reviewer sees the task, acceptance criteria, attempt, commit, branch, worktree, diff stat, agent summary, verify command/exit/duration/stdout/stderr excerpts, the optional screenshot evidence path and the structured-verdict schema. The prompt is deterministic and bounded: task text 8 KB, diff 4 KB, verify output 2 KB per stream, run summary 2 KB.
- **Verdict.** The model must return one JSON object: `verdict` (`approve`/`reject`), `summary`, `findings[{file,line,severity,message}]` and `feedback`. `severity` is `blocker`, `major`, `minor` or `nit`. The parser accepts one fenced block or the first object, caps 100 findings, and rejects missing/invalid fields. A malformed answer, an OpenCode failure, a timeout or an oversized answer is stored as a typed `error` verdict with `ApprovalStatus.Pending`; it is never converted to an approval.
- **Storage.** The verdict is one `Approvals` row with `Kind="review"` and a JSON payload (`schema:"review/v1"`) carrying the verdict, summary, findings, feedback, reviewer role/agent/model/session, commit/branch/worktree, diff stat, verify evidence, error code/message and cost. `review.completed` is emitted on the run and is best effort; the approval row is the durable marker. The payload has no schema migration; the existing `Approvals.PayloadJson` jsonb column is the store.
- **Visual evidence.** The builder is asked to write screenshots and a `manifest.json` with titles and captions under the ignored `.agentatrium/evidence` folder. The review gate copies valid PNG/JPEG/WebP files (max 20, 5 MB each, 25 MB total) into the project's `.atrium/evidence/<run>` store before the reviewer starts. The run page renders a gallery with the captions; the read-only evidence API streams the images. Missing evidence for a visible UI change is a reviewer finding.
- **Policy.** The reviewer verdict is evidence. `Project.ReviewMode` decides the approved path:
  - `Human` (default): a reviewer-approved run stays in `Review` for a human.
  - `Autonomous`: a reviewer-approved run is merged, moved to `Done` and pruned by the supervisor.
  A reviewer reject or reviewer output error is **never** a human decision in either mode: it returns the task to `Ready` with the reviewer evidence and a backoff while the feedback signature is new, or goes to the deterministic split/block path when it stalls. A reviewer configuration or run-evidence failure blocks immediately with `TaskStopReason.ReviewerConfigFailed` because a builder retry cannot repair the cause.
- **Human decision.** A human can approve, reject or request changes only a reviewer-approved, latest, succeeded run in `Review`. A human reject or request changes requires explicit feedback (max 4 KB). The decision is one `Approvals` row with `Kind="review.decision"`, `Status=Approved|Rejected`, actor `human` and a `review.decision/v1` payload whose `Decision` is `Approve`, `Reject` or `RequestChanges`, and which snapshots the reviewer verdict, feedback and findings plus the merge/prune outcome. A second identical decision is idempotent; a different decision is a conflict.
- **Approve.** The verified commit is merged into `Project.DefaultBranch` in the project's main checkout with `--no-ff`; the merge uses the approved commit SHA, not the mutable branch name, so a commit pushed after the tip check cannot slip in. The merge refuses `main`/`master`, a checkout on another branch, a dirty checkout, a missing branch and a branch tip that no longer equals the approved commit. It runs under a non-cancellable token with its own bounded timeout and under a process-wide merge gate, so only one review merge reaches the shared checkout at a time. A conflict is first recovered automatically: the default branch is merged into the run branch in the run worktree, content conflicts are resolved in favour of the reviewed work (then the default branch), `Project.VerifyCommand` runs in the worktree, and the merge is retried with the integration commit. `Supervisor:IntegrationAttempts` (default 2, zero disables) bounds these attempts; they never increment the task's agent attempt counter. A timeout or a conflict the resolver refuses is aborted with a non-cancellable `git merge --abort`; if the killed merge left a staged tree without `MERGE_HEAD`, the checkout is reset/cleaned because it was verified clean before the merge. The result is a typed `MergeConflict`/`MergeFailed`/`Timeout`; in Human mode the task stays in `Review`, the worktree/branch stay and the main checkout is left clean. Only after a successful merge does the service move `Review -> Done` in a conditional transaction with the decision row, then remove the worktree and delete the merged branch. A prune failure after the merge is recorded in the decision payload as `worktreePruned=false` + `pruneError` and emitted as `review.prune_failed`; the task stays `Done` because the merge is the truth. A repeated approve (or the panel's Retry prune action) retries only the prune with a non-cancellable token and emits `review.pruned` when it completes.
- **Autonomous approve.** The same merge path and conflict recovery are used with actor `supervisor`. A successful merge, including a recovered conflict, emits `review.auto_approved`/`review.merged` and prunes. An unresolved integration conflict returns the task to `Ready` once for a bounded remediation: the supervisor writes a `review.decision` rejection with the reviewer findings, the integration output and `ErrorCode="IntegrationRemediation"`/`RemediationDetail`, emits `review.remediation_requested`, and the next prompt tells the programmer to rebase/merge the default branch and make the verify command pass. `Supervisor:MaxIntegrationRemediations` (default 1, zero disables) bounds the remediation. A verify failure after a successful integration, or a repeated stale-base merge failure, enters the deterministic auto-repair policy below while its limits allow. Only when the same failure signature repeats beyond the limit, the per-task backstop is reached, the remediation is spent, or the failure is not code-repairable does the task block with `TaskStopReason.ReviewMergeFailed` and a `review.decision` payload with `ErrorCode="AutoMergeFailed"` (or the typed reason); it never waits for a human approval. The worktree and branch are kept for inspection.
- **Automatic merge/verify repair.** `AutoRepairPolicy` computes a deterministic SHA-256 failure signature over the error code, default-branch name and head, verify exit code, normalized verify error lines and the conflict file set from the latest `review.merge_failed`/`review.integration_attempt`/`review.auto_merge_failed` events (the block error is the fallback). Worktree/repository paths, timestamps, GUIDs, backslashes and duplicate whitespace are normalized before hashing, so the same failure after a repair keeps the same key while a new default head, conflict file or verify error is a new key. While `Supervisor:AutoRepairSameFailureLimit` (default 2) repairs for that signature and `Supervisor:AutoRepairMaxAttempts` (default 8) repairs for the task remain, one transaction CAS-returns `Review -> Ready` with `AgentAttempts=0`, the normalized `MaxAttempts`, `AvailableAt=now`, cleared lease/stop/decision claim and a bounded (<=1000-character) `Supervisor auto-repair guidance:` description section: merge the current default branch, keep both the task and default-branch changes, resolve every conflict, run the project verify command and commit the merge. The same transaction writes the durable `review.auto_repair` event with `repairKey`, the same-key/global attempt and limits, error code, branch/default branch/head, conflict files and verify exit code. The next builder run reuses the deterministic branch/worktree. A zero limit disables auto-repair (block immediately). Checkout preflight, reviewer configuration, budget and protected-branch failures never auto-repair; an exhausted task blocks with a `StopDetail` that names the repeated signature or the backstop. Once a remediation has been requested for the task, a repeated failure blocks instead of entering auto-repair.
- **Feedback-aware automatic retry.** A reviewer reject or reviewer output error writes a `review.decision` with actor `supervisor`, `Decision=Reject`, no human feedback, and copies the reviewer verdict, findings, feedback and typed error. `ReviewFeedbackSignature` hashes that evidence (verdict, typed error, reviewer summary/feedback, sorted blocker/major findings; no timestamps or ids) and the payload stores the signature plus the consecutive-repeat and distinct-signature counters. `ReviewFeedbackPolicy` is pure: lower than `Supervisor:ReviewFeedbackSameSignatureLimit` repeats, lower than `Supervisor:ReviewFeedbackMaxDistinctAttempts` distinct signatures and fewer than `Supervisor:ReviewFeedbackMultipleBlockerLimit` distinct-file blockers (defaults 1/4/2) mean the feedback is progressing; below the hard agent budget the task returns to `Ready` at `now + Supervisor:RetryBackoffSeconds` with the lease cleared. At `AgentAttempts >= MaxAttempts` with changed feedback it becomes `Blocked` with `TaskStopReason.MaxAttempts`. A stalled or clearly multi-blocker task is not requeued: it is split into one Ready Orchestrator remediation goal and the original becomes `Blocked` with `TaskStopReason.ReviewFeedbackSplit`; if the split is unsafe (depth limit, no Orchestrator, autonomy session, splitting disabled) it becomes `Blocked` with `TaskStopReason.ReviewFeedbackStalled`. The worktree and branch are kept. The transition, `review.auto_retry`, `review.feedback_stalled` and `task.split` events carry the reviewer evidence as reviewer evidence, never as human feedback. The executor loads the latest decision payload when it renders the next prompt, so reviewer findings, reviewer feedback and the typed reviewer error are present.
- **Automatic split.** The split goal is `Ready`, assigned to the project's first eligible Orchestrator agent role and top-level (`ParentTaskId` null, so the parent projection cannot complete the blocked original later). Its description carries the original task id/title/description/acceptance criteria, latest run/commit/branch/worktree, reviewer findings/feedback, signature/repeat/distinct counters, the reviewer-split marker with depth and the planning instruction; its acceptance criteria carry the original contract. The goal and the original stop/decision are one CAS transaction plus the `task.split` event (`goal_created`). The existing delegation lifecycle inserts the plan's `Ready` children with `ParentTaskId=goal` and emits `task.split` (`children_created`, child ids) next to `task.delegated`. `Supervisor:ReviewFeedbackMaxSplitDepth` (default 1) bounds the chain; the goal's marker records its depth, and a stalled goal at the limit blocks with `ReviewFeedbackStalled`. The Resolve dialog shows the signature/repeat counters, what the reviewer kept requiring, the goal and its children, and the retained original branch; it offers no "let the orchestrator repair" human option.
- **Configuration block.** When the reviewer never ran because of a configuration or run-evidence failure (`ReviewerRoleMissing`, `ReviewerRoleInvalid`, `ReviewerModelInvalid`, `WorktreeMissing`, `BranchMissing`, `CommitMissing`), no `review.decision` is written and the task is not requeued. It becomes `Blocked` with `TaskStopReason.ReviewerConfigFailed`, the reviewer error code and message in `StopDetail`, and a `review.configuration_failed` event; `AgentAttempts`/`Attempts` are unchanged. The completed run, worktree and branch are kept for the human. An unreadable stored `review` approval payload follows the same terminal path: `MalformedApprovalPayload` in `StopDetail` and a `review.payload_unreadable` event, so the corrupt row leaves `Review` and cannot starve later reviews.
- **Loop behaviour.** A `Review` task is not an empty queue. The supervisor advances a succeeded latest run when the reviewer verdict is missing (crash recovery), when a reviewer reject/error has no decision, or when a reviewer-approved run is eligible for autonomous merge. What remains is a reviewer-approved run waiting for a human in Human mode; the loop stays `Running` with a "waiting for a human review decision" detail. The deadline, budget and repeated-failure gates still apply. A human decision wakes the loop; a human Stop/Pause still wins.
- **Auth boundary.** `GET/POST /api/runs/{runId}/review[/decision]` and `GET /api/runs/{runId}/evidence[/{file}]` follow the first-party cookie boundary. An anonymous API call returns `401`; the run pages redirect to `/login`. See `docs/AUTH.md`.

Residual M3 risks: the merge is a local git merge in the project's main checkout, not a PR/CI gate; there is no force push and no merge to `main`/`master`; a merge that commits before its decision row is written can leave merged code with the task still in `Review` (a retry re-checks `AlreadyMerged` and completes the decision), and a crash after the merge and task transition but before the prune leaves the worktree for the retried approve/Retry prune. Reviewer session cost is persisted on `Runs.ReviewCostUsd` and in the per-session `RunReviewCosts` ledger, and the project/daily/task budget gates count it alongside the builder cost; a crash after the session ends but before that write can still lose the last session's cost. Reviewer permissions depend on the OpenCode role configuration; the worktree check is the fallback, not an OS sandbox. The supervisor recovery runs the reviewer again after a crash; if the reviewer repeatedly fails before writing a durable approval, the loop keeps retrying and the task stays in `Review`.

### Workers (M4.0 registry slice)

- `/workers` creates a worker token (shown once, stored as SHA-256) and lists every worker with online/offline state, machine/OS/version, last heartbeat and reported repositories.
- `AgentAtrium.Worker` is a Windows tray app: it stores the server URL, token, repository root and heartbeat interval, scans direct child git repositories and sends `POST /api/worker/heartbeat` with a bearer token every 30 seconds. The tray shows Online/Error, last heartbeat, repositories, **Send heartbeat now**, **Settings…**, **Open Atrium** and **Exit**.
- The registry API follows the first-party cookie boundary (`docs/AUTH.md`): `/api/workers` returns
  `401` anonymously, while the per-worker token only authorizes that worker's own heartbeat/read
  and its command queue. Revocation takes effect on the next call.
- **Assignment.** A project has a default worker; an agent can override it. A run records the worker actually chosen. A null worker keeps the run on the server-local OpenCode.
- **OpenCode execution.** The server enqueues typed OpenCode commands in `WorkerCommands`; the worker polls, executes them against its local OpenCode and posts the result. `WorkerOpenCodeRouter` routes by run worktree/session and falls back to the local OpenCode when no worker is assigned. The worker reports `server prefix -> local prefix` mappings; the server renders prompts with worker-local paths and the worker maps the session directory.
- **Live OpenCode state.** The board and office OpenCode card read the worker that owns the active run, never the app container's idle server. The server sends the read-only `opencode.live` bridge command; the worker probes its own OpenCode and returns health, active sessions, current tools and the fetch time. The card shows the worker name and its live session/tools, and the stream reads `live` while that worker answers. A worker with no active session shows an honest empty state; an unreachable worker stays unreachable instead of falling back to the local server.
- **Scope.** Git worktree, verify, commit, reviewer read-only checks, merge and prune still run on the server. A worker must see the shared worktree (for example `/mnt/user/Development` mapped to `Z:\`). A worker-owned local checkout and worker-side git are the next slices in `docs/WORKERS.md`.

### Project settings

- **Remediation chat.** The retry dialog can open one task-scoped, read-only conversation. It is seeded with the task acceptance criteria, the short failure explanation, the latest run/verify/reviewer evidence, the diff stat and the recent events; it never reads another project's rows and every free-text field is redacted and bounded. The agent may inspect the evidence and propose a fix, but it cannot edit the worktree, run shell commands, change task/run/loop state or retry; the real checkout is snapshotted before and after an exchange and a changed HEAD or dirty state discards the answer as untrusted. Messages are persisted with author, timestamp and task/latest-run ids. The conversation is a separate bounded chat lane at the worker, so it neither takes the reserved reviewer lane nor starves a builder; the UI shows `Waiting` while the lane is busy. Stop closes the conversation and New starts a fresh one on the same task without changing it. **Use this as retry guidance** copies the agreed agent answer into the normal Retry guidance (capped at the guidance limit, with a visible notice when it was shortened); the human still confirms the retry. An expired or missing run/session is reported honestly.

`/settings` (and `/settings/{projectId}`) is the in-app control surface for everything that must not be hardcoded:

- **Project.** Name, repository path, default branch, setup/verify commands, worktree root, project and daily budget, review mode and the reviewer role.
- **Hiring.** The primary recruiting flow is a Hire window reachable from the board and the office. The human chooses a role, a unique name, one of the persisted pixel looks and a model, sees a live preview (desk and role capacity) and confirms. The hire persists immediately, adds a desk and increases that role's parallel capacity; it wakes the supervisor so the next pool pass can use the new agent. The Settings add-agent form remains an advanced fallback.
- **Agents.** The project roster is editable: add an agent from a role, edit display name/initials/colour/look/desk, choose the role and set an optional model override. The override is per project; an empty override falls back to the role model. The supervisor uses the override for the next run. An agent with run history cannot be deleted; a project must keep at least one agent.
- **Roles.** The shared role library exposes the OpenCode agent name, fallback model, system prompt and permissions JSON. A shared role change is global; a team role (`Role.TeamId`) is used only inside its team. The per-agent model override remains the project-local escape hatch. Team management, team-scoped roles and the read-only AI role assistant are specified in [`TEAMS.md`](TEAMS.md).
- **Reviewer.** Each project stores its reviewer role name. The review gate resolves it for the task's team: the team's role with that name first, then the shared role, then the same order for the supervisor fallback. See `docs/TEAMS.md` §6.5.
- Every save is validated, persisted in PostgreSQL and re-read before the page reports success. The page never shows an optimistic value.

### Definition of done

A task is done only when:

1. The agent reports completion.
2. The project's verify command exits 0 in the worktree.
3. The diff is non-empty and within the task's scope.
4. A read-only reviewer returns a structured verdict for the run. A reject or reviewer output error with changed feedback returns to the queue; the same feedback beyond the limit or several independent blockers splits through an Orchestrator remediation goal; an unsafe split blocks with `ReviewFeedbackStalled`; a configuration or run-evidence failure (including an unreadable stored approval payload) blocks for a human with `ReviewerConfigFailed`; an approve waits for a human in `Human` mode or merges in `Autonomous` mode.
5. Merge follows the project policy: a local merge into the project default branch, never `main`/`master`; the worktree is pruned only after the merge succeeds. A merge/verify failure is returned to the builder with deterministic repair guidance while the auto-repair limits allow; only an exhausted signature/backstop or a non-repairable failure blocks for a human.

The run executor owns exactly one task transition: after a verified commit it moves the task
`Running -> Review` in the same lease-guarded transaction that marks the run `Succeeded`. While the
run is actually executing (the prompt is accepted and the run is `Running`), the executor also
publishes the agent's live state: `Working`, `CurrentTask` = the task title (bounded to 500
characters) and `StateChangedAt`. Nothing is written before that point, so a configuration,
worktree or session failure cannot leave an agent Working. The reviewer gate then records its
verdict on an `Approval` row and the review policy owns the later transitions: a reject/error with
changed feedback goes `Review -> Ready|Blocked`; a stalled or clearly multi-blocker reject/error
goes `Review -> Blocked` as `ReviewFeedbackSplit` with one Orchestrator remediation goal, or as
`ReviewFeedbackStalled` when the split is unsafe; an approve waits in `Review` in Human mode or goes
`Review -> Done` with the merge in Autonomous mode.
A failure before review returns the task to `Ready` with `RetryBackoffSeconds` until
`AgentAttempts >= MaxAttempts`, then blocks with a mapped `TaskStopReason` (`HumanBlocked` for
configuration failures). The lifecycle owns the terminal agent state: every finished run, including
a blocked one, leaves the agent `Idle`, clears `CurrentTask`, stamps `StateChangedAt` and adds the
persisted run cost exactly once. The blocked task, not the agent, carries the reason. Lease recovery
applies the same `Idle` state to an orphan run it reclaims, unless that agent still has another
active run. A startup and per-tick reconciliation repairs any stale `Error` with no active run. The
task's worktree and branch are retained after the run, success or failure, until the review policy
merges and prunes them (human approve in Human mode, autonomous approve in Autonomous mode); a retry
keeps them.

## 9. OpenCode integration

AgentAtrium uses the OpenCode HTTP API and event stream. The server is external; the app does not spawn agents in-process.

| Need | OpenCode surface |
|---|---|
| Health | `GET /api/info` (legacy servers: `GET /global/health`) |
| Active sessions | `GET /api/session/active` (`{ data: { ses_x: { type: "running" } } }`) |
| Create session | `POST /api/session` with `{ location: { directory }, title }` |
| Agent / model | `POST /api/session/{id}/agent`, then `POST /api/session/{id}/model` |
| Prompt | `POST /api/session/{id}/prompt` with `{ text }` |
| Wait | `POST /api/experimental/session/{id}/wait` (204 means idle) |
| Messages | `GET /api/session/{id}/message` (`{ data, cursor }`) |
| Stats | `GET /api/experimental/session/stats` plus `GET /api/session/{id}` |
| Diff | `GET /api/session/{id}/diff` (`{ data: FileDiff.Info[] }`) |
| Interrupt | `POST /api/session/{id}/interrupt` |
| Live events | server-sent events from the event endpoint |
| Permissions | permission events and the session permission endpoints |

Implementation rules:

- Treat the API as versioned and partially experimental. Pin the OpenCode version in deployment; log unknown event types.
- Authenticate with HTTP Basic when the server requires it: `OpenCode__Username` (default `opencode`) and `OpenCode__Password` from the environment or a secret store. An empty password sends no header for local unauthenticated servers.
- Normalize events into `RunEvent` rows and an in-memory `AgentState` snapshot.
- Reconnect with backoff. A dropped stream is not a failed run; resync from the session API.
- Do not show raw chain-of-thought. Show a reasoning indicator, a short summary and the tool timeline.
- Surface permission requests immediately. An office that hides "waiting for approval" is worse than a terminal.

## 10. Data model

Core tables:

| Table | Key fields |
|---|---|
| `Projects` | `Id`, `Name`, `RepoPath`, `DefaultBranch`, `SetupCommand`, `VerifyCommand`, `WorktreeRoot`, `DefaultWorkerId`, `BudgetUsd`, `DailyBudgetUsd`, `ReviewMode`, `ReviewerRoleName`, `ArchivedAt` (null = active) |
| `Teams` | `Id`, `ProjectId`, `Name`, `Slug`, `Color`, `Icon`, `Description`, `Preset`, `IsDefault`, `ArchivedAt` (null = active), `CreatedAt`, `UpdatedAt` |
| `Roles` | `Id`, `Name`, `AgentName`, `Model`, `SystemPrompt`, `PermissionsJson`, `TeamId` (null = shared library) |
| `Agents` | `Id`, `ProjectId`, `TeamId`, `RoleId`, `WorkerId`, `Model` (optional override), `DisplayName`, `Initials`, `Color`, `DeskIndex`, `State`, `CurrentTask`, `CostToday` |
| `TaskItems` | `Id`, `ProjectId`, `TeamId`, `RoleId`, `Title`, `Description`, `AcceptanceCriteria`, `Status`, `Priority`, `Attempts` (monotonic claim sequence), `AgentAttempts` (normal agent budget), `InfrastructureAttempts` (separate infrastructure budget), `MaxAttempts`, `AvailableAt`, `LeaseOwner`, `LeaseUntil`, `StopReason`, `StopDetail`, `DependsOnTaskIds` (jsonb), `WorkScope` |
| `Runs` | `Id`, `TaskId`, `AgentInstanceId`, `WorkerId`, `OpenCodeSessionId`, `Status`, `Attempt`, `WorktreePath`, `BranchName`, `CommitSha`, `PromptText`, `UsageJson`, `DiffStat`, `VerifyCommand`, `VerifyExitCode`, `VerifyStdout`, `VerifyStderr`, `VerifyDurationMs`, `FailureReason`, `Feedback`, `StartedAt`, `EndedAt`, `CostUsd`, `ReviewCostUsd`, `Tokens`, `Summary` |
| `BudgetReservations` | `Id`, `ProjectId`, `TaskId` (null while pending), `Attempt` (null while pending), `LeaseOwner`, `AmountUsd`, `StartedAt`, `CreatedAt`, `ExpiresAt` (pending only) — the in-flight builder budget ledger counted by the project/daily gate and released on the terminal run |
| `RunEvents` | `Id` (UUIDv7), `RunId`, `Type`, `PayloadJson`, `CreatedAt` |
| `ProjectLoops` | `Id`, `ProjectId` (unique), `Status`, `StopReason`, `StopDetail`, `StartedAt`, `DeadlineAt`, `UpdatedAt`, `UpdatedBy`, `LastHeartbeatAt` |
| `Agents.Avatar` | Persisted pixel look id used by the office canvas and hire preview |
| `TaskItems.ClaimedAgentId` | Idle agent reserved by the claim; cleared when the task leaves the claim |
| `Approvals` | `Id`, `RunId`, `Kind`, `PayloadJson`, `Status`, `CreatedAt`, `DecidedAt` — stores the reviewer verdict (`Kind="review"`) and the human or supervisor decision (`Kind="review.decision"`) without a schema change |
| `Workers` | `Id`, `Name` (unique), `TokenHash` (unique, SHA-256), `MachineName`, `OperatingSystem`, `AppVersion`, `RepositoriesJson`, `CapabilitiesJson`, `PathMappingsJson`, `LastSeenAt`, `CreatedAt`, `RevokedAt` — worker registry; online for 180 s after the last heartbeat |
| `WorkerCommands` | `Id`, `WorkerId`, `Kind`, `PayloadJson`, `Status`, `ResultJson`, `Error`, `CreatedAt`, `StartedAt`, `CompletedAt`, `LeaseUntil` — reverse-RPC queue for OpenCode calls |
| `ProjectAudits` | `Id`, `ProjectId`, `AuditTaskId` (unique), `Title`, `Scope` (`Code`/`Docs`/`All`), `Mode` (`ReportOnly`/`AutoCreate`), `Status`, `Summary`, `FocusNote`, `AutoThreshold`, `AutoMaxTasks`, `FindingCount`, `Error`, `CreatedByAccountId`, `CreatedBy`, `CreatedAt`, `StartedAt`, `CompletedAt`, `UpdatedAt` — one read-only report per `Kind=Audit` task |
| `AuditFindings` | `Id`, `ProjectId`, `ProjectAuditId`, `ReportOrder`, `Severity`, `Area`, `Title`, `Evidence`, `Impact`, `SuggestedFix`, `TestGap`, `SuggestedRole`, `Priority`, `Status` (`Open`/`Created`/`Dismissed`), `RemediationTaskId` (unique, `SetNull`), `DismissReason`, `DismissedAt`, `CreatedAt`, `UpdatedAt` — a proposal, never an action by itself |

Queue claim (Postgres):

```sql
UPDATE "TaskItems"
SET "Status" = 'Running',
    "Attempts" = "Attempts" + 1,
    "LeaseOwner" = @worker,
    "LeaseUntil" = @leaseUntil,
    "StartedAt" = @now
WHERE "Id" = (
  SELECT t."Id" FROM "TaskItems" AS t
  WHERE t."ProjectId" = @projectId
    AND t."AvailableAt" <= @now
    AND t."Status" = 'Ready'
    AND t."Attempts" < t."MaxAttempts"
    AND NOT EXISTS (
      SELECT 1
      FROM jsonb_array_elements_text(t."DependsOnTaskIds") AS dependency(id)
      LEFT JOIN "TaskItems" AS dependency_task ON dependency_task."Id" = dependency.id::uuid
      WHERE dependency_task."Id" IS NULL OR dependency_task."Status" <> 'Done'
    )
    AND (
      t."WorkScope" IS NULL
      OR NOT EXISTS (
        SELECT 1 FROM "TaskItems" AS earlier
        WHERE earlier."ProjectId" = t."ProjectId"
          AND earlier."WorkScope" = t."WorkScope"
          AND earlier."Id" <> t."Id"
          AND (earlier."CreatedAt" < t."CreatedAt"
               OR (earlier."CreatedAt" = t."CreatedAt" AND earlier."Id" < t."Id"))
          AND earlier."Status" IN ('Ready', 'Running', 'Review')
      )
    )
  ORDER BY t."Priority" ASC, t."CreatedAt" ASC, t."Id" ASC
  FOR UPDATE SKIP LOCKED
  LIMIT 1
)
RETURNING *;
```

`DapperTaskQueue.TryClaimAsync` runs that statement in a transaction and returns a `TaskClaim` with the task, its incremented attempt and the lease. Priority 1 is the highest; equal priorities go to the oldest `CreatedAt`, and `Id` is the final deterministic tie-break. The project id is part of the query so the claim can use `ix_tasks_claim`, whose leading column is `ProjectId`. The shipped claim, `CountReadyAsync` and `GetNextReadyAtAsync` also carry the archived-project guard `AND EXISTS (SELECT 1 FROM "Projects" AS p WHERE p."Id" = @projectId AND p."ArchivedAt" IS NULL)`, so an archived project hands out no work even when its loop row still says `Running`.

Dependencies and work scope are part of the claim predicate, not a post-claim filter:

- **Dependencies.** `TaskItems.DependsOnTaskIds` is a jsonb array of task ids. A Ready task is claimable only when every referenced task has status `Done`. `Ready`, `Running`, `Review`, `Blocked`, `Cancelled`, `Backlog` and a missing row all fail the predicate, so a dangling id can only hold work back, never release it. The array is empty (not null) for every task without dependencies.
- **Work scope.** `TaskItems.WorkScope` is an optional key. Tasks that share a non-null scope are strictly serialized in the project: a task is not claimable while any earlier same-scope task (`CreatedAt`, then `Id`) is `Ready`, `Running` or `Review`. `Done`, `Blocked` and `Cancelled` release the next same-scope task, and other non-queue states do not hold it. A null scope is independent of every other task, so unscoped work and different scopes can be claimed concurrently.
- **Same predicate everywhere.** `CountReadyAsync` and `GetNextReadyAtAsync` embed the same fragment as the claim: Ready, due, attempts left, dependencies `Done` and no earlier same-scope task in `Ready`/`Running`/`Review`. The supervisor therefore counts and waits on exactly the work the claimant could take; a scope-blocked or dependency-blocked task is not queued work and cannot make the loop spin or wait for a backoff that will never arrive. If every remaining task is blocked by a dependency or a scope, the project has no claimable work and the loop's normal `QueueEmpty` decision applies.

After the claim every mutation is guarded by `"LeaseOwner" = @owner AND "Attempts" = @attempt`:

- `RenewAsync` moves `LeaseUntil` forward.
- `ReleaseAsync` returns the task to `Ready` and clears the lease and `StartedAt`.
- `RequeueAsync` returns it to `Ready` with a future `AvailableAt` (the retry backoff) and clears the lease and `StartedAt`.
- `BlockAsync` writes `Status = 'Blocked'`, `StopReason` and `StopDetail` and clears the lease.

A superseded owner or an older claim of the same task matches no row and changes nothing; the methods return `false`. `ReleaseAsync` and `RequeueAsync` block with `TaskStopReason.MaxAttempts` when the claim already used the last attempt, because a `Ready` row at the attempt limit could never be claimed again. `EnforceAttemptBudgetAsync` is the watchdog transaction: it blocks every `Ready` row whose `AgentAttempts >= MaxAttempts` and every stale `Running` row with the same budget, no active run and no live lease, with a detail that names both counters. It never compares `Attempts`, so an infrastructure retry with a high claim sequence and agent attempts left stays claimable. `CountReadyAsync` counts only `Ready` rows whose `AvailableAt` has passed and whose `AgentAttempts` is not exhausted.

`RecoverExpiredAsync` takes the expired leases in one transaction with `FOR UPDATE SKIP LOCKED`, only for tasks that are still `Running` and have `LeaseOwner IS NOT NULL` and `LeaseUntil < now`. For each recovered task it marks the orphan non-terminal run `Failed` with `FailureReason = 'LeaseExpired'`, records a `run.failed` event in the same transaction, expires that run's pending approvals (`Status = 'Expired'`, `DecidedAt = now`), then requeues the task with `RecoveryBackoff` (30 seconds) on the separate infrastructure budget, or blocks it with `TaskStopReason.InfrastructureFailed` when that budget is spent. The task's latest-run agent is reset to `Idle` regardless of whether the task is requeued or blocked, with `CurrentTask = null` and `StateChangedAt = now`, even when the latest run was already terminal (`Failed`, `TimedOut`, `Cancelled` or `Succeeded`) before recovery; the reset is skipped when the agent still has another active run. The latest `Succeeded` run wins over expiry: the task moves to `Review`, its lease is cleared, the latest agent becomes `Idle`, and it is never requeued. Rows without a lease, such as the demo seed's `Running` tasks, are never touched. Recovery does not add a recovered run's cost to `AgentInstance.CostToday`; the run row and the project budget keep the cost, but the display cache is not updated on this crash path (a documented gap).

The M2 schema adds the lease columns and the queue indexes:

- `ix_tasks_claim` on `("ProjectId", "Priority", "CreatedAt", "AvailableAt")` where the task is `Ready`.
- `ix_tasks_lease` on `("LeaseUntil")` where a lease exists.
- `ux_runs_active_task` allows at most one `Starting`, `Running` or `WaitingForApproval` run per task.
- `ux_runs_task_attempt` makes `("TaskId", "Attempt")` unique, so a retry always gets a new attempt number.
- `ix_runs_active` serves the active-run lookup.

The `AddTaskDependenciesAndWorkScope` migration adds the two queue-ordering columns: `TaskItems.DependsOnTaskIds` (`jsonb`, not null, default `'[]'::jsonb`) and `TaskItems.WorkScope` (`character varying(120)`, nullable). Existing rows are backfilled by the column definition: dependencies become an empty array and the scope stays `NULL`, which is an independent task. The migration only adds and drops those columns; it does not rewrite task, run or approval data.

`AvailableAt` defaults to `now()` and `Runs.Attempt` defaults to `1`; existing rows are backfilled by the migration. Enums are stored as their names. `ProjectLoops` has exactly one row per project: the migration inserts a `Stopped` row for every existing project, the demo seed creates it for a fresh database, and `ProjectLoopStore.GetOrCreateAsync` creates it for projects added later.

The M2 migration is upgrade-safe for legacy data. Before creating the unique indexes it renumbers every run per task (`StartedAt`, then `Id`), so `Attempt` becomes 1, 2, 3… within each task, and lifts `TaskItems.Attempts` to `max(TaskItems.Attempts, max(Runs.Attempt))` so `Attempts + 1` cannot collide with the unique attempt index. If a legacy task has more than one active run, the newest (`StartedAt DESC`, then `Id DESC`, which also decides equal start times) stays active; older active runs are marked `Failed` with `EndedAt = now()`, `FailureReason = 'SupersededByMigration'` and a summary that keeps their previous summary. Pending approvals attached to superseded runs are marked `Expired` with `DecidedAt = now()`; approvals on the surviving run are untouched. Runs, events and approvals are never deleted by the repair.

`Down` reverses only the schema. It does not undo the repair (attempt renumbering, reconciled `Attempts`, superseded statuses/summaries or expired approvals), and the dropped columns lose their values; take a backup before downgrading a real installation.

The M4 project lifecycle adds `Projects.ArchivedAt` (nullable `timestamp with time zone`, `null` = active) and the partial index `ix_projects_archived_at` (`WHERE "ArchivedAt" IS NULL`). It adds no other lifecycle columns and no audit table: an archived project is a normal row with a non-null timestamp, and a permanent delete removes the row. `Agents` is the table name; `AgentInstance` is the EF Core entity mapped to it.

## 11. UI

### Design system (UI polish)

- Deep navy chrome (`#0f172a` / `#111827`), `#172033` cards, `#334155` borders, `#e2e8f0` text and `#94a3b8` muted text.
- Cyan `#38bdf8` is the brand, link and selection accent; lime `#a3e635` is working/healthy, pink `#f472b6` is review/thinking, amber `#fbbf24` needs a human, emerald `#34d399` is done and red `#f87171` is a failure.
- Cards use `rounded-2xl` with 16-20 px padding; section labels are 10-11 px uppercase, body 12-13 px, titles 15-16 px and buttons 12 px. The full contract is in `docs/UI_POLISH.md`.
- `Components/Layout/AppNavigation.razor` renders Board / Office / Designs / Audits / Runs / Knowledge / Metrics / Settings / Workers on every page. Board is `/`, Office is `/office`, Runs is `/runs`, Metrics is `/metrics`, Settings is `/settings`, Workers is `/workers`; the active item uses a cyan tint and `aria-current="page"`. There is no Projects tab: the shared header switcher (`Components/Layout/ProjectSwitcher.razor`) lists the same permitted projects as the board and changes the current project in place, keeping the page, route parameters and query string. The run pages keep the read-only / review-gate badge. A `◐ Theme` button toggles the light palette; the choice is stored in `localStorage` and applied before the first paint.

### Board (default)

- Four tabs: **Queued** (Backlog + Ready; priority then age), **In progress** (Review first, then Running), **Failed** (Blocked only; priority then age) and **Done** (Done + Cancelled; newest first by run end), each with its count in the tab label. Counts are top-level only, always shown including `0`, and sum to all top-level tasks. Review is an open approval gate, not a failure; only Blocked work moves to Failed and its row pill stays `Blocked`. Goals keep their persisted reconciled status (never rewritten by the board): an open `Backlog` goal with a `Running` or `Review` child step is counted and rendered on In progress (with the persisted `Backlog` pill), a `Backlog` goal whose children are only `Backlog`/`Ready` stays Queued, a goal whose children are all closed is `Done`, a blocked top-level goal lands on Failed, and expanded child steps are unchanged. Only the selected tab's rows render, with its own empty state; switching tabs keeps the selected task, its run evidence and any expanded goal. The Needs attention panel remains independent of the selected tab. The exact labels, status→tab table, order, counts, empty copy, ARIA contract and entry points are fixed in `docs/BOARD_TABS.md`. Each compact row shows title, role, priority, agent, a status pill, the newest run/verify/review badges and the Goal/From goal feature link. A goal is one top-level row; its steps are hidden until the chevron expands them, so a multi-step feature does not flood the board with child rows. The old four-column Kanban duplicated the same cards and spent a column on each state.
- Order: Queued sorts by ascending priority (1 is highest), then `CreatedAt`, then `Id`; In progress sorts Review before Running, then priority, then `CreatedAt`, then `Id`; Failed sorts by ascending priority, then `CreatedAt`, then `Id`; Done is newest first by `LatestRun.EndedAt ?? CreatedAt`, then priority, then `Id`. `StartedAt` does not affect any order, so a released or recovered task returns to its queue position. `docs/BOARD_TABS.md` gives the exact keys.
- Priority editing: every editable non-terminal row (Queued, In progress, Failed and expanded goal steps) and the selected task in the detail sidebar hosts a compact `P#` chip that opens P1–P5 and ↑/↓ Move controls. `ITaskService.UpdatePriorityAsync` validates 1–5, scopes the lookup to the project and rejects Done/Cancelled with a typed result; it writes `TaskItems.Priority` through EF Core and needs no schema migration. Move up/down is a ±1 priority change clamped at 1/5: it jumps the whole equal-priority band and cannot cross the status groups. Done-tab rows render a read-only badge; the UI and the service agree on the persistence rule. A successful change re-reads the snapshot, reorders the row, keeps the selected task and shows a short status message that only claims a re-read after it succeeded; a rejected write re-reads the authoritative row and shows the typed error.
- **Needs attention.** When any task is `Blocked`, a compact panel above the tabs lists every blocked task (child steps included) with its persisted stop-reason label (the raw code stays on the row for automation), a plain-language summary, what the supervisor already tried, any retained guidance note and a **Resolve** action. Resolve opens a dialog with task context, the failure in plain language, a situation-specific choice of the remaining human actions and a free-form instructions field; raw diagnostics stay collapsed. Automatic repair is never a UI option: a blocked row is already past the supervisor's automatic repair. The panel is independent of the selected tab, so a stopped queue is visible while a human browses Done work. Retry is one conditional `Blocked -> Ready` transition that clears the lease and stop columns, resets `AgentAttempts` to 0 for a fresh budget, sets `AvailableAt = now`, emits `task.retried` on the latest run with the previous stop reason and wakes the supervisor. The dialog's other action is **Cancel this task**: one conditional `Blocked -> Cancelled` transition that keeps the branch, worktree and stop evidence for audit, clears the lease and start fields, marks pending guidance as no longer pending, emits `task.cancelled` and `task.transitioned` and never starts a run. The retry resolution also accepts an optional short human guidance note; it is capped, stripped of control characters and common credential shapes, persisted with the task and human actor, and injected into the next claimed run's prompt as advice, including an Orchestrator goal's planning prompt. It is never a new goal and cannot bypass acceptance, verify, review, budget or safety rules; for an orchestrator goal the plan-validation gate still runs unchanged. A later retry with a note replaces the previous note; a retry without a note retains it. A retained note that was already delivered is not injected again and is shown as applied to an earlier run, never as applied to the most recent run. Both old and new values and actors are audited in `task.retried` and in a durable `RetryGuidanceAudits` row, including a retry on a task that has no run yet. The note is consumed only after the prompt is delivered, so a failed session start leaves it pending for the next claim. A human retry is also a decision to continue: if the project loop was stopped by the repeated-failure gate, the retry starts it again as the human (which resets the gate's run marker and clears the stop reason). A budget, deadline or deliberate human stop is never overridden, and a failed loop start is logged without undoing the retry. An unblocked task, a missing task or a task another writer already moved is reported instead of retried. `TaskRowView` also shows the stop-reason chip and detail on the blocked row itself.
- Card: title, role, priority, agent avatar, elapsed time, and the newest persisted run of that task: run id, status, attempt, verify result (`verified`, `verify failed`, `no verify`), exit code, commit (short), branch, cost, ended time and the failure reason. A task without a run says `No run yet`; the card never invents evidence.
- **Submit task** opens a direct form for a project member: title, description, acceptance criteria, role, priority 1–5, max attempts and an optional per-task budget. The project is the board's active project, not a hidden form field, and the server records the authenticated account as `CreatedByAccountId` and `OwnerAccountId`. The task is persisted `Ready` for the supervisor; a non-member never reaches the form or the API. The same form is available over `POST /api/projects/{projectId}/tasks`.
- **New request** opens a chat-style modal with one message composer and up to five image/file attachments (5 MB each, 10 MB total). Images and files can be attached with the picker or pasted into the composer with `Ctrl+V`; a text-only paste stays ordinary text. The message is stored as an `Orchestrator` goal and Aria receives it directly; no role, priority or acceptance fields are required. Attachments are written under `<repo>/.atrium/intake/<goalId>` in the checkout of every orchestrator that can claim the goal (the agent's own worker, else the project default or the local checkout) and listed as relative paths in the goal description. Aria decides how to split the request into one or more child tasks.
- Click a card: select the task (and its agent when one is persisted) in the detail panel.
- **Search.** A Search button next to New task and `Ctrl/Cmd+K` open a new-task-style modal over the current snapshot. Typing filters the union of the Queued, In progress and Failed tabs live — the open-work pool (including Blocked/Failed rows and the non-terminal steps of open goals, never Done/Cancelled work) — with case- and diacritics-insensitive AND matching over title, description, acceptance criteria, role, agent name and parent goal title. The trigger title, dialog heading, placeholder, aria-labels and both hints mention queued, in-progress and failed tasks in English and Czech. Suggestions show a result count and highlight the matched text; ↑/↓ move the cursor, Enter or a click selects, Esc or Close dismisses. Selecting switches to the tab that owns the row (Queued, In progress or Failed), expands the owning goal, calls the board's task selection, scrolls the row into view and returns focus to the Search trigger. The search is pure in-memory ranking: no database query, package or schema change.
- Detail panel: for a selected task, the latest persisted run from `RunQueryService.GetAsync(runId)` — summary, diff stat, commit/branch/worktree, verify command/exit/stdout/stderr excerpt, failure and feedback, and the real `RunEvents` timeline (type + time, or `No run events recorded.`). For an agent selection it shows the persisted state, current task and cost with `No run selected.`. The panel is read-only and has no role scripts, tool-call list or disabled controls.
- Supervisor card: loop state pill, stop reason/detail, claimable queue depth, active task, last supervisor tick, last lease recovery count/time or its error, worker-alive dot and the live read-only roster capacity (`active runs / capacity` for this project) with a per-role `busy/agents` breakdown. There is no concurrency input; hiring an agent is the only way to widen a role. Start is offered only while Stopped, Pause/Stop while Running, and Resume/Stop while Paused. An action re-reads the durable row; an invalid or lost race shows a message and the real state instead of an optimistic change.
- Live refresh: the page re-reads the snapshot every 3 seconds (`RefreshInterval` on `Home` via `PeriodicTimer`; zero or negative disables polling). The selected agent, selected task and board/office view survive a refresh; a selection is pruned only when its id disappears. Loads never overlap. The header shows `Live · updated HH:mm:ss` after a successful read. A failed read keeps the last good snapshot, shows `Paused · last update HH:mm:ss` and the error banner, and is never reported as live.
- Read failures and empty data: the read path never falls back to demo data. A database failure (including a cancelled read) propagates; the first failed read shows a read-failed screen with the error and the paused indicator. A reachable database without a project shows the empty-atrium screen. The live indicator is visible at every viewport width.

### Metrics

- `/metrics` reads persisted tasks, runs, run events, approvals, agents and roles for one project. Presets Today, This week, This month and a Custom range resolve in the user's timezone; project and role filters apply to every query.
- It shows created/completed/failed-blocked/cancelled/reviewer-approved counts, completion and finished-success rates, average and median total task duration, agent work duration, queue wait, average run duration, review rejection rate and cost per completed task.
- Per role it shows current queue depth, at-capacity waits, average/max Ready-to-run-start wait, busy/idle agent time and utilization. Charts are dependency-free SVG/CSS with accessible titles and a screen-reader table.
- Hiring projections appear only with sustained evidence. The thresholds and lookback are configurable in Settings. A hire shows the projected throughput gain, queue drain, assumptions, confidence, per-task/per-period cost and break-even, and links to the Hire flow with the role preselected. Idle, sufficient-capacity and low-sample roles explicitly say `No hire needed` or `Not enough data`.
- The full formulas and limitations are in `docs/METRICS.md`.

### Office

- The Home "Office" tab is a full-bleed pixel floor under the app header. The board's project sidebar and run-detail sidebar are hidden; the office provides its own right sidebar and bottom toolbar. Switching back to Board preserves the selected agent/task and the live refresh.
- The scene is drawn with PixiJS 8 from the original AgentAtrium Office Pack (`wwwroot/office/*.png`, see `docs/OFFICE_ASSETS.md`) using the same `DashboardSnapshot`: room shell, lounge, kitchen, recreation corner, meeting room, plants and rugs. The meeting room is labelled `MEETING · DECORATION` and is decoration per `docs/MEETING.md`; it never invents a meeting.
- The first floor's layout contract is `docs/OFFICE_LAYOUT.md`: the implemented 1440 x 810 canvas, the six desk slots in the four-column grid, the meeting room's exact copy and non-clickable rule, the shared approval desk for the human review gate, the seven-state status-ring table, the hit-target table, the responsive/reduced-motion/DOM-mirror rules and the tests that must pin them. The approval desk is not an agent desk and is outside the one-desk-per-agent invariant.
- The floor renders exactly one desk per persisted agent, ordered by `AgentCard.DeskIndex` and wrapping into more rows as the roster grows (four columns; 8 agents = two rows, 12 = three rows). There is no decorative empty desk row. Every desk shows the agent name and role; the full text is also available in the accessible desk roster for assistive technology and tests.
- Persisted state drives the pose at the desk: Working types, Thinking uses the thinking frame, WaitingForApproval raises a hand, Error uses the distinct hands-on-head red-alert pose, Done gets a green check, Offline stays at the desk in the slumped `Zzz` pose. Idle agents follow a presentation-only schedule seeded by the stable agent id plus the persisted `StateChangedAt` epoch: coffee in the kitchen, newspaper in the lounge, the fridge, the water cooler, the window, and table tennis only when paired with a second idle agent. The schedule resets when `AgentState` or `StateChangedAt` changes, and never changes a task, run, meeting or agent state.
- Clicking a desk selects the same agent as the board; the selected agent gets a lime ring, a marker and an accessible selection strip with the persisted `CurrentTask` (or `No current task`). The office sidebar also selects that agent. A selection is page state shared by both modes and is preserved across refreshes.
- Office sidebar: read-state badge, online count, Working/Idle/Needs you counts and a Done tasks count, agent list with states, project name/branch/path/task counts, latest tasks with the newest persisted `TaskCard.LatestRun` evidence, OpenCode and supervisor status, and the existing `LoopPanel` (Start/Pause/Resume/Stop, queue depth and real loop state). A run entry shows status, attempt, verify badge (`verified`/`verify failed`/`no verify`), branch, short commit, failure reason and a link to `/runs/{id}`; a task without a run says `No run yet`.
- The office never invents meetings, leaderboard, chat, activity or branches. Room furniture and idle actions are decoration; only agents, tasks, runs, project, OpenCode, supervisor and loop rows come from persisted state.
- Live refresh and read state are the board's. `Home` passes `SnapshotAt` and `LiveState` (`live`/`paused`/`unknown`) to the office; the toolbar badge and sidebar badge both show `Paused` after a failed read, never `Live`. The canvas payload includes the same `liveState` and `snapshotAt`. When the circuit is disconnected the canvas reports `Canvas offline`.
- The canvas is initialized once and then updated through `update(state)` without a remount; selection-only changes use `setSelection(id)`. A failed JS connection is reported as offline instead of throwing. Zoom (wheel and +/-), Fit, pan and resize are handled by the module.
- `/office-preview` is a standalone preview of the same `PixelOfficeView` with the same `IDashboardService` read policy, empty state and paused last-good behaviour. It is a documented alias/preview route, not a second office implementation.
- Limitations: the floor draws the full roster and wraps into more rows; very large rosters will eventually make the fitted scene small, and a paged/overflow view is a later improvement. The sidebar is hidden below the `lg` breakpoint. Wider viewports constrain the 16:9 scene by height and pillarbox it with side margins; taller/narrower viewports letterbox it with top and bottom margins.


### Audits (first slice)

- The board and the Audits page show a manager-only **Run audit** dialog: scope (`Code`, `Docs`,
  `All`), mode (`Report only` default / `Auto-create tasks`), threshold (`Critical`/`High` default/
  `Medium`), max auto tasks (1-20, default 8), optional budget and focus note.
- The project **Audits** navigation entry and `/audits?project=<id>` host the history. Start
  creates the `Kind=Audit` task in Ready plus a `Queued` report and signals the supervisor; a
  project without a staffed Orchestrator gets a typed error and no rows.
- `/audits/{id}` shows the read-only banner, report summary, audit task status/link, per-severity
  counts and the findings table (severity, area, title, evidence, impact, suggested fix, test gap,
  status, linked task). The raw agent summary is collapsed. Managers can select findings,
  create ordinary remediation tasks, or dismiss Open findings with an optional reason;
  non-managers read the same report without action controls.
- The audit task card shows its report status and links to the report. The report and every finding
  are project-scoped; a foreign audit is 404. Findings are proposals and never knowledge.
- Phase 2 scheduling is specified in `docs/AUDIT_FEATURE.md` §9.1 and is **not** in this slice; it
  depends on working hours and the PR-01/PR-02 audit blockers.

### Runs (M2.15 read-only history, M3 review actions)

- Read-only history at `/runs`: every persisted run newest first, with status, task, agent, attempt, started/ended, duration, cost, failure reason and the reviewer verdict/human decision badge. `/runs?project={id}` applies the same read-only list to one project and renders the `runs-project-filter` chip with `All runs`; that filtered address is the archived card's primary link and stays readable after archive. An empty database shows an empty state; no demo rows are invented.
- Detail at `/runs/{id:guid}`: task description and acceptance criteria, project, agent, attempt, session id, prompt, summary, diff stat, commit, worktree/branch, verify command/exit/stdout/stderr/duration, failure/feedback, reviewer verdict with findings and its verify/diff snapshot, the human decision with merge/prune evidence and the persisted `RunEvents` timeline ordered by `(CreatedAt, Id)`. Missing values render as `—`; an unknown run id uses the NotFound page.
- Review panel: reviewer verdict, summary, findings (`file:line`, severity, message), reviewer feedback, reviewer/session/commit and error code when the reviewer failed; the screenshot gallery with titles and captions; the decision with actor/time, merged commit/default branch, worktree pruned and branch deleted states, and a visible prune error. Approve, Request changes and Reject controls appear only while the task is `Review`, the run is `Succeeded`, the reviewer approved it, the run is the latest attempt, the current member has `CanReview`, and no decision exists; rejected/failed reviews explain the automatic retry instead. The panel re-reads after every action and never shows an optimistic success.
- The board Review column and card show the reviewer verdict and decision badge with the finding count; the shared left project panel shows the real supervisor/OpenCode state. Selecting a card opens the review panel in the run-detail sidebar.
- M3+ remaining action: replaying a finished run. The read-only pages do not render disabled controls for it.

### Settings (M3+)

- `/settings` (or `/settings/{projectId}`) edits the selected project, its teams, its agents, and the role library (shared plus team-scoped). The header project switcher lists every permitted project, highlights the current one and selects it without leaving the page (preserving the current page, route parameters and query string); its Admin-only **New project** action opens the project dialog and creates the project with its default team and Aria/Milo/Nova/Iris/Lina roster. There is no standalone project list page. Team management and the AI role assistant are specified in [`TEAMS.md`](TEAMS.md).
- **Accounts, roles and project access.** Two global roles exist: `Admin` (every project, project creation/settings, instance-wide Workers and hiring settings, account administration, any review decision) and `User` (only projects shared with it by an explicit `ProjectMembership`). A membership can grant `CanReview` separately; without it a member reads and submits tasks but never sees or passes review decisions. The first administrator is created only by the environment-gated bootstrap; open registration always creates a `User`; the last active administrator cannot be demoted or deactivated. The primary navigation has no Projects, Workers or Settings entries: Workers and instance settings are reachable only from the account menu's Administration entry (`/admin/settings`), which is Admin-only, and the account menu carries profile and sign-out for both roles. See `docs/SECURITY.md`, `docs/AUTH.md` and `docs/PROJECT_ACCESS.md`.
- Agents and roles are compact collapsible cards; opening a card reveals the fields, and `+ Add agent` is a visible expander. A shared role applies to every team; a team role applies only to its team. The per-project agent model override remains the escape hatch.
- Themes: the dark operations floor is the default; the header toggle switches the chrome to the documented light palette. The office canvas keeps its own light floor in both themes.
- Start/Pause/Stop the loop per project is available on the board from M2.12a.

### Project lifecycle (M4+)

A project is **active** while `Projects.ArchivedAt IS NULL` and **archived** when it is set. A
permanent delete removes the row; there is no persisted `Deleting` state. Archive, restore and
delete are human-only owner actions on the LAN/VPN control surface; agents, the supervisor and API
clients cannot invoke them. The backend lives in `ProjectLifecycleService`; its read-only preview
helpers (`GetArtifactCountsAsync`, `PreviewDeleteAsync`), the `/settings/{projectId}` Danger zone,
their dialogs and the project-filtered `/runs` view are specified in
`docs/PROJECT_LIFECYCLE.md`.

- **Archive** refuses the last active project (`LastActiveProject`: at least one project must stay
  active). Otherwise it stops a Running or Paused loop as a human (`StoppedByHuman`, actor
  `human`) and sets `ArchivedAt`. It keeps tasks, runs, agents, approvals, evidence, intake files,
  worktrees and branches as read-only history and hides the project from the switcher and
  board/office default. It is reversible through `Restore project`; restore clears `ArchivedAt`
  and leaves the loop stopped until a human presses Start. A run already in flight finishes and
  stays in the history; archive does not need to be idle because it removes nothing.
- **Delete** is permanent. It requires typing the exact project name and lists the rows, worktrees,
  local `atrium/<taskId>` branches, `.atrium/evidence/<runId>` and `.atrium/intake/<taskId>` that
  will be removed. A live run, live lease or active OpenCode session refuses the default delete
  before any change. The dialog reads a read-only `PreviewDeleteAsync` preview that lists every
  current blocker with recovery copy; the delete re-checks under its row lock and returns the
  first remaining refusal, which replaces the preview list. When the target is the last
  active project, a required replacement picker chooses another existing project, which must be
  archived and is restored in the same transaction. There is no "leave the atrium empty" choice:
  a sole active project cannot be deleted until another project exists. A sole archived project
  may be deleted without a replacement.
- A delete is not one vague "delete everything" call. The service validates the actor, exact name
  and replacement, stops the loop, validates every recorded path, locks the project and its task
  rows, re-checks active work under the lock, fails only pending worker commands that name this
  project, removes the rows child-first (`Approvals`, `RunEvents`, `Runs`, `TaskItems`,
  `TemporaryBoostEvents`, `TemporaryBoosts`, `Agents`, the project's team-scoped `Roles`, `Teams`,
  `ProjectLoops`, `Projects`; see `docs/TEAMS.md` §4.6), restores the chosen replacement and
  commits. Only then does it
  remove the recorded worktrees, `atrium/` branches, evidence and intake folders. A cleanup
  failure after the row commit is reported with the failed paths; the project rows are already
  gone and the checkout is untouched.
- The repository checkout at `Project.RepoPath`, its `.git` directory and files AgentAtrium did not
  create are **never** deleted. Delete removes only recorded project artifacts after path
  containment checks; no `rm -rf` of the repository, `git clean` or `git reset` is allowed.
- Archive exclusion is enforced in the data path, not only in the UI: the queue claim,
  `CountReadyAsync` and `GetNextReadyAtAsync` carry
  `EXISTS (SELECT 1 FROM "Projects" … WHERE "ArchivedAt" IS NULL)`, and
  `SupervisorProjectSelector`, `DashboardService` and `ProjectDirectory` filter archived rows.
  The delete locks the project's `TaskItems` rows with `FOR UPDATE` and re-checks active runs,
  leases and sessions under that lock, so a claim that commits after the preflight is caught
  before any row is removed. The full ordering and its failure cases are in
  `docs/PROJECT_LIFECYCLE.md` §5.5.
- Archived projects are absent from the switcher and from the board/office default and supervisor
  selection; their read-only route is `/settings/{projectId}`. Their run history stays readable at
  `/runs?project={projectId}`, and `/runs` remains the all-project history.
- The explicit human actor is enforced by the service (the constant `human`) and is observable on
  the loop row (`UpdatedBy = human`, `StopReason = StoppedByHuman`) and in the structured log. The
  shipped schema has no separate audit table; a permanent delete leaves no project row.

Exact confirmation copy, blocker copy, the file/branch policy table, keyboard/ARIA rules and the
`data-testid` contract are in `docs/PROJECT_LIFECYCLE.md`.

### Localization (EN/CS)

- Every user-facing string in `Components`, the user-visible service messages and the canvas labels has a key in the typed catalog `AgentAtrium.Web.Localization.AtriumText`. `EnglishText` is the base catalog and `CzechText` derives from it and overrides every key; the parity test fails when a Czech key is missing, empty or when the two catalogs disagree on the key set.
- The request culture provider applies the documented precedence: an explicit `?lang=` choice, then the `atrium-lang` cookie, then the browser's `Accept-Language` quality order, then English. The language links sit next to the theme toggle with an accessible group label, an active tint and `EN`/`CS` options. A click forces a full page load instead of an in-circuit navigation, so the request middleware always runs; the server persists the choice to the cookie and to the singleton `LanguageSettings` row, then redirects to the same page without the query key. The whole rendered UI and `<html lang>` switch together, and a reload keeps the choice.
- The catalog covers user-visible service output as well as markup: desk transcript states, board and office OpenCode health, project lifecycle notices and blockers, loop action refusals, project and agent validation, review decisions, task retry refusals and worker registry errors. A service never formats its own English copy for the UI; it resolves the same catalog key.
- The durable singleton row is read by the supervisor without a browser, so `TaskPromptInput`, `ReviewPromptInput`, `OrchestratorPromptInput` and the autonomy goal carry an explicit output-language directive: task titles, descriptions, acceptance criteria, review summaries, findings and run summaries are written in the selected language. Code, identifiers, commands, file paths, data-testid names, API/JSON fields, status and failure codes, role identifiers and the plan JSON schema never change. Existing persisted task titles are not rewritten.
- Role names stay the English identifiers in the database, prompts and APIs; the UI renders Czech display names (`Orchestrátor`, `Programátor`, `Designér`, `Recenzent`, `QA`) through the catalog helper.
- The catalog also covers the office canvas labels (rooms, idle activities, live badges) by passing a label map into `office-pixel.ts`; the English strings remain the canvas fallback. `docs/TESTING.md` lists the catalog parity, rendering, switcher, document-language, store and prompt-directive tests.

## 12. Safety and budgets

- One git worktree per task run. Never let two coding agents share a checkout. The run worktree and branch are retained until review/merge; the human approve path prunes them only after a successful merge into the project default branch, and a reject keeps them for the retry.
- No autonomous merge, deploy or destructive command without a project policy and, by default, a human gate. M3's merge is a human action. It never auto-merges `main`/`master`, refuses a dirty or wrong-branch checkout, aborts a conflict and leaves the checkout clean.
- Provider keys stay in OpenCode's configuration. AgentAtrium never stores them.
- The app is a control surface for shell-capable agents. First-party accounts and the cookie session are the application boundary: the loop API (`/api/loop/...`), review API (`/api/runs/{id}/review...`) and board pages require a session and return `401`/redirect when anonymous. `Admin` and `User` are separated by the project-membership ACL (`CanReview` gates review decisions, non-members get `404`, missing capabilities get `403`), the last active Admin is protected, and instance-wide workers/hiring settings are Admin-only under the account menu's Administration section. Keep the host LAN/VPN-only as defense in depth; see `docs/AUTH.md`, `docs/SECURITY.md` and `docs/PROJECT_ACCESS.md`.
- Budgets: task, project and per-day hard stops are enforced by the supervisor and the run executor. The project gate sums the persisted cost of terminal runs plus the live builder reservations before each claim; the daily gate does the same for runs and reservations started in the current UTC day. A task can carry an optional `BudgetUsd` cap (`null` = no cap, `0` = no spend); reaching it blocks the task before a run starts. While a run is in flight its reservation holds the estimated cost and the live poll raises it to the observed cost; the executor adds the live cost and the other reservations to the project and daily totals, and at or above any limit it interrupts the session once, persists the accrued cost, fails the run with `BudgetExhausted`, and the lifecycle blocks the task with `TaskStopReason.BudgetExhausted` without a retry. The lifecycle releases the reservation on every terminal outcome and lease recovery releases a crashed run's reservation. All scopes stop at equality, use decimal arithmetic and persist `BudgetExhausted` with the limit and spend. Zero is a valid no-spend limit; a negative limit is invalid and is treated as an exhausted budget stop with an explicit detail. Budget alerts are later work.
- The M2.17 preview (`agent-atrium.ibolya.cz`) uses the same first-party account boundary and must be bootstrapped with an administrator (`docs/AUTH.md`); it remains a LAN/VPN-only route. The stack is managed by Komodo in the real deployment. It runs a dedicated, isolated OpenCode server with only the preview clone visible and a read-only model auth file; never the shared OpenCode container or its config directory.
- Kill switch: Stop detaches the supervisor, cancels the run and leaves the worktree for inspection.

## 13. Milestones

| Milestone | Scope | Exit criteria |
|---|---|---|
| **M0** | Solution, Blazor shell, Postgres, seed, board, office canvas, CI | Build green, tests green, dashboard renders |
| **M1** | OpenCode observer: sessions, events, tool calls, reconnect | A live session appears and updates without refresh |
| **M2** | Supervisor: claim, worktree, run, verify, retry, stop | Five seeded tasks drain to Done on a toy repo |
| **M3** | Review gate + review policy + runs review actions + settings | A reviewer reject/error retries automatically; a reviewer approve waits for a human or auto-merges in Autonomous mode; a human can approve a local merge into the default branch and the worktree is pruned, or reject with feedback; a conflict/prune failure is typed and visible; project agents, models and the reviewer role are editable in `/settings` |
| **M4** | Budgets, sandbox, kill switch, notifications | A budget stop is recorded and visible |
| **M5** | Auth, Docker/Holly, replay, polish | Deployed behind auth with a documented runbook |

## 14. Testing

- Unit: state machines, prompt rendering (builder and reviewer), event normalization, budget math, reviewer verdict parsing.
- Integration: Postgres via Testcontainers, EF migrations, queue claim with `SKIP LOCKED`, review approval persistence, merge and prune against real git.
- Contract: a fake OpenCode server that streams recorded events and returns a scripted reviewer verdict.
- E2E: create a task, start the loop, assert the task reaches Review with a reviewer verdict; approve and assert the merge/prune; reject and assert the next prompt.
- UI: board renders the seeded states and review badges; office canvas mounts and destroys cleanly; the run detail renders the reviewer verdict, findings and the approve/reject controls.

See `docs/TESTING.md` for the current inventory.

## 15. Open questions

- Should the supervisor own one session per task, or reuse a long-lived session per agent? Current bias: one fresh session per run for isolation and clean retries.
- Should the orchestrator be allowed to create tasks indefinitely? Current bias: no. A goal has a finite task list and a budget; new tasks require a human or a new goal.
- How much reasoning should the UI show? Current bias: summaries and tool calls, never raw chain-of-thought.
- Should the office be 2D only? Current bias: yes. 3D is expensive and less legible.
