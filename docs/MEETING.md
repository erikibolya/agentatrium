# MEETING — research, comparison and decision

Status: **decided**. AgentAtrium does not orchestrate meetings in Office v2. The `MEETING` room on
the pixel floor is decoration, labelled as decoration, and the product never reports a meeting it
did not persist.

Decision date: 2026-12-03. Scope: Office v2 and the current task/reviewer product. This is a
documentation decision, not a schema change. Revisit only under the criteria in section 8.

Companion document: `docs/OFFICE_V2_SPEC.md`.

## 1. Decision in one paragraph

My Virtual Office has a real meeting system: agents start one-on-one or group meetings, walk to a
desk or the ten-seat table, end with a summary and action items, and the office lists active and
historical meetings. AgentAtrium has no meeting entity, no meeting API, no meeting UI and no
meeting event. Its coordination is a deterministic task queue plus a review gate: a run produces a
commit and verify evidence, a read-only reviewer returns a structured verdict, and a human
approves or rejects the merge. Adding a second, conversational scheduler now would invent state,
duplicate the review path and weaken the definition of done. Therefore v2 keeps the meeting room as
**set dressing** with explicit copy, and a future meeting feature is allowed only when a persisted
meeting entity and a real product need exist.

## 2. What AgentAtrium does today

The relevant contracts are in `docs/SPEC.md` and `docs/DEVELOPMENT_LOOP.md`:

- **Task lifecycle** (`docs/SPEC.md` section 6): `Backlog -> Ready -> Running -> Review -> Done`,
  with `Blocked` and `Cancelled`. The executor's only transition is `Running -> Review`.
- **Supervisor loop** (section 8): a deterministic `BackgroundService` claims a `Ready` task,
  creates one worktree, starts one OpenCode session, waits, collects the result, runs the verify
  command, commits and moves the task to `Review`. It stops on queue empty, budget, deadline,
  repeated failure or a human stop. It does not ask a model to keep going.
- **Review gate** (section 8, "Review gate"): a read-only reviewer session runs in the retained
  worktree, checks that `HEAD` and the dirty state did not change, and returns a structured
  verdict (`approve`/`reject`, summary, findings, feedback) stored on an `Approval` row with
  `Kind="review"`. The verdict is evidence, not the decision.
- **Human decision**: a human approves or rejects. Approve merges the approved commit into the
  project default branch with `--no-ff`, moves `Review -> Done` and only then prunes the worktree
  and branch. Reject returns the task to `Ready` (or `Blocked` at the attempt budget) with the
  reviewer findings and human feedback in the next prompt.
- **Budgets and evidence**: project and daily budget gates, `RunEvents`, `RunDetail`, verify
  stdout/stderr/exit, diff stat, commit, branch, worktree, cost and tokens are persisted. The
  board, the shared left project panel and `/runs/{id}` read the same state.

There is no `Meeting` entity, table, migration, endpoint, event type, sidebar card, nav item or
meeting seed row. The only occurrences of the word are the canvas label `drawMeetingRoom()` in
`web/src/office-pixel.ts`, one seeded task's acceptance-criteria text that mentions a meeting room
(`src/AgentAtrium.Infrastructure/Data/AtriumSeeder.cs`), and documentation that calls the room
decoration (`docs/OFFICE.md` section "Scene and behaviour", `docs/SPEC.md` section 11 "Office").
None of those is a meeting record. That is the baseline the decision must preserve.

## 3. Research: the My Virtual Office meeting system

Reference: **My Virtual Office**, `https://github.com/eliautobot/my-virtual-office`, README and
`app/server.py`, read on **2026-12-03** at the version the README advertises (**0.13.1**).
Licence: **AGPL-3.0**. The project is a self-hosted 2D/3D pixel office for AI agents.

### 3.1 What the meeting feature is

From the README section "Meetings":

- **One-on-one meetings** happen at a desk; **group meetings** happen around the meeting table,
  which has **10 seats** (5 per side).
