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
| **Role** | A reusable agent definition: prompt, model, permissions, allowed subagents. |
| **Agent instance** | A role assigned to a project. This is the thing with a desk, a name and a state. |
| **Task** | A unit of work with acceptance criteria, a role, a priority and a lifecycle. |
| **Run** | One attempt at a task by one agent instance. Maps to an OpenCode session. |
| **Run event** | A normalized event from OpenCode: tool call, message, reasoning summary, usage, permission. |
| **Approval** | A human decision that blocks a run: permission, merge, deploy, destructive action. |

An agent instance is always `role × project`. Two programmers on two projects are two instances, two desks and two independent state machines.

## 5. Roles

Initial role templates:

| Role | May edit | May run shell | May delegate | Purpose |
|---|---|---|---|---|
| Orchestrator | no | no | yes | Decompose a goal, write tasks, assign roles, report. |
| Programmer | yes | ask | no | Implement one task in a worktree, run tests, report. |
| Designer | yes | no | no | Produce interaction specs, layouts and visual direction. |
| Reviewer | no | no | no | Read the diff, check acceptance criteria, approve or reject. |
| QA | yes | yes | no | Write and run tests, reproduce failures, report evidence. |

Roles are stored as data, not hard-coded. The seed is a starting point, not a limit.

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
- A successful run stays in `Review`. The supervisor starts a read-only reviewer session in the retained worktree and stores its structured verdict as evidence on an `Approval` row (`Kind="review"`). The reviewer's approval is not the task decision.
- A human approves or rejects the reviewed run. Approve moves `Review -> Done`, merges the run branch into the project default branch and only then prunes the worktree/branch. Reject returns the task to `Ready` with the reviewer and human feedback (or to `Blocked` at the attempt budget) and keeps the worktree.
- A retry returns the task to `Ready` and records the attempt and feedback. The next prompt carries the previous review feedback.
- `Attempts >= MaxAttempts` forces `Blocked` and requires a human.
- Every transition is persisted with a timestamp and an actor (supervisor, human, runner). The task row has no actor column; the durable `Approval` payload and the `task.transitioned` event carry the actor.
- A task in `Review` is not an empty queue. The supervisor keeps the loop `Running` while any task waits for review, so a rejection can wake the retry instead of leaving the project stopped.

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

The supervisor is a deterministic `BackgroundService`. It does not ask a model to keep going.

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
  # The task stays in Review. A human decides outside the loop:
  #   approve -> merge branch -> Done -> prune; reject -> Ready/Blocked with feedback.
