# AgentAtrium — project archive and delete lifecycle

Status: the backend lifecycle is implemented; the read-only delete preview helpers and the UI are
specified here and not yet implemented. This document is the contract for the `/projects` cards,
the `/settings/{projectId}` Danger zone and the project-filtered `/runs` history. It describes the
shipped `ProjectLifecycleService`, `ProjectLifecycleModels`, the `Projects.ArchivedAt` column and
the `AddProjectArchivedAt` migration, and it specifies the Blazor surface that must call them. It
adds no runtime behaviour by itself and adds no schema of its own.

Related reading: `docs/SPEC.md` §4 (core concepts), §10 (data model), §11 (UI) and §12 (safety);
`docs/ARCHITECTURE.md` for the worktree, branch, queue and supervisor implementation;
`docs/TESTING.md` for the shipped lifecycle tests.

## 1. Scope and terms

A **project** is the existing `Projects` row: a repository, a default branch, a worktree root, a
verify command and a budget.

A project is **active** when `Projects.ArchivedAt IS NULL`. It is **archived** when
`Projects.ArchivedAt IS NOT NULL`. There is no third persisted lifecycle state: a permanent delete
removes the `Projects` row in one transaction and leaves no tombstone. The partial index
`ix_projects_archived_at` (`WHERE "ArchivedAt" IS NULL`) serves every active-project query.

| Term | Meaning in this document |
|---|---|
| **Active project** | A `Projects` row with `ArchivedAt IS NULL`. |
| **Archived project** | A `Projects` row with `ArchivedAt` set to the archive time. |
| **Last active project** | The target is active and no other `Projects` row has `ArchivedAt IS NULL`. |
| **Board default** | The active project the board and the office open when no project is explicitly selected. It is never archived. |
| **Project switcher** | The control that changes the current project. It lists active projects only. |
| **Live lease** | A `TaskItems` row with `Status = Running`, `LeaseOwner IS NOT NULL` and `LeaseUntil > now`. An expired lease is not live; normal lease recovery owns it. |
| **Active run** | A `Runs` row in `Starting`, `Running` or `WaitingForApproval`. |
| **Active OpenCode session** | A recorded run session for this project that OpenCode reports as active. |
| **Workspace artifacts** | The worktrees, local `atrium/<taskId>` branches, `.atrium/evidence/<runId>` folders and `.atrium/intake/<taskId>` folders that AgentAtrium created for the project. The repository checkout is **not** a workspace artifact. |
| **Worker command** | A `WorkerCommands` row that asks a worker to run an OpenCode or git operation: claim, lease renewal, worktree create/remove, setup, verify, prompt, interrupt, reviewer pass. |
| **Artifact inventory** | The recorded list of run ids, session ids, task ids, worktree paths, branch names, evidence folders and intake folders that a delete removes. It is built from the database, never from browser input. |

### 1.1 Lifecycle states

```
(absent) --create--> Active --archive--> Archived --restore--> Active
Active --delete--> (absent)
Archived --delete--> (absent)
```

Only `Active` and `Archived` are user-visible states. `Active` and `Archived` are the two values of
`Projects.ArchivedAt` (null and non-null). A delete is a single confirmed transaction followed by
workspace cleanup; it has no persisted intermediate state and no retry screen. The confirmation
dialog, not a database flag, is the only place a delete is "in progress".

### 1.2 Implementation map

| Area | Status | Source |
|---|---|---|
| `Projects.ArchivedAt` (nullable `timestamp with time zone`) and partial index `ix_projects_archived_at` | Implemented | `AddProjectArchivedAt` migration |
| Archive, restore and permanent delete, including exact-name confirmation, last-active replacement, active-work refusals, row removal and workspace cleanup | Implemented | `ProjectLifecycleService`, `ProjectLifecycleModels` |
| Archive exclusion in the claim, the project selector and the dashboard default | Implemented | `DapperTaskQueue`, `SupervisorProjectSelector`, `DashboardService` |
| Read-only delete preview: `GetArtifactCountsAsync` (public counts) and `PreviewDeleteAsync` (all blockers) | Specified, not implemented; the service keeps `CountArtifactsAsync` private and `DeleteAsync` returns one refusal at a time | this document §6.1, §12.2 |
| `RunHistory` `?project=` filter, `GetProjectAsync` lookup, chip and archived badge | Specified, not implemented; `RunQuery.ListAsync(projectId:)` already supports the filter, the page still passes `null` and `ProjectDirectory.ListAsync` is active-only | `RunHistory.razor`, `RunQueryService`, §3.1, §9 |
| Human-only actor guard (`ProjectLifecycleActors.Human`) | Implemented | `ProjectLifecycleService` |
| `/projects` card menu, `/settings/{projectId}` Danger zone, dialogs, copy and `data-testid` contract | Specified, not implemented | this document, §3–§10 |
| Automated tests of the UI contract | Planned | the UI note after the lifecycle rows in `docs/TESTING.md` |

The backend is the authority for state and refusals; the UI is a thin client that maps typed
results to the copy in §11. The UI must never show an optimistic archived or deleted state.

## 2. Requirement map

Every goal in the task card maps to a decision, exact copy and automation handle below.

| # | Goal | Concrete decision | Copy IDs | Test IDs |
|---|---|---|---|---|
| 1 | Entry points on `/projects` cards and `/settings/{projectId}` Danger zone | Card overflow menu and Danger zone buttons; archived cards expose Restore instead of Archive | `COPY_MENU_*`, `COPY_DANGER_*` | `project-card-menu`, `project-danger-zone`, `danger-archive-project`, `danger-delete-project` |
| 2 | Archive versus permanent delete in user language | §4 table: archive is reversible and keeps all history; delete removes the project row and named artifacts, but never the repository checkout | `COPY_ARCHIVE_*`, `COPY_DELETE_*` | `project-archive-dialog`, `project-delete-dialog` |
| 3 | Confirmation flow, exact name, replacement picker | One confirm for archive and restore; case-sensitive name for delete; a required replacement choice only when deleting the last active project (archived project only, no empty option) | `COPY_DELETE_NAME_*`, `COPY_DELETE_REPLACEMENT_*` | `project-delete-name`, `project-delete-confirm`, `project-delete-replacement` |
| 4 | Refusal states for active runs, live leases and OpenCode sessions | §6 + §12.2: the read-only preview lists every current blocker; the delete re-checks under its lock and returns the first refusal; no partial action. Archive does not use these blockers; it is reversible and stops new claims | `COPY_BLOCKER_*` | `project-lifecycle-blocker` |
| 5 | File and branch policy | §8 table; delete removes only recorded project paths; repository checkout is never deleted | `COPY_DELETE_REMOVED_*`, `COPY_DELETE_KEPT_*` | `project-delete-removed`, `project-delete-kept` |
| 6 | Owner/human-only rule and explicit human actor | §7: UI-only actions; the service accepts only the constant `human`; no agent, supervisor or API path | `COPY_HUMAN_ONLY_*` | `danger-human-only` |
| 7 | Archived visibility and restore path | §9: archived filter, badge, read-only banner and a project-filtered `/runs?project=` history; Restore from card or Danger zone; loop stays stopped | `COPY_ARCHIVED_*`, `COPY_RESTORE_*` | `project-card-archived-badge`, `project-card-restore`, `project-archived-banner`, `runs-project-filter`, `runs-project-archived-badge` |
| 8 | Keyboard, ARIA and `data-testid` contract | §10: native controls, roving menu focus, modal focus trap, live regions and stable test IDs | `COPY_ARCHIVE_CONFIRM`, `COPY_DELETE_CONFIRM`, `COPY_RESTORE_CONFIRM` | `project-archive-confirm`, `project-delete-confirm`, `project-restore-confirm`, §10.3 list |

Every test ID named in this document appears verbatim in the §10.3 table; the table is the single
source of truth for the automation contract. Every `COPY_*` name in this document appears in the §11
copy bank, and every bank row is referenced at least once.

## 3. Entry points

### 3.1 `/projects` cards

The projects page has a page heading, an `Active` / `Archived` filter and a card grid. Each card
shows the project name, default branch, repository path, budget, active/archived status, task and
run counts.

- Every **active or archived** card has an overflow button labelled `COPY_MENU_BUTTON`
  (`aria-label="Project actions for {project}"`, `data-testid="project-card-menu"`). The menu never
  triggers the card link.