- Meetings are started by **agents** with the built-in `VirtualOffice-Meetings` skill, through
  `POST /api/meetings/create`, or with `app/update_status.py`.
- The **Meetings window** lists active meetings and the history with summaries, including the
  **Office life morning stand-ups**.
- Meeting status is visible on the dashboard; agents have a `meeting` presence state.

### 3.2 The server contract (observed)

The meeting skill in `app/server.py` (`_vo_meetings_skill_content`) documents the agent-facing
flow:

```bash
# read
curl -sS {office_url}/api/meetings/active
curl -sS {office_url}/api/meetings/history

# create
curl -sS -X POST {office_url}/api/meetings/create \
  -H 'Content-Type: application/json' \
  -d '{"topic":"Topic","purpose":"Why we are meeting","kind":"discussion","organizer":"YOUR_AGENT_ID","participants":["YOUR_AGENT_ID","OTHER_AGENT_ID"]}'

# end
curl -sS -X POST {office_url}/api/meetings/end \
  -H 'Content-Type: application/json' \
  -d '{"id":"MEETING_ID","endedBy":"YOUR_AGENT_ID","summary":"What happened","resolution":"Decision/outcome","actionItems":["Next step"]}'
```

The skill's own rules are: always end with a useful summary; do not create a meeting for casual
one-off messages.

`_handle_meeting_create` validates and stores one active meeting with:

- `id`, `topic` (required, 200 chars), `purpose` (1000 chars), `kind` (slug, default
  `discussion`), `type` (`1on1` or `group`, inferred from the participant count);
- `organizer` and `participants`/`agents` (at least **two** valid agent keys, deduplicated, max
  50);
- `status: "active"`;
- a rules object: `{ "mode": "discussion-not-work", "endWhen": "purpose-complete",
  "resumeStateAfterEnd": "working-or-idle" }`.

`_handle_meeting_end` requires a **summary** (up to 8000 chars), and optionally `resolution`,
`endedBy`, `actionItems` (max 50) and per-agent `responses` (max 50). It marks the record
`completed`, stamps `endedAt`, removes it from the active list, and appends it to
`_meetingHistory`. The history keeps the **last 50** records. `append_meeting_history` lets the
Office life stand-up write a completed record without an active meeting.

The records live in the office's status/meetings file, next to presence. `gateway_presence`
receives the active list and the office renders the `meeting` presence. This is a separate store
from the Projects/task board.

### 3.3 What is good about it

- **Legibility.** Active vs history, participants, organizer, purpose and a summary are all
  visible; the room and the state agree.
- **Explicit semantics.** `discussion-not-work`, `endWhen: purpose-complete` and
  `resumeStateAfterEnd: working-or-idle` prevent a meeting from becoming a permanent state.
- **A durable close.** Ending requires a summary; resolution and action items make the meeting
  useful afterwards.
- **Honest movement.** Agents walk to the table/desk; the meeting is a visible, persisted record,
  not an animation.
- **Agent-initiated.** The `VirtualOffice-Meetings` skill lets agents coordinate without a human
  opening a dialog.

### 3.4 What does not transfer to AgentAtrium

- **Licence.** My Virtual Office is AGPL-3.0. Its code, schema, skill text, UI, sprites, furniture,
  fonts, sounds and layouts are prohibited by `docs/OFFICE_V2_SPEC.md` section 3. Nothing in this
  document is copied into AgentAtrium; it is factual research with a citation.
- **Free-text output.** A summary is prose. AgentAtrium's definition of done is a commit, a verify
  exit code, a structured reviewer verdict and a human decision. A meeting summary cannot replace
  any of those.
- **Agent-initiated scheduling.** In My Virtual Office an agent can create a meeting. In
  AgentAtrium the supervisor is deterministic; an agent that can schedule its own meeting is a
  second scheduler with no budget gate, no lease and no stop condition.
