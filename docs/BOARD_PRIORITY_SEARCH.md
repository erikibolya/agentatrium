# Board priority editing and live queued/in-progress/failed task search

Status: **implemented contract**. It specifies two board features that share the same row markup
and the same snapshot:

1. a compact **P1–P5 priority control** on open top-level rows (Queued, In progress and Failed),
   goal steps and the detail sidebar, and
2. a **live search modal** for queued, in-progress and failed tasks, opened from the board header
   or with `Ctrl/Cmd+K`.

> **Board tabs:** `docs/BOARD_TABS.md` is authoritative for the four-tab board (Queued,
> In progress, Failed, Done), its order, counts, empty states, ARIA contract and search copy. This
> document keeps the priority and search mechanics; where the two disagree about tabs,
> `BOARD_TABS.md` wins.

No schema change is needed. `TaskItems.Priority` is already an `int` with a default of 3, the queue
already reads it, and `TaskService` already validates new tasks at 1–5. No new dependency is
needed. The search runs over the snapshot already in memory; the only new browser code is a small
vanilla JavaScript module for the shortcut, focus trap and scrolling.

The contract is written against the four-tab board:
`Home.razor` (Queued/In progress/Failed/Done tabs, `new-task-modal`), `TaskRowView.razor`,
`GoalRowView.razor`, `DashboardSnapshot.cs`, `BoardOrdering.cs` and `web/src/app.css`.
`TaskCardView.razor` is no longer rendered by `Home`; it is kept for its rendering tests and must
follow the same no-nested-buttons rule if it is ever reused.

## 0. Decisions at a glance

| Question | Decision |
| --- | --- |
| Priority scale | Persisted `int` 1–5. P1 is highest; lower number runs first. No fractional or new column. |
| Where it is editable | Queued, In progress and Failed top-level rows (Blocked is non-terminal), expanded goal steps, sidebar feature children, and the selected non-terminal task in the detail sidebar. Done and Cancelled tasks stay read-only. |
| Control shape | One compact `P#` chip that opens a non-modal priority panel with **Move up**, **Move down**, P1–P5. The chip replaces the old read-only badge. |
| Move semantics | Move up/down changes `Priority` by exactly ±1, clamped 1–5. It never changes `Status` or `CreatedAt`. |
| Equal priorities | Keep `CreatedAt` order (oldest first). The arrows jump the whole equal-priority band; they never reorder two rows inside one band. |
| Fixed groups | Queued and Failed are priority-first (`Priority`, `CreatedAt`, `Id`); In progress is Review first, then Running. A priority change can never cross the In progress bands. Done is newest-first by run end. |
| Queue | Claims eligible `Ready` tasks by `Priority ASC, CreatedAt ASC`; the Queued tab uses the same keys. |
| Search scope | The open-work union of Queued, In progress and Failed: their top-level rows plus non-terminal child steps (so Blocked/Failed rows remain searchable). No Done results and no archived project data. |
| Search input | One text input, live results, case- and diacritics-insensitive, multi-term AND across six fields. |
| Shortcut | `Ctrl+K` on Windows/Linux, `Cmd+K` on macOS; board view only; toggles the modal. |
| New dependency | None. No schema change, no migration, no server search endpoint. |

## 1. Current board facts the implementation must preserve

- `Home` draws **Queued**, **In progress**, **Failed** and **Done** tabs. Only the selected tab's
  rows are in the DOM; counts are top-level only and always visible, including `0`.
- Queued order is `Priority`, `CreatedAt`, `Id`; status never ranks there (a P1 Backlog row sorts
  above a P3 Ready row).
- In progress order is band 0 (`Review`) then band 1 (`Running`), then `Priority`, `CreatedAt`,
  `Id`. Review is an open approval gate, not a failure.
- Failed contains only `Blocked` top-level rows, ordered by `Priority`, `CreatedAt`, `Id`; the
  row pill stays `Blocked`. Membership comes from the persisted status, never from attempts/runs.
- Goals keep their persisted reconciled status: an open goal is `Backlog` on Queued, a blocked
  top-level goal lands on Failed, and an incomplete goal is never projected as a separate
  `Delegated` status.
- Done is newest first by `LatestRun.EndedAt ?? CreatedAt`, then priority, then id; it includes
  `Cancelled`.
- A goal is one top-level row. Its children are hidden until `goal-toggle` expands
  `goal-steps`; children are ordered by priority then `CreatedAt` and are not duplicated as
  top-level rows.
- The current P# is read-only text in `TaskRowView` (metadata line), in the sidebar header
  (`Role · P# · Status`), and in the sidebar `goal-children` list.
- `TaskRowView` is currently one `<button>`; `GoalRowView` places that button beside the
  `goal-toggle` button. Adding a priority button inside `TaskRowView` as it stands would nest a
  button inside a button, which is invalid. Section 3 fixes the markup.
- The queue claims with
  `Status = 'Ready' AND AvailableAt <= now AND AgentAttempts < MaxAttempts ORDER BY Priority, CreatedAt`.
  `AvailableAt` affects eligibility, not ordering.
- The snapshot refreshes every 3 s. The search modal and the priority panel must survive a refresh
  without losing the query, the current result, focus or an open goal.

## 2. Visual language

Use the existing dark board tokens and classes; do not introduce a second palette.

| Role | Token / value | Use here |
| --- | --- | --- |
| App background | `#0b1120` | Modal backdrop is `bg-black/70` over this. |
| Panel / dialog | `#111827` | Search dialog and priority panel. |
| Card | `#172033` | Result rows, priority trigger background. |
| Raised | `#1e293b` | Hover / pressed. |
| Border | `#334155` | Panel and result borders. |
| Soft border | `#243044` | Inner dividers. |
| Text | `#e2e8f0` | Titles and values. |
| Muted | `#94a3b8` | Meta. |
| Faint | `#64748b` | Hints and disabled labels. |
| Cyan | `#38bdf8` | Selection, focus ring, match highlight. |
| Amber | `#fbbf24` | P1 and stale-snapshot notice. |
| Pink | `#f472b6` | Review status (unchanged). |
| Lime | `#a3e635` | Working status only; never the priority control. |
| Danger | `#f87171` | Persist failure. |

