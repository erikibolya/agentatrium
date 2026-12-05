# AgentAtrium — project archive and delete lifecycle

Status: specified, not implemented. This document is the contract for the `/projects` cards and
the `/settings/{projectId}` Danger zone. It adds no runtime behaviour by itself.

Related reading: `docs/SPEC.md` §4 (core concepts), §10 (data model), §11 (UI) and §12 (safety);
`docs/ARCHITECTURE.md` for the worktree, branch and queue implementation.

## 1. Scope and terms

A **project** is the existing `Projects` row: a repository, a default branch, a worktree root, a
verify command and a budget.

A project is **active** when `Project.LifecycleState = Active`. It is **archived** when
`LifecycleState = Archived`. It is **deleting** while a confirmed permanent delete is between its
request and the removal of its rows (`LifecycleState = Deleting`). A deleted project has no
`Projects` row.

A deleting project is always in exactly one of three sub-states, classified only from the
`Projects` row (section 5.7): **in progress** (a delete worker is alive), **stalled** (the worker
died without recording an error) or **failed** (`DeleteError` is set).

| Term | Meaning in this document |
|---|---|
| **Board default** | The active project the board and the office open when no project is explicitly selected. It is never an archived or deleting project. |
| **Project switcher** | The control that changes the current project. It lists active projects only. |
| **Live lease** | A `TaskItems` row with `Status = Running`, `LeaseOwner IS NOT NULL` and `LeaseUntil > now`. An expired lease is not live; normal lease recovery owns it. |
| **Active run** | A `Runs` row in `Starting`, `Running` or `WaitingForApproval`. |
| **Active OpenCode session** | A recorded run session for this project that OpenCode reports as running or waiting for approval. |
| **Delete heartbeat** | `Projects.DeleteHeartbeatAt`, advanced by the delete worker after every artifact and at least every 10 seconds. It is the only evidence that a delete is still alive. |
| **Stalled delete** | `LifecycleState = Deleting`, `DeleteError IS NULL` and a delete heartbeat older than 60 seconds. The worker is gone; no step failed and no project row was removed. |
| **Workspace artifacts** | The worktrees, local `atrium/<taskId>` branches, `.atrium/evidence/<runId>` folders and `.atrium/intake/<taskId>` folders that AgentAtrium created for the project. The repository checkout is **not** a workspace artifact. |
| **Worker command** | Any supervisor or runner operation that can mutate project state or the filesystem: claim, lease renewal, worktree create/remove, setup, verify, OpenCode session create/prompt/interrupt, reviewer pass. |
| **Lifecycle-aware claim** | A `TaskItems` claim that takes a `FOR SHARE` lock on the project's `Projects` row and grants work only while `LifecycleState = Active` (section 5.8). Archive and delete rely on it; without it a claim can start work after the safety checks. |

### 1.1 Lifecycle states

```
Active --archive--> Archived --restore--> Active
Active --delete--> Deleting --cleanup + row removal--> (gone)
Archived --delete--> Deleting --cleanup + row removal--> (gone)
Deleting --cleanup failure--> Deleting (DeleteError set; retry only)
Deleting --heartbeat stops, no error--> Deleting (stalled; retry only)
```

Only `Active` and `Archived` are user-selectable states. `Deleting` is an internal, hidden state
used to make a permanent delete crash-safe; it is never offered as a board default, is never listed
in the project switcher, and exposes only the deletion status and, when stalled or failed, a retry.
`Deleting` has no direct transition to `Archived` or `Active`.

## 2. Requirement map

Every goal in the task card maps to a decision, exact copy and automation handle below.

| # | Goal | Concrete decision | Copy IDs | Test IDs |
|---|---|---|---|---|
| 1 | Entry points on `/projects` cards and `/settings/{projectId}` Danger zone | Card overflow menu and Danger zone buttons; archived cards expose Restore instead of Archive | `COPY_MENU_*`, `COPY_DANGER_*` | `project-card-menu`, `project-danger-zone`, `danger-archive-project`, `danger-delete-project` |
| 2 | Archive versus permanent delete in user language | Section 4 table: archive is reversible and keeps all history; delete removes the project row and named artifacts, but never the repository checkout | `COPY_ARCHIVE_*`, `COPY_DELETE_*` | `project-archive-dialog`, `project-delete-dialog` |
| 3 | Confirmation flow, exact name, replacement picker | One confirm for archive; case-sensitive name for delete; required replacement choice only when deleting the last active project | `COPY_DELETE_NAME_*`, `COPY_DELETE_REPLACEMENT_*` | `project-delete-name`, `project-delete-confirm`, `project-delete-replacement` |
| 4 | Refusal states for active runs, live leases and OpenCode sessions | Section 6: all blockers are collected and shown; no partial action; exact copy per reason | `COPY_BLOCKER_*` | `project-lifecycle-blocker` |
| 5 | File and branch policy | Section 8 table; delete validates and removes only recorded project paths; repository checkout is never deleted | `COPY_DELETE_REMOVED_*`, `COPY_DELETE_KEPT_*` | `project-delete-removed`, `project-delete-kept` |
| 6 | Owner/human-only rule and explicit human actor | Section 7: UI-only actions; server stamps `human`; no agent, supervisor or API path; audit receipts record the human actor | `COPY_HUMAN_ONLY_*` | `danger-human-only`, `project-lifecycle-audit` |
| 7 | Archived visibility and restore path | Section 9: archived filter, badge and read-only banner; Restore from card or Danger zone; loop stays stopped | `COPY_ARCHIVED_*`, `COPY_RESTORE_*` | `project-card-archived-badge`, `project-card-restore`, `project-archived-banner` |
| 8 | Keyboard, ARIA and `data-testid` contract | Section 10: native controls, roving menu focus, modal focus trap, live regions and stable test IDs | `COPY_ARCHIVE_CONFIRM`, `COPY_DELETE_CONFIRM`, `COPY_RESTORE_CONFIRM` | `project-archive-confirm`, `project-delete-confirm`, `project-restore-confirm`, Section 10.3 list |

Supplementary decisions required by goals 2 and 4 (not separate task-card bullets): a delete whose
worker dies before Phase C is **stalled**, not silently in progress. Section 5.7 defines the
heartbeat, the three deleting sub-states, the exact copy and the retry entry point. Section 5.8
defines the claim side of the safety story: a claim takes the project's `FOR SHARE` lock and may
only start work while the project is `Active`, so archive/delete cannot race a claim into starting
work. Their handles are `project-card-deletion-status`, `project-delete-progress`,
`project-delete-stalled`, `danger-retry-delete` and `project-delete-retry-dialog`, all listed in
section 10.3; the claim rule is asserted by persisted-state tests, not by UI copy.

Every test ID named in this document appears verbatim in the section 10.3 table; the table is the
single source of truth for the automation contract.

## 3. Entry points

### 3.1 `/projects` cards

The projects page has a page heading, an `Active` / `Archived` filter and a card grid. Each card
shows the project name, default branch, repository path, budget, active/archived status, task and
run counts.

- Every **active or archived** card has an overflow button labelled `Project actions`
  (`aria-label="Project actions for {project}"`). The menu never triggers the card link.
- An **active** card menu contains `Archive project` and `Delete project permanently`.
- An **archived** card menu contains `Restore project` and `Delete project permanently`; it does
  not offer `Archive project`.
- A **deleting** project never appears in the project switcher, the board/office default or the
  `Active` filter. Under `/projects?filter=archived` it appears at the top of the grid as a status
  card (`data-testid="project-card-deletion-status"`, `data-state="deleting"`, `data-kind`,
  `data-phase`) with three variants, all read-only and all reached without a menu:
  - **in progress** (`data-kind="in_progress"`): badge `COPY_STATUS_DELETING_PROGRESS`, phase line
    `COPY_DELETE_PROGRESS_DETAIL`, no archive, delete or retry action. One link,
    `COPY_MENU_VIEW_DELETE` (`View deletion status`), opens `/settings/{projectId}`.
  - **stalled** (`data-kind="stalled"`, no `DeleteError`): badge `COPY_STATUS_DELETING`
    (`Deletion did not finish`), body `COPY_DELETE_STALLED_BODY` and one action,
    `COPY_DELETE_RETRY` (`Retry deletion`), which opens `/settings/{projectId}`.
  - **failed** (`data-kind="failed"`, `DeleteError` set): badge `COPY_STATUS_DELETING`, the
    persisted error rendered as `COPY_DELETE_RETRY_ERROR` and the same `Retry deletion` action.