```

### Stop conditions

- The project has no claimable Ready task at all, no run is active and no task is waiting in `Review`.
- The project budget or the optional daily budget is exhausted.
- The loop deadline is reached.
- The last `MaxConsecutiveFailures` terminal runs that started since the current Start are all failures.
- A human presses Pause or Stop.
- A required approval is rejected.

A ready task held back by a retry backoff is **not** an empty queue. The loop asks the queue for the earliest `AvailableAt` across claimable Ready rows (status Ready and `Attempts < MaxAttempts`, with finished dependencies and no earlier same-scope task in `Ready`/`Running`/`Review` — the same predicate as the claim), returns `NoWork` while it is in the future and keeps polling; the next claim after the backoff runs the retry instead of stopping the project. A Ready row that is already due but was not claimed (another worker or a race) is also a wait, not a stop. A Ready row at or above its attempt limit is unclaimable and is ignored, so legacy or hand-repaired data cannot hold the loop in a backoff wait forever. A Ready row that is waiting on an unfinished dependency or on an earlier task in its work scope is likewise not claimable and is not counted as queued work: it cannot make the loop spin, and when no other task is claimable the normal `QueueEmpty` stop applies.

The queue-empty decision is a snapshot, not a reservation. With more than one supervisor, another worker can claim or requeue the last Ready row between the `GetNextReadyAtAsync` read and `TryStopAsync`; the stop is still written and the Ready task waits for the next Start. Queue invariants are not violated, and the intended deployment is one worker per project. Budget and deadline checks are likewise per tick rather than atomic with a claim.

A task in `Review` is also not an empty queue. When nothing is claimable, no run is active and no retry backoff is pending, the loop checks for a Review task in the project. If one exists it returns `NoWork` with a "waiting for a human review decision" detail and leaves the loop `Running`; the human decision (approve or reject) is outside the loop, and a rejection's signal wakes the worker into the retry. The loop stops `QueueEmpty` only when there is no claimable Ready task, no active run, no retry backoff and no Review task.

Lease recovery is part of the supervisor, not a manual repair. On worker startup, before the first claim, and then every `Supervisor:RecoveryIntervalSeconds` (default 60), the worker calls `ITaskQueue.RecoverExpiredAsync` for the supervised project (the loop's project selection: the oldest project). The recovery timer is independent of `ProjectLoops`: it runs while the loop is Running, Paused or Stopped, because an expired lease left by a crashed worker must not keep a task Running forever just because a human stopped the loop. It never claims work and never touches another project. A failed attempt is logged, reported in `SupervisorState` as the latest recovery error and retried on the next interval; it does not stop the worker or the host. Recovery itself is the queue transaction in section 10: the orphan run becomes `Failed`/`LeaseExpired` with a `run.failed` event, its pending approvals expire, the task returns to `Ready` after the 30-second recovery backoff (or is blocked at the attempt limit), and the recovered run's agent becomes `Idle` (retry) or `Error` (block) with `CurrentTask = null` and `StateChangedAt = now`; the latest-run agent is reset even when that run was already terminal before recovery (the crash landed before the lifecycle applied it), and an agent that still has another active run is left alone. A live lease and a Running row without a lease are untouched. The recovered task is claimable on the next tick after its backoff, as a new attempt with no duplicate run. Recovery does not add the recovered run's cost to `AgentInstance.CostToday`; the run row keeps the cost and the project budget counts it, but the display cache is not updated on this crash path.

The gates run in a fixed order: deadline, budget, repeated failure. The first one that fires is persisted in `ProjectLoops.StopReason` (`LoopStopReason.Deadline`, `BudgetExhausted` or `RepeatedFailure`) with a human-readable `StopDetail`, the supervisor actor and the tick time, in one conditional update that never overwrites a human's pause or stop. A stop detail includes the deadline or the exhausted limit and spend.

Budget spend is the persisted cost of terminal runs (`Succeeded`, `Failed`, `TimedOut`, `Cancelled`) joined through the task's project. The project gate compares that total with `Project.BudgetUsd`; the daily gate compares the terminal-run cost started in the current UTC day with `Project.DailyBudgetUsd` when it is set. Both use decimal arithmetic and stop at equality, not only above it. Zero is a valid hard "no spend" budget; a negative project or daily limit is invalid and is treated as an exhausted budget stop with an explicit "invalid (negative)" detail, because no work can safely start under it. `AgentInstance.CostToday` is a display cache and is not the source of truth.

The repeated-failure gate orders terminal runs by `EndedAt ?? StartedAt` descending, then id, and considers at most `MaxConsecutiveFailures`. It only considers runs that started at or after `ProjectLoop.StartedAt`, the marker written by every human Start. A `RepeatedFailure` stop followed by Start therefore begins a fresh streak; the old failures remain durable history but cannot re-trigger the stop before the loop claims again. A `Succeeded` run resets the streak, non-terminal runs are skipped, and fewer terminal runs than the maximum are not yet a stop (unless the maximum is 1). A null start marker (legacy or hand-seeded row) falls back to the whole terminal history. A non-positive maximum from direct construction disables the gate; host options validation rejects it.

A task that leaves the queue for a reason other than success is persisted in `TaskItems.StopReason` (`TaskStopReason`) and `StopDetail`, so a retry prompt and the board can explain why.

Human loop transitions are durable and conditional: Start is allowed only from Stopped, Pause only from Running, Resume only from Paused, and Stop from Running or Paused. Start sets the deadline from `Supervisor:MaxLoopHours`; Pause keeps it; Resume shifts it forward by the paused duration so time spent paused does not consume the loop's wall-clock budget. Every transition records the actor and time, and a concurrent transition is reported as a conflict rather than overwritten.

### Review gate (M3)

After a verified, committed run, `RunLifecycle` leaves the task in `Review` and records the durable `review.pending` marker with the run's agent cost. `Supervisor:AutoCompleteReview` defaults to `false`; setting it to `true` is an explicit emergency/legacy auto-complete mode for gated tests, not the product path.

The supervisor then runs one reviewer pass in the run's retained worktree:

- **Role.** The reviewer role is the project role named `Supervisor:ReviewerRoleName` (default `Reviewer`). The seed ships it with `edit:"deny"` and `shell:"deny"`. A missing role, a blank `AgentName` or an invalid model is a typed review error; no session is started, no approval is fabricated, and the task stays in `Review`.
- **Read-only intent.** The prompt forbids editing, committing, merging, rebasing, tagging, pushing and running write commands. The gate also records `HEAD` and the dirty state before the session and checks both after it. A changed worktree or `HEAD` is a typed `ReviewerModifiedWorktree` error and the verdict is discarded.
- **Evidence.** The reviewer sees the task, acceptance criteria, attempt, commit, branch, worktree, diff stat, agent summary, verify command/exit/duration/stdout/stderr excerpts and the structured-verdict schema. The prompt is deterministic and bounded: task text 8 KB, diff 4 KB, verify output 2 KB per stream, run summary 2 KB.
- **Verdict.** The model must return one JSON object: `verdict` (`approve`/`reject`), `summary`, `findings[{file,line,severity,message}]` and `feedback`. `severity` is `blocker`, `major`, `minor` or `nit`. The parser accepts one fenced block or the first object, caps 100 findings, and rejects missing/invalid fields. A malformed answer, an OpenCode failure, a timeout or an oversized answer is stored as a typed `error` verdict with `ApprovalStatus.Pending`; it is never converted to an approval.
- **Storage.** The verdict is one `Approvals` row with `Kind="review"` and a JSON payload (`schema:"review/v1"`) carrying the verdict, summary, findings, feedback, reviewer role/agent/model/session, commit/branch/worktree, diff stat, verify evidence, error code/message and cost. `review.completed` is emitted on the run and is best effort; the approval row is the durable marker. The payload has no schema migration; the existing `Approvals.PayloadJson` jsonb column is the store. A human decision is blocked while no review approval exists: the API returns 409 `review_pending`, the board/run page hides the controls, and a typed reviewer error still unlocks them because the error approval is durable.
- **Human decision.** The reviewer verdict is evidence. The task stays in `Review` even when the reviewer approves. A human decision is one `Approvals` row with `Kind="review.decision"`, `Status=Approved|Rejected`, actor `human`, timestamp and a `review.decision/v1` payload that snapshots the reviewer verdict, feedback and findings plus the merge/prune outcome. The decision requires the durable review approval and the latest succeeded run; an old run or a still-running reviewer is a typed conflict. A `Review` task with a succeeded latest run and no review approval is recovered by the supervisor on a later tick (the gate is idempotent per run), so a crash during the reviewer session does not leave the task permanently undecidable.
- **Approve.** The verified commit is merged into `Project.DefaultBranch` in the project's main checkout with `--no-ff`; the merge uses the approved commit SHA, not the mutable branch name, so a commit pushed after the tip check cannot slip in. The merge refuses `main`/`master`, a checkout on another branch, a dirty checkout, a missing branch and a branch tip that no longer equals the approved commit. It runs under a non-cancellable token with its own bounded timeout. A conflict, timeout or cancellation is aborted with a non-cancellable `git merge --abort`; if the killed merge left a staged tree without `MERGE_HEAD`, the checkout is reset/cleaned because it was verified clean before the merge. The result is a typed `MergeConflict`/`MergeFailed`/`Timeout`; the task stays in `Review`, the worktree/branch stay and the main checkout is left clean. Only after a successful merge does the service move `Review -> Done` in a conditional transaction with the decision row, then remove the worktree and delete the merged branch. A prune failure after the merge is recorded in the decision payload as `worktreePruned=false` + `pruneError` and emitted as `review.prune_failed`; the task stays `Done` because the merge is the truth. A repeated approve (or the panel's Retry prune action) retries only the prune with a non-cancellable token and emits `review.pruned` when it completes.
- **Reject.** Human feedback is capped at 4 KB. It is required after a reviewer approve or reviewer error; falling back to the reviewer's summary would relabel evidence as the human's reason. When the reviewer itself rejected, the human may leave the feedback blank and the reviewer feedback/summary is used for the transition detail, but it is stored and labelled as reviewer evidence, not as `Human feedback`. Below the attempt budget the task returns to `Ready` at `now + Supervisor:RetryBackoffSeconds` with the lease cleared; at `Attempts >= MaxAttempts` it becomes `Blocked` with `TaskStopReason.MaxAttempts`. The worktree and branch are kept for inspection and the retry. The transition and `review.rejected` events carry the human feedback and the reviewer feedback/summary as separate fields, and `SupervisorSignal` wakes the loop. The executor loads the latest rejected `review.decision` payload when it renders the next prompt, so the reviewer findings, reviewer feedback and human feedback are all present in the next attempt under the correct labels.
- **Idempotence.** A second identical decision returns the persisted state without a second merge, prune or transition; only a still-unfinished prune is retried (with `CancellationToken.None`), and a successful retry emits `review.pruned` with a "completed on retry" message. A different decision after the first, a stale run that is no longer the newest attempt for the task, a still-pending reviewer verdict, or a task that is no longer in `Review` is a typed conflict and changes nothing.
- **Loop behaviour.** A `Review` task is not an empty queue. The supervisor first recovers a succeeded latest run with no review approval (the gate is idempotent per run), then returns `NoWork` with a "waiting for a human review decision" detail and keeps the project loop `Running`; the deadline, budget and repeated-failure gates still apply. A reject wakes the loop so the retry can run; a human Stop/Pause still wins.
- **Auth boundary.** `GET/POST /api/runs/{runId}/review[/decision]` are unauthenticated like the loop API. They are a local/LAN control surface and must not be exposed publicly before the M5 auth boundary.

Residual M3 risks: the merge is a local git merge in the project's main checkout, not a PR/CI gate; there is no force push and no merge to `main`/`master`; a merge that commits before its decision row is written can leave merged code with the task still in `Review` (a retry re-checks `AlreadyMerged` and completes the decision), and a crash after the merge and task transition but before the prune leaves the worktree for the retried approve/Retry prune. Reviewer session cost is recorded in the approval payload but is not added to a run or to the project budget (the budget gate sums terminal runs only). Reviewer permissions depend on the OpenCode role configuration; the worktree check is the fallback, not an OS sandbox. The supervisor recovery runs the reviewer again after a crash; if the reviewer repeatedly fails before writing a durable approval, the loop keeps retrying and the task stays in `Review`.

### Definition of done

A task is done only when:

1. The agent reports completion.
2. The project's verify command exits 0 in the worktree.
3. The diff is non-empty and within the task's scope.
4. A read-only reviewer returns a structured verdict for the run, and a human approves the review.
5. Merge follows the project policy: a local merge into the project default branch, never `main`/`master`; the worktree is pruned only after the merge succeeds.

The run executor owns exactly one task transition: after a verified commit it moves the task
`Running -> Review` in the same lease-guarded transaction that marks the run `Succeeded`. While the
run is actually executing (the prompt is accepted and the run is `Running`), the executor also
publishes the agent's live state: `Working`, `CurrentTask` = the task title (bounded to 500
characters) and `StateChangedAt`. Nothing is written before that point, so a configuration,
worktree or session failure cannot leave an agent Working. The reviewer gate then records its
verdict on an `Approval` row and the task stays in `Review`. The human decision service owns the
later transitions: `Review -> Done` with the merge, or `Review -> Ready|Blocked` with the feedback.
A failure before review returns the task to `Ready` with `RetryBackoffSeconds` until
`Attempts >= MaxAttempts`, then blocks with a mapped `TaskStopReason` (`HumanBlocked` for
configuration failures). The lifecycle owns the terminal agent state: it sets `Idle` for a retry or
a completed review and `Error` for a block, clears `CurrentTask`, stamps `StateChangedAt` and adds
the persisted run cost exactly once. Lease recovery applies the same `Idle`/`Error` state to an
orphan run it reclaims, unless that agent still has another active run. The task's worktree and
branch are retained after the run, success or failure, until the human approval merges and prunes
them; a rejection keeps them for the retry.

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
| `Projects` | `Id`, `Name`, `RepoPath`, `DefaultBranch`, `SetupCommand`, `VerifyCommand`, `WorktreeRoot`, `BudgetUsd`, `DailyBudgetUsd` |
| `Roles` | `Id`, `Name`, `AgentName`, `Model`, `SystemPrompt`, `PermissionsJson` |
| `Agents` | `Id`, `ProjectId`, `RoleId`, `DisplayName`, `Initials`, `Color`, `DeskIndex`, `State`, `CurrentTask`, `CostToday` |
| `TaskItems` | `Id`, `ProjectId`, `RoleId`, `Title`, `Description`, `AcceptanceCriteria`, `Status`, `Priority`, `Attempts`, `MaxAttempts`, `AvailableAt`, `LeaseOwner`, `LeaseUntil`, `StopReason`, `StopDetail`, `DependsOnTaskIds` (jsonb), `WorkScope` |
| `Runs` | `Id`, `TaskId`, `AgentInstanceId`, `OpenCodeSessionId`, `Status`, `Attempt`, `WorktreePath`, `BranchName`, `CommitSha`, `PromptText`, `UsageJson`, `DiffStat`, `VerifyCommand`, `VerifyExitCode`, `VerifyStdout`, `VerifyStderr`, `VerifyDurationMs`, `FailureReason`, `Feedback`, `StartedAt`, `EndedAt`, `CostUsd`, `Tokens`, `Summary` |
| `RunEvents` | `Id` (UUIDv7), `RunId`, `Type`, `PayloadJson`, `CreatedAt` |
| `ProjectLoops` | `Id`, `ProjectId` (unique), `Status`, `StopReason`, `StopDetail`, `StartedAt`, `DeadlineAt`, `UpdatedAt`, `UpdatedBy`, `LastHeartbeatAt` |
| `Approvals` | `Id`, `RunId`, `Kind`, `PayloadJson`, `Status`, `CreatedAt`, `DecidedAt` — also stores the reviewer verdict (`Kind="review"`) and the human decision (`Kind="review.decision"`) without a schema change |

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

`DapperTaskQueue.TryClaimAsync` runs that statement in a transaction and returns a `TaskClaim` with the task, its incremented attempt and the lease. Priority 1 is the highest; equal priorities go to the oldest `CreatedAt`, and `Id` is the final deterministic tie-break. The project id is part of the query so the claim can use `ix_tasks_claim`, whose leading column is `ProjectId`.

Dependencies and work scope are part of the claim predicate, not a post-claim filter:

- **Dependencies.** `TaskItems.DependsOnTaskIds` is a jsonb array of task ids. A Ready task is claimable only when every referenced task has status `Done`. `Ready`, `Running`, `Review`, `Blocked`, `Cancelled`, `Backlog` and a missing row all fail the predicate, so a dangling id can only hold work back, never release it. The array is empty (not null) for every task without dependencies.
- **Work scope.** `TaskItems.WorkScope` is an optional key. Tasks that share a non-null scope are strictly serialized in the project: a task is not claimable while any earlier same-scope task (`CreatedAt`, then `Id`) is `Ready`, `Running` or `Review`. `Done`, `Blocked` and `Cancelled` release the next same-scope task, and other non-queue states do not hold it. A null scope is independent of every other task, so unscoped work and different scopes can be claimed concurrently.
- **Same predicate everywhere.** `CountReadyAsync` and `GetNextReadyAtAsync` embed the same fragment as the claim: Ready, due, attempts left, dependencies `Done` and no earlier same-scope task in `Ready`/`Running`/`Review`. The supervisor therefore counts and waits on exactly the work the claimant could take; a scope-blocked or dependency-blocked task is not queued work and cannot make the loop spin or wait for a backoff that will never arrive. If every remaining task is blocked by a dependency or a scope, the project has no claimable work and the loop's normal `QueueEmpty` decision applies.

After the claim every mutation is guarded by `"LeaseOwner" = @owner AND "Attempts" = @attempt`:

- `RenewAsync` moves `LeaseUntil` forward.
- `ReleaseAsync` returns the task to `Ready` and clears the lease and `StartedAt`.
- `RequeueAsync` returns it to `Ready` with a future `AvailableAt` (the retry backoff) and clears the lease and `StartedAt`.
- `BlockAsync` writes `Status = 'Blocked'`, `StopReason` and `StopDetail` and clears the lease.

A superseded owner or an older claim of the same task matches no row and changes nothing; the methods return `false`. `ReleaseAsync` and `RequeueAsync` block with `TaskStopReason.MaxAttempts` when the claim already used the last attempt, because a `Ready` row at the attempt limit could never be claimed again. `CountReadyAsync` counts only `Ready` rows whose `AvailableAt` has passed and whose attempts are not exhausted.

`RecoverExpiredAsync` takes the expired leases in one transaction with `FOR UPDATE SKIP LOCKED`, only for tasks that are still `Running` and have `LeaseOwner IS NOT NULL` and `LeaseUntil < now`. For each recovered task it marks the orphan non-terminal run `Failed` with `FailureReason = 'LeaseExpired'`, records a `run.failed` event in the same transaction, expires that run's pending approvals (`Status = 'Expired'`, `DecidedAt = now`), then requeues the task with `RecoveryBackoff` (30 seconds) or blocks it with `TaskStopReason.MaxAttempts` when `Attempts >= MaxAttempts`. The task's latest-run agent is reset to `Idle` (retry) or `Error` (block) with `CurrentTask = null` and `StateChangedAt = now`, even when the latest run was already terminal (`Failed`, `TimedOut`, `Cancelled` or `Succeeded`) before recovery; the reset is skipped when the agent still has another active run. The latest `Succeeded` run wins over expiry: the task moves to `Review`, its lease is cleared, the latest agent becomes `Idle`, and it is never requeued. Rows without a lease, such as the demo seed's `Running` tasks, are never touched. Recovery does not add a recovered run's cost to `AgentInstance.CostToday`; the run row and the project budget keep the cost, but the display cache is not updated on this crash path (a documented gap).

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

## 11. UI

### Board (default)

- Columns: Ready, Working, Review, Done.
- Order: ascending priority (1 is highest), then `CreatedAt`; `StartedAt` does not affect the order, so a released or recovered task returns to its queue position.
- Card: title, role, priority, agent avatar, elapsed time, and the newest persisted run of that task: run id, status, attempt, verify result (`verified`, `verify failed`, `no verify`), exit code, commit (short), branch, cost, ended time and the failure reason. A task without a run says `No run yet`; the card never invents evidence.
- Click a card: select the task (and its agent when one is persisted) in the detail panel.
- Detail panel: for a selected task, the latest persisted run from `RunQueryService.GetAsync(runId)` — summary, diff stat, commit/branch/worktree, verify command/exit/stdout/stderr excerpt, failure and feedback, and the real `RunEvents` timeline (type + time, or `No run events recorded.`). For an agent selection it shows the persisted state, current task and cost with `No run selected.`. The panel is read-only and has no role scripts, tool-call list or disabled controls.
- Supervisor card: loop state pill, stop reason/detail, claimable queue depth, active task, last supervisor tick, last lease recovery count/time or its error, and worker-alive dot. Start is offered only while Stopped, Pause/Stop while Running, and Resume/Stop while Paused. An action re-reads the durable row; an invalid or lost race shows a message and the real state instead of an optimistic change.
- Live refresh: the page re-reads the snapshot every 3 seconds (`RefreshInterval` on `Home` via `PeriodicTimer`; zero or negative disables polling). The selected agent, selected task and board/office view survive a refresh; a selection is pruned only when its id disappears. Loads never overlap. The header shows `Live · updated HH:mm:ss` after a successful read. A failed read keeps the last good snapshot, shows `Paused · last update HH:mm:ss` and the error banner, and is never reported as live.
- Read failures and empty data: the read path never falls back to demo data. A database failure (including a cancelled read) propagates; the first failed read shows a read-failed screen with the error and the paused indicator. A reachable database without a project shows the empty-atrium screen. The live indicator is visible at every viewport width.

### Office

- The Home "Office" tab is a full-bleed pixel floor under the app header. The board's project sidebar and run-detail sidebar are hidden; the office provides its own right sidebar and bottom toolbar. Switching back to Board preserves the selected agent/task and the live refresh.
- The scene is drawn procedurally with PixiJS 8 from the same `DashboardSnapshot`: tiled floor, windows, lounge, kitchen, meeting room, two desk pods with eight indexed desks, plants and rugs. A bottom row of empty desks is decorative and does not add state.
- Agents are placed by `AgentCard.DeskIndex`; the persisted state drives the pose: Working types, Thinking floats dots, WaitingForApproval raises a hand and gets an amber bubble, Error is red, Done gets a green check, Idle has coffee. Name plaques and state chips stay on the desk apron so both pod rows remain legible.
- Clicking a desk selects the same agent as the board; the selected agent gets a lime ring, a marker and a larger bubble with the persisted `CurrentTask`. The office sidebar also selects that agent. A selection is page state shared by both modes and is preserved across refreshes.
- Office sidebar: read-state badge, online count, Working/Idle/Needs you counts and a Done tasks count, agent list with states, project name/branch/path/task counts, latest tasks with the newest persisted `TaskCard.LatestRun` evidence, OpenCode and supervisor status, and the existing `LoopPanel` (Start/Pause/Resume/Stop, queue depth and real loop state). A run entry shows status, attempt, verify badge (`verified`/`verify failed`/`no verify`), branch, short commit, failure reason and a link to `/runs/{id}`; a task without a run says `No run yet`.
- The office never invents meetings, leaderboard, chat, activity or branches. Room furniture is decoration; only agents, tasks, runs, project, OpenCode, supervisor and loop rows come from persisted state.
- Live refresh and read state are the board's. `Home` passes `SnapshotAt` and `LiveState` (`live`/`paused`/`unknown`) to the office; the toolbar badge and sidebar badge both show `Paused` after a failed read, never `Live`. The canvas payload includes the same `liveState` and `snapshotAt`. When the circuit is disconnected the canvas reports `Canvas offline`.
- The canvas is initialized once and then updated through `update(state)` without a remount; selection-only changes use `setSelection(id)`. A failed JS connection is reported as offline instead of throwing. Zoom (wheel and +/-), Fit, pan and resize are handled by the module.
- `/office-preview` is a standalone preview of the same `PixelOfficeView` with the same `IDashboardService` read policy, empty state and paused last-good behaviour. It is a documented alias/preview route, not a second office implementation.
- Limitations: the floor has eight interactive desk positions; agents beyond that range stay visible in the sidebar but are not drawn on the canvas. The sidebar is hidden below the `lg` breakpoint. Wider viewports constrain the 16:9 scene by height and pillarbox it with side margins; taller/narrower viewports letterbox it with top and bottom margins.

### Runs (M2.15 read-only history, M3 review actions)

- Read-only history at `/runs`: every persisted run newest first, with status, task, agent, attempt, started/ended, duration, cost, failure reason and the reviewer verdict/human decision badge. An empty database shows an empty state; no demo rows are invented.
- Detail at `/runs/{id:guid}`: task description and acceptance criteria, project, agent, attempt, session id, prompt, summary, diff stat, commit, worktree/branch, verify command/exit/stdout/stderr/duration, failure/feedback, reviewer verdict with findings and its verify/diff snapshot, the human decision with merge/prune evidence and the persisted `RunEvents` timeline ordered by `(CreatedAt, Id)`. Missing values render as `—`; an unknown run id uses the NotFound page.
- Review panel: reviewer verdict, summary, findings (`file:line`, severity, message), reviewer feedback, reviewer/session/commit and error code when the reviewer failed; the human decision with actor/time, merged commit/default branch, worktree pruned and branch deleted states, and a visible prune error. Approve/Reject controls appear only while the task is `Review`, the run is `Succeeded` and no human decision exists. The panel re-reads after every action and never shows an optimistic success.
- The board Review column and card show the reviewer verdict and decision badge with the finding count; the office sidebar shows the same persisted review state. Selecting a card opens the review panel in the run-detail sidebar.
- M3+ remaining action: replaying a finished run. The read-only pages do not render disabled controls for it.

### Settings (M3+)

- Projects, roles, agent instances, budgets, OpenCode servers, theme.
- Start/Pause/Stop the loop per project is available on the board from M2.12a; Settings will add the project-level configuration behind it.

## 12. Safety and budgets

- One git worktree per task run. Never let two coding agents share a checkout. The run worktree and branch are retained until review/merge; the human approve path prunes them only after a successful merge into the project default branch, and a reject keeps them for the retry.
- No autonomous merge, deploy or destructive command without a project policy and, by default, a human gate. M3's merge is a human action. It never auto-merges `main`/`master`, refuses a dirty or wrong-branch checkout, aborts a conflict and leaves the checkout clean.
- Provider keys stay in OpenCode's configuration. AgentAtrium never stores them.
- The app is a control surface for shell-capable agents. Do not expose it publicly without auth. LAN/VPN first. The loop control API (`/api/loop/...`) and the review API (`/api/runs/{id}/review...`) are unauthenticated in M3 and follow the same rule.
- Budgets: project and per-day hard stops are enforced by the supervisor before each claim. The project gate sums the persisted cost of terminal runs; the daily gate sums terminal runs started in the current UTC day. Both stop at or above the configured limit, use decimal arithmetic and persist `BudgetExhausted` with the limit and spend. Zero is a valid no-spend limit; a negative limit is invalid and is treated as an exhausted budget stop with an explicit detail. Per-task budgets and budget alerts are later work.
- The M2.17 preview (`agent-atrium.ibolya.cz`) is an explicitly temporary LAN/VPN-only exception: no app auth, no public route. The M5 auth boundary is required before any public exposure. The stack is managed by Komodo in the real deployment. It runs a dedicated, isolated OpenCode server with only the preview clone visible and a read-only model auth file; never the shared OpenCode container or its config directory.
- Kill switch: Stop detaches the supervisor, cancels the run and leaves the worktree for inspection.

## 13. Milestones

| Milestone | Scope | Exit criteria |
|---|---|---|
| **M0** | Solution, Blazor shell, Postgres, seed, board, office canvas, CI | Build green, tests green, dashboard renders |
| **M1** | OpenCode observer: sessions, events, tool calls, reconnect | A live session appears and updates without refresh |
| **M2** | Supervisor: claim, worktree, run, verify, retry, stop | Five seeded tasks drain to Done on a toy repo |
| **M3** | Review gate + human approvals + runs review actions | A successful run stays in Review with a persisted reviewer verdict; a human approves a local merge into the default branch and the worktree is pruned, or rejects with feedback that reaches the next prompt; a conflict/prune failure is typed and visible |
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
