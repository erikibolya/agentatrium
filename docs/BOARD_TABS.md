# Board tabs: Queued, In progress, Done

Status: **design contract for implementation**. This document is docs-only; the task that added it
changes no production code and no tests. It replaces the board's current two tabs (Active / Done)
with three tabs and fixes every label, mapping, order, count, empty state, ARIA attribute and entry
point. The implementation task edits `src/AgentAtrium.Web/Components/Pages/Home.razor` (and the
tests listed in §8) against this contract.

Cross-references: `docs/SPEC.md` §11 "Board (default)" links here; `docs/BOARD_PRIORITY_SEARCH.md`
§1 and §4 describe the current two-tab board and must be updated by the implementation task.
`docs/TESTING.md` gets the new rows in the same task.

No schema, API, package or database change is involved. The snapshot already carries every field
the three tabs need (`TaskCard.Status`, `Priority`, `CreatedAt`, `LatestRun.EndedAt`,
`ParentTaskId`, `ChildTaskCount`, `ChildTasksDone`).

## 0. Decisions at a glance

| Question | Decision |
| --- | --- |
| Tab labels | **Queued** · **In progress** · **Done** (sentence case, exactly these strings) |
| Tab 1 membership | `Backlog` + `Ready` top-level tasks |
| Tab 2 membership | `Running` + `Review` + `Blocked` top-level tasks, plus an incomplete goal whose own status is `Done` or `Cancelled` |
| Tab 3 membership | `Done` + `Cancelled` top-level tasks that are not incomplete goals |
| Incomplete goal | Shown in **In progress** when its own status is terminal; every incomplete goal keeps the row pill **Delegated**. Never in **Done** until every non-cancelled child is `Done` |
| Tab 1 order | `Priority` ascending, then `CreatedAt` ascending, then `Id` ascending |
| Tab 2 order | Band 0: `Review`, `Blocked`, terminal incomplete goals (`Delegated`); band 1: `Running`. Within a band: `Priority`, `CreatedAt`, `Id` |
| Tab 3 order | `LatestRun.EndedAt ?? CreatedAt` descending, then `Priority` ascending, then `Id` ascending |
| Counts | One badge per tab, counting **top-level rows only**; the sum always equals the number of top-level tasks; `0` is rendered, never hidden |
| Empty states | Queued: `Nothing queued yet.` · In progress: `Nothing in progress.` · Done: `Nothing has shipped yet.` |
| Tab values | `queued`, `progress`, `done` (lowercase canonical; `data-board-tab` and `SelectBoardTab` use these) |
| Default | **Queued** on a fresh page load, on project switch and after `ClearBoard()` |
| Search pool | Top-level rows of **Queued ∪ In progress** plus their non-terminal child steps; never `Done`/`Cancelled` |
| Office review entry | Opens the board on **In progress** (Review/Blocked sort first) and selects nothing |
| New task entry | Opening the modal does not change the tab; a successful intake lands on the tab that owns the newly created goal |
| URL | Unchanged: only `?project=` is encoded. The tab is component state, not a query parameter (see §6.4) |
| Dependency | None |

These decisions are normative. "Not specified" is not an option for the implementer.

## 1. Labels

| Order | Visible label | Canonical value | Resource key (when localization lands) |
| --- | --- | --- | --- |
| 1 | `Queued` | `queued` | `Board.Tab.Queued` |
| 2 | `In progress` | `progress` | `Board.Tab.InProgress` |
| 3 | `Done` | `done` | `Board.Tab.Done` |

Rules:

- Render exactly `Queued`, `In progress`, `Done`. ASCII only: one capital letter per label, no
  colon, no trailing period, no count inside the label text. The count is a separate badge inside
  the same tab button, so the accessible name reads `Queued 3`, `In progress 2`, `Done 5`.
- `In progress` has a plain space, not a non-breaking space or hyphen.
- Left-to-right order is the work flow: Queued → In progress → Done. It must not follow the count,
  recency or the currently selected tab.
