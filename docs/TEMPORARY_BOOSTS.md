# Temporary capacity boosts — design note

Status: accepted for the current milestone. This note is the ADR-style durable record for
time-boxed and task-set temporary capacity.

## Context

The roster-derived pool is permanent by design: a hire changes the long-lived roster, its hiring
projection and its fixed cost baseline. A human still needs a short burst for a deadline or a known
batch of tasks without pretending those workers are permanent employees. The physical worker also
has a finite number of OpenCode lanes (run + review + live), so a boost that over-opens sessions
would recreate the old `createSession` timeout instead of adding capacity.

## Decision

Add a project-scoped `TemporaryBoost` aggregate with three modes:

- **Duration** — ends at a chosen instant. The board offers 15/30/60/120 minutes; the API accepts
  any minute value in the configured range.
- **TaskSet** — stores an immutable snapshot of task ids at start. The boost ends when every task in
  the snapshot is `Done`, `Blocked` or `Cancelled`, or when a human stops it. Tasks created after the
  snapshot are never inserted into it and cannot be claimed by its temporary agents.
- **Auto** — the human chooses only a bounded duration and a ceiling, never a role or count. The
  durable auto scheduler reads the claimable work by role on every supervisor/worker wake and on the
  reaper's bounded interval, and adds an externalist only where a role has waiting tasks without an
  available agent. It reuses an existing idle externalist before creating another, stops at the same
  deadline/stop boundary as a duration boost, and completes when no claimable work remains.

A boost creates ordinary `AgentInstance` rows with `TemporaryBoostId` set (named externalists, with
the chosen role, avatar and a desk) and never edits a permanent agent. Every permanent-roster read
excludes rows with a non-null `TemporaryBoostId`:

- the hiring projection and metrics agent counts,
- the project directory agent count,
- role capacity evidence used by hiring.

A permanent hire still needs a genuinely free desk, so the Hire dialog previews the same desk the
save will use: permanent agents and active temporary externalists both occupy their desks (the
unique `(ProjectId, DeskIndex)` index enforces it). Only the capacity projection and the
duplicate-name check ignore the temporary rows.

Project Settings renders a running boost's externalists in a separate read-only block and never as
editable roster rows, so a human cannot rename, re-role, re-desk or delete one mid-boost. The same
rule keeps the permanent surfaces honest:

- the Hire dialog's capacity projection and duplicate-name check use the permanent roster only
  (its desk preview does count active externalist desks, so it agrees with the save),
- the Settings "Add an agent" form prefills the next desk above both the permanent roster and the
  active externalists, so its prefilled submit cannot collide with a temporary desk,
- the "cannot remove the last agent" guard counts permanent agents only,
- a generated externalist name never blocks a permanent hire.

The actual scheduler still counts active temporary agents, so a boost is additive capacity.

## Capacity policy

The pure `TemporaryBoostPlanner` is the single source of the decision:

1. Take the worker's reported OpenCode lane capacity (`Workers.OpenCodeLaneCapacity`, run + review +
   live). When no worker has reported it, use the conservative documented default (8). The worker
   runtime derives that width from its hardware recommendation, so the boost cap and the scheduler's
   hardware session cap agree.
2. Reserve the reviewer/QA lane first. A boost can never take that lane.
3. Subtract every permanent agent and every active temporary agent from the remaining work lanes.
4. Cap the request by the per-boost limit, the project's active-temporary limit and the worker's
   remaining lanes.
5. If another project has claimable Ready work, also cap the boost at this project's fair share of
   the worker's work lanes after its permanent agents. A boosted project can grow, but it cannot
   take another ready project's guaranteed share.
6. Return the granted count and a human-readable warning. The board shows the warning; the service
   does not open sessions the worker cannot serve.

The same plan feeds the preview/estimate API and the start path, so the visible constraints and the
created rows cannot disagree. The start path runs the preview and the insert in one transaction
under the same transaction-scoped advisory lock (`temporary-boost-auto`) that the auto scheduler,
the stop path and the reaper take, so two concurrent requests — or a start and an auto pass in two
projects sharing a worker — cannot both spend the same remaining lane; the second sees the first
commit and is capped or refused honestly.