- An **active** card menu contains `COPY_MENU_ARCHIVE` (`project-card-archive`) and
  `COPY_MENU_DELETE` (`project-card-delete`).
- An **archived** card menu contains `COPY_MENU_RESTORE` (`project-card-restore`) and
  `COPY_MENU_DELETE` (`project-card-delete`); it does not offer `COPY_MENU_ARCHIVE`.
- Menu actions open the dialogs from §5. They never act immediately, even when the project is
  already stopped.
- The card itself opens the active project board. An archived card never opens the live board: it
  renders no `Open` or `Office` action, its runs link is relabelled `COPY_ARCHIVED_RUNS_LINK`
  (`project-card-runs`) and opens the read-only run history filtered to this project
  (`/runs?project={projectId}`), and its Settings link opens `/settings/{projectId}`. Active cards
  keep their existing Runs link under the same `project-card-runs` test id, so every card already
  emits the query. `RunHistory` must read the `project` query string into
  `RunQuery.ListAsync(projectId:)` (the service already filters by it), render
  `runs-project-filter` with the project name and `COPY_ARCHIVED_RUNS_ALL` pointing at `/runs`, and
  show `runs-project-archived-badge` with `COPY_ARCHIVED_BADGE` / `COPY_ARCHIVED_SINCE` when the
  project is archived. The name and archive date come from a new read-only
  `RunQueryService.GetProjectAsync(Guid projectId, CancellationToken)` returning
  `RunHistoryProject(Guid Id, string Name, DateTimeOffset? ArchivedAt)` or `null`; it queries
  `Projects` by id and therefore includes archived rows. `IProjectDirectory.ListAsync` is
  active-only and must not be used for this header. An unknown project id keeps the filter applied,
  shows the ordinary empty history and renders no filter chip; it never falls back to another
  project's runs. This new filter is UI work listed in §1.2, not an existing behaviour.
- An **archived** card shows the archived badge (`project-card-archived-badge`,
  `data-archived-at`) with `COPY_ARCHIVED_BADGE` and `COPY_ARCHIVED_SINCE`; an active card shows
  `COPY_STATUS_ACTIVE` and an archived card also carries `COPY_STATUS_ARCHIVED`. Status is always
  text, never colour alone.
- The **Active** filter lists active cards; its empty state is `project-empty-active`. The
  **Archived** filter lists archived cards; its empty state is `project-empty-archived`.
- The page root is `projects-page`; the filters are `projects-filter-active` and
  `projects-filter-archived`.

Cards use `data-testid="project-card"` plus `data-project-id` and `data-state` (`active`,
`archived`). There is no `deleting` card: a delete removes the row before the page can render it.

**Styling** follows the existing dark UI and adds no new palette. Cards keep the `/projects` card
surface from `docs/SPEC.md` §11 that `Projects.razor` already renders:
`rounded-2xl border border-[#334155] bg-[#172033] p-4`. The Danger zone is a settings section
(`rounded-3xl border border-white/10 bg-[#0b0f17]/70 p-5 lg:p-6`, the same as the neighbouring
settings sections) with inner rows `rounded-xl border border-[#334155] bg-[#0b1120]`. Dialogs use
the existing modal surface (`rounded-2xl border border-[#334155] bg-[#111827] shadow-2xl`) over a
`bg-black/70 backdrop-blur-sm` backdrop. The destructive confirm and the Danger zone's delete
button use the existing danger tone (`border-[#f87171]/30 bg-[#f87171]/10 text-[#fecaca]`, hover
`hover:bg-[#f87171]/20`); archive/restore use the ordinary settings tone (`border-[#334155]
bg-[#172033] text-[#cbd5e1]`, hover `hover:border-[#475569] hover:text-white`). Body text is
`text-[#e2e8f0]`/`text-[#94a3b8]`, headings `text-white`, and archived state is always also text,
never colour alone. No Tailwind class here introduces a colour outside the SPEC §11 palette.

### 3.2 `/settings/{projectId}` Danger zone

The settings page ends with one Danger zone section:

- Heading: `COPY_DANGER_HEADING`.
- Description: `COPY_DANGER_DESCRIPTION`.
- Active project: `Archive project` (`danger-archive-project`) and `Delete project permanently`
  (`danger-delete-project`) buttons.
- Archived project: `Restore project` (`danger-restore-project`) and `Delete project permanently`
  (`danger-delete-project`) buttons; the archived banner, badge and archived date also appear at
  the top of the page.
- The buttons open the same dialogs as the cards; there is no second confirmation implementation.
- A static human-only note is always present (`danger-human-only`, see §7).
- The page root is `project-settings-page`; the Danger zone is `project-danger-zone`.

When the project is the last active project, `Archive project` is rendered disabled with
`aria-disabled="true"` and `aria-describedby` pointing at `project-archive-last-active`, which
contains `COPY_ARCHIVE_LAST_ACTIVE`. The menu item stays visible so the reason is discoverable.
The service re-checks the rule under the project lock; a race that makes the project last-active
returns `LastActiveProject` and the open dialog shows the same copy in `project-lifecycle-error`.

### 3.3 What is not an entry point

No button, link, agent tool, MCP tool, supervisor method or `/api` route archives or deletes a
project. `LoopPanel` has no lifecycle action. The OpenCode adapter cannot issue one. A future API
would need the per-project owner role; the account/cookie boundary already exists (`docs/AUTH.md`),
but the only lifecycle surface is still the two Blazor routes above.

## 4. Archive versus permanent delete

| User question | Archive | Delete |
|---|---|---|
| What happens to the loop? | It stops. A `Running` or `Paused` loop row becomes `Stopped` with `StoppedByHuman` and actor `human`. No new claim starts. A run already in flight finishes and is kept. | It stops before the authoritative check. The delete is refused while a live run, lease or session exists (default cleanup). |
| Can the action be undone? | Yes. Restore clears `ArchivedAt` and returns the project to active. | No. The project row and the named artifacts are removed. |
| Tasks, runs, agents, approvals | Kept exactly as they are, read-only. | Removed with the project. |
| Worktrees and `atrium/<taskId>` branches | Kept. No git mutation. | Removed after path validation and row removal. |
| `.atrium/evidence/<runId>` and `.atrium/intake/<taskId>` | Kept. | Removed for recorded ids only. |
| OpenCode sessions | Stored session ids kept as history; no session is started, prompted or deleted. | Stored ids removed with the run rows; the external OpenCode session store is kept. An active recorded session blocks the default delete. |
| Repository checkout | Kept. | **Kept. Never deleted, never cleaned, never reset.** |
| Switcher and board default | Hidden from both. | Removed from both; the replacement rule applies when it was the last active project. |
| Human actor | The service accepts only `human`; the loop stop records `UpdatedBy = human` and the action is logged. | Same guard and log; the row is gone afterwards and no content-free audit table exists in the shipped schema. |

Archive is the normal "stop working on this, keep the history" action. Delete is the irreversible
"remove this project from AgentAtrium" action. The UI never uses the word "remove" for archive and
never presents archive as a form of delete.

**The asymmetry is deliberate.** Archive is allowed while work is in flight because it keeps every
row and artifact, is fully reversible, and the queue guard stops new claims. Delete destroys the
rows and files, so it refuses live work. Archive never needs the blocker list in §6; delete does.

## 5. Confirmation flow

### 5.1 Common dialog rules

- One shared modal component is used from both entry points. The three instances are
  `project-archive-dialog`, `project-delete-dialog` and `project-restore-dialog`.
- The title is the dialog's accessible name; the description is `aria-describedby`. The title and
  description nodes are `project-archive-title` / `project-archive-description`,
  `project-delete-title` / `project-delete-description` and the restore dialog's title and
  description respectively.
- The destructive button is never pre-focused. Archive, restore and the delete cancellation focus
  `Cancel`; delete focuses the name input.
- `Escape`, the close button and `Cancel` close the dialog without a request while `busy` is false.
  While a request is running, `Escape` and outside clicks do nothing, both buttons are disabled and
  the dialog has `aria-busy="true"` (`project-lifecycle-busy`).
- The page behind the dialog is inert and the dialog traps focus.
- On close, focus returns to the control that opened it. On success, focus moves to the page
  heading and the success message is announced in `project-lifecycle-status-message`
  (`role="status"`, `aria-live="polite"`).