- The tab label is **not** a task status. The row pill for `Running` stays `Working` (existing
  `TaskRowView` copy); the tab label is never rendered as a row status.

Why these three:

- **Queued** is the product's own vocabulary: the supervisor card already reports queue depth and
  the queue claims `Ready` work; `Backlog` + `Ready` are the two waiting states. It is one short
  noun/state that a translator can render without a gender-bearing adjective (Czech `Ve frontě`,
  German `In der Warteschlange`, Polish `W kolejce`).
- **In progress** is the standard WIP label and is honest about all three member states. A task in
  `Review` or `Blocked` is not idle and not finished; calling the tab `Working` would be false for
  both. It also avoids `Active`, which is the current implementation's name and is ambiguous
  ("everything unfinished?"), and avoids reusing `Backlog` for a tab that also contains `Ready`.
- **Done** is already the terminal row pill and the shortest unambiguous state. It translates as an
  impersonal/neuter result in inflecting languages (Czech `Hotovo`), which avoids gender agreement
  with a task noun.

Rejected alternatives: `Active` (collides with the old tab and hides the Queued/In-progress
distinction), `Backlog` (excludes `Ready`), `Working` (false for Review/Blocked), `Finished`
(longer, no benefit over Done), `Pending` (suggests waiting for a human, not for an agent).

Visuals: keep the existing tab strip. Dots reuse the status palette:

| Tab | Dot class | Meaning |
| --- | --- | --- |
| Queued | `bg-sky-400` | waiting to be claimed (sky = Ready) |
| In progress | `bg-[#a3e635]` | live work (lime = working) |
| Done | `bg-emerald-400` | finished (emerald = done) |

Selected/unselected styling stays `BoardTabClass` (cyan `#38bdf8` tint when selected). Do not add a
fourth colour or a progress bar to the tab strip.

## 2. Status → tab mapping

`WorkItemStatus` has exactly seven values. The mapping is total and disjoint for top-level tasks.

Let `incomplete(goal)` be the existing definition (unchanged):
`goal.ChildTaskCount > 0 && goal.ChildTasksDone < goal.ChildTaskCount`.
`ChildTaskCount` already excludes cancelled children (the dashboard read model filters
`Status != Cancelled`), so a goal whose only children were cancelled is complete.

| `WorkItemStatus` | Normal top-level task | Incomplete goal (`incomplete == true`) | Row pill |
| --- | --- | --- | --- |
| `Backlog` | **Queued** | **Queued** | `Backlog` (goal: `Delegated`) |
| `Ready` | **Queued** | **Queued** | `Ready` (goal: `Delegated`) |
| `Running` | **In progress** | **In progress** | `Working` (goal: `Delegated`) |
| `Review` | **In progress** | **In progress** | `Review` (goal: `Delegated`) |
| `Blocked` | **In progress** | **In progress** | `Blocked` (goal: `Delegated`) |
| `Done` | **Done** | **In progress** | `Done` (goal: `Delegated`) |
| `Cancelled` | **Done** | **In progress** | `Cancelled` (goal: `Delegated`) |

Canonical placement function (single source for the three lists, the search pool and the entry
points):

```text
TabOf(task):                       // precondition: task.ParentTaskId is null
  if incomplete(task) && task.Status in { Done, Cancelled } -> "progress"
  if task.Status in { Backlog, Ready }    -> "queued"
  if task.Status in { Running, Review, Blocked } -> "progress"
  if task.Status in { Done, Cancelled }   -> "done"
```

Passing a child row to `TabOf` is a programming error and must never happen in the board code.

Invariants the implementation and its tests must hold:

1. **Exactly one tab per top-level task.** `task.ParentTaskId is null` rows are partitioned by
   `TabOf`; no row appears twice and no row is dropped.
2. **Counts add up.** `QueuedTasks.Count + ProgressTasks.Count + DoneTasks.Count` equals the number
   of top-level tasks in the snapshot (including incomplete goals and cancelled work).