### Auto capacity

Auto mode does not invent a second capacity system: it feeds the same planner with a different
"requested" value. It reads the claimable Ready work grouped by role with the exact queue claim
predicate, subtracts the agents of that role that could actually claim the waiting work and are idle
right now (no `Running` claim and no active run), and turns the remainder into per-role demand.
`DistributeDemand` grants the plan's total round-robin across the roles in highest-priority order,
never above a role's own deficit.

An agent is only "available" when the claim predicate would let it take the work. Permanent and
duration/auto externalists can claim any task of their role, but a task-set externalist can claim
only a task in its own immutable snapshot. The scheduler therefore counts idle task-set agents only
while their snapshot still contains claimable work of the same role, capped by the distinct tasks
they can consume. An idle task-set externalist no longer masks demand for a Ready task outside its
snapshot, and an unstaffed role cannot be left waiting behind an agent that is unable to claim it.

An auto boost may also start with zero granted externalists when all work lanes are already taken
(e.g. only the reviewer/live lane is left). It stays `Active` and the next supervisor/reaper pass
staffs the waiting role as soon as capacity appears; starting it empty is honest, whereas refusing
it would force the human to watch the dialog for a free lane.

The planner then applies the unchanged rules: the reviewer/live lane is reserved, permanent and
active temporary agents are deducted from the work lanes, the ceiling and the per-project temporary
limit cap the boost, and another ready project keeps its fair share. The scheduler runs in a
transaction under `pg_advisory_xact_lock('temporary-boost-auto')`, the same lock every other
capacity writer takes, so a duration/task-set start, the supervisor wake, the reaper and a human
stop are serial. It re-reads the persisted boost and its deadline inside that lock; an expired or
stopped boost can never gain an agent.

Several auto boosts may be active in one project. A pass reads that project's claimable demand once,
then hands the deficit to the active boosts in creation order, capped by each boost's remaining
`Ceiling`. The worker lane, per-project temporary and fair-share counters are incremented in memory
after every creation (pending rows are not visible to the next SQL read), so a second boost cannot
spend a lane the first already took; it only staffs demand the earlier boosts left.

`TemporaryBoost.Ceiling` is the hard maximum live externalists for an auto boost. `GrantedAgents`
and `Roles` are recomputed from the persisted live externalists after each pass, so the dialog and
the office show the actual composition rather than the request.

## Queue guard

The PostgreSQL claim joins the temporary agent to its boost:

- the boost must be `Active` and not past `ExpiresAt`,
- an `Auto` boost's agent may claim any claimable task for its role (like `Duration`), but only
  while the boost is active and inside its deadline,
- a `TaskSet` boost's agent may claim only a task id in its jsonb snapshot.

`RunExecutor` applies the same rule when it chooses the run's agent, so a second selection path
cannot hand a temporary agent work outside the snapshot. A stopped/expired/completed boost therefore
stops new claims immediately; in-flight runs keep their session and may finish. Because the queue
reserves one agent atomically with the claim, a boost that ends between that claim and the run
assignment keeps the reserved externalist eligible for that single run: the claim was granted before
the boundary, and failing it with `AgentMissing` would block the human's task. Cleanup retains the
agent row for exactly that window.

## Lifecycle and cleanup

`TemporaryBoostReaper` evaluates all active boosts at startup and every 15 seconds. It uses only the
persisted row:

- a duration or auto boost past `ExpiresAt` becomes `Expired`,
- a task-set boost whose snapshot is entirely terminal becomes `Completed`,
- an auto boost with no claimable work left and no externalist run in flight becomes `Completed`,
- a human stop writes `Stopped` first.