- A blocker, name mismatch, replacement error or request failure is never a silent no-op; it is
  visible text with `role="alert"` (`project-lifecycle-error`) except for an open blocker list,
  which uses `project-lifecycle-blockers`.
- A pre-commit refusal changes nothing. That covers every typed refusal in §12.2 up to and
  including the row transaction: no project row, task, run, approval, agent, worktree, branch,
  evidence or intake change. The one documented exception is `CleanupFailed` (§5.5 step 10), which
  happens after the row commit and therefore reports leftovers rather than pretending the delete
  did not happen. The UI re-reads the persisted project state after every request and never shows
  an optimistic archived/deleted state.

### 5.2 Archive dialog

Title (`COPY_ARCHIVE_TITLE`), body (`COPY_ARCHIVE_BODY`), kept list (`COPY_ARCHIVE_KEPT_HEADING`,
`COPY_ARCHIVE_KEPT_1`, `COPY_ARCHIVE_KEPT_2`, `COPY_ARCHIVE_KEPT_3` and `COPY_ARCHIVE_KEPT_4`),
the note (`COPY_ARCHIVE_NOTE`) and buttons (`COPY_ARCHIVE_CANCEL`, `COPY_ARCHIVE_CONFIRM`). One
confirm is enough; there is no typing step. The kept list container is `project-archive-kept`;
the cancel button is `project-archive-cancel`. While the request runs the dialog shows
`COPY_ARCHIVE_BUSY`; success announces `COPY_ARCHIVE_SUCCESS` and a failure announces
`COPY_ARCHIVE_FAILURE` with the service reason.

The kept counts come from `GetArtifactCountsAsync` (§12.2). The dialog reads them at open. The
archive method recomputes them inside the transaction, so the dialog is a preview.

On confirm, the shipped service runs, in order:

1. Reject any actor other than `human` (`HumanOnly`, no read or write).
2. Preflight: the project exists and is active, and at least one other active project exists
   (`LastActiveProject` otherwise). This preflight does not touch the loop.
3. Stop the loop with `StoppedByHuman` and actor `human`; retry a conflicting transition up to
   three times. Any state other than `Stopped` returns `Conflict` and changes nothing.
4. Begin the transaction, lock every active `Projects` row with `FOR UPDATE`, re-find the target and
   re-check that more than one active project remains.
5. Lock the loop row `FOR UPDATE` and re-check that it is still `Stopped`.
6. Set `ArchivedAt = now` (`WHERE "Id" = @id AND "ArchivedAt" IS NULL`), count the retained
   artifacts and commit.

Task, run, approval, agent, worktree, branch, evidence and intake rows are not changed. A task in
`Review` stays in `Review`; its approve/reject controls are hidden while the project is archived and
return after restore. "Read-only history" is a product/UI rule: AgentAtrium exposes no edit, run,
review or lifecycle mutation for the project and writes no task or run row. It does not change
permissions on disk and does not rewrite the retained files.

If the project is the last active project, the entry point renders `project-archive-last-active`
with `COPY_ARCHIVE_LAST_ACTIVE` and disables the archive action (§3.2). If a race makes the project
last-active after the dialog opened, the server returns `LastActiveProject`; the dialog shows the
same copy in `project-lifecycle-error` with `data-reason="last_active_project"` and no optimistic
archived state is shown.

### 5.3 Delete dialog

The dialog is ordered: blockers, last-active replacement, `What will be removed`, `What will be
kept`, name input, buttons. It is scrollable on small screens; the name input and the buttons stay
reachable at 360 px width. The blocker section reads `PreviewDeleteAsync` (§12.2) once at open and
again on `COPY_BLOCKER_CHECK_AGAIN`; its rows are rendered, never inferred from the service's
free-text refusal.

- Title (`project-delete-title`, `COPY_DELETE_TITLE`) and body (`project-delete-description`,
  `COPY_DELETE_BODY`).
- Removed list (`project-delete-removed`, `COPY_DELETE_REMOVED_HEADING`, then `COPY_DELETE_REMOVED_1`,
  `COPY_DELETE_REMOVED_2`, `COPY_DELETE_REMOVED_3`, `COPY_DELETE_REMOVED_4`,
  `COPY_DELETE_REMOVED_5`, `COPY_DELETE_REMOVED_6` and `COPY_DELETE_REMOVED_7`) uses live counts
  from `GetArtifactCountsAsync`. Counts are read at open and re-read before the request; the dialog
  shows the new counts if the project changed.
- Kept list (`project-delete-kept`, `COPY_DELETE_KEPT_HEADING`, `COPY_DELETE_KEPT_1`,
  `COPY_DELETE_KEPT_2` and `COPY_DELETE_KEPT_3`).
- The name field (`project-delete-name`, label `COPY_DELETE_NAME_LABEL`, hint
  `project-delete-name-hint` with `COPY_DELETE_NAME_HINT`) compares `Ordinal` after trimming
  leading and trailing whitespace. Internal spaces, punctuation, case and accents must match.
- Mismatch copy (`COPY_DELETE_NAME_ERROR`) appears after the first edit and is associated with the
  input by `aria-describedby`; the input gets `aria-invalid="true"` only while the value is
  non-empty and wrong (`project-delete-name-error`).
- Buttons: `COPY_DELETE_CANCEL` (`project-delete-cancel`) and `COPY_DELETE_CONFIRM`
  (`project-delete-confirm`). Pressing Enter in the name input submits only when the name matches
  and the replacement rule is satisfied; otherwise it shows the same inline error and sends
  nothing. While the request runs the dialog shows `COPY_DELETE_BUSY`.
- Success copy (`COPY_DELETE_SUCCESS`) is announced and the page redirects to `/projects`; a
  pre-commit refusal announces `COPY_DELETE_FAILURE` with the service reason; a post-commit
  cleanup failure announces `COPY_DELETE_CLEANUP_FAILURE` (§5.5).

The delete is not one vague "delete everything" call. The dialog lists the exact categories, and the
service executes them in the fixed order in §5.5.

### 5.4 Last active project and the replacement picker

A project is the **last active project** when it is active (`ArchivedAt IS NULL`) and no other
project is active.

- If at least one other active project exists, no picker is shown. The board default falls back to
  the most recently opened other active project; if there is no browser selection, the oldest
  other active project by `CreatedAt`.
- If the target is the last active project, the delete dialog shows the required replacement
  picker (`project-delete-replacement`, label `COPY_DELETE_REPLACEMENT_LABEL`, body
  `COPY_DELETE_REPLACEMENT_BODY`). It lists every other existing project. Because the target is
  the only active project, **every other project is archived**: options render with
  `COPY_DELETE_REPLACEMENT_ARCHIVED` and `data-archived="true"`
  (`project-delete-replacement-option`, `data-project-id`). There is no "(active)" choice and no
  "leave the atrium empty" choice: at least one project must stay active.
- Choosing an archived project restores it to active (`ArchivedAt = NULL`) in the same transaction
  that removes the target. No option is preselected. `COPY_DELETE_CONFIRM` stays disabled until
  the human picks one; `project-delete-replacement-required` shows
  `COPY_DELETE_REPLACEMENT_REQUIRED`. Selecting a project announces
  `COPY_DELETE_REPLACEMENT_RESULT` in `project-lifecycle-status-message`.
- If the target is active, no other project exists and no replacement can be chosen, the picker
  renders the empty option list with `COPY_DELETE_NO_REPLACEMENT` and the confirm stays disabled.
  A sole active project cannot be deleted. Create or restore another project first.
- If the target is **archived**, it is not the last active project even when it is the only row.
  No replacement is shown or accepted. Deleting the sole archived project is allowed and leaves
  the atrium empty; restore it first if that is not the intent.
- The picker is a render-time decision that the service re-checks under the project lock, not a
  client-side guarantee. A replacement sent when the target is no longer the last active project
  is refused with `ReplacementInvalid` and the copy `COPY_DELETE_REPLACEMENT_INVALID`; the dialog
  re-reads and either hides the picker (another active project now exists) or keeps it (the chosen
  project disappeared). Nothing is deleted on that refusal.
- Archive never shows the picker. Archive is refused for the last active project (§5.2).

### 5.5 Delete execution order and failure semantics

The shipped service executes a delete in this order. The dialog's removed/kept lists describe it;
no step is implicit.