3. **Children never own a tab.** Only top-level rows are counted, sorted and rendered as board
   cards. A child row renders only when its goal is expanded, exactly as today.
4. **Done contains only finished work.** An incomplete goal is never in Done, even when its own
   status is `Done`/`Cancelled`, because its children still carry open work.
5. **No extra bucket.** There is no "Other", "Archived" or "Unassigned" tab. A persisted status
   outside the seven enum values is a bug; do not hide it in a fourth list.

### 2.1 The terminal incomplete goal ("Delegated")

- It is placed in **In progress** by the exception above. `Done` would claim the feature is
  finished; `Queued` would claim it has not started. Its planning is finished but its steps are
  still open, so it is live work.
- Its pill is **Delegated** on every tab, as today: `data-display-status="Delegated"` and visible
  text `Delegated`. This is the existing rule in `Home.DisplayStatus`, `TaskRowView` and
  `TaskSearchDialog`; keep it. A non-terminal goal with unfinished children also reads
  `Delegated` (existing behaviour), even when it sits in Queued; the tab describes whether the
  goal's own work has started, the pill describes that the work is carried by its steps, and the
  `Goal n/m` badge shows child progress.
- It is not priority-editable: `ITaskService.UpdatePriorityAsync` rejects `Done`/`Cancelled`, so
  the row renders the read-only `P#` badge. That is the intended edge, not a bug.
- Its expanded steps are the non-cancelled children, ordered by `Priority`, `CreatedAt` (existing
  `ChildTasksOf`). Cancelled children remain hidden.

### 2.2 What happened to the old Active set

The old `ActiveTasks` was "not Done/Cancelled, **or** an incomplete goal". The old `DoneTasks`
already filtered `Status is Done or Cancelled` with `!IsIncompleteGoal`, so its membership does not
change at all. Under this mapping:

```text
old Active  ==  top-level(Queued) ∪ top-level(In progress)
old Done    ==  complete top-level(Done) ∪ complete top-level(Cancelled)
new Done    ==  old Done            // same membership; only the Id tie-break in §3.3 is new
```

`TaskSearch.ActiveTasks` therefore already means "the union of tabs 1 and 2"; it needs no logic
change, only a comment/documentation update. This document adds **no** new status to Done and
removes none: `Cancelled` is already there today, and the implementation must keep it (§8). The
only change to Done is the deterministic `Id` tie-break; its label and count semantics are
unchanged.

## 3. Ordering

All lists are rebuilt from the live snapshot on every refresh. Ordering never changes on a refresh
unless the underlying data changes; there is no client-side drag order and no persisted order
column.

### 3.1 Queued (tab 1)

```text
Priority ASC, CreatedAt ASC, Id ASC
```

- Extend `BoardOrdering` with one three-key order and use it from both work tabs. Concretely: add
  `Sort(IEnumerable<TaskCard> tasks, Func<TaskCard, int> leadingRank)` that orders by
  `leadingRank`, then `Priority`, `CreatedAt`, `Id`; keep the existing `Sort(tasks)` as
  `Sort(tasks, _ => 0)`. The dashboard read model keeps its current call and gains only the `Id`
  tie-break. This is the single priority order for the board and the queue.
- **Do not apply `StatusRank` here.** The old rank put `Ready` (2) ahead of `Backlog` (3)
  regardless of priority, which contradicts the required priority-first order. A P1 `Backlog`
  task sorts above a P3 `Ready` task. `Home` calls `BoardOrdering.Sort(QueuedTasks, _ => 0)`.
- `StartedAt` never participates: a released or recovered task must return to its queue position.
- `AvailableAt`, attempts/back-off and role eligibility do not reorder the board; they only decide
  claimability, which is the supervisor's business.

### 3.2 In progress (tab 2)

```text
Band 0: Status in { Review, Blocked } OR ( incomplete(goal) AND Status in { Done, Cancelled } )
Band 1: Status == Running
then Priority ASC, CreatedAt ASC, Id ASC
```