- **Separate store.** The meeting record is a status-file list, not a task row. AgentAtrium would
  need a new entity, migration, API, auth surface, retention and UI before it could show a real
  meeting.
- **No verification/merge.** A meeting action item is text. It does not create a task, a run, a
  reviewer verdict or a merge. Coordination would still have to fall back to the existing task
  flow.

## 4. Comparison with the AgentAtrium task/reviewer flow

| Dimension | My Virtual Office meetings | AgentAtrium task + reviewer flow |
|---|---|---|
| Unit of coordination | A meeting (topic, purpose, participants, summary). | A task and one or more runs. |
| Trigger | Agent skill, `POST /api/meetings/create`, `update_status.py`. | Human/ orchestrator writes a `Ready` task; the deterministic supervisor claims it. |
| Participants | Agent keys at a desk or a 10-seat table. | One agent instance (`role × project`) per run. |
| Lifecycle | `active -> completed`; history last 50. | `Backlog -> Ready -> Running -> Review -> Done`, plus `Blocked`/`Cancelled`; attempts, leases, retry backoff. |
| Output | Free-text summary, resolution, action items, responses. | Commit, diff stat, verify command/exit/stdout/stderr, run events, summary, usage, cost. |
| Evidence | The meeting record in a status file. | `RunEvents`, `RunDetail`, `Approval Kind="review"` with a structured verdict and findings. |
| Decision | Organizer/agent ends the meeting; a human may read it later. | Read-only reviewer verdict as evidence; a **human** approves/rejects; the reviewer is not the decision. |
| Merge/deploy | None. | Human-approved local `--no-ff` merge into the default branch; prune only after merge; never `main`/`master`. |
| Budget | None. | Project and daily hard stops before each claim; cost persisted per run. |
| Failure handling | A summary can be missing until end; the meeting just stays active. | Typed failure reasons, retries, attempt budget, lease recovery, repeated-failure stop. |
| Office truth | Presence includes `meeting`; the room shows the meeting. | No meeting state; the floor shows desks, agents, tasks and runs. |
| Licence | AGPL-3.0. | MIT. |

The important difference is not the room. It is **what counts as done**. A meeting produces a
conversation; AgentAtrium produces a verified, reviewed, human-approved change. The second is the
product.

## 5. Decision: no meeting orchestration now

**AgentAtrium does not add meeting orchestration, a meeting entity, a meeting API, a meeting
skill, stand-ups, meeting history or a meeting presence state in Office v2.**

Reasons:

1. **There is no meeting entity.** Persisting one is a schema migration, a store, an API, an auth
   surface, retention and a UI. None of that exists, and inventing it in a view task would violate
   the repository's "no invented state" rule.
2. **The deterministic loop already coordinates.** The supervisor owns claim, worktree, run,
   verify, review and stop conditions. A meeting would be a second scheduler with no lease, no
   budget gate and no deterministic stop.
3. **The review gate is stronger than a meeting summary.** `Review` already collects the
   structured verdict and findings; the human decision already merges or rejects. A meeting would
   either duplicate that evidence or bypass it.
4. **A free-text meeting cannot satisfy the definition of done.** It has no commit, no verify
   exit, no diff, no structured verdict and no merge. Calling a task "done" after a meeting would
   be a product lie.
5. **The office must stay honest.** The floor renders `DashboardSnapshot`. If no meeting is
   persisted, drawing attendees, a live meeting or a "0 meetings" card would invent state. The
   honest representation of "no meeting feature" is decoration with explicit copy.
6. **The reference is AGPL and not portable.** My Virtual Office's meeting code, schema and UI are
   AGPL-3.0; its assets are prohibited. Even a clean-room meeting feature would need a product
   case, not a copy of another product's room.
7. **The goal acceptance criteria require it.** The Office v2 goal requires an honest projection
   of persisted state, no invented activity and a meeting decision that forbids invented meetings.
   This decision is the direct consequence (section 7).