1. **Guard and preflight.** Reject a non-`human` actor (`HumanOnly`). Load the project. Compare the
   trimmed confirmation with the project name (`Ordinal`, `NameMismatch`). Compute whether the
   target is the last active project. Require a different existing replacement when it is
   (`ReplacementRequired` / `ReplacementInvalid`).
2. **Stop the loop.** Stop it as a human before any active-work decision, so a stopped loop is the
   durable state even when the delete is refused. A loop that cannot be stopped is `Conflict`.
3. **Preflight active work.** Read active runs, the live lease and the recorded OpenCode session
   ids. With the default cleanup options, `ActiveRun`, `LiveLease`, `ActiveSession` or
   `OpenCodeUnreachable` aborts with no row or file change. The loop stays `Stopped`.
4. **Validate paths.** Resolve every recorded worktree path. A path that is the repository checkout,
   an ancestor of it, outside the project worktree root, or not a recorded path is
   `InvalidWorktreePath` (`COPY_PATH_ERROR`) before any change.
5. **Begin the row transaction.** Lock every active `Projects` row `FOR UPDATE` and the target row,
   re-evaluate the last-active rule and the replacement under that lock, lock the loop row and
   verify it stayed `Stopped`, then lock the project's `TaskItems` rows `FOR UPDATE`. A supervisor
   claim uses `FOR UPDATE SKIP LOCKED`, so once these rows are locked no new claim can start.
6. **Authoritative re-check.** Re-read active runs, the live lease and the OpenCode sessions under
   the lock. A run that started after the preflight is caught here and refused (`ActiveRun`),
   keeping every row. Re-validate the worktree paths.
7. **Interrupt only when cleanup is explicitly selected.** The default path never interrupts a
   session; it would have refused in step 6. `ProjectCleanupOptions.CleanupActiveWork` is a
   service-level override that stops the loop and interrupts recorded sessions first. This UI does
   **not** expose that option; it always calls with `ProjectCleanupOptions.Default`.
8. **Fail pending worker commands.** Every still-`Pending` `WorkerCommands` row whose JSON payload
   names this project's id, a task id, a run id, a session id, a worktree path or a branch becomes
   `Failed` with `Error = "The project was deleted before this command ran."`, `CompletedAt = now`
   and `LeaseUntil = null`. Unrelated commands stay `Pending`. The command row is kept as a failed
   receipt, never deleted.
9. **Remove rows child-first.** `Approvals`, `RunEvents`, `Runs`, `TaskItems`,
   `TemporaryBoostEvents`, `TemporaryBoosts`, `Agents` (the EF entity is `AgentInstance`; the
   table is `Agents` in `docs/SPEC.md` §10), the team-scoped `Roles` whose `TeamId` belongs to the
   project's teams (shared roles are never deleted), `Teams`, `ProjectLoops`, then `Projects`. If a
   replacement was chosen and is archived, clear its `ArchivedAt` in the same transaction. Commit.
   This is the only irreversible step for rows. The teams extension is specified in
   `docs/TEAMS.md` §4.6.
10. **Remove workspace artifacts.** After the commit, remove each recorded worktree through
    `IWorktreeService.RemoveAsync` (missing local paths are skipped), delete each recorded
    `atrium/` branch through `DeleteBranchAsync` (protected branches are never targeted), delete
    `.atrium/evidence/<runId>` and `.atrium/intake/<taskId>` through the contained child-directory
    helper. The repository checkout and `.atrium` root are never targets.

**Failure semantics.** A failure before or during step 9 rolls back the row transaction and leaves
every row and file in place; the UI shows `COPY_DELETE_FAILURE` with the service reason. A failure in step 10
happens after the rows are gone: the project no longer exists, and the service returns
`CleanupFailed` naming the paths it could not remove. The UI must show
`COPY_DELETE_CLEANUP_FAILURE` and must not offer a retry against the vanished project; the human can
remove the named leftovers or restore them from a backup. The repository checkout is untouched in
both cases. There is no persisted "deleting" flag, heartbeat or retry dialog because the shipped
schema has none.

### 5.6 Restore dialog

Archived cards and the Danger zone open one confirm (`project-restore-dialog`,
`COPY_RESTORE_TITLE`, `COPY_RESTORE_BODY`, `project-restore-cancel`, `COPY_RESTORE_CANCEL`,
`project-restore-confirm`, `COPY_RESTORE_CONFIRM`). While the request runs the dialog shows
`COPY_RESTORE_BUSY`; success announces `COPY_RESTORE_SUCCESS`. Restore:

1. Rejects any actor other than `human`.
2. Requires the project to exist and be archived (`NotArchived` otherwise).
3. Clears `ArchivedAt` (`WHERE "Id" = @id AND "ArchivedAt" IS NOT NULL`).
4. Does **not** start the loop. The loop stays `Stopped` until the human presses Start.
5. Changes no task, run, approval, agent, worktree, branch, evidence or intake row.

If the atrium had no active project, the restored project becomes the board default. Otherwise the
current board default is unchanged.

## 6. Refusal states

### 6.1 Delete blockers

The dialog's blocker list comes from the read-only `PreviewDeleteAsync` (§12.2), which collects
instead of short-circuiting: if three things are live, it returns three blockers, and the dialog
lists three items with one `COPY_BLOCKER_CLOSE` button and a `COPY_BLOCKER_CHECK_AGAIN` action. The
delete confirm button is not rendered while the preview has any blocker.

The preview is a snapshot, not an authorization. On confirm the shipped `DeleteAsync` re-checks
under its row locks and returns only the first refusal in the fixed order `ActiveRun` →
`LiveLease` → `ActiveSession` → `OpenCodeUnreachable`. The dialog then replaces the preview list
with that one blocker (same `data-reason`, same copy) and keeps the confirm hidden; it must not
claim that the confirm enumerated every blocker. A preview with zero blockers never bypasses the
confirm-time check. The dialog title is `COPY_BLOCKER_DELETE_HEADING`; the intro is
`COPY_BLOCKER_DELETE_INTRO`. The list is `project-lifecycle-blockers`; each item is
`project-lifecycle-blocker`.

| Reason (`data-reason`) | Exact copy | Recovery |
|---|---|---|
| `active_run` | `COPY_BLOCKER_ACTIVE_RUN` | Open the run, stop it, wait for a terminal status, then reopen the dialog. |
| `live_lease` | `COPY_BLOCKER_LIVE_LEASE` | Wait for the lease to expire or stop the loop; the periodic recovery owned by the supervisor clears it. The dialog has a `COPY_BLOCKER_CHECK_AGAIN` action. |
| `active_session` | `COPY_BLOCKER_ACTIVE_SESSION` | Interrupt the session in OpenCode and wait until `GET /api/session/active` no longer lists it. |
| `opencode_unreachable` | `COPY_BLOCKER_OPENCODE_UNREACHABLE` | Restore the OpenCode connection; AgentAtrium refuses rather than guessing. |
| `race` | `COPY_BLOCKER_RACE` | The state changed after the dialog opened. The UI re-reads and shows the current blockers; no action was applied. |

The active-run check uses the run row, the lease check uses `LeaseUntil > now`, and the session
check uses the recorded run session ids (`Runs.OpenCodeSessionId`) against the OpenCode active
session endpoint. A health failure is an `opencode_unreachable` blocker because the product cannot
prove that no agent is still writing.

The shipped service messages never invite an explicit-cleanup switch: they tell the caller to stop
the run, loop or session and try again, because this surface has none (§5.5 step 7). The UI still
maps the typed `ProjectLifecycleError` to the copy above so the rendered wording stays stable; the
service message remains the fallback for a non-UI caller.

### 6.2 Archive refusal

Archive has exactly one state refusal beyond the human guard: the last active project
(`LastActiveProject`, `COPY_ARCHIVE_LAST_ACTIVE`). The entry point renders it inline
(`project-archive-last-active`) and disables the archive action; a race that returns it after the
dialog opens shows the same copy in `project-lifecycle-error`. A loop-stop conflict is a form error
with `COPY_BLOCKER_RACE`, not a blocker list. Archive does not inspect active runs, leases or
sessions; see §4.

## 7. Human-only rule and the explicit actor

AgentAtrium is a LAN/VPN control surface for shell-capable agents. Archiving, restoring and
deleting a project are reserved for the human owner. This is a product guard. The first-party
cookie boundary is in place (`docs/AUTH.md`); per-project owner permissions are still a later
slice, so keep the host on the LAN/VPN.