- This satisfies "review/blocked first, then running" and keeps the human-attention work at the
  top. A `Running` incomplete goal is simply `Running` and sorts in band 1; it does not get a third
  band.
- Replace the old `StatusRank` with a private `ProgressRank` returning `0` for band 0 and `1` for
  band 1, and call `BoardOrdering.Sort(ProgressTasks, ProgressRank)`. `StatusRank` has no other
  caller; retire it rather than leaving dead mappings for `Ready`/`Backlog`.
- Within a band, priority then age matches the queue/priority contract in `docs/BOARD_PRIORITY_SEARCH.md`.
  A priority change can reorder inside a band but never crosses band 0/1 (Review/Blocked/Delegated
  stays above Running).
- The **Needs attention** panel above the tabs is unchanged and independent of the tab: it lists
  every `Blocked` task (children included) and its Retry action. A blocked top-level task therefore
  appears both in that panel and in the In progress tab; that duplication is intentional.

### 3.3 Done (tab 3)

```text
(LatestRun.EndedAt ?? CreatedAt) DESC, Priority ASC, Id ASC
```

- Newest finished work first, by the end time of the newest run; a task with no run (or a run
  without `EndedAt`) falls back to `CreatedAt`, so it still has a stable place.
- `Cancelled` rows are included and use the same key; a cancelled task with a run sorts by that
  run's end. A task cancelled before it ever ran sorts by `CreatedAt`.
- `Priority` is only a tie-break; the tab is a recency list, not a work queue.
- No `StatusRank`. Incomplete goals never reach this list (§2.1).

### 3.4 Nested steps

Unchanged: expanded goal steps are `ChildTasksOf(goal)` = non-cancelled children ordered by
`Priority`, `CreatedAt`. A child's own status does not create sub-groups inside the expansion.

## 4. Counts and empty states

### 4.1 Count badges

| Tab | Count test id | Value |
| --- | --- | --- |
| Queued | `board-tab-queued-count` | number of top-level rows in Queued |
| In progress | `board-tab-progress-count` | number of top-level rows in In progress |
| Done | `board-tab-done-count` | number of top-level rows in Done |

Rules:

- Count **top-level rows only**. Never count children, and never count a task twice.
- Render the badge even when the value is `0`; no conditional hiding.
- Text is the invariant integer, no thousands separator, no word "tasks".
- The badge updates on the same 3-second snapshot refresh as the rows. Do not add `aria-live` to a
  count badge; announcing three numbers every refresh is noise. The selected tab's `aria-selected`
  and the panel contents carry the state.
- The **Needs attention** panel and the four header stats (`Active agents`, `In flight`,
  `Needs you`, `Spend today`) are independent of the badges and are unchanged by this task.

### 4.2 Empty states

The panel renders the selected tab's empty copy when its list is empty. Keep the existing single
dashed, centered empty box (`data-testid="board-empty"` may be added for tests; it is not a
required test id, the exact text is).

| Tab | Exact empty copy | Exact hint next to the tab strip |
| --- | --- | --- |
| Queued | `Nothing queued yet.` | `Backlog and ready work · priority first` |
| In progress | `Nothing in progress.` | `Review and blocked first · then running` |
| Done | `Nothing has shipped yet.` | `Newest first · shipped this cycle` |

- Only the selected tab's empty copy is in the DOM at any time.
- The hint is the existing muted `p` next to the tab list and switches with the tab; it is not a
  second empty state.
- Empty means zero **top-level** rows. A goal with hidden children keeps the tab non-empty.
- Done uses the existing `Nothing has shipped yet.` string so the current copy survives; Queued and
  In progress get their own strings because the old `No active tasks.` no longer describes either
  list.

## 5. ARIA / tablist contract

The board renders exactly this shape (classes omitted; reuse the existing strip classes):

