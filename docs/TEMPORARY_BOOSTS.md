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

Add a project-scoped `TemporaryBoost` aggregate with two modes:

- **Duration** — ends at a chosen instant. The board offers 15/30/60/120 minutes; the API accepts
  any minute value in the configured range.
- **TaskSet** — stores an immutable snapshot of task ids at start. The boost ends when every task in
  the snapshot is `Done`, `Blocked` or `Cancelled`, or when a human stops it. Tasks created after the
  snapshot are never inserted into it and cannot be claimed by its temporary agents.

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
under a transaction-scoped advisory lock, so two concurrent requests cannot both spend the same
remaining lane; the second sees the first commit and is capped or refused honestly.

## Queue guard

The PostgreSQL claim joins the temporary agent to its boost:

- the boost must be `Active` and not past `ExpiresAt`,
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

- a duration boost past `ExpiresAt` becomes `Expired`,
- a task-set boost whose snapshot is entirely terminal becomes `Completed`,
- a human stop writes `Stopped` first.

Ending a boost writes an audit event and deactivates its agents. Agents with no run history are
deleted, which releases the desk. Agents with run history are retained (the run rows need them),
moved to a reserved high desk range and given `TemporaryUntil = now`; they no longer contribute
capacity or appear in the office. A single stop or reaper pass can end several boosts before it
saves, so parked desks are handed out by an in-memory cursor per project rather than re-reading the
stored maximum; two retained boosts can never collide on the unique desk index. Restart recovery is
the same evaluation over the same rows, not process memory.

The board keeps one aggregate temporary-capacity card. Its single Stop action stops every active
boost in the project (`StopAsync(projectId, null, ...)`), because the card sums the agents of all
active boosts; stopping only the first would hide the control while the other kept claiming work.
With more than one active boost the card says so and the button reads "Stop all".

## Audit and API

`TemporaryBoosts` records mode, status, requested/granted counts, role mix, snapshot, warning,
boundary and timestamps. `TemporaryBoostEvents` is an append-only UUIDv7 ledger (`boost.created`,
`boost.capped`, `boost.started`, `boost.stopped`, `boost.expired`, `boost.completed`,
`boost.cleaned`).

The HTTP surface is:

- `GET /api/boost/{projectId}` — active and recent boosts,
- `GET /api/boost/{projectId}/preview` — extra slots, role mix, worker cap, reviewer reserve, fair
  share, task-set size and estimated duration/cost,
- `POST /api/boost/{projectId}` — start,
- `POST /api/boost/{projectId}/stop` — stop one boost or every active boost.

The auth model is enforced on the server, not only in the component:

- reading a boost needs `Read` on the project,
- previewing, starting and stopping need `HireAgent`, which the auth model reserves for an
  administrator or a project member the owner deliberately allowed to manage the roster,
- the board renders the Boost action only when the same `CanManage` decision allows it.

A refused call returns the standard project-access response (404 for a project the caller may not
see, 403 for a member without the capability), so a boost cannot be started by a regular member or
an unauthenticated caller through the API.

## Verification

Verified on 2026-12-09 after merging the current `dev` (auth model, worker hardware capacity)
into the boost branch:

- `dotnet build AgentAtrium.slnx` — exit 0, 0 errors.
- `dotnet test AgentAtrium.slnx` — 2026 passed, 0 failed, 0 skipped (11 m 27 s). This includes
  the duration, task-set, worker-cap, fair-share, reviewer-lane, restart-recovery, stop-now,
  cleanup and audit tests listed in `docs/TESTING.md`.
- Manual restart check: an active task-set boost was started in the running app, the process was
  stopped and started again against the same database, and the boost was still active and visible
  with its externalist and remaining snapshot task. Stopping it removed the externalist, restored
  the permanent six-agent roster and released its desk. Evidence images are in
  `.agentatrium/evidence/`.

## Consequences

- The permanent roster, hiring projection and fixed cost baseline are unchanged by a boost.
- A boost is bounded by the physical worker and the reviewer lane rather than a compiled-in global
  concurrency number.
- Fair share still distributes the whole pool; a boost raises the pool additively instead of giving
  one project an unbounded monopoly.
- A very small lane (one or two sessions) leaves no room for a boost after the reviewer reserve and
  the permanent roster; the preview says so instead of queueing a session that would time out.