Rules:

- The only callers are the two Blazor routes. The component calls the lifecycle service with the
  constant `ProjectLifecycleActors.Human` for the delete preview, archive, restore and delete;
  there is no request parameter, query string, hidden field or agent role that can set another
  actor.
- The supervisor, run executor, reviewer gate, task queue, scheduler, OpenCode adapter, MCP tools
  and subagents have no lifecycle method and no permission that grants one.
- The service rejects any actor other than `human` before it reads or writes project state. The
  rejection is `COPY_HUMAN_ONLY_REFUSAL` and changes nothing.
- The explicit human actor is observable in the shipped data: the loop stop writes
  `ProjectLoops.UpdatedBy = human` and `StopReason = StoppedByHuman`, and the service writes a
  structured log entry naming the actor. The shipped schema has no `ProjectLifecycleEvents` table;
  a delete removes the project rows and leaves no content-free audit receipt. This document does
  not invent one.
- The Danger zone shows `COPY_HUMAN_ONLY_NOTE` permanently so the rule is visible before any
  button is pressed.
- The API surface does not grow. A future `/api/projects/{id}/archive` or `DELETE` route is
  forbidden until the M5 owner authentication exists; it must then require the owner role and
  enforce the same constant actor.

## 8. File and branch policy

All paths are resolved before any filesystem change. The **repository checkout** is
`Project.RepoPath`. It, its `.git` directory and every file AgentAtrium did not create are never
removed, cleaned or reset by archive or delete. There is no `rm -rf` of the repository and no
`git clean`/`git reset` in the project checkout.

| Artifact | Archive | Delete | Safety rule |
|---|---|---|---|
| Recorded task worktrees (`Runs.WorktreePath`, normally `{WorktreeRoot}/<taskId>`) | Kept; read-only history. | Removed through `IWorktreeService.RemoveAsync` after the row transaction commits. | Only paths recorded for this project and under the resolved worktree root. A path that equals `RepoPath`, is an ancestor of it, or is outside the root is `InvalidWorktreePath` before any change. A missing local path is already clean and skipped; a worker-owned path is removed on its worker. |
| Local branches `atrium/<taskId>` (`Runs.BranchName`) | Kept. | Removed through `DeleteBranchAsync` after the worktree is gone. | Exact recorded names only. Never delete `DefaultBranch`, `main`/`master`, a remote ref or the current `HEAD`. The service's branch guard refuses protected names. |
| `.atrium/evidence/<runId>` (under `<RepoPath>/.atrium`) | Kept. | Removed for recorded run ids only. | The helper resolves the child path and refuses it unless it is a strict descendant of `.atrium/evidence`. It never removes the `.atrium` directory itself or another project's folder. |
| `.atrium/intake/<taskId>` (under `<RepoPath>/.atrium`) | Kept; read-only source material. | Removed for recorded task ids only. | Intake files may be the only copy of uploaded material; the delete dialog counts the folders before the human types the name. Same strict-descendant rule as evidence. |
| OpenCode sessions (`Runs.OpenCodeSessionId`) | Stored ids kept as history; no session is created, prompted or deleted. | Stored ids removed with the run rows; AgentAtrium does **not** delete the external OpenCode session store. | Any active recorded session blocks the default delete (`active_session`). A delete started with the explicit cleanup override interrupts the recorded sessions first. |
| Worker commands (claims, leases, setup/verify, reviewer passes) | No new claim starts: the queue claim carries `AND EXISTS (SELECT 1 FROM "Projects" … WHERE "ArchivedAt" IS NULL)`, so an archived project hands out no work. The loop is `Stopped`. Already-queued commands are not cancelled. | Pending commands whose payload names this project, task, run, session, worktree or branch are marked `Failed` in the row transaction; unrelated commands stay `Pending`. | AgentAtrium never kills an arbitrary OS process. A command that is already executing must finish or be stopped through its normal run/loop control first. |
| Repository checkout (`RepoPath`, `.git`, source and user files) | Kept. | **Kept; never deleted.** | No lifecycle phase targets `RepoPath`. The delete dialog repeats this in `COPY_DELETE_KEPT_1`; success copy repeats it. |

`WorktreeRoot` may be outside the repository. Evidence and intake remain under
`<RepoPath>/.atrium`; worktrees use the configured root. A path that fails containment is
`InvalidWorktreePath` and aborts before the row transaction, with `COPY_PATH_ERROR`.

**Delete-safety invariant.** The set of files a delete can remove is exactly the set of paths
recorded on `Runs` and `TaskItems` for this project, filtered by the containment rules above. A
path that is not recorded, not under the root, or equal to/above the repository checkout is never
removed. There is no wildcard, no directory sweep and no `git clean`.

## 9. Archived visibility and restore path

While archived:

- The project is absent from the project switcher and from board/office default resolution.
- It is present under `/projects?filter=archived` with
  `data-testid="project-card-archived-badge"` (`data-archived-at`), `COPY_ARCHIVED_BADGE` and
  `COPY_ARCHIVED_SINCE`.
- The archived card, the `/settings/{projectId}` page and the `/runs?project={projectId}` history
  convey the archived state with `COPY_ARCHIVED_BADGE` and `COPY_ARCHIVED_SINCE`; the settings page
  shows the banner (`project-archived-banner`, `COPY_ARCHIVED_BANNER`) and
  `project-readonly-history` (`COPY_READONLY_HISTORY`). The filtered history renders
  `runs-project-filter` (`data-project-id`) with the project name and `COPY_ARCHIVED_RUNS_ALL`, and
  `runs-project-archived-badge` (`data-archived-at`). The board, office and review controls are
  not live: no Start/Pause/Resume/Stop, no approve/reject, no Retry prune, no task edits. The
  read-only region is `project-readonly`.
- Run history and run detail remain readable at `/runs?project={projectId}` and `/runs/{id}`; the
  runs are not hidden from the history. `/runs` without a query stays the all-project history. The
  archived project's runs appear with the normal persisted evidence.
- The current board selection falls back to the most recently opened other active project, else the
  oldest active project by `CreatedAt`; if there is none, the empty-atrium screen is shown.
- The supervisor never selects an archived project, even when it is the oldest project. Lease
  recovery is not run for it. The queue claim, `CountReadyAsync` and `GetNextReadyAtAsync` all
  exclude it, so a stale loop row cannot hand out work.

Restore paths:

1. `/projects?filter=archived` → card menu → `Restore project`.
2. `/settings/{projectId}` → Danger zone → `Restore project`.

Both open `COPY_RESTORE_*`. Restore is one confirm, is allowed only from archived, and leaves the
loop `Stopped`. It does not change any task or artifact. After restore the project appears in the
switcher and is eligible for the board default; if the atrium was empty, it becomes the default.

## 10. Keyboard, ARIA and `data-testid` contract

### 10.1 Keyboard

- Card overflow button: `Tab` reaches it; `Enter`/`Space` opens the menu; `ArrowDown` opens and
  focuses the first item; `ArrowUp`/`ArrowDown` move; `Home`/`End` jump; `Escape` closes and
  returns focus to the button; `Tab` closes the menu and moves naturally.
- Menu items are real `<button role="menuitem">` elements. No action triggers on hover.
- A disabled `Archive project` item stays focusable so its `aria-describedby` reason is announced;
  it does not open the dialog.
- Dialog: focus is trapped; `Tab`/`Shift+Tab` cycle inside; `Escape` closes only when not busy;
  focus returns to the invoking control. Delete focuses the name input; archive and restore focus
  `Cancel`.
- Replacement choices are native radio inputs in a `radiogroup`; arrow keys change the selection;
  the group is required and cannot be skipped by `Enter`.
- `Enter` in the name input sends the request only when the name and replacement rules pass.
  Otherwise it shows the inline error and sends nothing.
- Busy state disables both buttons, sets `aria-busy="true"`, and swallows `Escape`.
- The run history filter is ordinary page content: the project name is text, `COPY_ARCHIVED_RUNS_ALL`
  is a native link reachable by `Tab`, and the run table keeps its native table navigation. No
  keyboard trap and no custom role.

### 10.2 ARIA