Ending a boost writes an audit event and deactivates its agents. Agents with no run history are
deleted, which releases the desk. Agents with run history are retained (the run rows need them),
moved to a reserved high desk range and given `TemporaryUntil = now`; they no longer contribute
capacity or appear in the office. A single stop or reaper pass can end several boosts before it
saves, so parked desks are handed out by an in-memory cursor per project rather than re-reading the
stored maximum; two retained boosts can never collide on the unique desk index. Restart recovery is
the same evaluation over the same rows, not process memory.

The board keeps one aggregate temporary-capacity card above the task tabs and the office floats the
same card over the canvas; both read the same dashboard snapshot, so neither can invent a boost the
board does not have. The card shows the aggregate count, the duration countdown, auto mode or the
task-set progress bar (`done / total`, remaining) and the human-readable cap warning. Its single
Stop action asks for confirmation and, like the dialog, stops every active boost in the project
(`StopAsync(projectId, null, ...)`), because the card sums the agents of all active boosts; stopping
only the first would hide the control while the other kept claiming work. With more than one active
boost the card says so and the button reads "Stop all". An expired duration boost reads `Expired`
rather than a negative countdown, and an empty active list renders no card at all, so the empty state
is the absence of capacity rather than a card claiming zero. The office overlay is absolutely
positioned at a fixed 360 px and capped by the canvas width, so starting, expiring or stopping a
boost never resizes the floor and the card can never stretch across it or hide the floor label. A
reader without `HireAgent` sees neither the card nor the Boost action.

The dialog's active block shows the live counts by role and the worker capacity actually in use:
physical lanes, the reviewer/live reserve, the used work lanes and the free remainder. Auto mode
therefore reads the same numbers the planner uses instead of a second estimate. Escape and a
backdrop click close the dialog, Escape first cancels the destructive stop confirmation, and every
control carries an accessible name. `wwwroot/js/boost-dialog.js` traps Tab inside the modal and
returns focus to the Boost or Manage control that opened it when the dialog closes. The office marks
every externalist with `data-temporary`, a visible `TEMP` plaque on the canvas and a TEMP chip in the
shared team panel; an expired or stopped externalist disappears from both because the dashboard and
office read only agents whose boost is active and whose `TemporaryUntil` has not passed. The
permanent Hire action keeps its lime control and the temporary Boost action keeps its amber one, so
a hire that changes the roster cannot be mistaken for capacity that expires.

## Audit and API

`TemporaryBoosts` records mode, status, requested/granted counts, role mix, snapshot, warning,
boundary and timestamps. `TemporaryBoostEvents` is an append-only UUIDv7 ledger (`boost.created`,
`boost.capped`, `boost.started`, `boost.stopped`, `boost.expired`, `boost.completed`,
`boost.cleaned`).

The HTTP surface is:

- `GET /api/boost/{projectId}` — active and recent boosts,
- `GET /api/boost/{projectId}/preview` — extra slots, role mix, worker cap, reviewer reserve, fair
  share, task-set size, waiting-task demand and estimated duration/cost. `mode=auto` takes
  `minutes` and `ceiling` and needs no `roleId`/`count`,
- `POST /api/boost/{projectId}` — start. `mode=auto` takes `ceiling` and an empty/omitted `roles`
  list,
- `POST /api/boost/{projectId}/stop` — stop one boost or every active boost.

The auth model is enforced on the server, not only in the component:

- reading a boost needs `Read` on the project,
- previewing, starting and stopping need `HireAgent`, which `ProjectAccessService` grants only to
  an administrator; a regular project member cannot be granted it, even with `CanReview`,
- the board renders the Boost action only when the same `CanManage` decision allows it.

A refused call returns the standard project-access response (404 for a project the caller may not
see, 403 for a member without the capability), so a boost cannot be started by a regular member or
an unauthenticated caller through the API.

## Runbook

### Start a duration boost

1. Open the project board or office and choose **Temporary boost**. The same dialog is available
   from either surface; both read the same dashboard snapshot.