- A deleting card has no overflow menu. The card never retries a delete itself: `Retry deletion`
  only navigates, and the request is sent from the Danger zone after the retry confirm in section
  5.7. A stale page that posts a retry while the delete is alive gets the already-running refusal.
- Menu actions open the dialogs from section 5. They never act immediately, even when the project
  is already stopped.
- The card itself opens the active project board. An archived card opens the read-only project
  overview (`/projects/{projectId}`), not the live board.

Cards use `data-testid="project-card"` plus `data-project-id` and `data-state` (`active`,
`archived`, `deleting`).

**Styling** follows the existing dark UI and adds no new palette. Cards, the deletion status card
and the Danger zone panel use the board's card surface (`rounded-2xl border border-white/10
bg-white/[0.02]`; inner rows `rounded-xl border border-white/10 bg-white/[0.03]`). Dialogs use the
same surface family on the app background (`rounded-2xl border border-white/10 bg-[#0b0f17]
shadow-2xl`) over a `bg-black/60` backdrop. The destructive confirm and the Danger zone's delete
button use the existing Stop tone (`border-red-300/30 bg-red-300/10 text-red-100`, hover
`bg-red-300/20`); archive/restore use the ordinary `border-white/10 bg-white/[0.02]` tone. Body
text is `text-slate-300`/`text-slate-400`, headings `text-white`, and archived/deleting state is
always also text, never colour alone.

### 3.2 `/settings/{projectId}` Danger zone

The settings page ends with one Danger zone section:

- Heading: `Danger zone`.
- Description: `Archive is reversible. Delete is permanent. Both actions are recorded with the
  human actor.`
- Active project: `Archive project` and `Delete project permanently` buttons.
- Archived project: `Restore project` and `Delete project permanently` buttons; the archived
  banner and archived date also appear at the top of the page.
- Deleting project — the Danger zone shows exactly one of the three sub-states from section 5.7,
  never an archive, restore or delete button:
  - **in progress**: `project-delete-progress` with `COPY_STATUS_DELETING_PROGRESS`,
    `COPY_DELETE_PROGRESS_DETAIL`, `COPY_DELETE_PROGRESS_COUNTS`, `COPY_DELETE_PROGRESS_NOTE`,
    the delete start time, and `danger-retry-delete` rendered disabled (`aria-disabled="true"`).
    The page re-reads the row every 5 seconds; on completion it redirects to `/projects` and
    announces `COPY_DELETE_SUCCESS`.
  - **stalled**: `project-delete-stalled` with `COPY_STATUS_DELETING`,
    `COPY_DELETE_STALLED_BODY`, the last heartbeat time (or `COPY_DELETE_NO_HEARTBEAT` when the
    row never recorded one) and an enabled `Retry deletion` (`danger-retry-delete`).
  - **failed**: `project-delete-stalled` with `COPY_STATUS_DELETING`, the persisted `DeleteError`
    rendered as `COPY_DELETE_RETRY_ERROR` and an enabled `danger-retry-delete`.
  - Both retry variants open the retry dialog in section 5.7; there is no inline retry and no
    second `Danger zone` section.
- The buttons open the same dialogs as the cards; there is no second confirmation implementation.
- A static human-only note is always present (see section 7).

Test IDs: `project-settings-page`, `project-danger-zone`, `danger-archive-project`,
`danger-delete-project`, `danger-restore-project`, `danger-retry-delete`,
`project-delete-progress`, `project-delete-stalled`, `project-lifecycle-status`,
`project-lifecycle-audit`, `danger-human-only`.

### 3.3 What is not an entry point

No button, link, agent tool, MCP tool, supervisor method or `/api` route archives or deletes a
project. `LoopPanel` has no lifecycle action. The OpenCode adapter cannot issue one. A future API
would need the M5 auth boundary and an owner role; until then the only surface is the two Blazor
routes above.

## 4. Archive versus permanent delete

| User question | Archive | Delete |
|---|---|---|
| What happens to the loop? | It stops. A `Running` or `Paused` loop becomes `Stopped`, recorded as a human stop. No new claim, session, setup, verify or review pass starts. | It stops before cleanup. A delete cannot begin while a live run, lease or session exists. |
| Can the action be undone? | Yes. Restore returns the project to active. | No. The project row and the named artifacts are removed. |
| Tasks, runs, agents, approvals | Kept exactly as they are, read-only. | Removed with the project. |
| Worktrees and `atrium/<taskId>` branches | Kept. No git mutation. | Removed after path validation. |
| `.atrium/evidence/<runId>` and `.atrium/intake/<taskId>` | Kept. | Removed. |
| OpenCode sessions | Stored session IDs retained; no session is started or deleted. | Refused while any recorded session is active; external OpenCode history is kept, stored IDs are removed with the run rows. |
| Repository checkout | Kept. | **Kept. Never deleted, never cleaned, never reset.** |
| Switcher and board default | Hidden from both. | Removed from both; replacement rule applies when it was the last active project. |
| Audit | `project.archived` with actor `human`. | `project.delete_requested` (plus `project.delete_retried` on every retry) and `project.deleted` with actor `human`; content-free audit receipts survive. |

Archive is the normal "stop working on this, keep the history" action. Delete is the irreversible
"remove this project from AgentAtrium" action. The UI never uses the word "remove" for archive and
never presents archive as a form of delete.

## 5. Confirmation flow

### 5.1 Common dialog rules

- One shared modal component is used from both entry points.
- The title is the dialog's accessible name; the description is `aria-describedby`.
- The destructive button is never pre-focused. Archive, restore and delete-retry focus `Cancel`;
  delete focuses the name input.
- `Escape`, the close button and `Cancel` close the dialog without a request while `busy` is
  false. While a request is running, `Escape` and outside clicks do nothing, both buttons are
  disabled and the dialog has `aria-busy="true"`.
- The page behind the dialog is inert and the dialog traps focus.
- On close, focus returns to the control that opened it. On success, focus moves to the page
  heading and the success message is announced in a `role="status"` region.
- A blocker, name mismatch or request failure is never a silent no-op; it is visible text with
  `role="alert"`.
- A failed action changes nothing. The UI re-reads the persisted project state after every
  request and never shows an optimistic archived/deleted state.

### 5.2 Archive dialog

Title (`COPY_ARCHIVE_TITLE`), body (`COPY_ARCHIVE_BODY`), kept list (`COPY_ARCHIVE_KEPT_*`), note
(`COPY_ARCHIVE_NOTE`) and buttons (`COPY_ARCHIVE_CANCEL`, `COPY_ARCHIVE_CONFIRM`). One confirm is
enough; there is no typing step.

On confirm, in one database transaction:

1. Re-check the human actor, the project is `Active` and no blocker from section 6 exists.
2. Lock the project row (`SELECT … FOR UPDATE` on `Projects`) **first**, then re-read the active
   runs and live leases inside that same transaction. Reading them before the lock or from the
   dialog's snapshot proves nothing. Section 5.8 defines the claim side of this handshake: a
   supervisor claim takes a `FOR SHARE` lock on the same row before it updates `TaskItems` and
   claims nothing unless the project is still `Active`. Whichever transaction takes the row first
   wins; the other either sees the new lease (archive refuses with `live_lease`) or the new
   `Archived` state (claim returns no task).
3. Stop the loop if it is `Running` or `Paused`: `Status = Stopped`, `StopReason =
   StoppedByHuman`, `StopDetail = "Project archived by human."`, `UpdatedBy = human`.
4. Set `LifecycleState = Archived`, `LifecycleChangedAt = now`, `LifecycleChangedBy = human`.
5. Append `project.archived` with the artifact counts and actor `human`.

Task, run, approval and agent rows are not changed. A task in `Review` stays in `Review`; its
approve/reject controls are hidden while the project is archived and return after restore. A
reviewer gate already in flight is a blocker (active OpenCode session), so archive never cuts a
live reviewer off. "Read-only history" is a product/UI rule: AgentAtrium exposes no edit, run,
review or lifecycle mutation for the project and writes no task or run row. It does not change
permissions on disk and does not rewrite the retained files.

### 5.3 Delete dialog

The dialog is ordered: blockers, last-active replacement, `What will be removed`, `What will be
kept`, name input, buttons. It is scrollable on small screens; the name input and the buttons stay
reachable at 360 px width.

- Title (`COPY_DELETE_TITLE`) and body (`COPY_DELETE_BODY`).
- Removed list (`COPY_DELETE_REMOVED_HEADING`, seven `COPY_DELETE_REMOVED_*` lines) uses live counts
  from the snapshot. Counts are read at open and re-read before the request; the dialog shows the
  new counts if the project changed.
- Kept list (`COPY_DELETE_KEPT_HEADING`, three `COPY_DELETE_KEPT_*` lines).
- The name field (`COPY_DELETE_NAME_LABEL`, `COPY_DELETE_NAME_HINT`) compares `Ordinal` after
  trimming leading and trailing whitespace. Internal spaces, punctuation, case and accents must
  match. The confirm button stays disabled until the comparison succeeds and any required
  replacement is chosen.
- Mismatch copy (`COPY_DELETE_NAME_ERROR`) appears after the first edit and is associated with the
  input by `aria-describedby`; the input gets `aria-invalid="true"` only while the value is
  non-empty and wrong.
- Buttons: `COPY_DELETE_CANCEL` and `COPY_DELETE_CONFIRM`. Pressing Enter in the name input
  submits only when the name matches and the replacement rule is satisfied; otherwise it shows the
  same inline error and sends nothing.
- Success copy (`COPY_DELETE_SUCCESS`) is announced and the page redirects to `/projects`.

### 5.4 Last active project and the replacement picker

A project is the **last active project** when it is the only project with
`LifecycleState = Active` (ignoring projects already `Deleting`).

- If at least one other active project exists, no picker is shown. The board default falls back to
  the most recently opened other active project; if there is no browser selection, the oldest
  other active project by `CreatedAt`.
- If the target is the last active project, the delete dialog shows the required replacement
  picker (`COPY_DELETE_REPLACEMENT_LABEL`, `COPY_DELETE_REPLACEMENT_BODY`). It lists the other
  non-deleting projects plus the explicit empty option (`COPY_DELETE_REPLACEMENT_EMPTY`, which
  leaves the atrium with no active project and shows the empty-atrium screen). Because the target
  is the only `Active` project, **every other non-deleting project is `Archived`**: the picker
  renders those with `COPY_DELETE_REPLACEMENT_ARCHIVED` and `data-archived="true"`, and there is
  no "(active)" choice because none can exist when the picker is shown. An active option is a
  contract violation, not a missing state. Choosing an archived project restores it to `Active` in
  the same final transaction as the delete.
- The picker is a render-time decision that Phase A re-checks, not a client-side guarantee. If the
  target is no longer the last active project when the request arrives, the replacement is not
  required and is ignored. If a chosen archived replacement became `Active` in the meantime, it is
  accepted as-is without a restore; if it became `Deleting` or was removed, the section 5.7
  fallback applies. The dialog does not live-refresh its option list, so these changes are handled
  by that server re-check rather than by a new option appearing while it is open.
- No option is preselected. `COPY_DELETE_CONFIRM` stays disabled until the human picks one; the
  helper text `COPY_DELETE_REPLACEMENT_REQUIRED` explains why. Selecting an archived project
  announces `COPY_DELETE_REPLACEMENT_RESULT` (`The board will open {replacement} after the
  delete.`); selecting the explicit empty option announces `COPY_DELETE_REPLACEMENT_EMPTY_RESULT`
  (`The board will show the empty-atrium screen after the delete.`) in the same `role="status"`
  region. The two announcements are exhaustive, so every picker choice produces exactly one
  announced result and no choice is silent.
- If the target is the last active project and the only option is `Leave the atrium empty`, that
  option still requires an explicit click. Deleting the only project is allowed; the product does
  not fabricate a replacement.
- Archive never shows the picker. Archiving the last active project is allowed and leaves the
  empty-atrium screen, because archive is reversible.

### 5.5 Restore dialog

Archived cards and the Danger zone open one confirm (`COPY_RESTORE_TITLE`, `COPY_RESTORE_BODY`,
`COPY_RESTORE_CANCEL`, `COPY_RESTORE_CONFIRM`). Restore:

1. Re-checks actor `human` and `LifecycleState = Archived`.
2. Sets `LifecycleState = Active`, `LifecycleChangedAt = now`, `LifecycleChangedBy = human`.
3. Appends `project.restored`.
4. Does **not** start the loop. The loop stays `Stopped` until the human presses Start.
5. Changes no task, run, approval, agent, worktree, branch, evidence or intake row.

If the atrium had no active project, the restored project becomes the board default. Otherwise the
current board default is unchanged.

### 5.6 Delete execution order and failure semantics

A delete is not one vague "delete everything" call. It has three phases, and each phase is
idempotent so a crash can be retried from the Danger zone.

**Phase A — validate and quiesce (database transaction).**

1. Validate actor `human`, exact name and replacement choice.
2. Collect blockers; any blocker aborts with no change.
3. Validate every artifact path (section 8). Any path escape or foreign worktree aborts with no
   change.
4. Lock the project row (`SELECT … FOR UPDATE`) as the **first** statement, then re-check no live
   lease and no active run inside the same transaction, exactly as in section 5.2 step 2 and
   section 5.8. Without the lock-first order a claim committed between the check and the state
   change would start work whose rows and artifacts Phase B/C then removes.
5. Stop the loop as in archive.
6. Set `LifecycleState = Deleting`, `DeleteRequestedAt`, `DeletePhase = Cleanup`,
   `DeleteHeartbeatAt = now`, `DeleteError = null`, and write the artifact inventory and counts
   into the `project.delete_requested` audit payload. The inventory is the retry input: no later
   phase reads paths or ids from a browser request.

**Phase B — workspace cleanup (filesystem, then git).**

1. Remove each recorded project worktree with `git worktree remove --force`, then
   `git worktree prune`. A missing path is already clean and is skipped.
2. Delete each recorded local branch with `git branch -D <exact recorded name>`. Never touch a
   remote branch, the default branch, `main`/`master`, or the current `HEAD`.
3. Remove `.atrium/evidence/<runId>` for the recorded run IDs and
   `.atrium/intake/<taskId>` for the recorded task IDs.
4. Write `DeleteHeartbeatAt = now` after every removed artifact and at least every 10 seconds, so
   a slow worktree removal never looks dead. Phase B success sets `DeletePhase = Rows` and writes
   the heartbeat again.

A failure here sets `DeleteError` and keeps the project `Deleting`. No project row is removed, so
the human can retry or ask an operator to inspect the path. The error copy is
`COPY_DELETE_RETRY_ERROR`.

**Phase C — remove rows (database transaction).**

Delete in child-first order: `Approvals`, `RunEvents`, `Runs`, `TaskItems`, `Agents` (the EF entity
is `AgentInstance`; the table is `Agents` in `docs/SPEC.md` §10), `ProjectLoops`, then `Projects`.
Restore the chosen archived replacement to `Active` in the same transaction. Append
`project.deleted` with the project name, id, counts, replacement and actor `human`. Audit rows have
no foreign key to the deleted project, so the receipts survive.

Only Phase C makes the project permanently gone. A crash after Phase A and before Phase C leaves a
`Deleting` project that section 5.7 reports as **in progress** while its heartbeat is fresh and as
**stalled** afterwards; the retry skips missing artifacts and finishes. A crash during Phase A
rolls back, because no filesystem change has happened yet.

### 5.7 Delete progress, stall detection and retry

These are the only three states a `Deleting` project can be observed in, and the classification is
read from the `Projects` row alone — never from an in-memory job list, a log line or an optimistic
client flag.

| Condition | `data-kind` | What the human sees | Retry offered |
|---|---|---|---|
| `DeleteError IS NOT NULL` | `failed` | `COPY_STATUS_DELETING` plus `COPY_DELETE_RETRY_ERROR` | Yes |
| `DeleteError IS NULL` and `DeleteHeartbeatAt > now - 60s` | `in_progress` | `COPY_STATUS_DELETING_PROGRESS` plus the phase and counts | No |
| `DeleteError IS NULL` and `DeleteHeartbeatAt <= now - 60s` | `stalled` | `COPY_STATUS_DELETING` plus `COPY_DELETE_STALLED_BODY` | Yes |
| `DeleteError IS NULL` and `DeleteHeartbeatAt IS NULL` | `stalled` | `COPY_STATUS_DELETING` plus `COPY_DELETE_STALLED_BODY` | Yes |

The third and fourth rows are the same `stalled` state. A null heartbeat is never `in_progress`: it
means no delete worker ever recorded a beat, so nothing proves the delete is alive. Every reader
(the Danger zone, the card status, the retry update) must therefore test null explicitly, because
`NULL <= @staleBefore` is unknown, not true.

Timing constants: `DeleteHeartbeatInterval = 10s`, `DeleteStalledAfter = 60s`; the retry predicate
uses `@staleBefore = @now - DeleteStalledAfter`. The threshold is six missed heartbeats, so a
legitimately slow git operation is never reported as stalled. A process killed between Phase B and
Phase C stops beating and becomes `stalled` after at most 60 seconds; it is never reported as
`in_progress` forever.

**In progress is not retryable, and the server says so.** The Danger zone renders
`danger-retry-delete` disabled while `data-kind="in_progress"`. If a retry request still arrives —
second tab, stale page, double submit — the server changes nothing and returns
`COPY_DELETE_ALREADY_RUNNING` with `data-reason="delete_in_progress"` in `project-lifecycle-error`
and HTTP 409. A project that is not `Deleting` returns the same refusal path with the race copy.

**Retry is one confirm, not a second name typing.** The original confirmation, exact name and
artifact inventory are already persisted in `project.delete_requested`; asking for the name again
would imply the first delete might not have happened. `Retry deletion` opens a dialog
(`project-delete-retry-dialog`, title `COPY_DELETE_RETRY_TITLE`, body `COPY_DELETE_RETRY_BODY`,
`COPY_DELETE_CANCEL`, confirm `COPY_DELETE_RETRY_CONFIRM`) that names the project, states the
cleanup is safe to repeat and repeats that the repository checkout is kept. Cancel is focused; the
common dialog rules in section 5.1 apply. The confirm runs one transaction whose first statement is
the conditional update below; that update is the only concurrency control and takes the row lock.
Inside the same transaction, after the lock is held, the server re-checks actor `human`,
`LifecycleState = Deleting` and that no active run or live lease exists; a blocker found there
rolls the transaction back (the heartbeat write is discarded, nothing applied) and uses the
section 6 blocker list and copy, so a resurrected worker is refused rather than half-deleted.
Checking the lease before the lock would repeat the archive race that section 5.8 closes:

```sql
UPDATE "Projects"
SET "DeletePhase" = 'Cleanup', "DeleteHeartbeatAt" = @now, "DeleteError" = NULL
WHERE "Id" = @id
  AND "LifecycleState" = 'Deleting'
  AND (
        "DeleteError" IS NOT NULL
        OR "DeleteHeartbeatAt" IS NULL
        OR "DeleteHeartbeatAt" <= @staleBefore
      )
RETURNING "Id";
```

The three-branch predicate is the SQL form of the section 5.7 table: `failed`, `stalled`, and the
null-heartbeat variant of `stalled`. A null heartbeat must be matched by `IS NULL`; writing only
`"DeleteHeartbeatAt" <= @staleBefore` would evaluate to unknown for that row and match nothing, so
the human's retry would do nothing on the exact `stalled` state the document promises to retry.

Zero rows means the delete is already running or the project is no longer deleting; the dialog
closes, the page re-reads the row and shows the current sub-state with the already-running or race
copy. A successful retry appends `project.delete_retried` with the actor `human` and the phase it
resumed from, then re-runs Phase B from the recorded inventory (missing artifacts are skipped) and
Phase C. It never asks for a new name, new paths or a new replacement. If the retry fails again the
dialog stays open, the confirm returns to enabled and `COPY_DELETE_RETRY_FAILURE` is rendered in
`project-lifecycle-error` with `role="alert"`; the persisted `DeleteError` is also written, so the
next page load shows the `failed` sub-state.

The replacement chosen at the original confirmation is still applied by Phase C. If that
replacement was itself archived or deleted in the meantime, Phase C applies section 5.4: an
archived replacement is restored, a replacement that no longer exists falls back to the oldest
remaining active project, and if none remains the atrium opens empty. The `project.deleted` receipt
records the replacement that actually applied, so the audit cannot claim a project that is gone.

### 5.8 Lifecycle-aware claim — no work starts after archive or delete

A row lock on `Projects` alone does not stop a supervisor claim: today's claim path reads the loop
row and then updates only `TaskItems` (`SupervisorLoop.ExecuteOnceAsync` → `QueueWorkSource` →
`DapperTaskQueue.TryClaimAsync`), so it never touches `Projects` and never waits for the lifecycle
transaction. The claim path is therefore part of this contract, not an implementation detail of the
lifecycle service. Until it changes, archive and delete are unsafe and must not ship.

**The rule.** One claim, one transaction, and the `Projects` row is locked **before**
`TaskItems` is touched:

1. `SELECT "LifecycleState" FROM "Projects" WHERE "Id" = @projectId FOR SHARE`.
   - No row: the project is gone; return no claim.
   - Not `Active`: return no claim. No lease, no run, no worktree, no session.
2. Run the existing claim update for `TaskItems`, extended with a project guard so the same
   predicate holds even if the lock read is ever removed:

```sql
UPDATE "TaskItems"
SET "Status" = 'Running', "Attempts" = "Attempts" + 1,
    "LeaseOwner" = @owner, "LeaseUntil" = @leaseUntil, "StartedAt" = @now
WHERE "Id" = (
    SELECT "Id" FROM "TaskItems"
    WHERE "ProjectId" = @projectId
      AND "Status" = 'Ready'
      AND "AvailableAt" <= @now
      AND "Attempts" < "MaxAttempts"
    ORDER BY "Priority" ASC, "CreatedAt" ASC
    FOR UPDATE SKIP LOCKED
    LIMIT 1)
  AND EXISTS (
    SELECT 1 FROM "Projects"
    WHERE "Id" = @projectId AND "LifecycleState" = 'Active')
RETURNING *;
```

3. Commit. The `FOR SHARE` lock is held until commit, so the state cannot change between step 1 and
   step 3.

`FOR SHARE` does not block another claim (many claims may share the lock) and does block the
lifecycle transaction's `FOR UPDATE`. The two cases are exhaustive:

- **Claim first.** The claim commits a `Running` task with a live lease. The lifecycle transaction
  then acquires `FOR UPDATE` and, *after* the lock, reads `TaskItems`: it sees the live lease and
  refuses with `live_lease`. Nothing is archived or deleted; the human retries after the run ends.
  Reading the lease before the lock would miss exactly this row.
- **Lifecycle first.** The lifecycle transaction commits `Archived` or `Deleting`. The waiting
  `FOR SHARE` is granted on the new row version (PostgreSQL re-reads the updated row under READ
  COMMITTED), the claim sees a non-`Active` state and returns no task. The loop writes nothing and
  no lease exists, so Phase B/C cannot race a claim into starting work.

Both the claim path and the lifecycle path take the `Projects` lock before `TaskItems`, so their
lock order is the same and cannot deadlock. PostgreSQL queues a waiting `FOR UPDATE` ahead of later
`FOR SHARE` requests, so new claims cannot starve a pending archive. Stated as a testable
invariant: **every `TaskItems` transition that can start work — the queue claim's `Ready` →
`Running` with a new `LeaseOwner`/`LeaseUntil`, and any future path that turns a task into a
runnable attempt — takes the `FOR SHARE` lock on the project's `Projects` row before it updates
`TaskItems` and holds it until commit, and no lifecycle transaction reads `TaskItems` before it
holds the `FOR UPDATE` lock.** Updates that only maintain or end an existing attempt —
`RenewAsync`, `ReleaseAsync`, `BlockAsync`, `RequeueAsync`, `RecoverExpiredAsync` — are exempt:
they cannot create a new live lease or start a run, so archive/delete either already see that
attempt's lease and refuse, or the attempt is no longer live. They must never turn a task into
`Running`; only the locked claim does that.

The rest of the tick is guarded the same way, because a claim is not the only way work starts:

- `SupervisorProjectSelector` filters `LifecycleState = 'Active'` in its project query, and
  `SupervisorLoop` re-checks it after `GetOrCreateAsync` and after a null claim. An archived or
  deleting project returns `LoopOutcome.Idle`; a null claim for a project that just left `Active`
  is `Idle`, never a `QueueEmpty` stop and never a loop-row write.
- The reviewer recovery pass starts a session without a live claim, so `ReviewGate` opens one
  transaction, takes the same `FOR SHARE` lock, reads `LifecycleState`, creates the reviewer
  session and writes `review.session_started` with the session id on the run, then commits — all
  before the first prompt (§6). **The lock is held from the state read until that commit, not
  released after the read.** Releasing it after the read would leave a gap in which archive's
  `FOR UPDATE` is granted, its post-lock session check finds nothing, and the reviewer then creates
  a session the archive never saw. With the lock held to commit, the two interleavings are
  exhaustive: a reviewer that commits first makes archive wait, and archive's post-lock re-read
  finds the recorded active session (`active_session`); an archive that commits first makes
  `ReviewGate` see a non-`Active` project and skip the pass, creating no session. A reviewer whose
  session is already running is therefore a visible blocker, never an invisible session.
- `RunExecutor` re-checks the state under its live claim before it creates a worktree or session;
  the lease already blocks archive/delete, this is the second fence.
- Lease renewal does not need the row lock: an expired lease is not live, and recovery only returns
  a task to `Ready`, which the next claim gates on `Active`.

The lifecycle side never compensates by killing a worker. If a claim or a reviewer pass slipped
through, the safe outcome is a visible blocker and a refused action, not a cleanup of a running
process.

## 6. Refusal states

Blockers are collected, not short-circuited: if three things are live, the dialog lists three
items and one `Close` button. The archive/delete confirm button is not rendered while any blocker
exists. The dialog title is `COPY_BLOCKER_ARCHIVE_HEADING` or `COPY_BLOCKER_DELETE_HEADING`; the
intro is `COPY_BLOCKER_ARCHIVE_INTRO` or `COPY_BLOCKER_DELETE_INTRO`.

| Reason (`data-reason`) | Exact copy | Recovery |
|---|---|---|
| `active_run` | `COPY_BLOCKER_ACTIVE_RUN` | Open the run, stop it, wait for a terminal status, then reopen the dialog. |
| `live_lease` | `COPY_BLOCKER_LIVE_LEASE` | Wait for the lease to expire or stop the loop; the periodic recovery owned by the supervisor clears it. The dialog has a `Check again` action. |
| `active_session` | `COPY_BLOCKER_ACTIVE_SESSION` | Interrupt the session in OpenCode and wait until `GET /api/session/active` no longer lists it. |
| `opencode_unreachable` | `COPY_BLOCKER_OPENCODE_UNREACHABLE` | Restore the OpenCode connection; AgentAtrium refuses rather than guessing. |
| `race` | `COPY_BLOCKER_RACE` | The state changed after the dialog opened. The UI re-reads and shows the current blockers; no action was applied. |

The active-run check uses the run row, the lease check uses `LeaseUntil > now`, and the session
check uses the recorded run session IDs — the executor session (`Runs.OpenCodeSessionId`) and every
reviewer session recorded in a `review.session_started` run event — against the OpenCode
active-session endpoint. The reviewer gate writes that event before the first reviewer prompt, so a
reviewer already talking to OpenCode is discoverable by the blocker check instead of only after its
verdict is stored. A terminal run with a still-active OpenCode session is a blocker; a terminal run
whose session is gone is not. An OpenCode health failure is an `opencode_unreachable` blocker for
both archive and delete, because the product cannot prove that no agent is still writing.

A server-side race (a claim between the snapshot and the request) returns the same `race` copy and
HTTP 409; it never half-applies. A name mismatch, missing replacement, invalid actor or a retry of a
delete that is still running (`delete_in_progress`) is a form error with `project-lifecycle-error`,
not a blocker list.

## 7. Human-only rule and the explicit actor

AgentAtrium is a LAN/VPN control surface for shell-capable agents. Archiving, restoring, retrying a
delete and deleting a project are reserved for the human owner. This is a product guard, not a
substitute for the M5 auth boundary; the app still must not be exposed publicly before M5.

Rules:

- The only callers are the two Blazor routes. The component calls the lifecycle service with the
  constant `ProjectLifecycleActors.Human` for archive, restore, delete and retry; there is no
  request parameter, query string, hidden field or agent role that can set another actor.
- The supervisor, run executor, reviewer gate, task queue, scheduler, OpenCode adapter, MCP tools
  and subagents have no lifecycle method and no permission that grants one. No retry job is exposed
  as a background API: a retry is only started by the human's confirmed request.
- The service rejects any actor other than `human` before it reads or writes project state. The
  rejection is `COPY_HUMAN_ONLY_REFUSAL` and changes nothing.
- Every accepted action appends an audit row with `Actor = "human"`. The table has a database check
  constraint `Actor = 'human'`; no service actor is a valid row.
- The Danger zone shows `COPY_HUMAN_ONLY_NOTE` permanently and the latest audit line
  (`COPY_HUMAN_ONLY_AUDIT`) so the human can see who acted and when.
- The API surface does not grow. A future `/api/projects/{id}/archive` or `DELETE` route is
  forbidden until the M5 owner authentication exists; it must then require the owner role and
  write the same audit row.

## 8. File and branch policy

All paths are resolved before Phase A. The **repository checkout** is `Project.RepoPath`. It, its
`.git` directory and every file AgentAtrium did not create are never removed, cleaned or reset by
archive or delete. There is no `rm -rf` of the repository and no `git clean`/`git reset` in the
project checkout.

| Artifact | Archive | Delete | Safety rule |
|---|---|---|---|
| Recorded task worktrees (`Runs.WorktreePath`, normally `{WorktreeRoot}/<taskId>`) | Kept; read-only history. | Removed. | Only paths recorded for this project and under the resolved worktree root. Must be a linked worktree of this repository, never the main checkout, never a foreign repository, never `RepoPath` itself or an ancestor. |
| Local branches `atrium/<taskId>` (`Runs.BranchName`) | Kept. | Removed with `git branch -D` after the worktree is gone. | Exact recorded names only. Never delete `DefaultBranch`, `main`/`master`, a remote ref or the current `HEAD`. Unmerged branches are included; the dialog counts them. |
| `.atrium/evidence/<runId>` (under `<RepoPath>/.atrium`) | Kept. | Removed for recorded run IDs only. | Never remove the `.atrium` directory itself, `worktrees`, `intake` rows for another project, or a path outside the project's `.atrium` tree. |
| `.atrium/intake/<taskId>` (under `<RepoPath>/.atrium`) | Kept; read-only source material. | Removed for recorded task IDs only. | Intake files may be the only copy of uploaded material; the delete dialog counts the folders before the human types the name. Same path containment as evidence. |
| OpenCode sessions (`Runs.OpenCodeSessionId`, plus reviewer session ids in `review.session_started` run events) | Stored IDs kept as history; no session is created, prompted or deleted. | Stored IDs removed with the run rows; AgentAtrium does **not** delete the external OpenCode session store. | Any active recorded session blocks both actions. After a delete the OpenCode server keeps its own history. |
| Worker commands (claims, leases, setup/verify, reviewer passes) | No new claim or command starts: the lifecycle-aware claim (section 5.8) takes the project's `FOR SHARE` lock and returns no task once the project is `Archived`. Queued work stays in the read-only task history. The loop is `Stopped`. | No new command after Phase A: the claim requires `LifecycleState = Active`, and a live lease or run blocks Phase A. A reviewer pass start also re-checks the state under the same lock. Queue/loop rows are removed in Phase C. | AgentAtrium never kills an arbitrary OS process. A live worker command must finish or be stopped through its normal run/loop control first. |
| Repository checkout (`RepoPath`, `.git`, source and user files) | Kept. | **Kept; never deleted.** | No lifecycle phase targets `RepoPath`. The delete dialog repeats this in `COPY_DELETE_KEPT_1`; success copy repeats it. |

`WorktreeRoot` may be outside the repository. Evidence and intake remain under
`<RepoPath>/.atrium`; worktrees use the configured root. A path that fails containment or is not a
linked worktree of the project is a typed refusal (`InvalidWorktreePath` or
`ForeignWorktree`) and aborts before Phase A, with `COPY_PATH_ERROR`.

## 9. Archived visibility and restore path

While archived:

- The project is absent from the project switcher and from board/office default resolution.
- It is present under `/projects?filter=archived` with
  `data-testid="project-card-archived-badge"` (`data-archived-at`) and `COPY_ARCHIVED_BADGE` /
  `COPY_ARCHIVED_SINCE`. The same filter also lists deleting status cards from section 3.1; those
  are not archived projects, carry no Restore action and cannot be opened as history.
- The read-only overview and settings page show the banner (`COPY_ARCHIVED_BANNER`,
  `data-testid="project-archived-banner"`). The board, office and review controls are not live:
  no Start/Pause/Resume/Stop, no approve/reject, no Retry prune, no task edits.
- Run history and run detail remain readable at `/runs` and `/runs/{id}`; the runs are not hidden
  from the history. The archived project's runs appear with the normal persisted evidence.
- The current board selection falls back to the most recently opened other active project, else the
  oldest active project by `CreatedAt`; if there is none, the empty-atrium screen is shown.
- The supervisor never selects an archived project, even when it is the oldest project. Lease
  recovery is not run for it.

Restore paths:

1. `/projects?filter=archived` → card menu → `Restore project`.
2. `/settings/{projectId}` → Danger zone → `Restore project`.

Both open `COPY_RESTORE_*`. Restore is one confirm, is allowed only from `Archived`, and leaves the
loop `Stopped`. It does not change any task or artifact. After restore the project appears in the
switcher and is eligible for the board default; if the atrium was empty, it becomes the default.

## 10. Keyboard, ARIA and `data-testid` contract

### 10.1 Keyboard

- Card overflow button: `Tab` reaches it; `Enter`/`Space` opens the menu; `ArrowDown` opens and
  focuses the first item; `ArrowUp`/`ArrowDown` move; `Home`/`End` jump; `Escape` closes and
  returns focus to the button; `Tab` closes the menu and moves naturally.
- Menu items are real `<button role="menuitem">` elements. No action triggers on hover.
- Dialog: focus is trapped; `Tab`/`Shift+Tab` cycle inside; `Escape` closes only when not busy;
  focus returns to the invoking control. Delete focuses the name input; archive, restore and the
  delete-retry dialog focus `Cancel`.
- The delete-retry dialog follows the same rules. `Enter` on the retry confirm sends the retry;
  there is no name field and no replacement picker in it.
- Replacement choices are native radio inputs in a `radiogroup`; arrow keys change the selection;
  the group is required and cannot be skipped by `Enter`.
- `Enter` in the name input sends the request only when the name and replacement rules pass.
  Otherwise it shows the inline error and sends nothing.
- Busy state disables both buttons, sets `aria-busy="true"`, and swallows `Escape`.

### 10.2 ARIA

- Dialogs: `role="dialog"`, `aria-modal="true"`, `aria-labelledby` → title, `aria-describedby` →
  description; the page behind is `inert`.
- Status/success: `role="status"`, `aria-live="polite"`.
- Blockers, mismatch and request errors: `role="alert"`.
- Delete in progress (`project-delete-progress`) is a `role="status"` region with
  `aria-live="polite"`; its phase change is announced, not shouted.
- A `stalled` or `failed` delete loaded from the database is static text inside
  `project-delete-stalled`, not `role="alert"`: `role="alert"` is reserved for errors caused by the
  current interaction. A retry that is refused while the delete is alive is `role="alert"` and
  carries `data-reason="delete_in_progress"`.
- Deleting, stalled and failed states are conveyed by text, not colour alone.
- Name input: labelled `COPY_DELETE_NAME_LABEL`, described by hint and error; `aria-invalid` only
  for a non-empty mismatch.
- Replacement group: `role="radiogroup"`, `aria-labelledby`, `aria-describedby` for the required
  helper. The selected choice's result is announced in a `role="status"`, `aria-live="polite"`
  region: `COPY_DELETE_REPLACEMENT_RESULT` for an archived replacement and
  `COPY_DELETE_REPLACEMENT_EMPTY_RESULT` for the empty option.
- Archived status is conveyed by text (`Archived`), not colour alone.
- The Danger zone uses a heading and `aria-describedby` for the reversible/permanent distinction.
- Buttons have accessible names that include the project when the surrounding context is not
  enough: `aria-label="Archive project {project}"`, `aria-label="Delete project {project}
  permanently"`, `aria-label="Restore project {project}"`,
  `aria-label="Retry deletion of {project}"`.

### 10.3 `data-testid` contract

These names are part of the automation contract and must not be renamed or localized.

| Area | Test IDs |
|---|---|
| Projects page | `projects-page`, `projects-filter-active`, `projects-filter-archived`, `project-card`, `project-card-menu`, `project-card-archive`, `project-card-delete`, `project-card-restore`, `project-card-archived-badge`, `project-card-deletion-status`, `project-empty-active`, `project-empty-archived` |
| Settings | `project-settings-page`, `project-lifecycle-status`, `project-lifecycle-audit`, `project-danger-zone`, `danger-archive-project`, `danger-delete-project`, `danger-restore-project`, `danger-retry-delete`, `danger-human-only` |
| Shared blockers and states | `project-lifecycle-blockers`, `project-lifecycle-blocker`, `project-lifecycle-error`, `project-lifecycle-status-message`, `project-lifecycle-busy` |
| Archive dialog | `project-archive-dialog`, `project-archive-title`, `project-archive-description`, `project-archive-kept`, `project-archive-cancel`, `project-archive-confirm` |
| Delete dialog | `project-delete-dialog`, `project-delete-title`, `project-delete-description`, `project-delete-removed`, `project-delete-kept`, `project-delete-replacement`, `project-delete-replacement-option`, `project-delete-replacement-empty`, `project-delete-replacement-required`, `project-delete-name`, `project-delete-name-hint`, `project-delete-name-error`, `project-delete-cancel`, `project-delete-confirm` |
| Delete progress and retry | `project-delete-progress`, `project-delete-stalled`, `project-delete-retry-dialog`, `project-delete-retry-confirm`, `project-delete-retry-cancel` |
| Restore dialog | `project-restore-dialog`, `project-restore-confirm`, `project-restore-cancel` |
| Archived view | `project-archived-banner`, `project-readonly`, `project-readonly-history` |

The archived badge is `project-card-archived-badge` and the archived-card restore action is
`project-card-restore` everywhere: requirement map, sections 3, 9 and this table. No other spelling
of either name is valid.

Required data attributes:

- `project-card`: `data-project-id`, `data-state`.
- `project-card-archived-badge`: `data-archived-at`.
- `project-card-deletion-status`: `data-kind` (`in_progress`, `stalled`, `failed`), `data-phase`
  (`cleanup`, `rows`) and `data-project-id`. It never carries a menu or lifecycle button.
- `project-delete-progress`: `data-phase`, `data-heartbeat-at`, and `data-count` on its count line.
- `project-delete-stalled`: `data-kind` (`stalled`, `failed`) and `data-last-heartbeat-at`
  (omitted when `DeleteHeartbeatAt` is null; the body then shows `COPY_DELETE_NO_HEARTBEAT`).
- `danger-retry-delete`: `data-kind` (`stalled`, `failed`) when enabled; `aria-disabled="true"`
  when the delete is in progress.
- `project-lifecycle-error`: `data-reason` (`delete_in_progress`, `race`).
- `project-delete-removed` list items: `data-count` for `tasks`, `runs`, `agents`, `worktrees`,
  `branches`, `unmerged-branches`, `evidence`, `intake`.
- `project-lifecycle-blocker`: `data-reason` (`active_run`, `live_lease`, `active_session`,
  `opencode_unreachable`, `race`).
- `project-delete-replacement-option`: `data-project-id`, `data-archived` (always `"true"`: the
  picker appears only when the target is the last active project, so every non-empty option is an
  archived project; an active option is a contract violation, not a missing state).
- `project-lifecycle-status`: `data-state` (`active`, `archived`, `deleting`),
  `data-sub-state` (`in_progress`, `stalled`, `failed`; only while deleting), `data-archived-at`,
  `data-delete-phase`.

Tests assert the exact copy, disabled/enabled state, focus target, `aria-*` values and the
persisted `LifecycleState`; a test that only checks "the handler ran" is not acceptance.

## 11. Exact copy bank

All strings are literal UI copy. `{...}` placeholders are replaced at render time. Keep the
sentence case, punctuation and capitalisation exactly as written.

### 11.1 Entry points and shared

| ID | Exact copy |
|---|---|
| `COPY_MENU_BUTTON` | `Project actions` |
| `COPY_MENU_ARCHIVE` | `Archive project` |
| `COPY_MENU_DELETE` | `Delete project permanently` |
| `COPY_MENU_RESTORE` | `Restore project` |
| `COPY_DANGER_HEADING` | `Danger zone` |
| `COPY_DANGER_DESCRIPTION` | `Archive is reversible. Delete is permanent. Both actions are recorded with the human actor.` |
| `COPY_HUMAN_ONLY_NOTE` | `Only a human can archive or delete a project. Agents, the supervisor and API clients cannot.` |
| `COPY_HUMAN_ONLY_REFUSAL` | `Project archive and delete are human-only actions. No change was made.` |
| `COPY_HUMAN_ONLY_AUDIT` | `Last lifecycle action: {action} by human on {date}.` |
| `COPY_ARCHIVED_BADGE` | `Archived` |
| `COPY_ARCHIVED_SINCE` | `Archived {date}` |
| `COPY_ARCHIVED_BANNER` | `Archived project. This is read-only history. Restore the project to run work again.` |
| `COPY_READONLY_HISTORY` | `The loop is stopped and all controls are read-only while this project is archived.` |
| `COPY_STATUS_ACTIVE` | `Active` |
| `COPY_STATUS_ARCHIVED` | `Archived` |
| `COPY_STATUS_DELETING` | `Deletion did not finish` |
| `COPY_STATUS_DELETING_PROGRESS` | `Deletion in progress` |
| `COPY_MENU_VIEW_DELETE` | `View deletion status` |
| `COPY_DELETE_PHASE_CLEANUP` | `Removing worktrees, branches, evidence and intake files` |
| `COPY_DELETE_PHASE_ROWS` | `Removing database rows` |
| `COPY_DELETE_PROGRESS_DETAIL` | `Step: {phase}. Delete started {startedAt}.` |
| `COPY_DELETE_PROGRESS_COUNTS` | `{done} of {total} workspace artifacts removed.` |
| `COPY_DELETE_PROGRESS_NOTE` | `A delete is already running for this project. This page refreshes every 5 seconds; the project disappears when the delete finishes.` |
| `COPY_DELETE_STALLED_BODY` | `No delete progress for more than {stalledSeconds} seconds, so the delete stopped before it finished. No step failed and no project row was removed. Retry deletion to finish removing the project; completed steps are skipped.` |
| `COPY_DELETE_NO_HEARTBEAT` | `No delete heartbeat was recorded.` |
| `COPY_DELETE_ALREADY_RUNNING` | `A delete is already running for this project. Nothing was changed. Wait until it finishes or stops responding before retrying.` |
| `COPY_DELETE_RETRY` | `Retry deletion` |
| `COPY_DELETE_RETRY_ERROR` | `Deletion could not finish. {reason} The project remains in Deleting state; retry when the path is available.` |
| `COPY_PATH_ERROR` | `Nothing was deleted. AgentAtrium refused a path that is not a recorded worktree of this project. The repository checkout is untouched.` |

### 11.2 Archive

| ID | Exact copy |
|---|---|
| `COPY_ARCHIVE_TITLE` | `Archive "{project}"?` |
| `COPY_ARCHIVE_BODY` | `Archiving stops the project loop and hides {project} from the project switcher and the board default. Tasks, runs, agents, evidence, intake files and worktrees are kept as read-only history. You can restore {project} at any time.` |
| `COPY_ARCHIVE_KEPT_HEADING` | `What will be kept` |
| `COPY_ARCHIVE_KEPT_1` | `{taskCount} tasks, {runCount} runs and {agentCount} agents, including their review verdicts and decisions.` |
| `COPY_ARCHIVE_KEPT_2` | `{worktreeCount} worktrees and {branchCount} local atrium branches.` |
| `COPY_ARCHIVE_KEPT_3` | `Evidence in .atrium/evidence and intake files in .atrium/intake.` |
| `COPY_ARCHIVE_KEPT_4` | `The repository checkout at {repo}; it is never deleted.` |
| `COPY_ARCHIVE_NOTE` | `The loop is stopped and no new work starts while the project is archived.` |
| `COPY_ARCHIVE_CANCEL` | `Keep project active` |
| `COPY_ARCHIVE_CONFIRM` | `Archive project` |
| `COPY_ARCHIVE_BUSY` | `Archiving {project}…` |
| `COPY_ARCHIVE_SUCCESS` | `Project "{project}" archived. Restore it from Projects › Archived.` |
| `COPY_ARCHIVE_FAILURE` | `Nothing was archived. {reason} The project is unchanged.` |

### 11.3 Delete

| ID | Exact copy |
|---|---|
| `COPY_DELETE_TITLE` | `Delete "{project}" permanently?` |
| `COPY_DELETE_BODY` | `This cannot be undone. Deleting {project} removes the project row and the workspace artifacts listed below. The repository checkout is never deleted.` |
| `COPY_DELETE_REMOVED_HEADING` | `What will be removed` |
| `COPY_DELETE_REMOVED_1` | `The project row, its settings, budget and loop state.` |
| `COPY_DELETE_REMOVED_2` | `{agentCount} agents and their desks.` |
| `COPY_DELETE_REMOVED_3` | `{taskCount} tasks, {runCount} runs, {eventCount} run events and {approvalCount} review approvals.` |
| `COPY_DELETE_REMOVED_4` | `{worktreeCount} worktrees under {worktreeRoot}.` |
| `COPY_DELETE_REMOVED_5` | `{branchCount} local branches named atrium/<taskId> ({unmergedCount} not merged into {defaultBranch}).` |
| `COPY_DELETE_REMOVED_6` | `Evidence in .atrium/evidence/<runId> ({evidenceCount} run folders).` |
| `COPY_DELETE_REMOVED_7` | `Intake files in .atrium/intake/<taskId> ({intakeCount} task folders).` |
| `COPY_DELETE_KEPT_HEADING` | `What will be kept` |
| `COPY_DELETE_KEPT_1` | `The repository checkout at {repo}, including its .git directory and every file AgentAtrium did not create.` |
| `COPY_DELETE_KEPT_2` | `OpenCode session history on the OpenCode server. AgentAtrium removes only its stored session ids.` |
| `COPY_DELETE_KEPT_3` | `Audit receipts with the project name, id, time, counts and actor. They contain no task, run or evidence content.` |
| `COPY_DELETE_REPLACEMENT_LABEL` | `Replacement project` |
| `COPY_DELETE_REPLACEMENT_BODY` | `This is the last active project. Choose the project the board should open after {project} is deleted. Archived projects are restored when you choose them.` |
| `COPY_DELETE_REPLACEMENT_ARCHIVED` | `{replacement} (archived — will be restored)` |
| `COPY_DELETE_REPLACEMENT_EMPTY` | `Leave the atrium empty` |
| `COPY_DELETE_REPLACEMENT_REQUIRED` | `Choose a replacement project, or choose Leave the atrium empty, before deleting.` |
| `COPY_DELETE_REPLACEMENT_RESULT` | `The board will open {replacement} after the delete.` |
| `COPY_DELETE_REPLACEMENT_EMPTY_RESULT` | `The board will show the empty-atrium screen after the delete.` |
| `COPY_DELETE_NAME_LABEL` | `Type "{project}" to confirm` |
| `COPY_DELETE_NAME_HINT` | `The project name is case-sensitive.` |
| `COPY_DELETE_NAME_ERROR` | `The project name does not match. Type "{project}" exactly to enable Delete project permanently.` |
| `COPY_DELETE_CANCEL` | `Cancel` |
| `COPY_DELETE_CONFIRM` | `Delete project permanently` |
| `COPY_DELETE_BUSY` | `Deleting {project}…` |
| `COPY_DELETE_SUCCESS` | `Project "{project}" deleted. The repository checkout at {repo} was kept.` |
| `COPY_DELETE_FAILURE` | `Nothing was deleted. {reason} The project is unchanged.` |

### 11.4 Delete retry

| ID | Exact copy |
|---|---|
| `COPY_DELETE_RETRY_TITLE` | `Finish deleting "{project}"?` |
| `COPY_DELETE_RETRY_BODY` | `The delete of {project} stopped before it finished. Retrying continues from the recorded artifact list: worktrees, branches, evidence and intake files that are already gone are skipped, then the project rows are removed. The repository checkout at {repo} is kept.` |
| `COPY_DELETE_RETRY_CONFIRM` | `Finish deleting project` |
| `COPY_DELETE_RETRY_BUSY` | `Finishing deletion of {project}…` |
| `COPY_DELETE_RETRY_FAILURE` | `The delete still did not finish. {reason} Nothing was lost; the project remains in Deleting state.` |

### 11.5 Restore

| ID | Exact copy |
|---|---|
| `COPY_RESTORE_TITLE` | `Restore "{project}"?` |
| `COPY_RESTORE_BODY` | `Restoring makes {project} active again and puts it back in the project switcher. The loop stays stopped, so no work starts until you press Start. Tasks, runs, agents, evidence, intake files, worktrees and branches are unchanged.` |
| `COPY_RESTORE_CANCEL` | `Keep project archived` |
| `COPY_RESTORE_CONFIRM` | `Restore project` |
| `COPY_RESTORE_BUSY` | `Restoring {project}…` |
| `COPY_RESTORE_SUCCESS` | `Project "{project}" restored. Press Start when you want the loop to run.` |

### 11.6 Blockers

| ID | Exact copy |
|---|---|
| `COPY_BLOCKER_ARCHIVE_HEADING` | `Archive is blocked` |
| `COPY_BLOCKER_DELETE_HEADING` | `Delete is blocked` |
| `COPY_BLOCKER_ARCHIVE_INTRO` | `Resolve these items before the project can be archived:` |
| `COPY_BLOCKER_DELETE_INTRO` | `Resolve these items before the project can be deleted:` |
| `COPY_BLOCKER_ACTIVE_RUN` | `Run {shortRunId} is {runStatus} for "{taskTitle}". Stop the run and wait until it ends before archiving or deleting "{project}".` |
| `COPY_BLOCKER_LIVE_LEASE` | `The supervisor holds a live lease on "{taskTitle}" until {leaseUntil}. Stop the loop or wait for the lease to expire, then try again.` |
| `COPY_BLOCKER_ACTIVE_SESSION` | `OpenCode reports session {sessionId} as active for "{taskTitle}". Interrupt it and wait until it is idle before archiving or deleting "{project}".` |
| `COPY_BLOCKER_OPENCODE_UNREACHABLE` | `AgentAtrium cannot reach OpenCode, so it cannot prove that no session is active. Restore the OpenCode connection and try again.` |
| `COPY_BLOCKER_RACE` | `The project changed while this confirmation was open. Nothing was archived or deleted. Review the blockers and try again.` |
| `COPY_BLOCKER_CLOSE` | `Close` |
| `COPY_BLOCKER_CHECK_AGAIN` | `Check again` |

## 12. Data and audit contract

The implementation adds these fields to `Project`:

- `LifecycleState` (`Active`, `Archived`, `Deleting`), stored by name, default `Active`.
- `LifecycleChangedAt`, `LifecycleChangedBy` (`human`).
- `DeleteRequestedAt`, `DeletePhase` (`Cleanup`, `Rows`), `DeleteHeartbeatAt`, `DeleteError`.

`DeletePhase` and `DeleteHeartbeatAt` exist only to report a delete's sub-state (section 5.7). They
are operational markers, not history: they are overwritten in place, are never shown as evidence,
and disappear with the `Projects` row in Phase C. A `Deleting` row with a null `DeleteHeartbeatAt`
is treated as `stalled` (it was written by a version or a transaction that never started the
worker), never as `in_progress`.

It adds one append-only table, `ProjectLifecycleEvents`:

| Field | Meaning |
|---|---|
| `Id` | UUIDv7. |
| `ProjectId` | The deleted project's id, with **no foreign key** so the receipt survives the row removal. |
| `ProjectName` | Snapshot of the name at action time. |
| `Action` | `archived`, `restored`, `delete_requested`, `delete_retried`, `deleted`. |
| `Actor` | Always `human`; database check constraint. |
| `OccurredAt` | UTC timestamp. |
| `DetailJson` | Counts, replacement id/name, lifecycle state at action time, path scope and error. No task, run, prompt, diff or evidence content. |

`project.archived`, `project.restored`, `project.delete_requested`, `project.delete_retried` and
`project.deleted` are audit rows, not `RunEvents`; they are not tied to a run. The audit row is the
explicit human actor evidence required by this lifecycle. Deleting the project removes all
project-owned rows; the audit receipts are the only surviving records and contain no project
content.

`LifecycleState = Archived` or `Deleting` is checked by the supervisor before every claim and by
the dashboard snapshot when it resolves the switcher and board default. The claim check must not
be a read-then-act: `TryClaimAsync` must take the project's `FOR SHARE` row lock and require
`LifecycleState = Active` in the same transaction that updates `TaskItems` (section 5.8). A project
in either state is never selected by `SupervisorProjectSelector` and never produces a lease.

## 13. Test plan

The feature is not done until the following user-visible paths and persisted states are covered.

UI / component:

- `/projects` active and archived cards render the menu, badge, counts and exact labels; the menu
  keyboard and focus contract (Enter/Space, arrows, Home/End, Escape) is asserted.
- Archive dialog: exact copy, one confirm, cancel focus, no typing field, blockers hide the
  confirm button, success moves to archived.
- Delete dialog: exact copy, disabled confirm until the exact name and replacement pass, case
  sensitivity, whitespace trim, Enter does not bypass, mismatch is announced, removed/kept lists
  include live counts, success redirects and announces.
- Last-active picker: absent when another active project exists, present when it is the last,
  required, offers archived projects only (`data-archived="true"`, never an "(active)" option),
  archived choice restores and becomes the board default, empty choice shows the
  empty-atrium screen, and each choice announces its result (`COPY_DELETE_REPLACEMENT_RESULT` or
  `COPY_DELETE_REPLACEMENT_EMPTY_RESULT`); a replacement that became active before submit is
  accepted without a restore.
- Blockers: each reason renders its exact copy and `data-reason`; multiple blockers render
  together; `Check again` re-reads; race shows no optimistic state.
- Archived view: banner, badge, hidden switcher/default, read-only controls, `/runs` still
  readable, restore dialog and restored state.
- Deleting cards and settings: `in_progress` renders the progress copy with no retry and no menu;
  `stalled` and `failed` render the exact copy, `data-kind`, `data-last-heartbeat-at` and an enabled
  `Retry deletion`; a null-heartbeat `stalled` row omits `data-last-heartbeat-at` and renders
  `COPY_DELETE_NO_HEARTBEAT`; the in-progress retry renders disabled with `aria-disabled="true"`,
  and no request is sent when it is activated.
- Retry dialog: exact copy, `Cancel` focused, no name field and no replacement picker, busy state
  disables both buttons, success removes the project and redirects, failure keeps the dialog and
  announces `COPY_DELETE_RETRY_FAILURE`; a retry against a fresh heartbeat shows
  `COPY_DELETE_ALREADY_RUNNING` with `data-reason="delete_in_progress"` and changes nothing.
- Human-only note and audit line render; a non-human service call is rejected with copy and no
  state change.

Integration (Postgres + a temporary git repository):

- Archive sets `Archived`, stops a Running loop with the human stop reason, leaves tasks, runs,
  approvals, worktrees, branches, evidence and intake untouched, and excludes the project from
  supervisor selection.
- Restore clears `Archived`, leaves the loop Stopped, changes no task/artifact, and makes the
  project eligible for the default again.
- Delete removes the child rows in the documented order (`Approvals`, `RunEvents`, `Runs`,
  `TaskItems`, `Agents`, `ProjectLoops`, `Projects`), removes only the recorded worktrees and
  branches, removes only the project's evidence/intake folders, keeps `RepoPath` and its `.git`
  intact, restores a chosen archived replacement, and leaves the `project.deleted` receipt.
- Path escape/foreign worktree and a failure during cleanup leave the project `Deleting` with
  `DeleteError` and no row loss; a retry completes.
- Delete heartbeat: Phase A writes `DeleteHeartbeatAt`; Phase B advances it after each artifact;
  classification is `in_progress` at 59 s and `stalled` at 61 s with no error; a null heartbeat on a
  `Deleting` row is `stalled`.
- Simulated crash after Phase B (worker stopped, no `DeleteError`) is reported `stalled`, the
  conditional retry update claims it, missing artifacts are skipped, Phase C completes, and the
  `project.delete_retried` plus `project.deleted` receipts exist with actor `human`.
- A retry while the heartbeat is fresh updates zero rows and changes no state; a retry of a project
  that is not `Deleting` is refused.
- Null-heartbeat retry: a `Deleting` row with `DeleteError IS NULL` and `DeleteHeartbeatAt IS NULL`
  classifies as `stalled`, the retry update matches it (one row returned), the retry completes and
  Phase C removes the project. A regression test asserts the predicate matches the null row, so a
  retry on the document's own stalled state can never be a zero-row no-op.
- Claim/archive serialization (section 5.8), two connections and an explicit lock step:
  - claim before archive: `TryClaimAsync` commits a Running task with a live lease, the archive
    transaction then blocks on `FOR UPDATE`, proceeds after the claim commit and refuses with
    `live_lease`; the task stays Running, the project stays `Active`;
  - archive before claim: the archive transaction commits `Archived` while a claim waits on
    `FOR SHARE`; the claim returns no task, `TaskItems` is unchanged (still `Ready`), no lease and
    no run exist, and the project stays `Archived`;
  - the same two cases for `Deleting` and for a reviewer pass start through `ReviewGate`;
  - a claim for an archived or deleting project writes nothing even when the loop thinks it is
    `Running`.
- A live lease, active run, active session and unreachable OpenCode each abort with no state
  change; an expired lease does not block.
- The database constraint rejects a non-human audit actor.

E2E (Playwright, planned with the existing browser test layer): one real keyboard pass through
archive, restore and delete, including the name field and the last-active picker, plus one stalled
delete finished through `Retry deletion`.

## 14. Out of scope

- Soft-deleting a project and keeping the `Projects` row with a deleted flag. Delete is permanent
  after Phase C; only content-free audit receipts survive.
- Deleting remote branches or the OpenCode server's session store.
- Deleting the repository checkout, running `git clean`/`git reset`, or touching files
  AgentAtrium did not create.
- Per-agent, per-role or per-project permission overrides for archive/delete.
- A public or API-only lifecycle surface before the M5 auth boundary.