- Dialogs: `role="dialog"`, `aria-modal="true"`, `aria-labelledby` → title, `aria-describedby` →
  description; the page behind is `inert`.
- Status/success: `project-lifecycle-status-message` with `role="status"`, `aria-live="polite"`.
- Blockers, mismatch and request errors: `project-lifecycle-error` with `role="alert"`; the
  multi-item blocker list is `project-lifecycle-blockers` with each `project-lifecycle-blocker`
  carrying `data-reason`.
- Archived state is conveyed by text (`Archived`), not colour alone.
- The Danger zone uses a heading and `aria-describedby` for the reversible/permanent distinction.
- The human-only note is static text, not an alert.
- Buttons have accessible names that include the project when the surrounding context is not
  enough: `aria-label="Archive project {project}"`,
  `aria-label="Delete project {project} permanently"`,
  `aria-label="Restore project {project}"`.
- The name input is labelled `COPY_DELETE_NAME_LABEL`, described by hint and error;
  `aria-invalid` only for a non-empty mismatch.
- Replacement group: `role="radiogroup"`, `aria-labelledby`, `aria-describedby` for the required
  helper. The selected choice's result is announced in `project-lifecycle-status-message`.
- `runs-project-filter` is a labelled group (`aria-label` naming the project) containing the
  project name, the `All runs` link and the archived badge as text; the filtered table keeps its
  column headers.

### 10.3 `data-testid` contract

These names are part of the automation contract and must not be renamed or localized.

| Area | Test IDs |
|---|---|
| Projects page | `projects-page`, `projects-filter-active`, `projects-filter-archived`, `project-card`, `project-card-menu`, `project-card-archive`, `project-card-delete`, `project-card-restore`, `project-card-runs`, `project-card-archived-badge`, `project-empty-active`, `project-empty-archived` |
| Settings | `project-settings-page`, `project-danger-zone`, `danger-archive-project`, `danger-delete-project`, `danger-restore-project`, `danger-human-only` |
| Shared blockers and states | `project-lifecycle-blockers`, `project-lifecycle-blocker`, `project-lifecycle-error`, `project-lifecycle-status-message`, `project-lifecycle-busy` |
| Run history (project filter) | `runs-project-filter`, `runs-project-archived-badge` |
| Archive dialog | `project-archive-dialog`, `project-archive-title`, `project-archive-description`, `project-archive-kept`, `project-archive-last-active`, `project-archive-cancel`, `project-archive-confirm` |
| Delete dialog | `project-delete-dialog`, `project-delete-title`, `project-delete-description`, `project-delete-removed`, `project-delete-kept`, `project-delete-replacement`, `project-delete-replacement-option`, `project-delete-replacement-required`, `project-delete-name`, `project-delete-name-hint`, `project-delete-name-error`, `project-delete-cancel`, `project-delete-confirm` |
| Restore dialog | `project-restore-dialog`, `project-restore-confirm`, `project-restore-cancel` |
| Archived view | `project-archived-banner`, `project-readonly`, `project-readonly-history` |

Required data attributes:

- `project-card`: `data-project-id`, `data-state` (`active` or `archived`).
- `project-card-archived-badge`: `data-archived-at`.
- `runs-project-filter`: `data-project-id`.
- `runs-project-archived-badge`: `data-archived-at`.
- `project-delete-removed` list items: `data-count` for `tasks`, `runs`, `run-events`,
  `approvals`, `agents`, `worktrees`, `branches`, `evidence`, `intake`.
- `project-lifecycle-blocker`: `data-reason` (`active_run`, `live_lease`, `active_session`,
  `opencode_unreachable`, `race`).
- `project-delete-replacement-option`: `data-project-id`, `data-archived` (always `"true"`: the
  picker appears only when the target is the last active project, so every option is an archived
  project; an active option is a contract violation, not a missing state).
- `project-lifecycle-error`: `data-reason` for a server refusal
  (`active_run`, `live_lease`, `active_session`, `opencode_unreachable`, `replacement_invalid`,
  `replacement_required`, `last_active_project`, `race`, `cleanup_failed`).

Tests assert the exact copy, disabled/enabled state, focus target, `aria-*` values and the
persisted `ArchivedAt`; a test that only checks "the handler ran" is not acceptance.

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
| `COPY_HUMAN_ONLY_NOTE` | `Only a human can archive, restore or delete a project. Agents, the supervisor and API clients cannot.` |
| `COPY_HUMAN_ONLY_REFUSAL` | `Project archive and delete are human-only actions. No change was made.` |
| `COPY_STATUS_ACTIVE` | `Active` |
| `COPY_STATUS_ARCHIVED` | `Archived` |
| `COPY_ARCHIVED_BADGE` | `Archived` |
| `COPY_ARCHIVED_SINCE` | `Archived {date}` |
| `COPY_ARCHIVED_BANNER` | `Archived project. This is read-only history. Restore the project to run work again.` |
| `COPY_ARCHIVED_RUNS_LINK` | `View run history` |
| `COPY_ARCHIVED_RUNS_ALL` | `All runs` |
| `COPY_READONLY_HISTORY` | `The loop is stopped and all controls are read-only while this project is archived.` |
| `COPY_PATH_ERROR` | `Nothing was deleted. AgentAtrium refused a path that is not a recorded worktree of this project. The repository checkout is untouched.` |

### 11.2 Archive

| ID | Exact copy |
|---|---|
| `COPY_ARCHIVE_TITLE` | `Archive "{project}"?` |
| `COPY_ARCHIVE_BODY` | `Archiving stops the project loop and hides {project} from the project switcher and the board default. Tasks, runs, agents, approvals, evidence, intake files, worktrees and branches are kept as read-only history. You can restore {project} at any time.` |
| `COPY_ARCHIVE_KEPT_HEADING` | `What will be kept` |
| `COPY_ARCHIVE_KEPT_1` | `{taskCount} tasks, {runCount} runs and {agentCount} agents, including their review verdicts and decisions.` |
| `COPY_ARCHIVE_KEPT_2` | `{worktreeCount} worktrees and {branchCount} local atrium branches.` |
| `COPY_ARCHIVE_KEPT_3` | `Evidence in .atrium/evidence and intake files in .atrium/intake.` |
| `COPY_ARCHIVE_KEPT_4` | `The repository checkout at {repo}; it is never deleted.` |
| `COPY_ARCHIVE_NOTE` | `The loop is stopped and no new work starts while the project is archived. A run already in flight finishes and stays in the history.` |
| `COPY_ARCHIVE_CANCEL` | `Keep project active` |
| `COPY_ARCHIVE_CONFIRM` | `Archive project` |
| `COPY_ARCHIVE_BUSY` | `Archiving {project}…` |
| `COPY_ARCHIVE_SUCCESS` | `Project "{project}" archived. Restore it from Projects › Archived.` |
| `COPY_ARCHIVE_FAILURE` | `Nothing was archived. {reason} The project is unchanged.` |
| `COPY_ARCHIVE_LAST_ACTIVE` | `This is the only active project. At least one project must stay active, so archive is unavailable. Delete it with a replacement instead.` |

### 11.3 Delete