Rules:

- Priority chips are mono, 10–11 px, uppercase-free (`P1`, not `P 1`). Trigger height 28 px on
  desktop and at least 44 px on touch. No lime and no red as a priority colour: lime means
  working, red means failure. P1 is amber, P2 is cyan, P3 uses `#e2e8f0`, P4/P5 use `#94a3b8`.
- The search dialog uses the same shell as `new-task-modal`: fixed overlay, `bg-black/70`,
  `backdrop-blur-sm`, `rounded-2xl`, `border-[#334155]`, `bg-[#111827]`, cyan section label and
  white dialog title.
- The existing type scale applies: 10–11 px mono labels, 12–13 px body/meta, 15–18 px titles,
  12 px buttons. Nothing readable is below 11 px.
- Focus is always visible: `outline-none ring-2 ring-[#38bdf8]/70 ring-offset-2
  ring-offset-[#111827]` (or the repository's equivalent). Hover is never the only affordance.

## 3. Priority control

### 3.1 Markup: no nested buttons

`TaskRowView` changes its root from `<button>` to a row container with a selection button and the
priority chip as siblings. The selection button keeps all current row content (status dot, title,
badges, metadata, status pill, elapsed). The chip must not select the task.

```razor
@* TaskRowView.razor — shape, not final class names *@
<div data-testid="task-row"
     data-task-id="@Task.Id"
     data-status="@Task.Status"
     data-priority="@Task.Priority"
     class="group relative flex w-full items-center gap-2 rounded-xl border px-3 py-2.5 @CardClass">
    <button type="button"
            data-testid="task-row-select"
            class="flex min-w-0 flex-1 items-center gap-3 text-left">
        @* current row content, unchanged *@
    </button>
    <PriorityControl Task="Task" ... />
    <span data-task-status="@Task.Status" ...>@StatusLabel</span>
    <span class="hidden ...">@Elapsed(Task.StartedAt)</span>
</div>
```

- `GoalRowView` keeps its `div` wrapper and its `goal-toggle` button. Its flex wrapper holds
  `TaskRowView` (whose own wrapper contains `task-row-select` and the priority chip) beside
  `goal-toggle`; no button is ever inside another button.
- `TaskCardView`, if reused, gets the same treatment: a card `div` with a select button and a
  chip, not a button containing a chip.
- The sidebar header already has no outer button; replace the `P#` text with the chip.
- The sidebar `goal-children` list currently uses one button per child. Change each entry to
  `div[data-testid="goal-child-row"]` containing
  `button[data-testid="goal-child-select"]` and the same priority chip. Clicking the chip must not
  select the child.
- Use `@key="Task.Id"` on every row and goal wrapper so an optimistic reorder does not destroy
  focus or the open panel. Keep the selected row highlighted exactly as today.

### 3.2 Trigger

The trigger is one native button. It replaces the read-only `P#` in all editable surfaces.

```html
<button type="button"
        data-testid="task-priority-button"
        data-task-id="{taskId}"
        data-priority="{1-5}"
        data-priority-state="idle|pending|error"
        aria-haspopup="dialog"
        aria-expanded="false"
        aria-controls="priority-popover-{taskId:N}"
        aria-label="Priority P3 for {title}. Change priority.">
  P3 <span aria-hidden="true">▾</span>
</button>
```

- `data-priority` is the value currently shown, including an optimistic one.
- Pending: `aria-busy="true"`, `aria-disabled="true"`, `data-priority-state="pending"`, no second
  click accepted. Keep it focusable and show a small pulse dot, not a spinner that shifts layout.
- Error: `data-priority-state="error"` and the error text in the row/sidebar region described in
  section 3.5.
- Read-only surfaces (Done-tab rows, a detail sidebar whose selected task is Done or Cancelled,
  and terminal child steps) render a plain span instead:
  `span[data-testid="priority-readonly"][data-priority]` with the old badge styling. The persisted
  terminal status wins because `UpdatePriorityAsync` rejects exactly that status. Never render a
  disabled chip where there is no action.
- Only one priority panel is open at a time. Opening another closes the first without a change.
- `aria-controls` on the trigger is present while the panel is open and omitted while it is
  closed; the panel id is `priority-popover-{taskId:N}`.

### 3.3 Panel

The panel is a non-modal dialog anchored to the trigger.

```html
<div id="priority-popover-{taskId:N}"
     role="dialog"
     aria-modal="false"
     aria-labelledby="priority-popover-title-{taskId:N}"
     data-testid="priority-popover"
     data-task-id="{taskId}"
     class="fixed z-40 w-[216px] rounded-xl border border-[#334155] bg-[#111827] p-3 shadow-2xl">
  <p id="priority-popover-title-{taskId:N}">Priority · {title}</p>
  <div role="group" aria-label="Priority levels">
    <button data-testid="priority-option-1" data-priority="1" aria-pressed="true|false">P1</button>
    ...
    <button data-testid="priority-option-5" data-priority="5" aria-pressed="true|false">P5</button>
  </div>
  <div class="border-t border-[#243044]">
    <button data-testid="priority-move-up">↑ Move up</button>
    <button data-testid="priority-move-down">↓ Move down</button>
  </div>
  <p>P1 runs first. Equal priorities keep the oldest task first.</p>
</div>
```

- Accessible names: options read "Set priority P1 (highest)" … "Set priority P5 (lowest)";
  arrows read "Move {title} up one priority level" / "Move {title} down one priority level".
- The current option has `aria-pressed="true"`; all others `false`.
- `Move up` is disabled at P1; `Move down` is disabled at P5. Disabled is native `disabled`.
- Desktop placement: 8 px below the trigger, right-aligned when the trigger is in the right half,
  left-aligned otherwise; flip above when fewer than 240 px remain below; never clip outside the
  viewport. Re-anchor after a re-render caused by a refresh.
- Below 640 px the panel becomes a bottom sheet: `position: fixed; inset-inline: 0; bottom: 0;
  max-width: 480px; margin-inline: auto; border-radius: 16px 16px 0 0; padding-bottom:
  env(safe-area-inset-bottom)`. A `bg-black/60` scrim covers the board; tap the scrim to close.
  All panel controls are at least 44 px tall.
- `z-40`, below the search/new-task modal (`z-50`). Opening search closes the panel.
- If the task disappears from the open-work set (Queued, In progress and Failed) while the panel
  is open, close it without an error and let the normal refresh/render remove the control.

### 3.4 Opening, closing and focus

- Click/Enter/Space on the trigger toggles the panel.
- On open, focus the currently pressed option. If a pending state prevents editing, focus the
  trigger instead.
- `Esc` closes the panel and returns focus to the trigger.
- Clicking outside closes the panel and returns focus to the trigger only if focus was inside the
  panel; a click on another row may take its own focus.
- `Tab`/`Shift+Tab` move through the panel in DOM order. Leaving the panel with `Tab` closes it.
- Selecting a level or an enabled arrow applies the change, closes the panel immediately and
  returns focus to the trigger. The trigger may move because of the new order; `@key` keeps focus
  on it.
- Choosing the level that is already pressed is a close-only no-op: no service call, no pending
  state, no error.
- The panel does not trap focus and does not set `aria-modal="true"`.

### 3.5 Persistence, optimistic state and errors

Add a narrow service rather than growing the intake path:

```csharp
public enum PriorityUpdateOutcome { Updated, Invalid, NotFound, Conflict, Failed }

public sealed record PriorityUpdateResult(
    PriorityUpdateOutcome Outcome,
    int? CurrentPriority,
    string? Error);

public interface ITaskPriorityService
{
    Task<PriorityUpdateResult> SetPriorityAsync(
        Guid projectId,
        Guid taskId,
        int newPriority,
        int expectedPriority,
        CancellationToken cancellationToken = default);
}
```

- Validate `newPriority` in 1–5 before touching the database. `Invalid` returns
  "Priority must be between 1 (highest) and 5."
- Update with one guarded statement:
  `UPDATE "TaskItems" SET "Priority" = @new WHERE "Id" = @id AND "ProjectId" = @project AND
  "Priority" = @expected`. No migration, no history row, no supervisor signal.
- Zero rows affected: read the row and return `NotFound` ("This task no longer exists.") or
  `Conflict` ("Priority changed in another tab. The board was refreshed."). Any other failure is
  `Failed` ("Priority wasn't saved. Try again."). Never throw into the render tree.
- The UI update is optimistic:
  1. Immediately show the new P value, set `pending`, and apply the same value as the sort key so
     the row moves at once.
  2. Call the service with the value that was displayed when the panel opened as
     `expectedPriority`.
  3. On `Updated`, apply the returned value to the in-memory task, clear `pending`, and call
     `RefreshAsync()`. The next successful snapshot is authoritative; if that read fails, the
     newly persisted value is still the correct one to show, and the normal `live-error` banner
     explains the stale board.
  4. On `Conflict`, `Invalid`, `NotFound` or `Failed`, drop the optimistic value, call
     `RefreshAsync()`, show the error and return focus to the trigger.
- A background snapshot that arrives while a request is pending must not flicker the chip back to
  the old value. Keep the pending override keyed by task id until the request completes.
- Error region: `p[data-testid="priority-error"][role="alert"][data-task-id]`, amber/red text
  directly under the row (or under the sidebar header). One error at a time is enough; a new
  attempt or a successful change clears it. Do not use a toast that can be missed.
- The row/sidebar surface is the only gate for editability. The service does not need a status
  guard: the UI decides whether the task is non-terminal (Queued, In progress or Failed), and an
  API caller outside the board cannot create a queue problem because the queue only reads Ready
  rows.

## 4. Ordering and move semantics

### 4.1 Fixed groups

The board order is fixed by group, then priority, then age:

| Tab | Group/band | How it is recognised |
| --- | --- | --- |
| Queued | Priority-first | `Backlog` or `Ready` |
| In progress | Band 0 | `Review` (the open approval gate) |
| In progress | Band 1 | `Running` |
| Failed | Priority-first | `Blocked` |
| Done | Newest run end first | `Done` or `Cancelled`, ordered by `LatestRun.EndedAt ?? CreatedAt` descending |

Within Queued, Failed and each In progress band: `Priority ASC`, then `CreatedAt ASC`, then `Id`
ascending. Done is separate (newest first). The groups never move relative to each other; a
priority change never edits `Status`, so it cannot leave its tab or In progress band. Goals keep
their persisted reconciled status, so an open goal is Queued and a blocked top-level goal is
Failed.

### 4.2 What Move up / Move down means

- **Move up** writes `Priority = current - 1`; **Move down** writes `Priority = current + 1`.
  Values are clamped to 1–5 by disabling the button at the bound, not by silently clamping a
  persisted value.
- The arrows never swap two tasks, never rewrite another task's priority, never change
  `CreatedAt`, and never change `Status`.
- A move crosses the whole band of the current priority at once. Example: B, C and D are P3, in
  CreatedAt order B, C, D. Moving D up to P2 puts D above B and C (all P3), but D joins any
  existing P2 rows at its CreatedAt position. Moving D again to P1 puts it above every P2 row;
  it cannot be placed between an older and a younger P1 row.
- Two tasks with the same priority are ordered by `CreatedAt`, oldest first. There is no drag and
  drop and no fractional rank: priority is a 1–5 band, not an arbitrary sequence. A person who
  wants a row above an older row in the same band chooses a higher band (a lower number). This is
  deliberate: the queue uses `CreatedAt` as the tie-breaker and the board must not claim an
  order the queue does not use.
- Bounds: P1 → Move up disabled; P5 → Move down disabled.
- If the new priority does not change the visible position because the target band already has
  older rows above it, the write still succeeds and the chip still updates. The board never
  pretends the row moved further than priority allows.

### 4.3 Goals and child steps

- A goal's priority moves the goal row within its persisted-status tab/band. Children are
  unaffected.
- A child step's priority reorders it inside its parent's expanded `goal-steps` list (priority,
  then `CreatedAt`). The child stays under the same parent; moves cannot promote it to a top-level
  row or change its status.
- Child steps are not grouped by their own status in the nested list: a Review child and a Ready
  child are ordered by priority/CreatedAt under the parent. This is the current `ChildTasksOf`
  behaviour and stays unchanged.
- A child step's priority also changes its project-wide queue position, because the queue sees all
  Ready tasks, not just siblings. The UI must not describe a child move as "within this goal"
  only: the hint says "P1 runs first; ready tasks are claimed across the project."

### 4.4 Queue relationship

- The queue claims only `Ready` tasks whose `AvailableAt <= now` and `AgentAttempts < MaxAttempts`, in
  `Priority ASC, CreatedAt ASC` order. Re-prioritising a Ready task therefore changes the next
  claim; re-prioritising Running, Review or Blocked changes its board position (and any future
  requeue) but cannot pre-empt the run already in flight.
- A backed-off Ready task remains on the board in its priority position even though it is not
  claimable until `AvailableAt`. The UI must not promise that the first card in Ready is always
  claimable at that instant.
- Within the Queued tab, the board's priority/CreatedAt order matches the queue's ordering. Across
  tabs it does not, because In progress surfaces Review before Running and Failed surfaces Blocked
  work separately. This is expected.

## 5. Search entry point and shortcut

### 5.1 Button beside New task

Replace the single right-hand New task button in the board header with an action group:

```html
<div class="flex flex-wrap items-center gap-2">
  <button type="button"
          data-testid="board-search-button"
          aria-keyshortcuts="Control+K Meta+K"
          aria-label="Search queued, in-progress and failed tasks (Ctrl+K)"
          class="... secondary ...">
    <span aria-hidden="true">⌕</span>
    <span>Search</span>
    <kbd aria-hidden="true">Ctrl K</kbd>
  </button>
  <button type="button" data-testid="new-task-button" ...>+ New task</button>
</div>
```

- Search is secondary (panel fill, `#334155` border, muted text, cyan on hover/focus). New task
  stays the cyan primary.
- The shortcut hint is `Ctrl K` on Windows/Linux and `⌘K` on macOS. Detect with
  `navigator.platform`/`userAgent` once, after first render; render `Ctrl K` as the SSR-safe
  default.
- At 640 px and below the group is full width; both buttons share the row equally, keep visible
  labels and are at least 44 px tall. If the header is too narrow, they wrap and each becomes full
  width; Search remains first.
- The button is only on the board view. The office keeps its current header.

### 5.2 Ctrl/Cmd+K

- A small vanilla module `wwwroot/js/board-search.js` registers one document `keydown` listener.
  Home imports it once and calls `setEnabled(true/false)` when the view changes; it unregisters on
  dispose.
- Match exactly `key === "k" || key === "K"`, `(ctrlKey || metaKey)`, and neither `altKey` nor
  `shiftKey` (so `Ctrl+Shift+K` is left alone).
- When enabled: `preventDefault()` and call back into .NET to toggle the modal.
- Ignore the shortcut when the event target is any editable element (`input`, `textarea`, `select`,
  `[contenteditable="true"]`), including the search input, and while `new-task-modal` is open.
  The search input has its own key handler for the toggle, so the document listener must not also
  fire for it.
- The module is disabled in the office view, so the browser's own `Ctrl+K` is not stolen there.
- `Ctrl/Cmd+K` while the modal is open closes it and returns focus to the Search button.

## 6. Search modal

### 6.1 Shell and layout

Model the shell on `new-task-modal`, but keep the search list as the main body.

```html
<div data-testid="task-search-modal"
     class="fixed inset-0 z-50 flex items-center justify-center bg-black/70 p-4 backdrop-blur-sm">
  <div role="dialog"
       aria-modal="true"
       aria-labelledby="task-search-title"
       aria-describedby="task-search-description"
       data-testid="task-search-dialog"
       class="flex max-h-[min(680px,85vh)] w-full max-w-2xl flex-col overflow-hidden rounded-2xl border border-[#334155] bg-[#111827] shadow-2xl">
    <header>...</header>
    <div class="border-b ...">
      <label for="task-search-input" class="sr-only">Search queued, in-progress and failed tasks</label>
      <input id="task-search-input" data-testid="task-search-input" role="combobox" ... />
      <button data-testid="task-search-clear">Clear</button>
      <button data-testid="task-search-close" aria-label="Close search">Close</button>
    </div>
    <div data-testid="task-search-results" role="listbox" ...>...</div>
    <footer data-testid="task-search-footer">...</footer>
  </div>
</div>
```

- Header: cyan mono label `Search`, title `Search queued, in-progress and failed tasks`
  (`id="task-search-title"`), one muted line (`id="task-search-description"`): "Titles,
  descriptions, acceptance criteria, role, agent and parent goal. Only queued, in-progress or
  failed open work; done and cancelled work stays out." Close button in the top-right, same style
  as the new task modal's Close.
- Input: `type="text"`, `autocomplete="off"`, `spellcheck="false"`, `maxlength="200"`,
  `placeholder="Search queued, in-progress and failed tasks…"`, bound on `oninput` (no debounce;
  the snapshot is local). The Czech strings mirror the same pool: `Hledat úkoly ve frontě,
  v průběhu a selhané` / `…`, with hints naming `selhané`/`selhaný` tasks.
- A `Clear` button appears only when the query is not empty; it clears the query, returns focus to
  the input and shows the empty-query hint.
- Footer: left, count (`3 matches` / `1 match` / `50 of 61 matches`); right, key hints
  `↑↓ to move · Enter to open · Esc to close`. On touch widths the key hints are replaced with
  `Tap a task to open it`.
- Desktop: centered, `max-w-2xl`, maximum height 85vh, list scrolls inside. Backdrop click closes.
- Mobile (<640 px): full screen sheet, `h-[100dvh]`, no outer padding, dialog `h-full w-full
  rounded-none`, header stays visible at the top so the on-screen keyboard does not hide the
  input, list flexes and scrolls, footer respects `env(safe-area-inset-bottom)`. The overlay does
  not push a history entry; `Esc`, the close button and the backdrop close it.

### 6.2 Opening, closing and background

- Opening: store the element that opened it (button or currently focused element), set the board
  shell `inert` and `aria-hidden="true"`, lock body scroll, render the dialog, then focus the
  input. The query starts empty on every open.
- Closing: restore `inert`, `aria-hidden`, body scroll and focus. If the user chose a result,
  focus follows section 9; otherwise focus returns to `board-search-button`.
- Opening search closes any open priority panel. Opening `new-task-modal` is impossible while
  search is open because the overlay is modal; `Ctrl/Cmd+K` is ignored while the new-task modal
  is open.
- Clicking the backdrop closes. Clicking inside the dialog does not.
- Clearing/keeping the query on close: closing always clears the query and the current result, so
  reopening is a fresh search. The board selection made from a result is not undone.

## 7. Matching rules

### 7.1 Searchable set

A task is searchable when it is open work, i.e. it can appear on the Queued, In progress or Failed
tab:

- **Top-level task** (`ParentTaskId is null`): searchable when
  `Status is not Done and not Cancelled` — this includes `Blocked`/Failed rows.
- **Child step** (`ParentTaskId is not null`): searchable when its parent is one of those
  searchable top-level rows and the child's own status is not Done and not Cancelled.

This mirrors the union of the Queued, In progress and Failed tabs. Consequences:

- A Done or Cancelled child of an open goal is not searchable; child steps still need a
  non-terminal status to appear.
- A child whose parent is Done or Cancelled is not searchable, even if the child's own status is
  Ready.
- A Done or Cancelled top-level task is not searchable, even though the Done tab shows it.
- A Blocked top-level task (shown on Failed) is searchable; selecting it opens the Failed tab.
- Goals keep their persisted reconciled status, so an open goal is searchable because it is open
  work, not because of a UI projection.
- Child results are included even when their parent goal is collapsed; selecting one expands the
  parent (section 9).

The search does not read the database and does not add a server endpoint. It uses the current
`DashboardSnapshot`. While the modal is open, the normal 3 s refresh updates the source list in
place (section 10).

### 7.2 Fields

For every searchable task, match over:

1. `Title`
2. `Description`
3. `AcceptanceCriteria`
4. role name (`TaskCard.Role`)
5. agent name (see read-model note below)
6. parent goal title (`TaskCard.ParentTitle`)

Status, priority, ids, run evidence and branch names are not text-search fields; they remain
visible as metadata on the result.

Read-model additions (no schema change):

- Add `string AcceptanceCriteria` to `TaskCard` and project `TaskItems.AcceptanceCriteria` in
  `DashboardService`. It is already stored and already used by the task/review prompts.
- Add `string? AssignedAgentName` (or equivalent) from the project's agent for the task's role,
  picked by `DeskIndex` then `Id` when a role has more than one agent. The existing
  `TaskCard.AgentName` is run evidence from `LatestRun` and is null for a Ready task; search must
  not silently miss "Milo" just because no run exists. Resolve one value,
  `AgentName ?? AssignedAgentName ?? "Unassigned"`, and use it for both matching and display so
  every agent match is visible in the result.
- `ParentTitle` already exists and is projected. No other field is needed.

### 7.3 Normalisation

Normalise both the query and every field with the same fold:

1. Trim and lowercase with `ToLowerInvariant`.
2. Unicode `FormD`, remove `NonSpacingMark` (covers Czech `á č ď é ě í ň ó ř š ť ú ů ý ž`).
3. Apply a small map for letters that do not decompose: `ł→l`, `đ→d`, `ø→o`, `æ→ae`, `œ→oe`,
   `ß→ss`, `þ→th`.
4. Replace every rune that is not a letter or digit with a single space; collapse whitespace runs;
   trim again.

Examples: `Kuchyň` matches `kuchyn`; `Příliš` matches `prilis`; `Łódź` matches `lodz`;
`review/gate` matches the terms `review` and `gate`; `P1` matches `p1`.

Normalisation must keep an index map back to the original string so highlights cover the original
characters, including a single `ß` highlighted for `s`. Merge overlapping ranges before rendering.

### 7.4 Multi-term AND

- Split the normalised query on whitespace. Drop empty terms.
- A task matches when **every** term is found in at least one of the six fields. Different terms
  may match different fields. There is no phrase search, OR, negation, wildcard or field prefix.
- One-character terms are allowed. A whitespace-only query is the empty-query state, not a match
  for everything.
- A term can match multiple fields. Once a task matches, only its match kind (title prefix, title
  contains or other field) and the tie-break keys decide its position; a matched field does not
  add points.
- Matching is substring matching on the normalised field, not whole-word matching.

### 7.5 Ranking

`TaskSearch.Search` ranks each matching task by match kind first:

1. `TitlePrefix` — the normalised title starts with the normalised query.
2. `Title` — every term appears in the normalised title, but the title does not start with the
   whole query.
3. `Other` — the terms matched at least one of the other searchable fields.

Within the same match kind, tie-break by:

1. `Priority` ascending.
2. `CreatedAt` ascending (oldest first).
3. `Id` ascending.

Status, tab and display group are never ranking keys in search: a Blocked/Failed row, a Review row
and a Ready row with the same match kind and priority sort only by creation time and id. Search
returns the same ordered list for the open-work pool of Queued, In progress and Failed.

Render at most **50** results. If more match, the footer says `50 of N matches`; the list scrolls.
The ranking is deterministic and stable across refreshes for an unchanged snapshot.

## 8. Suggestion content and highlighting

Each option is a flat result row inside the listbox:

```html
<div role="option"
     id="task-search-option-{taskId:N}"
     data-testid="task-search-result"
     data-task-id="{taskId}"
     data-result-index="{0-based}"
     data-status="{status}"
     aria-selected="true|false"
     class="...">
  <span data-testid="task-search-result-status" class="...">Review</span>
  <span class="min-w-0 flex-1">
    <span class="block truncate text-[13px] font-semibold text-white">@Highlight(Title)</span>
    <span class="mt-0.5 block font-mono text-[10px] uppercase tracking-[0.08em] text-[#94a3b8]">
      P@Priority · @Role · @AgentName
      @if (ParentTitle is not null) { <span>· From goal · @Highlight(ParentTitle)</span> }
    </span>
    @if (Snippet is not null) {
      <span class="mt-1 block text-[11px] leading-5 text-[#94a3b8]">@Highlight(Snippet)</span>
    }
  </span>
</div>
```

- Status pill uses the existing row tones and label (`Blocked` for Failed work; never `Failed` as
  a row status).
- The meta line always shows `P#`, role and the resolved agent name from section 7.2; the parent is
  appended for child steps.
- Snippet: if a term matches `Description`, show at most 120 characters around the first match,
  trimmed at word boundaries where practical, with leading/trailing ellipsis. If no description
  match but acceptance matches, use acceptance. If only role/agent/title matches, omit the
  snippet; those values are already visible and highlighted.
- Highlight every occurrence of every term in the visible title, meta values and snippet with
  `<mark data-testid="task-search-highlight" class="rounded bg-[#38bdf8]/20 px-0.5 text-[#e0f2fe]">`.
  Do not use the browser's yellow default. Render a list of text/`mark` segments, never
  `MarkupString`, so task text cannot inject HTML.
- The option's accessible name is the concatenation of title, status, priority, role, agent and
  parent (the visible text is sufficient; `aria-label` is optional).
- Selected option: `bg-[#38bdf8]/10`, cyan left border, text unchanged. Hover uses
  `bg-[#1e293b]`; it is not the only indication.
- Empty meta values are omitted, not rendered as `· ·`.

## 9. Keyboard, focus and selection

### 9.1 Keys

| Context | Key | Behaviour |
| --- | --- | --- |
| Board (not typing) | `Ctrl+K` / `Cmd+K` | Open search, prevent default. If search is open, close it and focus the Search button. Ignored in editable fields and while new-task is open. |
| Search input | `ArrowDown` | Move the current option down; if none, select the first; wrap from last to first. |
| Search input | `ArrowUp` | Move up; wrap from first to last. |
| Search input | `Enter` | Open the current option. If no current option, do nothing. Ignore while an IME composition is active. |
| Search dialog (any focus) | `Esc` | Close, clear the query, focus the Search button. |
| Search dialog (any focus) | `Ctrl+K` / `Cmd+K` | Close and focus the Search button (toggle). |
| Search input | `Tab` / `Shift+Tab` | Cycle inside the dialog: input → Clear (when visible) → Close → input. Never tab into the board. |
| Priority panel | `Esc` | Close and focus the trigger. |
| Priority trigger | `Enter` / `Space` | Toggle the panel. |

- The input keeps DOM focus for the whole search; options are not tab stops. The current option is
  expressed with `aria-activedescendant`, not by moving focus.
- The dialog's DOM order is input, Clear, Close (put Close visually top-right with CSS if needed)
  so the Tab cycle above is literal.
- Mouse hover moves the current option visually and updates `aria-activedescendant` but does not
  move focus. Click/tap opens the option immediately.
- The current option is scrolled into view inside the list without scrolling the page.
- `Enter` on a result must not submit a form; there is no `<form>`, and the handler calls
  `preventDefault` where needed.

### 9.2 Selection and focus return

When a result is chosen (Enter, click or tap):

1. Close the modal and clear the query.
2. Switch to the tab that owns the result (`TabOf`): Queued, In progress or Failed; the search never returns Done/Cancelled work.
3. If the chosen task is a child step, add its `ParentTaskId` to `_expandedGoalIds` so its row
   exists. If it is a top-level row, no expansion is needed.
4. Select the task through the same `SelectTaskAsync` path used by a row (loads the sidebar and
   run evidence). The search does not duplicate selection logic.
5. After the next render, scroll `[data-testid="task-row"][data-task-id="{id}"]` into view
   (`block: "center"`) and focus `[data-testid="task-row-select"]` inside it, using
   `focus({ preventScroll: true })` after the scroll.
6. If the row cannot be rendered (the task disappeared or became terminal between the click and
   the render), keep the modal closed, refresh, focus the Search button and show a polite
   `data-testid="task-search-error"` message: "That task is no longer in Queued, In progress or
   Failed." Do not leave focus on a removed element.

On close without a selection (`Esc`, backdrop, Close, `Ctrl/Cmd+K`), focus returns to
`board-search-button`; if the board is now empty and that button no longer exists, focus the board
main region instead.

## 10. States and refresh behaviour

### 10.1 Empty query

- Input is focused, the listbox is not rendered, `aria-expanded="false"`, no
  `aria-activedescendant`.
- Show `data-testid="task-search-hint"` with: "Type to search queued, in-progress and failed tasks.
  Titles, descriptions, acceptance criteria, role, agent and parent goal."
- Footer count is omitted or says `Type to search`; it does not claim `0 matches`.
- `↑/↓/Enter` do nothing. `Esc` closes.

### 10.2 No results

- Show `data-testid="task-search-empty"`:
  "No queued, in-progress or failed task matches “{query}”." plus the muted line "Search covers
  queued, in-progress and failed tasks only; done work is on the Done tab."
- No listbox is rendered; `aria-expanded="false"`. The input still has focus.
- Footer says `0 matches`. `↑/↓/Enter` do nothing. `Esc` closes. The Clear button is visible.

### 10.3 Results

- Listbox rendered with `data-testid="task-search-results"`, `role="listbox"`,
  `aria-label="Matching queued, in-progress and failed tasks"`, `aria-multiselectable="false"`.
- The first result is active on the first non-empty query; subsequent keystrokes keep the active
  task id if it is still a result, otherwise select the result at the previous index (clamped),
  otherwise none.
- The count in the footer and the visually hidden status region update live.

### 10.4 Refresh while open

The 3 s snapshot refresh must not disturb the modal:

- Keep the modal open, the query, focus where the user left it and the list scroll position.
- Recompute matching and ranking from the new snapshot.
- Preserve the current result by task id. If it vanished, choose the result at the previous index
  (clamped), else none; scroll the new current result into view.
- Update visible priority, status, assigned agent, parent goal and run-independent metadata in
  place. A task that leaves the open-work set (for example a normal task becoming Done) disappears
  from the results; a newly queued, in-progress or failed task can appear.
- If a query is active and the new snapshot has no matches, switch to the no-results state without
  closing.
- The board's existing `live-indicator`/`live-error` stays behind the modal. Inside the dialog,
  when `_refreshError` is not null, show
  `data-testid="task-search-stale"` (`role="status"`, amber): "Showing the last good snapshot.
  Retrying…". Search still works on that snapshot.
- If the snapshot becomes null (project removed), close the modal, clear search state and let the
  board's empty state render. Do not restore focus to a trigger that no longer exists.
- If a priority edit made in another tab changes a result's rank, re-rank without changing the
  active id; if the active row moved off-screen, scroll it into view.

### 10.5 Long query / single character

- `maxlength=200`; longer paste is truncated by the browser.
- A one-character query searches normally. Leading/trailing whitespace is ignored. A query made
  only of whitespace is the empty-query state.
- Repeated spaces collapse. Punctuation becomes a separator (section 7.3), so `fix: login` and
  `fix login` behave the same.

## 11. ARIA and accessibility contract

Search trigger:

- `aria-label="Search queued, in-progress and failed tasks (Ctrl+K)"` (macOS may say `⌘K`),
  `aria-keyshortcuts="Control+K Meta+K"`.

Dialog:

- `data-testid="task-search-dialog"`, `role="dialog"`, `aria-modal="true"`,
  `aria-labelledby="task-search-title"`, `aria-describedby="task-search-description"`.
- `task-search-title` is the visible `h2`; the description is the visible muted line. Both ids are
  unique in the document.
- Background board shell is `inert` while open; restore exactly the previous state.

Input:

- `role="combobox"`, `aria-autocomplete="list"`, `aria-expanded="true|false"`,
  `aria-controls="task-search-results"` only while the listbox exists,
  `aria-activedescendant="task-search-option-{id}"` only while an option is active,
  `aria-describedby` the hint/description id.
- A real `<label for="task-search-input" class="sr-only">Search queued, in-progress and failed tasks</label>`;
  the placeholder is not the label.

Results:

- `role="listbox"` with `aria-label="Matching queued, in-progress and failed tasks"`.
- Each result `role="option"` with a stable `id`, `aria-selected`, and `data-task-id`.
- Active option has `aria-selected="true"`; the others `false`. The input's
  `aria-activedescendant` points at the current option.
- Highlighted `<mark>` text is plain text to the accessibility tree; no extra label.

Status announcements:

- One visually hidden `div[data-testid="task-search-status"][role="status"][aria-live="polite"]
  [aria-atomic="true"]` announces `N matching queued, in-progress and failed tasks` / `No matching queued, in-progress and failed tasks`. Do not
  announce on every render, only when the query or result count changes. The visible no-results
  block is plain text; this live region is its single announcement.
- `task-search-stale` has its own `role="status"` and is not repeated in the hidden count region,
  so the stale notice is announced once.

Priority control:

- Trigger has an explicit `aria-label` including the title and current P value, plus
  `aria-haspopup="dialog"` and `aria-expanded`.
- Panel has `role="dialog"` (not modal), `aria-modal="false"`, `aria-labelledby`; options are
  toggle buttons with `aria-pressed`; arrows are native buttons with explicit labels and `disabled`
  at bounds.
- Error region uses `role="alert"`.

General:

- Focus rings meet 3:1 against the panel; text meets 4.5:1.
- All interactive targets are at least 32×32 px desktop and 44×44 px on touch.
- No information is conveyed by colour alone: P1 also reads `P1`; selected option also has
  `aria-selected`; stale state also has text.
- Reduced-motion users get no pulse animation beyond the existing `animate-pulse` conventions; the
  pending chip may show a static dot when `prefers-reduced-motion: reduce`.

## 12. Exact test ids

Use these names verbatim. Where an id repeats per task, scope the assertion by
`data-task-id` on the row or result.

### Priority

| Test id | Element / purpose |
| --- | --- |
| `task-row` | Row wrapper (`div`) with `data-task-id`, `data-status`, `data-priority`; replaces the old button root. |
| `task-row-select` | The row's native selection button. |
| `task-priority-button` | Editable priority chip (`P#`), with `data-task-id`, `data-priority`, `data-priority-state`. |
| `priority-readonly` | Non-editable P# badge on terminal/Done surfaces outside the open-work set; `data-priority`. |
| `priority-popover` | Open priority panel; `data-task-id`; `role="dialog"`. |
| `priority-option-1` … `priority-option-5` | P1–P5 option buttons; `data-priority`, `aria-pressed`. |
| `priority-move-up` / `priority-move-down` | Arrow buttons; `disabled` at bounds. |
| `priority-error` | Inline `role="alert"` error; `data-task-id`. |
| `goal-child-row` | Sidebar feature-child wrapper. |
| `goal-child-select` | Sidebar feature-child selection button. |

### Search

| Test id | Element / purpose |
| --- | --- |
| `board-search-button` | Header Search entry point. |
| `task-search-modal` | Fixed overlay. |
| `task-search-dialog` | Dialog box (`role="dialog"`). |
| `task-search-input` | The combobox input. |
| `task-search-clear` | Clear-query button (only when query is non-empty). |
| `task-search-close` | Close button. |
| `task-search-results` | Listbox (`role="listbox"`). |
| `task-search-result` | One option (`role="option"`); `data-task-id`, `data-result-index`, `data-status`. |
| `task-search-result-status` | Status pill inside a result. |
| `task-search-highlight` | Each `<mark>` around a matched span. |
| `task-search-hint` | Empty-query hint. |
| `task-search-empty` | No-results message. |
| `task-search-status` | Visually hidden polite live region. |
| `task-search-count` | Visible footer count. |
| `task-search-stale` | Last-good-snapshot notice while a refresh is failing. |
| `task-search-error` | Selection race / action error. |
| `task-search-footer` | Footer container. |

Do not reuse `new-task-*` ids for search, and do not reuse `task-search-*` ids for the new-task
modal.

## 13. Test scenarios a programmer must cover

These are the user-visible paths and persisted states; they are listed here so the implementation
does not need a second UX decision. Follow the repository policy: test through the real rendered
path and assert persisted state, not only that a handler ran.

### Priority

1. A queued, in-progress or failed top-level row, an expanded goal step and the detail sidebar
   each render `task-priority-button` with the persisted P value; the old read-only `P#` text is
   gone from those surfaces.
2. The rendered row contains no `<button>` inside another `<button>` (goals, standalone rows,
   expanded steps and sidebar children).
3. Opening the chip and choosing P2 persists `Priority = 2` through `ITaskPriorityService` and the
   board re-sorts the row within its status group after refresh.
4. Move up/down persists ±1, is disabled at P1/P5, and never changes `Status` or `CreatedAt`.
5. Equal-priority tasks keep `CreatedAt` order; a move from P3 to P2 lands above the whole P3 band,
   and the queue order for Ready tasks is priority then `CreatedAt`.
6. A priority change cannot cross tabs or the In progress bands: a priority change never moves a
   Review row below a Running row, and a Blocked row stays on Failed regardless of priority.
7. A child step's priority reorders it within its parent's expanded list and changes its
   project-wide queue position without moving it out of the goal.
8. A terminal task outside the open-work set (a Done-tab row, a terminal child, a Done task in the
   detail sidebar) shows `priority-readonly`, not a control; open goals and Blocked rows remain
   editable.
9. A concurrent change returns `Conflict`, reverts the optimistic value, keeps the last good
   snapshot and shows `priority-error`.
10. A failed save shows `priority-error`, restores the previous P value and leaves the row in its
    old position.
11. While a save is pending, a background refresh does not flicker the chip back or lose focus.

### Search

12. `board-search-button` is beside `new-task-button`; `Ctrl+K` and `Cmd+K` open the modal and
    `Esc` closes it. In editable fields and while new-task is open, the shortcut does nothing.
13. Opening focuses `task-search-input`; closing without a selection returns focus to
    `board-search-button`; the board is `inert` while open.
14. An empty query shows `task-search-hint` and no listbox; a whitespace-only query behaves the
    same.
15. `Kuchyň` matches `kuchyn`, `Příliš` matches `prilis`, and a multi-term query only matches tasks
    where every term occurs somewhere across title, description, acceptance criteria, role, agent
    or parent goal.
16. Done and Cancelled tasks do not appear, but Blocked/Failed rows and open goals do; a Done child
    of an open goal does not appear; a child whose parent is Done or Cancelled does not appear.
17. Ranking is deterministic: title-prefix hits beat title hits beat other-field hits, then
    priority ascending, `CreatedAt` ascending and `Id`; status or tab is never a ranking key.
18. Matches are wrapped in `task-search-highlight` in the title/meta/snippet; overlapping matches
    are merged; rendered task text cannot inject HTML.
19. `ArrowDown`/`ArrowUp` wrap, `Enter` opens the current result, `Tab` cycles inside the dialog and
    never reaches the board.
20. Selecting a child result switches to the owning tab (Queued, In progress or Failed), expands its
    parent goal, scrolls the row into view and focuses `task-row-select`; selecting a top-level result
    does the same without expansion, and a Failed/Blocked result opens the Failed tab.
21. Refresh while open preserves the query and open-work task id, updates status/priority/agent in
    place, removes a task that became Done and keeps the modal open; a failed refresh shows
    `task-search-stale` and keeps the last good results.
22. No results shows `task-search-empty`, `aria-expanded="false"`, zero arrows/Enter action and an
    active Clear button.
23. At 360×640 the modal is a full-height sheet, the Search/New task buttons are at least 44 px,
    and choosing a result works by tap; the priority panel is a bottom sheet with 44 px controls.
24. `task-search-status` announces count changes once, not on every render; `aria-activedescendant`
    points at the current option and disappears when there is none.

### Regression fences

25. Board tabs, goal expand/collapse, selection and run evidence keep working across search and
    priority interactions.
26. `dotnet build` and the existing Web tests remain green; no migration is added and no package
    reference changes.

## 14. Implementation notes

- Place the reusable chip/panel in `Components/Dashboard/PriorityControl.razor` (or a similarly
  small component) and use it from `TaskRowView`, the sidebar feature-child list and the detail
  sidebar. It needs the task, a callback, and a busy/error state; it must not own the snapshot.
- Keep selection in `Home` (`_selectedTaskId`, `_selectedAgentId`) and the search query/active id in
  `Home` as component state. Do not add a global store.
- Use one JS module, `wwwroot/js/board-search.js`, for the shortcut, background `inert`/scroll lock,
  panel anchoring, focus trap and `scrollIntoView`. Return a disposable object and release it in
  `DisposeAsync`, matching the existing `intake-paste.js` pattern. Do not add a package.
- Put `@key="Task.Id"` on rows; without it, reordering after a priority change can drop focus and
  close the panel.
- No schema change, no new table, no audit row. Priority remains the single `TaskItems.Priority`
  value; history is not required by this feature.
- No drag and drop, no inline title editing, no bulk priority, no search over Done/archived data,
  no saved searches and no server-side search in this slice.

## 15. Definition of done

- The document's decisions are implemented without adding UX questions: all priority surfaces,
  the fixed groups, the ±1 move contract, the equal-priority rule and the queue relationship; the
  search entry/shortcut, matching, highlighting, ranking, every state in section 10,
  keyboard/focus return and mobile sheet.
- Every id in section 12 exists exactly once per intended element instance.
- The tests in section 13 pass, including the persisted priority assertions and the no-results /
  refresh / focus paths.
- `dotnet build AgentAtrium.slnx` is green, no migration is added, and no dependency is added.
