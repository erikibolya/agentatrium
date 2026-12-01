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

- A run cannot move a task directly to `Done`: the executor's only transition is `Running -> Review`. M2's temporary policy completes a verified run from `Review` to `Done` (`Supervisor:AutoCompleteReview`, default true); M3 replaces it with a reviewer gate.
- A retry returns the task to `Ready` and records the attempt and feedback.
- `Attempts >= MaxAttempts` forces `Blocked` and requires a human.
- Every transition is persisted with a timestamp and an actor (supervisor, human, runner).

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
  review = run_reviewer(task, worktree)     # read-only reviewer session

  if verify.ok and review.approved:
    mark_review_or_done(task)
    open_pr_or_merge(worktree)              # policy per project
  else:
    retry_or_block(task, verify.feedback + review.feedback)
```

### Stop conditions

- The project has no claimable Ready task at all and no run is active.
- The project budget or the optional daily budget is exhausted.
- The loop deadline is reached.
- The last `MaxConsecutiveFailures` terminal runs that started since the current Start are all failures.
- A human presses Pause or Stop.
- A required approval is rejected.

A ready task held back by a retry backoff is **not** an empty queue. The loop asks the queue for the earliest `AvailableAt` across claimable Ready rows (status Ready and `Attempts < MaxAttempts`, the same predicate as the claim), returns `NoWork` while it is in the future and keeps polling; the next claim after the backoff runs the retry instead of stopping the project. A Ready row that is already due but was not claimed (another worker or a race) is also a wait, not a stop. A Ready row at or above its attempt limit is unclaimable and is ignored, so legacy or hand-repaired data cannot hold the loop in a backoff wait forever.

The queue-empty decision is a snapshot, not a reservation. With more than one supervisor, another worker can claim or requeue the last Ready row between the `GetNextReadyAtAsync` read and `TryStopAsync`; the stop is still written and the Ready task waits for the next Start. Queue invariants are not violated, and the intended deployment is one worker per project. Budget and deadline checks are likewise per tick rather than atomic with a claim.

Lease recovery is part of the supervisor, not a manual repair. On worker startup, before the first claim, and then every `Supervisor:RecoveryIntervalSeconds` (default 60), the worker calls `ITaskQueue.RecoverExpiredAsync` for the supervised project (the loop's project selection: the oldest project). The recovery timer is independent of `ProjectLoops`: it runs while the loop is Running, Paused or Stopped, because an expired lease left by a crashed worker must not keep a task Running forever just because a human stopped the loop. It never claims work and never touches another project. A failed attempt is logged, reported in `SupervisorState` as the latest recovery error and retried on the next interval; it does not stop the worker or the host. Recovery itself is the queue transaction in section 10: the orphan run becomes `Failed`/`LeaseExpired` with a `run.failed` event, its pending approvals expire, and the task returns to `Ready` after the 30-second recovery backoff (or is blocked at the attempt limit). A live lease and a Running row without a lease are untouched. The recovered task is claimable on the next tick after its backoff, as a new attempt with no duplicate run.

The gates run in a fixed order: deadline, budget, repeated failure. The first one that fires is persisted in `ProjectLoops.StopReason` (`LoopStopReason.Deadline`, `BudgetExhausted` or `RepeatedFailure`) with a human-readable `StopDetail`, the supervisor actor and the tick time, in one conditional update that never overwrites a human's pause or stop. A stop detail includes the deadline or the exhausted limit and spend.

Budget spend is the persisted cost of terminal runs (`Succeeded`, `Failed`, `TimedOut`, `Cancelled`) joined through the task's project. The project gate compares that total with `Project.BudgetUsd`; the daily gate compares the terminal-run cost started in the current UTC day with `Project.DailyBudgetUsd` when it is set. Both use decimal arithmetic and stop at equality, not only above it. Zero is a valid hard "no spend" budget; a negative project or daily limit is invalid and is treated as an exhausted budget stop with an explicit "invalid (negative)" detail, because no work can safely start under it. `AgentInstance.CostToday` is a display cache and is not the source of truth.

The repeated-failure gate orders terminal runs by `EndedAt ?? StartedAt` descending, then id, and considers at most `MaxConsecutiveFailures`. It only considers runs that started at or after `ProjectLoop.StartedAt`, the marker written by every human Start. A `RepeatedFailure` stop followed by Start therefore begins a fresh streak; the old failures remain durable history but cannot re-trigger the stop before the loop claims again. A `Succeeded` run resets the streak, non-terminal runs are skipped, and fewer terminal runs than the maximum are not yet a stop (unless the maximum is 1). A null start marker (legacy or hand-seeded row) falls back to the whole terminal history. A non-positive maximum from direct construction disables the gate; host options validation rejects it.

A task that leaves the queue for a reason other than success is persisted in `TaskItems.StopReason` (`TaskStopReason`) and `StopDetail`, so a retry prompt and the board can explain why.

Human loop transitions are durable and conditional: Start is allowed only from Stopped, Pause only from Running, Resume only from Paused, and Stop from Running or Paused. Start sets the deadline from `Supervisor:MaxLoopHours`; Pause keeps it; Resume shifts it forward by the paused duration so time spent paused does not consume the loop's wall-clock budget. Every transition records the actor and time, and a concurrent transition is reported as a conflict rather than overwritten.

### Definition of done

A task is done only when:

1. The agent reports completion.
2. The project's verify command exits 0 in the worktree.
3. The diff is non-empty and within the task's scope.
4. A read-only reviewer approves against the acceptance criteria.
5. Merge or deploy follows the project policy (human gate where required).

The run executor owns exactly one task transition: after a verified commit it moves the task
`Running -> Review` in the same lease-guarded transaction that marks the run `Succeeded`. M2.11's
`RunLifecycle` owns every transition after that: the temporary `Review -> Done` completion
(`Supervisor:AutoCompleteReview`, default true for M2), the failure/retry/block transition, and the
review verdicts that M3 adds in `Review`. A failure returns the task to `Ready` with
`RetryBackoffSeconds` until `Attempts >= MaxAttempts`, then blocks with a mapped `TaskStopReason`
(`HumanBlocked` for configuration failures). The lifecycle also updates the run's agent instance
(`Idle` for a retry or a completed review, `Error` for a block) and adds the persisted run cost
exactly once. The task's worktree and branch are retained after the run, success or failure, until
M3 removes the checkout after review/merge. The worktree is the review artifact; the executor never
deletes it.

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
| `TaskItems` | `Id`, `ProjectId`, `RoleId`, `Title`, `Description`, `AcceptanceCriteria`, `Status`, `Priority`, `Attempts`, `MaxAttempts`, `AvailableAt`, `LeaseOwner`, `LeaseUntil`, `StopReason`, `StopDetail` |
| `Runs` | `Id`, `TaskId`, `AgentInstanceId`, `OpenCodeSessionId`, `Status`, `Attempt`, `WorktreePath`, `BranchName`, `CommitSha`, `PromptText`, `UsageJson`, `DiffStat`, `VerifyCommand`, `VerifyExitCode`, `VerifyStdout`, `VerifyStderr`, `VerifyDurationMs`, `FailureReason`, `Feedback`, `StartedAt`, `EndedAt`, `CostUsd`, `Tokens`, `Summary` |
| `RunEvents` | `Id` (UUIDv7), `RunId`, `Type`, `PayloadJson`, `CreatedAt` |
| `ProjectLoops` | `Id`, `ProjectId` (unique), `Status`, `StopReason`, `StopDetail`, `StartedAt`, `DeadlineAt`, `UpdatedAt`, `UpdatedBy`, `LastHeartbeatAt` |
| `Approvals` | `Id`, `RunId`, `Kind`, `PayloadJson`, `Status`, `CreatedAt`, `DecidedAt` |

Queue claim (Postgres):

```sql
UPDATE "TaskItems"
SET "Status" = 'Running',
    "Attempts" = "Attempts" + 1,
    "LeaseOwner" = @worker,
    "LeaseUntil" = @leaseUntil,
    "StartedAt" = @now