```html
<div role="tablist" aria-label="Board tasks" data-testid="board-tabs">
  <button type="button" role="tab"
          id="board-tab-queued"
          data-testid="board-tab-queued"
          data-board-tab="queued"
          aria-selected="true"
          aria-controls="board-panel">
    <span aria-hidden="true" class="... bg-sky-400"></span>
    <span>Queued</span>
    <span data-testid="board-tab-queued-count" class="...">3</span>
  </button>
  <button type="button" role="tab"
          id="board-tab-progress"
          data-testid="board-tab-progress"
          data-board-tab="progress"
          aria-selected="false"
          aria-controls="board-panel">
    <span aria-hidden="true" class="... bg-[#a3e635]"></span>
    <span>In progress</span>
    <span data-testid="board-tab-progress-count" class="...">2</span>
  </button>
  <button type="button" role="tab"
          id="board-tab-done"
          data-testid="board-tab-done"
          data-board-tab="done"
          aria-selected="false"
          aria-controls="board-panel">
    <span aria-hidden="true" class="... bg-emerald-400"></span>
    <span>Done</span>
    <span data-testid="board-tab-done-count" class="...">5</span>
  </button>
</div>

<div id="board-panel"
     role="tabpanel"
     data-testid="board-panel"
     data-board-tab="queued"
     aria-labelledby="board-tab-queued"
     class="...">
  <!-- rows of the selected tab, or exactly one empty state -->
</div>
```

Required rules:

1. **Exactly three** elements with `role="tab"` exist in the board section; the tablist has
   `aria-label="Board tasks"`.
2. Each tab is a native `<button type="button">` with the exact `id`, `data-testid` and
   `data-board-tab` values above. `data-testid` and `id` are the same string.
3. `aria-selected` is the literal string `"true"` on the selected tab and `"false"` on the other
   two. Exactly one is `true`. Do not rely on a bool rendering (`True`/`False` is wrong).
4. Every tab has `aria-controls="board-panel"`. The panel's `aria-labelledby` is
   `board-tab-<selected>` and its `data-board-tab` is the selected canonical value.
5. **One panel, one visible list.** Do not render three tabpanels and hide two. The single
   `#board-panel` contains only the selected tab's rows (or its empty state), so a `Done` row is
   not in the DOM while Queued is selected.
6. The panel carries `data-board-tab` as the authoritative machine-readable current tab. Tests
   read this value and the `aria-selected` attributes, not the CSS classes.
7. The count badge is inside its tab button and its text is part of the tab's accessible name.
   Do not add an `aria-label` that replaces the visible label.
8. Keyboard: each tab is reachable with `Tab` in visual order; `Enter` and `Space` activate it
   natively. This slice deliberately does **not** add roving `tabindex`, arrow-key navigation,
   `Home`/`End` or a focus trap. If arrow-key navigation is added later, it is a separate change
   with its own tests; do not half-implement it now.
9. Clicking a tab keeps focus on that tab (native button behaviour). Programmatic switches
   (office review, search, new task) do not invent a focus target; the search flow keeps its
   existing "return focus to the Search trigger".
10. Switching tabs changes only the panel contents. The selected task id, its loaded run detail,
    the sidebar and every expanded goal survive a switch, a refresh and a round trip through all
    three tabs. The tab itself is not persisted across a full page load (§6.4).

The old `board-tab-active` id/testid and the old `Active` label are removed. No alias element is
kept.

## 6. Entry points and deep-link behaviour

Canonical tab values are `queued`, `progress`, `done`. `SelectBoardTab` is the only mutator.

### 6.1 `SelectBoardTab`

- Accepts exactly `queued`, `progress`, `done`, case-insensitively; stores the lowercase canonical
  value.
- Any other value, including the legacy `active`, is ignored: the current tab stays selected, no
  exception is thrown, no default is applied. (External callers and old tests are expected to move
  to the new values; a silent alias would hide a real bug.)
- `IsBoardTab(value)` compares the canonical lowercase value with ordinal comparison.
- All call sites move to the new set: the three tab buttons, `OpenBoardReviewAsync`,
  `SelectTaskFromSearchAsync`, `SendIntakeAsync` (on success), `SelectProjectByIdAsync` (project
  switch) and `ClearBoard` (which also resets to `queued`). The field initializer `_boardTab` is
  `"queued"`.