2. Keep **Duration**, choose the role, the externalist count and 15/30/60/120 minutes, then read
   **Preview / estimate**. The preview is the planner's real answer: extra slots, role mix, worker
   lane total, reviewer reserve, fair share and the cap warning.
3. Choose **Start boost**. If the request exceeds the work lanes or the project's fair share, the
   dialog and the board card show the capped count and the reason. The service creates only the
   granted rows; do not raise a worker cap or the per-boost limit to silence the warning.

Equivalent API:

```bash
curl -b cookies.txt -H 'Content-Type: application/json' \
  -X POST "http://127.0.0.1:5188/api/boost/<projectId>" \
  -d '{"mode":"duration","roles":[{"roleId":"<roleId>","count":4}],"minutes":30}'
```

### Start a task-set boost

Choose **Task set**, either snapshot every claimable task or select tasks, then start. The ids are
written once to `TemporaryBoosts.TaskSetTaskIds`; a task created later is never inserted and a
temporary agent cannot claim outside the snapshot. The boost ends only when every snapshot task is
`Done`, `Blocked` or `Cancelled`, or when a human stops it.

### Stop now

The card's **Stop now** asks for confirmation, then stops every active boost in the project. The API
is `POST /api/boost/<projectId>/stop` (optionally `?boostId=<id>`). The status is written before
cleanup: new claims stop immediately, in-flight runs may finish, unstarted externalists are deleted
and the desk is released. An externalist with run history is retained, moved to the reserved high
desk range and marked `TemporaryUntil = now` so it no longer contributes capacity.

### Expiry and restart

- At `ExpiresAt` the queue stops handing new work to the boost even before the reaper writes
  `Expired`. The reaper runs immediately at startup and every 15 seconds.
- After a process restart the persisted boost row, its deadline, its snapshot and its temporary
  agents are the source of truth. The startup pass must not create a second externalist or desk; if
  it did, that is a blocker, not something to hide by widening the cap.
- To inspect a running installation:

```sql
select "Id", "Status", "Mode", "GrantedAgents", "ExpiresAt" from "TemporaryBoosts";
select "DisplayName", "DeskIndex", "TemporaryBoostId", "TemporaryUntil" from "Agents" order by "DeskIndex";
select "Type", "Actor", "CreatedAt" from "TemporaryBoostEvents" order by "CreatedAt";
```

- A live externalist has an active boost and `TemporaryUntil` in the future. A retained one has a
  terminal boost and `TemporaryUntil` at or before now. No `TemporaryBoostId` may appear on a
  permanent roster row, and no permanent agent's name, role, desk or cost may change.

### Authorization

`GET /api/boost/{projectId}` needs project `Read`. Preview, start and stop need `HireAgent`, which is
administrator-only. A member receives 403, a caller outside the project receives 404 and an
anonymous caller receives 401. The board hides the Boost action from the same decision.

## Verification

Verified on 2026-12-10 against a running ASP.NET Core host, a fresh PostgreSQL 17 database and an
**authenticated scripted OpenCode v2 HTTP worker**. The worker enforced HTTP Basic auth on every
request and recorded each request and response. It implements the app's real OpenCode adapter path
(create session, agent/model, prompt, wait, messages, stats, diff, permissions, interrupt and SSE)
but is not a model-backed OpenCode server, so provider latency, model quality and token/cost
variance are not claimed by this pass.

- `dotnet build AgentAtrium.slnx` — 0 errors.
- `dotnet test AgentAtrium.slnx --no-build` — 2228 passed, 0 failed, 0 skipped (8 m 5 s), exit 0,
  after the final code change; the only later edits are documentation.
- Duration: an 8-lane worker with six permanent agents granted **1 of 4** requested externalists and
  returned the visible cap warning. Three Ready tasks were then claimed by Milo, Sol and
  `Externist 7`; all three runs reached `Succeeded` with verify exit 0 and a real diff, and the
  temporary run is persisted against the temporary agent id. The authenticated worker recorded one
  create-session per run, all HTTP 200, with no 401, 429 or timeout. Review sessions also
  authenticated and completed; the reviewer lane was reserved in every preview.