| ID | Exact copy |
|---|---|
| `COPY_DELETE_TITLE` | `Delete "{project}" permanently?` |
| `COPY_DELETE_BODY` | `This cannot be undone. Deleting {project} removes the project row and the workspace artifacts listed below. The repository checkout is never deleted.` |
| `COPY_DELETE_REMOVED_HEADING` | `What will be removed` |
| `COPY_DELETE_REMOVED_1` | `The project row, its settings, budget and loop state.` |
| `COPY_DELETE_REMOVED_2` | `{agentCount} agents and their desks.` |
| `COPY_DELETE_REMOVED_3` | `{taskCount} tasks, {runCount} runs, {eventCount} run events and {approvalCount} review approvals.` |
| `COPY_DELETE_REMOVED_4` | `{worktreeCount} worktrees under the project worktree root.` |
| `COPY_DELETE_REMOVED_5` | `{branchCount} local branches named atrium/<taskId>.` |
| `COPY_DELETE_REMOVED_6` | `Evidence in .atrium/evidence/<runId> ({evidenceCount} run folders).` |
| `COPY_DELETE_REMOVED_7` | `Intake files in .atrium/intake/<taskId> ({intakeCount} task folders).` |
| `COPY_DELETE_KEPT_HEADING` | `What will be kept` |
| `COPY_DELETE_KEPT_1` | `The repository checkout at {repo}, including its .git directory and every file AgentAtrium did not create.` |
| `COPY_DELETE_KEPT_2` | `OpenCode session history on the OpenCode server. AgentAtrium removes only its stored session ids.` |
| `COPY_DELETE_KEPT_3` | `Every other project and every path outside this project's recorded worktrees, evidence and intake folders.` |
| `COPY_DELETE_REPLACEMENT_LABEL` | `Replacement project` |
| `COPY_DELETE_REPLACEMENT_BODY` | `This is the last active project. Choose the project the board should open after {project} is deleted. Only archived projects are available; the chosen project is restored when you confirm.` |
| `COPY_DELETE_REPLACEMENT_ARCHIVED` | `{replacement} (archived — will be restored)` |
| `COPY_DELETE_REPLACEMENT_REQUIRED` | `Choose a replacement project before deleting. At least one project must stay active.` |
| `COPY_DELETE_NO_REPLACEMENT` | `There is no other project to choose as the replacement. Create or restore another project before deleting this one.` |
| `COPY_DELETE_REPLACEMENT_RESULT` | `The board will open {replacement} after the delete.` |
| `COPY_DELETE_REPLACEMENT_INVALID` | `The replacement project is no longer valid. Nothing was deleted. Re-read the project list and choose again.` |
| `COPY_DELETE_NAME_LABEL` | `Type "{project}" to confirm` |
| `COPY_DELETE_NAME_HINT` | `The project name is case-sensitive.` |
| `COPY_DELETE_NAME_ERROR` | `The project name does not match. Type "{project}" exactly to enable Delete project permanently.` |
| `COPY_DELETE_CANCEL` | `Cancel` |
| `COPY_DELETE_CONFIRM` | `Delete project permanently` |
| `COPY_DELETE_BUSY` | `Deleting {project}…` |
| `COPY_DELETE_SUCCESS` | `Project "{project}" deleted. The repository checkout at {repo} was kept.` |
| `COPY_DELETE_FAILURE` | `Nothing was deleted. {reason} The project is unchanged.` |
| `COPY_DELETE_CLEANUP_FAILURE` | `The project row and its dependent rows were deleted, but some workspace artifacts could not be removed: {errors}. The repository checkout was kept.` |

### 11.4 Restore

| ID | Exact copy |
|---|---|
| `COPY_RESTORE_TITLE` | `Restore "{project}"?` |
| `COPY_RESTORE_BODY` | `Restoring makes {project} active again and puts it back in the project switcher. The loop stays stopped, so no work starts until you press Start. Tasks, runs, agents, evidence, intake files, worktrees and branches are unchanged.` |
| `COPY_RESTORE_CANCEL` | `Keep project archived` |
| `COPY_RESTORE_CONFIRM` | `Restore project` |
| `COPY_RESTORE_BUSY` | `Restoring {project}…` |
| `COPY_RESTORE_SUCCESS` | `Project "{project}" restored. Press Start when you want the loop to run.` |

### 11.5 Delete blockers

| ID | Exact copy |
|---|---|
| `COPY_BLOCKER_DELETE_HEADING` | `Delete is blocked` |
| `COPY_BLOCKER_DELETE_INTRO` | `Resolve these items before the project can be deleted:` |
| `COPY_BLOCKER_ACTIVE_RUN` | `Run {shortRunId} is {runStatus} for "{taskTitle}". Stop the run and wait until it ends before deleting "{project}".` |
| `COPY_BLOCKER_LIVE_LEASE` | `The supervisor holds a live lease on "{taskTitle}" until {leaseUntil}. Stop the loop or wait for the lease to expire, then try again.` |
| `COPY_BLOCKER_ACTIVE_SESSION` | `OpenCode reports session {sessionId} as active for "{taskTitle}". Interrupt it and wait until it is idle before deleting "{project}".` |
| `COPY_BLOCKER_OPENCODE_UNREACHABLE` | `AgentAtrium cannot reach OpenCode, so it cannot prove that no session is active. Restore the OpenCode connection and try again.` |
| `COPY_BLOCKER_RACE` | `The project changed while this confirmation was open. Nothing was archived or deleted. Review the current state and try again.` |
| `COPY_BLOCKER_CLOSE` | `Close` |
| `COPY_BLOCKER_CHECK_AGAIN` | `Check again` |

## 12. Data and service contract

### 12.1 Schema

The shipped schema is `Projects.ArchivedAt` (`timestamp with time zone`, nullable, `null = active`)
plus the partial index `ix_projects_archived_at` (`WHERE "ArchivedAt" IS NULL`). The
`AddProjectArchivedAt` migration adds both and its `Down` removes both. There is no
`LifecycleState`, `LifecycleChangedAt`, `LifecycleChangedBy`, `DeleteRequestedAt`, `DeletePhase`,
`DeleteHeartbeatAt`, `DeleteError` column and no `ProjectLifecycleEvents` table. An earlier draft of
this document proposed those; the shipped service uses `ArchivedAt` and a synchronous delete, and
this revision follows the shipped contract. `Agents` is the table name; `AgentInstance` is the EF
Core entity mapped to it.

`ArchivedAt` is read by:

- `DapperTaskQueue.TryClaimAsync`, `CountReadyAsync` and `GetNextReadyAtAsync` through the shared
  `ActiveProjectPredicateSql` (`EXISTS (SELECT 1 FROM "Projects" AS p WHERE p."Id" = @projectId AND
  p."ArchivedAt" IS NULL)`), so an archived project hands out no work.
- `SupervisorProjectSelector`, which filters `ArchivedAt == null` for selection.
- `DashboardService` and `ProjectDirectory`, which resolve the switcher and board default from
  active projects only.

### 12.2 Service surface

`ProjectLifecycleService` exposes:

- `ArchiveAsync(Guid projectId, string actor, CancellationToken)`
- `RestoreAsync(Guid projectId, string actor, CancellationToken)`
- `DeleteAsync(Guid projectId, string actor, string confirmation, Guid? replacementProjectId,
  ProjectCleanupOptions?, CancellationToken)`

`ProjectLifecycleModels` defines the typed results (`ProjectArchiveResult`,
`ProjectRestoreResult`, `ProjectDeleteResult`), `ProjectArtifactCounts`, `ProjectCleanupOptions`
and the `ProjectLifecycleError` enum. The UI maps errors, not free text:

| `ProjectLifecycleError` | UI handling | Copy |
|---|---|---|
| `HumanOnly` | form error, no state change | `COPY_HUMAN_ONLY_REFUSAL` |
| `LastActiveProject` (archive) | inline archive refusal, confirm disabled | `COPY_ARCHIVE_LAST_ACTIVE` |
| `ProjectNotFound`, `AlreadyArchived`, `NotArchived`, `Conflict` | re-read and show race/form error | `COPY_BLOCKER_RACE` |
| `NameMismatch` | name field error | `COPY_DELETE_NAME_ERROR` |
| `ReplacementRequired` | replacement picker required | `COPY_DELETE_REPLACEMENT_REQUIRED` |
| `ReplacementInvalid` | re-read and show replacement error | `COPY_DELETE_REPLACEMENT_INVALID` |
| `ActiveRun` | blocker `active_run` | `COPY_BLOCKER_ACTIVE_RUN` |
| `LiveLease` | blocker `live_lease` | `COPY_BLOCKER_LIVE_LEASE` |
| `ActiveSession` | blocker `active_session` | `COPY_BLOCKER_ACTIVE_SESSION` |
| `OpenCodeUnreachable` | blocker `opencode_unreachable` | `COPY_BLOCKER_OPENCODE_UNREACHABLE` |
| `InvalidWorktreePath` | form error, nothing deleted | `COPY_PATH_ERROR` |
| `CleanupFailed` | post-delete warning | `COPY_DELETE_CLEANUP_FAILURE` |

The delete dialog needs a read-only preview before the destructive call. The UI change must expose
two public read-only members on `ProjectLifecycleService`; neither starts a transaction, writes a
row, stops the loop or interrupts a session.

**Counts.** `GetArtifactCountsAsync(Guid projectId, CancellationToken)` returns
`ProjectArtifactCounts` and is the public wrapper over the existing private `CountArtifactsAsync`.
It is the same inventory the delete recomputes under its lock; the preview is never the authority.
The preview must use the delete's filters, not a looser count: worktrees and branches only for
recorded non-empty names, branches only when they start with `atrium/` and are not the
default/`main`/`master`, and evidence/intake only when the child folder still exists. A count that
includes a path the delete would keep is a contract violation.