### 6.2 Default and navigation

- A fresh load of `/` renders the board with **Queued** selected and no task selected.
- `/office` renders the office. The board tab is whatever it was before the switch; a fresh office
  load has `queued` underneath and the first `Show board` shows Queued.
- `ShowBoardAsync` (company nav, office "Back to board", the office toolbar) only changes the view;
  it preserves the current tab, selection, run detail and expanded goals.
- Project switch (`SelectProjectByIdAsync`, and `ClearBoard` when the project disappears) clears
  selection/run detail and resets the tab to Queued. A project must never inherit the previous
  project's tab.
- Archived/no-project and read-failure screens are unchanged; they do not render the tab strip.

### 6.3 Office approval desk → "Open board review"

`PixelOfficeView` exposes `Open board review` in the toolbar and in the approval-desk selection
strip, plus the canvas approval-desk action. Both buttons invoke `OnOpenBoardReview`, which Home
handles in `OpenBoardReviewAsync`.

- `OpenBoardReviewAsync` sets `_boardTab = "progress"` **before** `SetViewAsync("board")`, then
  renders. Review and Blocked rows are first in that tab, which is the reason for the entry point.
- It does **not** select a task and does **not** expand a goal. With zero or several review tasks
  any selection would be invented (unchanged rationale).
- `Select approval desk` alone only selects the desk in the office; it does not open the board.
- If the project has no Review/Blocked rows, the board still opens on In progress and shows
  `Nothing in progress.`; it must not fall back to Queued or Done.

### 6.4 URL contract

- This slice does **not** add `?tab=`. The address bar continues to encode only `?project=<id>`
  (and `/office` for the office route), exactly as `ReplaceUrlAsync` does today.
- The tab is component state: a reload, a bookmark or a shared link always opens Queued. Tab
  switches do not push history entries and do not call `pushState`; `ReplaceUrlAsync` is unchanged.
- If a future task adds a tab query parameter, its accepted values are exactly `queued`,
  `progress`, `done`; an unknown value falls back to `queued`. That future change is explicitly
  out of scope here, so the current URL tests keep their meaning.

### 6.5 Search → task selection

`TaskSearch.ActiveTasks` is the search pool. It must remain exactly the union of tabs 1 and 2:

```text
include a top-level task t  iff  TabOf(t) is "queued" or "progress"
include a child c of such a t iff  c.Status is not Done and not Cancelled
```

A top-level `Done`/`Cancelled` task is therefore included only when it is an incomplete goal (then
`TabOf` places it in progress). No `Done`/`Cancelled` child is ever included.

This is already what `IsActive` implements (`not Done/Cancelled OR incomplete goal` for the parent,
plus the same predicate for the child), so the behaviour does not change; the implementation task
updates the XML comment to say "Queued ∪ In progress" instead of "Active tab". Do not widen the
pool to Done and do not filter the pool to Running only.

**Visible copy that must stop saying `active`.** Removing the Active tab makes several existing
strings stale. They are part of this contract because a reviewer will otherwise see "Search active
tasks" over a board that has no Active tab. Replace them exactly:

| Location | Current string | Target string |
| --- | --- | --- |
| `Home.razor` Search trigger `title` | `Search active tasks · Ctrl/Cmd+K` | `Search queued and in-progress tasks · Ctrl/Cmd+K` |
| `TaskSearchDialog` `<h2 id="task-search-title">` | `Search active tasks` | `Search queued and in-progress tasks` |
| search input `placeholder` | `Search the active board…` | `Search queued and in-progress tasks…` |
| search input `aria-label` | `Search active tasks` | `Search queued and in-progress tasks` |
| empty-query hint | `Type to search the active board. Try a task title, an agent name or a word from the acceptance criteria.` | `Type to search queued and in-progress tasks. Try a task title, an agent name or a word from the acceptance criteria.` |
| no-result hint | `No active task matches “{query}”. Done and cancelled tasks are never searched.` | `No queued or in-progress task matches “{query}”. Done and cancelled tasks are never searched.` |
| results listbox `aria-label` | `Active task suggestions` | `Queued and in-progress task suggestions` |