- Worker caps: at 8 lanes the preview for a further externalist granted zero; with the 12-lane
  worker and all 11 work lanes used, the start was refused with `Capped at 0 of 1 ...`; the dialog
  showed `0 extra slot(s)` and a visible disabled **Start boost** button. The cap was never raised
  to hide a timeout.
- Fair share: a one-agent project and a zero-agent project both held Ready work; each requested two
  externalists and both were granted two, while the six-agent project was capped at zero. The four
  temporary externalists filled exactly the remaining work lanes, the reviewer/live lane stayed
  reserved, and a further request in either active project returned zero free lanes. Stopping both
  boosts restored each project to its permanent roster.
- Task set: a three-task snapshot stayed `Active` when later tasks appeared; the temporary
  externalist claimed only snapshot tasks, and an idle temporary externalist did not claim a
  low-priority task outside its snapshot. Marking the snapshot tasks terminal wrote `Completed` and
  `Cleaned`, removed the externalist and left the late tasks to permanent agents.
- Expiry: with a boundary three seconds after four tasks were claimed, the temporary externalist's
  in-flight run started before the boundary and succeeded after it; the reaper wrote `Expired` and
  `Cleaned`, retained the temporary agent at a high desk with `TemporaryUntil`, and tasks created at
  the boundary were claimed only by permanent agents.
- Stop now: the dialog confirmation and the API both wrote `Stopped` first, audited
  `boost.stopped` + `boost.cleaned`, released the desks and removed the externalists. An externalist
  with run history was retained off the permanent desks with `TemporaryUntil`.
- Restart: killing and restarting the app against the same database kept an active boost and the
  same two externalist ids on the same desks, created no duplicate agent or desk, and the restarted
  supervisor claimed work normally; the persisted deadline later expired the boost cleanly.
- Authorization: a normal member read the boost (200) but received 403 from preview, start and stop;
  the member's board HTML had no boost action, and anonymous calls returned 401.
- Permanent surfaces: the six permanent rows kept their ids, names, roles, desks and null
  `TemporaryBoostId`; roles, models and `Projects.BudgetUsd = 25.00` were unchanged, and the
  settings page showed only the permanent agents.
- One cosmetic empty-state defect was found and reported as a follow-up: a task-set preview with no
  claimable task falls back to the default mode/worker labels (`Duration mode`, `8 lanes (default)`)
  beside the correct "No claimable task exists to snapshot." message. Start is disabled and no
  session is opened; no verified boost path is affected.
- Auto mode remains covered by the focused `TemporaryBoostAutoTests` / `TemporaryBoostPlannerTests`
  / `TemporaryBoostFlowTests` / `TemporaryBoostApiTests` / `TemporaryBoostServiceTests` /
  `SupervisorWorkerTests` / `PixelOfficeViewRenderingTests` suites: two-role demand creates only the
  needed externalists and reuses them, no work creates none and completes, the worker cap prevents
  oversubscription, fair share and the reviewer lane stay intact, deadline/stop cleanup removes the
  agents, restart resumes from persisted rows, and the permanent roster is unchanged.

Evidence screenshots at 1440 x 900, with captions, are in `.agentatrium/evidence/manifest.json`;
the full running-app table and the automated-fence list are in `docs/TESTING.md` section 11.
The same folder keeps the authenticated worker request log, the persisted claim rows, the boost
audit ledger and the empty permanent-roster diff as raw evidence.

## Consequences

- The permanent roster, hiring projection and fixed cost baseline are unchanged by a boost.
- A boost is bounded by the physical worker and the reviewer lane rather than a compiled-in global
  concurrency number.
- Fair share still distributes the whole pool; a boost raises the pool additively instead of giving
  one project an unbounded monopoly.
- A very small lane (one or two sessions) leaves no room for a boost after the reviewer reserve and
  the permanent roster; the preview says so instead of queueing a session that would time out.