**Blockers.** `PreviewDeleteAsync(Guid projectId, string actor, CancellationToken)` returns
`ProjectDeletePreviewResult`:

```csharp
public sealed record ProjectDeleteBlocker(
    ProjectLifecycleError Reason,          // ActiveRun, LiveLease, ActiveSession, OpenCodeUnreachable
    Guid? RunId = null,
    RunStatus? RunStatus = null,
    Guid? TaskId = null,
    string? TaskTitle = null,
    DateTimeOffset? LeaseUntil = null,
    string? SessionId = null);

public sealed record ProjectDeleteBlockerPreview(
    IReadOnlyList<ProjectDeleteBlocker> Blockers,
    bool OpenCodeReachable);

public sealed record ProjectDeletePreviewResult(
    ProjectLifecycleError Error,
    string? Message,
    ProjectDeleteBlockerPreview? Preview);
```

The three records live in `ProjectLifecycleModels.cs` next to `ProjectArtifactCounts`. No schema
change is involved.

`PreviewDeleteAsync` behaves exactly as follows:

- It rejects any actor other than `human` with `HumanOnly` before reading (`COPY_HUMAN_ONLY_REFUSAL`)
  and returns `ProjectNotFound` for an unknown id. Those are the only errors; blockers are a
  successful preview with a non-empty list.
- Active runs: every `Runs` row in `Starting`, `Running` or `WaitingForApproval` for this project,
  ordered by `StartedAt` then `Id`, one `ActiveRun` blocker each, with run id, status, task id and
  task title.
- Live leases: every `TaskItems` row with `Status = Running`, `LeaseOwner IS NOT NULL` and
  `LeaseUntil > now`, ordered by `LeaseUntil` then `Id`, one `LiveLease` blocker each with task id,
  title and lease expiry. Listing every lease is intentional: `DeleteAsync` reports only the first,
  but the human should see all of them.
- OpenCode sessions: the distinct non-empty `Runs.OpenCodeSessionId` values are checked against
  `IOpenCodeClient.GetActiveSessionsAsync`. Each active match is one `ActiveSession` blocker,
  ordered by session id (`Ordinal`), carrying the session id and the task of its earliest recorded
  run (`StartedAt`, then `Id`). When the call fails, the preview adds one `OpenCodeUnreachable`
  blocker and sets `OpenCodeReachable = false`; run and lease blockers found before the call are
  still returned. With no recorded session ids the client is not called and `OpenCodeReachable`
  is `true`.
- The list order is always `ActiveRun`, then `LiveLease`, then `ActiveSession`, then
  `OpenCodeUnreachable`, matching the order in which `DeleteAsync` refuses.
- It never returns blockers for another project, never reads a path from browser input and never
  removes anything. It is read-only but still human-guarded, so §7 holds for every lifecycle read
  and write.

A preview with zero blockers does not authorize the delete. `DeleteAsync` re-runs the same checks,
including the authoritative pass under the `FOR UPDATE` locks, and can return a single
`ActiveRun`/`LiveLease`/`ActiveSession`/`OpenCodeUnreachable` that appeared after the dialog
opened; the dialog then shows that one blocker as described in §6.1.

`ProjectCleanupOptions.Default` removes worktrees, branches, evidence and intake and refuses live
work. `ProjectCleanupOptions.Full` / `CleanupActiveWork = true` is an explicit operator override
that stops the loop and interrupts recorded sessions first. This UI always calls with the default;
the override is specified here only so the service contract is not silent about it.

## 13. Test plan

The backend behaviour is already covered by `docs/TESTING.md` and
`tests/AgentAtrium.Tests/Database/ProjectLifecycleTests.cs`. The UI contract below is the planned
coverage for the Blazor surface; it is **not** implemented in this change and is recorded as such
in the note after the lifecycle rows in `docs/TESTING.md`.

UI / component:

- `/projects` active and archived cards render the menu, badge, counts and exact labels; the menu
  keyboard and focus contract (Enter/Space, arrows, Home/End, Escape) is asserted.
- Archive dialog: exact copy, one confirm, cancel focus, no typing field, last-active action is
  disabled with `project-archive-last-active`, success moves to archived.
- Delete dialog: exact copy, disabled confirm until the exact name and replacement pass, case
  sensitivity, whitespace trim, Enter does not bypass, mismatch is announced, removed/kept lists
  include live counts, success redirects and announces.
- Last-active picker: absent when another active project exists, present when it is the last,
  required, offers archived projects only (`data-archived="true"`, never an "(active)" option and
  never an empty option), an archived choice restores and becomes the board default, and a sole
  active project with no other project shows `COPY_DELETE_NO_REPLACEMENT` with the confirm
  disabled.
- Blockers: each reason renders its exact copy and `data-reason`; multiple blockers render
  together; `Check again` re-reads; race shows no optimistic state.
- Preview service: `PreviewDeleteAsync` rejects a non-human actor, returns `ProjectNotFound` for an
  unknown id, lists every active run, every live lease and every active session in the fixed order
  with the correct ids, statuses, titles and expiry, returns `opencode_unreachable` while keeping
  the run/lease blockers it already found, and changes no row, file or loop state. It does not call
  OpenCode when no session id is recorded. A zero-blocker preview still does not authorize the
  delete: a blocker that appears afterwards is refused by the confirm and replaces the list.
- Run history filter: `/runs?project={id}` passes the id to `RunQuery.ListAsync(projectId:)` and
  renders only that project's runs and `runs-project-filter`; `/runs` stays all-project; an
  archived project shows `runs-project-archived-badge` and `COPY_ARCHIVED_RUNS_ALL` links back to
  `/runs`; an unknown id shows the empty history, never another project's runs.
  `RunQuery.GetProjectAsync` resolves an archived project's name and `ArchivedAt` (the active-only
  `IProjectDirectory` is not used) and returns `null` for an unknown id.
- Archived view: banner, badge, hidden switcher/default, read-only controls, the filtered `/runs`
  history, restore dialog and restored state.
- Human-only note renders; a non-human service call is rejected with copy and no state change.

Integration (Postgres + a temporary git repository), already shipped:

- Archive sets `ArchivedAt`, stops a Running loop with the human stop reason, leaves tasks, runs,
  approvals, agents, worktrees, branches, evidence and intake untouched, and excludes the project
  from the directory, board default and supervisor selection.
- Archive of the only non-archived project is `LastActiveProject` with no loop change.
- Restore clears `ArchivedAt`, leaves the loop Stopped, changes no task/artifact, and makes the
  project eligible for the default again.
- Delete removes the child rows in the documented order (`Approvals`, `RunEvents`, `Runs`,
  `TaskItems`, `TemporaryBoostEvents`, `TemporaryBoosts`, `Agents`, the project's team-scoped
  `Roles`, `Teams`, `ProjectLoops`, `Projects`; shared roles survive — `docs/TEAMS.md` §4.6),
  removes only the recorded worktrees and
  branches, removes only the project's evidence/intake folders, keeps `RepoPath` and its `.git`
  intact, restores a chosen archived replacement, and fails only the matching pending worker
  commands.
- A live run, live lease, active session and unreachable OpenCode each abort with no state change;
  an expired lease does not block. The explicit cleanup override interrupts and deletes.
- A path escape or foreign worktree is `InvalidWorktreePath` before any change; a cleanup failure
  after the row commit returns `CleanupFailed` and keeps the checkout.
- The queue guard rejects an archived project's claim; a run that starts after the preflight is
  caught under the delete lock.

## 14. Out of scope

- Soft-deleting a project and keeping the `Projects` row with a deleted flag. Delete is permanent;
  no project row survives.
- A persisted `Deleting` state, delete heartbeat, stall detection or `Retry deletion` dialog. The
  shipped schema has none; a delete either commits the row removal and then cleans up, or rolls
  back.
- Deleting remote branches or the OpenCode server's session store.
- Deleting the repository checkout, running `git clean`/`git reset`, or touching files
  AgentAtrium did not create.
- Per-agent, per-role or per-project permission overrides for archive/delete.
- A public or API-only lifecycle surface before per-project owner authorization exists.