Rules for this copy:

- `in-progress` is hyphenated only as an attributive adjective inside a sentence. The tab label is
  still the exact, unhyphenated `In progress`; do not rename the tab to match the search copy.
- The dialog subtitle `Title, description, acceptance criteria, role, agent or parent goal. Done and
  cancelled work stays out.` is already accurate and stays unchanged.
- Update the XML/doc comments that say "active task set"/"Active tab" (`TaskSearch` class and
  `ActiveTasks`, `TaskSearchDialog` header, `Home.ActiveTasks`, `SelectTaskFromSearchAsync`,
  `OpenBoardReviewAsync`, `SelectBoardTab`) to the Queued/In progress vocabulary. Comments are not
  user-visible, but leaving "Active" there predicts the wrong model to the next implementer.
- The only user-visible search text not listed here is unchanged.

`SelectTaskFromSearchAsync`:

1. Switches the view to the board if it is not already there (existing).
2. Resolves the owning top-level row: for a top-level result that is the task; for a child result
   its `ParentTaskId` row.
3. Sets `_boardTab = TabOf(owner)` so the row is guaranteed to be rendered. A Queued result opens
   Queued; an In-progress result opens In progress. It never opens Done.
4. Adds a child result's parent to `_expandedGoalIds` (existing).
5. Calls `SelectTaskAsync` on the result (existing), then `ScrollTaskIntoViewAsync` on the result's
   id and returns focus to the Search trigger via the existing close flow.
6. If the owner id is not in the snapshot (a stale dialog), do not switch tabs or select; keep the
   current board state. `TaskSearch` and the dialog read the same snapshot, so this is a guard only.

### 6.6 New task → created goal

- Clicking **New task** opens the intake modal; it does not change the tab, the selection or the
  board view.
- On a successful `SendIntakeAsync`, the service has persisted one `Ready` Orchestrator goal and
  returned its `TaskId`. After the existing `RefreshAsync()`:
  1. Find the created task in the fresh snapshot by id.
  2. If found, set `_boardTab = TabOf(task)` (normally `queued`; if the supervisor already claimed
     it, `progress`), render the new tab (`StateHasChanged`), then `ScrollTaskIntoViewAsync(taskId)`.
     Scrolling only works once the row is in the DOM, so the render must complete first.
  3. If not found, leave the current tab unchanged.
  4. Keep the existing success message and modal close; do not select the task and do not open the
     run detail (there may be no run yet).
- The user's later manual tab switches are never overridden by a refresh. Only this explicit
  success path moves the tab.

## 7. What does not change

- The **Needs attention** panel, its Retry action, and its independence from the selected tab.
- Row/card markup (`TaskRowView`, `GoalRowView`), the `Goal n/m` and `Working · n steps` badges,
  the `From goal` badge, priority controls, run evidence and the detail sidebar.
- Live refresh (3 s), the paused/last-good behaviour and the read-failure screen.
- `BoardOrdering`'s priority-then-age contract for the queue (only the `Id` tie-break is added).
- `TaskSearch` matching and ranking; only the pool's documentation and the visible "active" copy in
  §6.5 change.
- The supervisor's claim order and every persisted status transition.

## 8. Implementation and test contract

Implementation surface in `Home.razor`:

- `_boardTab` default `"queued"`; `ClearBoard` resets to `"queued"`.
- Replace `ActiveTasks` with `QueuedTasks` and `ProgressTasks` (or keep private helpers with those
  names); keep `DoneTasks`'s existing `Status is Done or Cancelled` filter with
  `!IsIncompleteGoal` — `Cancelled` is already included today, so do not narrow it to `Done` only.