### What we do instead

- Coordination of work is the task board and the supervisor queue.
- Quality is the reviewer verdict plus the human decision.
- The office shows the real roster, desks, states, tasks and run evidence.
- If a future need is genuinely conversational (for example a design trade-off that cannot be
  expressed as a task), it must first become a persisted, bounded entity with a product owner,
  not a canvas animation.

## 6. The MEETING room is decoration

The room stays because a believable office has one and because it balances the floor. It is not a
feature. The following rules are part of the v2 design and must be implemented with the room:

### 6.1 Exact copy

- **Wall sign:** `MEETING` with a smaller `DECORATION` sub-label. The sub-label is visible at Fit,
  not only on hover.
- **Room tooltip / accessible description:**
  `Meeting room — decoration only. AgentAtrium does not schedule or record meetings.`
- **Office legend / first-run info:**
  `Rooms are decoration. Coordination happens in tasks and review.`
- **If the room is a hotspot** (optional): activating it shows only the sentence above; there is no
  panel, no list, no count and no action. The recommended implementation is no hotspot at all.

### 6.2 Forbidden copy and UI

The room, the sidebar, the stats and the page must not show:

- `No meetings today`, `0 meetings`, `Next meeting`, `Upcoming`, `Calendar`, `Schedule`,
  `Stand-up`, `Minutes`, `Attendees`, `Join`, `Start meeting`, `Meeting history`.
- A meeting count, a meeting card, a meetings tab, a meeting filter or a meeting badge.
- An agent walking into the room, sitting in a meeting chair, or a speech bubble in the room.
- A paper plane, a calendar prop or a clock labelled "meeting".
- A "0" that implies a tracked-but-empty feature. Absence of a feature is not an empty list.

### 6.3 Behaviour

- No `meeting` value in `AgentState`, `RunEvent` or `DashboardSnapshot`.
- No pathfinding target in the meeting room; idle actions never use the meeting table.
- No meeting endpoint, no agent skill, no `POST /api/meetings/*` equivalent.
- The room is not a selection target and cannot open a detail view.
- The room's chairs stay empty; the whiteboard stays a generic sketch (no invented agenda).
- The room may be visible in screenshots and marketing; the caption calls it decoration.

### 6.4 Tests

When the room copy is implemented:

- The rendered office contains the exact wall sign/label copy.
- The accessible description matches section 6.1.
- The canvas payload has no meeting field; the snapshot has no meeting row; the API has no meeting
  route.
- No sidebar/stat/nav string from the forbidden list appears.
- A snapshot-only render with zero tasks still shows no meeting count or meeting empty state.
- An agent never appears in the meeting room in a deterministic scene fixture.

## 7. Consistency with the Office v2 goal acceptance criteria

The goal's acceptance criteria are the contract this decision must not break. The mapping:

| Goal acceptance criterion | How this decision satisfies it |
|---|---|
| Art licence policy: CC0/MIT/commercial-use only, record source/author/licence/attribution, exclude AGPL, non-commercial and My Virtual Office assets. | The research cites My Virtual Office but imports nothing. The room is original procedural art. The policy is in `docs/OFFICE_V2_SPEC.md` section 3 and explicitly prohibits AGPL, non-commercial and all My Virtual Office assets. |
| Desk count equals the agent roster; grows by `DeskIndex`; no empty or decorative desks. | The meeting room contains no desk, so it cannot add a desk or a fake seat. The chairs are furniture, not desks. `docs/OFFICE_V2_SPEC.md` section 4 removes the v1 `OPEN DESK` row and fixes the count rule. |
| Name + role plaques on every desk. | The meeting room has no desk and therefore no plaque; every real desk is covered by section 4.4. The room label is a room sign, not an agent plaque. |
| Seeded, deterministic idle catalogue, resets on `AgentState`/`StateChangedAt`, presentation-only. | The meeting room is not an idle action. The catalogue in section 5 has no `meeting` entry, and idle actions never target the meeting room. |
| Working/thinking/waiting/error/done poses from persisted `AgentState`. | There is no `meeting` state to map. The pose table in section 6 has exactly the persisted enum values; the room never changes an agent's pose. |
| Live desk: click a working agent, real transcript sections, bounded polling, offline/error/no-session honesty, same `DashboardSnapshot`. | The live desk has no meeting section and no meeting data source. The room is not clickable; the close-up reads only the same snapshot, run detail and transcript. Absence of a meeting is not a "meeting" empty state. |
| MEETING decision cites the reference, is consistent with the goal, forbids invented meetings. | This document cites My Virtual Office's README and `app/server.py`, compares it with the task/reviewer flow, decides no orchestration, and mandates the decoration copy in section 6. |