WHERE "Id" = (
  SELECT "Id" FROM "TaskItems"
  WHERE "ProjectId" = @projectId
    AND "Status" = 'Ready'
    AND "AvailableAt" <= @now
    AND "Attempts" < "MaxAttempts"
  ORDER BY "Priority" ASC, "CreatedAt" ASC
  FOR UPDATE SKIP LOCKED
  LIMIT 1
)
RETURNING *;
```

`DapperTaskQueue.TryClaimAsync` runs that statement in a transaction and returns a `TaskClaim` with the task, its incremented attempt and the lease. Priority 1 is the highest; equal priorities go to the oldest `CreatedAt`. The project id is part of the query so the claim can use `ix_tasks_claim`, whose leading column is `ProjectId`.

After the claim every mutation is guarded by `"LeaseOwner" = @owner AND "Attempts" = @attempt`:

- `RenewAsync` moves `LeaseUntil` forward.
- `ReleaseAsync` returns the task to `Ready` and clears the lease and `StartedAt`.
- `RequeueAsync` returns it to `Ready` with a future `AvailableAt` (the retry backoff) and clears the lease and `StartedAt`.
- `BlockAsync` writes `Status = 'Blocked'`, `StopReason` and `StopDetail` and clears the lease.

A superseded owner or an older claim of the same task matches no row and changes nothing; the methods return `false`. `ReleaseAsync` and `RequeueAsync` block with `TaskStopReason.MaxAttempts` when the claim already used the last attempt, because a `Ready` row at the attempt limit could never be claimed again. `CountReadyAsync` counts only `Ready` rows whose `AvailableAt` has passed and whose attempts are not exhausted.

`RecoverExpiredAsync` takes the expired leases in one transaction with `FOR UPDATE SKIP LOCKED`, only for tasks that are still `Running` and have `LeaseOwner IS NOT NULL` and `LeaseUntil < now`. For each recovered task it marks the orphan non-terminal run `Failed` with `FailureReason = 'LeaseExpired'`, records a `run.failed` event in the same transaction, expires that run's pending approvals (`Status = 'Expired'`, `DecidedAt = now`), then requeues the task with `RecoveryBackoff` (30 seconds) or blocks it with `TaskStopReason.MaxAttempts` when `Attempts >= MaxAttempts`. Rows without a lease, such as the demo seed's `Running` tasks, are never touched.

The M2 schema adds the lease columns and the queue indexes:

- `ix_tasks_claim` on `("ProjectId", "Priority", "CreatedAt", "AvailableAt")` where the task is `Ready`.
- `ix_tasks_lease` on `("LeaseUntil")` where a lease exists.
- `ux_runs_active_task` allows at most one `Starting`, `Running` or `WaitingForApproval` run per task.
- `ux_runs_task_attempt` makes `("TaskId", "Attempt")` unique, so a retry always gets a new attempt number.
- `ix_runs_active` serves the active-run lookup.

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

### Runs (M2.15 read-only history, M3+ actions)

- Read-only history at `/runs`: every persisted run newest first, with status, task, agent, attempt, started/ended, duration, cost and failure reason. An empty database shows an empty state; no demo rows are invented.
- Detail at `/runs/{id:guid}`: task description and acceptance criteria, project, agent, attempt, session id, prompt, summary, diff stat, commit, worktree/branch, verify command/exit/stdout/stderr/duration, failure/feedback and the persisted `RunEvents` timeline ordered by `(CreatedAt, Id)`. Missing values render as `—`; an unknown run id uses the NotFound page.
- M3+ actions: review verdict, merge approval and replay of a finished run. The read-only pages do not render disabled controls for them.

### Settings (M3+)

- Projects, roles, agent instances, budgets, OpenCode servers, theme.
- Start/Pause/Stop the loop per project is available on the board from M2.12a; Settings will add the project-level configuration behind it.

## 12. Safety and budgets

- One git worktree per task run. Never let two coding agents share a checkout. The run worktree and branch are retained until review/merge; M3 prunes them after the merge decision.
- No autonomous merge, deploy or destructive command without a project policy and, by default, a human gate.
- Provider keys stay in OpenCode's configuration. AgentAtrium never stores them.
- The app is a control surface for shell-capable agents. Do not expose it publicly without auth. LAN/VPN first. The loop control API (`/api/loop/...`) is unauthenticated in M2 and follows the same rule.
- Budgets: project and per-day hard stops are enforced by the supervisor before each claim. The project gate sums the persisted cost of terminal runs; the daily gate sums terminal runs started in the current UTC day. Both stop at or above the configured limit, use decimal arithmetic and persist `BudgetExhausted` with the limit and spend. Zero is a valid no-spend limit; a negative limit is invalid and is treated as an exhausted budget stop with an explicit detail. Per-task budgets and budget alerts are later work.
- The M2.17 preview (`agent-atrium.ibolya.cz`) is an explicitly temporary LAN/VPN-only exception: no app auth, no public route. The M5 auth boundary is required before any public exposure. The stack is managed by Komodo in the real deployment. It runs a dedicated, isolated OpenCode server with only the preview clone visible and a read-only model auth file; never the shared OpenCode container or its config directory.
- Kill switch: Stop detaches the supervisor, cancels the run and leaves the worktree for inspection.

## 13. Milestones

| Milestone | Scope | Exit criteria |
|---|---|---|
| **M0** | Solution, Blazor shell, Postgres, seed, board, office canvas, CI | Build green, tests green, dashboard renders |
| **M1** | OpenCode observer: sessions, events, tool calls, reconnect | A live session appears and updates without refresh |
| **M2** | Supervisor: claim, worktree, run, verify, retry, stop | Five seeded tasks drain to Done on a toy repo |
| **M3** | Review gate + approvals + runs view | Rejected work returns with feedback; a human can approve a merge |
| **M4** | Budgets, sandbox, kill switch, notifications | A budget stop is recorded and visible |
| **M5** | Auth, Docker/Holly, replay, polish | Deployed behind auth with a documented runbook |

## 14. Testing

- Unit: state machines, prompt rendering, event normalization, budget math.
- Integration: Postgres via Testcontainers, EF migrations, queue claim with `SKIP LOCKED`.
- Contract: a fake OpenCode server that streams recorded events.
- E2E: create a task, start the loop, assert the task reaches Done, assert the diff and the run log.
- UI: board renders the seeded states; office canvas mounts and destroys cleanly; clicking a card selects the agent.

See `docs/TESTING.md` for the current inventory.

## 15. Open questions

- Should the supervisor own one session per task, or reuse a long-lived session per agent? Current bias: one fresh session per run for isolation and clean retries.
- Should the orchestrator be allowed to create tasks indefinitely? Current bias: no. A goal has a finite task list and a budget; new tasks require a human or a new goal.
- How much reasoning should the UI show? Current bias: summaries and tool calls, never raw chain-of-thought.
- Should the office be 2D only? Current bias: yes. 3D is expensive and less legible.