- `BoardTasks` switches on the selected canonical value.
- `BoardEmptyText` and the hint return the §4.2 strings.
- Replace `StatusRank` with `ProgressRank` (0/1) and pass it as the `leadingRank` of the extended
  `BoardOrdering.Sort`; Queued uses a constant `0` rank.
- `SelectBoardTab` whitelist, `OpenBoardReviewAsync`, `SelectTaskFromSearchAsync`,
  `SendIntakeAsync`, `SelectProjectByIdAsync`, `ClearBoard` and the tab/pane markup per §5/§6.
- The §6.5 visible search copy in `Home.razor` and `TaskSearchDialog.razor`; no user-visible
  "active" wording remains in the board/search surface.
- `TabOf` (or equivalent) is the only placement helper; the lists, counts, search selection and
  new-task selection call it, so they cannot drift.

Tests the implementation task must add or update (names are suggestions; the assertions are the
contract):

| Test | Asserts |
| --- | --- |
| `Home_BoardTabs_RenderQueuedByDefaultWithThreeTabsAndCounts` | three `role=tab`, `data-board-tab="queued"`, one `aria-selected="true"`, the three count ids |
| `Home_BoardTabs_EveryTopLevelTaskAppearsInExactlyOneTab` | parameterized over all seven statuses; sum of counts equals top-level rows; no duplicate id in the union |
| `Home_BoardTabs_TerminalIncompleteGoalIsInProgressAndReadsDelegated` | a `Done`/`Cancelled` goal with unfinished children is in In progress, pill `Delegated`, read-only priority |
| `Home_BoardTabs_QueuedOrdersByPriorityThenAge` | P1 Backlog above P3 Ready; equal priority by `CreatedAt` |
| `Home_BoardTabs_ProgressOrdersReviewAndBlockedBeforeRunning` | band 0 before band 1, priority inside each band |
| `Home_BoardTabs_DoneOrdersNewestRunEndFirstAndKeepsCancelled` | `EndedAt` desc, `CreatedAt` fallback, complete `Cancelled` rows still present |
| `Home_BoardTabs_EmptyStatesUseTheDocumentedCopy` | exact three strings, one at a time, `0` counts still rendered |
| `Home_BoardTabs_AriaContract` | ids/testids/`aria-controls`/`aria-labelledby`/`data-board-tab`, one panel only |
| `Home_BoardTabs_SwitchingKeepsSelectionRunEvidenceAndExpandedGoal` | existing test extended to the three-way round trip |
| `Home_BoardTabs_SelectBoardTabAcceptsOnlyCanonicalValues` | `progress`/`queued`/`done` work; `active`/garbage are ignored without throwing |
| `BoardSearch_ActivePoolIsTheUnionOfQueuedAndProgress` | parent and non-terminal child included; Done/Cancelled top-level and Done/Cancelled child excluded |
| `BoardSearch_CopyNoLongerSaysActive` | trigger `title`, dialog `<h2>`, input `aria-label`/placeholder and both hints use the §6.5 strings; rendered search surface contains no "active" wording |
| `Home_BoardTabs_SearchSelectionOpensTheOwningTab` | a Queued result opens Queued, a child result opens its parent's tab and expands it, focus returns to Search |
| `Home_BoardTabs_OfficeReviewEntryOpensProgressWithoutSelection` | `OpenBoardReviewAsync` selects In progress, no task id, sidebar absent |
| `Home_BoardTabs_NewTaskLandsOnTheCreatedGoalsTab` | successful intake selects the created goal's tab and scrolls it into view |
| `Home_BoardTabs_NeedsAttentionStaysIndependent` | Blocked panel visible in all three tabs; Retry does not change the tab |

Existing tests that pin the old two-tab contract (`HomeLiveRenderingTests`, `TaskPriorityRenderingTests`,
`BoardPrioritySearchTests`, `TaskSearchTests`, `GoalRowViewRenderingTests`, `TaskCardViewRenderingTests`)
must be updated by the implementation task; this docs-only task changes none of them.

No open questions. Where this document and any older board text disagree, this document wins until
the implementation task updates that text.