## 8. When to revisit

A meeting feature may be reconsidered only when **all** of these are true:

1. A **persisted `Meeting` entity** exists (or is designed and approved) with: project, topic,
   purpose, organizer, participant agent ids, start/end, status, a bounded transcript/event
   reference, summary, resolution and action items. It has a migration, retention and an auth
   boundary.
2. There is a **product need that tasks and review cannot express**: for example a multi-agent
   design deliberation whose output must be a durable, bounded artifact before tasks are written.
   "It looks nice in the office" is not a need.
3. The trigger is **deterministic**: a human starts it, or the supervisor starts a bounded
   deliberation with a budget and a stop condition. Agents do not get an unbounded second
   scheduler.
4. The meeting output is **verifiable or convertible**: it produces tasks, findings or a decision
   that enters the existing review/human gate. A free-text summary alone is not a decision.
5. The office can show it **honestly** from the persisted entity: active/history, participants,
   summary, action items and a real empty state. Only then does the meeting room become a live
   view, not decoration.
6. The implementation is **clean-room** under the MIT repository; no My Virtual Office code,
   schema, text, sprite, furniture, font or layout is used. The licence policy still applies.
7. The repository's `docs/SPEC.md`, `docs/ARCHITECTURE.md` and `docs/TESTING.md` are updated with
   the entity, lifecycle, endpoints, security and tests before the UI is built.

Until all seven hold, the room stays decoration and the answer to "can agents meet?" is "no; they
coordinate through tasks and review."

## 9. Consequences

- No meeting table in the data model, no migration, no API, no skill, no supervisor branch.
- No meeting card, count, history, stand-up or attendee list in the office or the board.
- The office keeps a visually balanced room and a one-line explanation; the explanation is part of
  the UI acceptance tests, not a comment.
- The task/reviewer flow remains the only coordination and decision path. A future meeting feature
  must integrate with it, not replace it.
- Reviewers should reject any change that adds a meeting count, a fake attendee, a meeting bubble
  or a "No meetings" empty state without the entity from section 8.

## 10. References

- My Virtual Office repository: `https://github.com/eliautobot/my-virtual-office` (AGPL-3.0),
  README sections "Meetings", "Office life", "Projects", "Office editor"; read 2026-12-03.
- My Virtual Office server: `https://github.com/eliautobot/my-virtual-office/blob/main/app/server.py`
  — `_vo_meetings_skill_content`, `_handle_meeting_create`, `_handle_meeting_end`,
  `_append_meeting_history_record`; read 2026-12-03.
- My Virtual Office product page: `https://myvirtualoffice.ai` (feature list and licence summary).
- AgentAtrium task lifecycle and review gate: `docs/SPEC.md` sections 6 and 8.
- AgentAtrium office contract: `docs/OFFICE.md`, `docs/SPEC.md` section 11.
- AgentAtrium development loop and definition of done: `docs/DEVELOPMENT_LOOP.md`.
- Office v2 art, licence, desk, idle pose and live desk direction: `docs/OFFICE_V2_SPEC.md`.
