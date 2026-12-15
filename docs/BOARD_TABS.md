# Board tabs: Queued, In progress, Failed, Done

Status: **implemented contract**. The board is split into four tabs — Queued, In progress, Failed
and Done. This document fixes every label, mapping, order, count, empty state, ARIA attribute,
entry point and search string.

Cross-references: `docs/SPEC.md` §11 "Board (default)" links here; `docs/BOARD_PRIORITY_SEARCH.md`
describes priority editing and the live search modal over the same snapshot. `docs/TESTING.md`
carries the test rows for the same behaviour.

No schema, API, package, status or database change is involved. The snapshot already carries every
field the four tabs need (`TaskCard.Status`, `Priority`, `CreatedAt`, `LatestRun.EndedAt`,
`ParentTaskId`, `ChildTaskCount`, `ChildTasksDone`).

> **Parent-goal reconciliation and board projection.** A goal's persisted status is derived from
> its children (`ParentGoalStatusRule` and `IGoalStatusReconciler`): while any child is open the goal
> is `Backlog`, and when every child is Done/Cancelled the goal is `Done` with `CompletedAt`. The
> board never edits that persisted status. For placement only, a `Backlog` goal with at least one
> child step in `Running` or `Review` projects into **In progress**; a `Backlog` goal whose open
> children are only `Backlog`/`Ready` stays **Queued**. A goal whose children are all closed is
> already persisted `Done` and stays **Done**; a blocked top-level goal lands on **Failed** and is
> rendered with the persisted `Blocked` pill. The old "terminal incomplete goal / Delegated"
> projection stays retired: the goal row pill is still `Backlog`, and the `Goal n/m` and active-step
> badges remain child progress evidence, not a second status.

## 0. Decisions at a glance

| Question | Decision |
| --- | --- |
| Tab labels | **Queued** · **In progress** · **Failed** · **Done** (sentence case, exactly these strings) |
| Tab 1 membership | `Backlog` + `Ready` top-level tasks, including `Backlog` goals whose children are only `Backlog`/`Ready` |
| Tab 2 membership | `Running` + `Review` top-level tasks, plus `Backlog` goals with at least one child step in `Running` or `Review` (Review is an open approval gate, not a failure) |
| Tab 3 membership | `Blocked` top-level tasks only |
| Tab 4 membership | `Done` + `Cancelled` top-level tasks |
| Blocked row pill | `Blocked`, never `Failed`. Blocked is the persisted status of work that attempted a run and got stuck |
| Incomplete goal | A goal with open children persists as `Backlog`; it projects to In progress while a child is `Running` or `Review`, otherwise it stays Queued. The supervisor reconciles it to `Done` only when every child is closed. A blocked top-level goal lands on Failed |
| Tab 1 order | `Priority` ascending, then `CreatedAt` ascending, then `Id` ascending |
| Tab 2 order | Band 0: `Review` rows and projected `Backlog` goals with a `Review` child; band 1: `Running` rows and projected goals whose active steps are only `Running`. Within a band: `Priority`, `CreatedAt`, `Id` |
| Tab 3 order | `Priority` ascending, then `CreatedAt` ascending, then `Id` ascending |
| Tab 4 order | `LatestRun.EndedAt ?? CreatedAt` descending, then `Priority` ascending, then `Id` ascending |
| Counts | One badge per tab, counting **top-level rows only**; the four counts sum to the number of top-level tasks; `0` is rendered, never hidden |
| Empty states | Queued: `Nothing queued yet.` · In progress: `Nothing in progress.` · Failed: `Nothing is stuck right now.` · Done: `Nothing has shipped yet.` |
| Tab values | `queued`, `progress`, `failed`, `done` (lowercase canonical; `data-board-tab` and `SelectBoardTab` use these) |
| Default | **Queued** on a fresh page load, on project switch and after `ClearBoard()` |
| Search pool | Top-level rows of **Queued ∪ In progress ∪ Failed** (open work, i.e. not Done/Cancelled) plus their non-terminal child steps; never `Done`/`Cancelled` |
| Office review entry | Opens the board on **In progress** (Review sorts first) and selects nothing |
| New task entry | Opening the modal does not change the tab; a successful intake lands on the tab that owns the newly created goal |
| URL | Unchanged: only `?project=` is encoded. The tab is component state, not a query parameter (see §6.4) |
| Dependency | None |

These decisions are normative. "Not specified" is not an option for the implementer.

## 1. Labels

| Order | Visible label | Canonical value | English resource | Czech resource |
| --- | --- | --- | --- | --- |
| 1 | `Queued` | `queued` | `Board.QueuedTab` = `Queued` | `Ve frontě` |
| 2 | `In progress` | `progress` | `Board.ProgressTab` = `In progress` | `V průběhu` |
| 3 | `Failed` | `failed` | `Board.FailedTab` = `Failed` | `Selhané` |
| 4 | `Done` | `done` | `Board.DoneTab` = `Done` | `Hotové` |

Rules:

- Render exactly `Queued`, `In progress`, `Failed`, `Done`. ASCII only: one capital letter per
  label, no colon, no trailing period, no count inside the label text. The count is a separate
  badge inside the same tab button, so the accessible name reads `Queued 3`, `In progress 2`,
  `Failed 1`, `Done 5`.
- `In progress` has a plain space, not a non-breaking space or hyphen.
- Left-to-right order is the work flow: Queued → In progress → Failed → Done. It must not follow
  the count, recency or the currently selected tab.
- The tab label is **not** a task status. The row pill for `Running` stays `Working` (existing
  `TaskRowView` copy); a Failed-tab row keeps the persisted `Blocked` pill, never `Failed`.

Why these four:

- **Queued** is the product's own vocabulary: the supervisor card already reports queue depth and
  the queue claims `Ready` work; `Backlog` + `Ready` are the two waiting states.
- **In progress** is the standard WIP label for live work: a task in `Review` is waiting on an
  approval gate, not stuck. Keeping Review alongside Running keeps the review gate visible in the
  office "Open board review" entry point.
- **Failed** separates work that needs a human decision (resolve or retry a `Blocked` task) from
  ordinary in-flight work. The tab label is a workflow label; the persisted status and row pill
  remain `Blocked`, because the task attempted a run and got stuck rather than inventing a new
  `Failed` task status. Membership is always derived from `Status == Blocked`, never from
  `Attempts` or `LatestRun`.
- **Done** is already the terminal row pill and the shortest unambiguous state. It translates as
  an impersonal/neuter result in inflecting languages (Czech `Hotové`), which avoids gender
  agreement with a task noun.

Rejected alternatives: `Active` (collides with the old tab and hides the Queued/In-progress
distinction), `Backlog` (excludes `Ready`), `Working` (false for Review), `Finished` (longer, no
benefit over Done), `Pending` (suggests waiting for a human, not for an agent).

Visuals: keep the existing tab strip. Dots reuse the status palette:

| Tab | Dot class | Meaning |
| --- | --- | --- |
| Queued | `bg-sky-400` | waiting to be claimed (sky = Ready) |
| In progress | `bg-[#a3e635]` | live work (lime = working) |
| Failed | `bg-[#f87171]` | stuck work (red = failure / Blocked) |
| Done | `bg-emerald-400` | finished (emerald = done) |

Selected/unselected styling stays `BoardTabClass` (cyan `#38bdf8` tint when selected). Do not add
another colour or a progress bar to the tab strip. The tablist uses `flex flex-wrap max-w-full`
(with the strip's existing padding and gap) so all four tabs remain visible at 375px and wrap onto
a second line instead of causing horizontal page overflow.

## 2. Status → tab mapping

`WorkItemStatus` has exactly seven values. The mapping is total and disjoint for top-level tasks.

A goal keeps a persisted `Backlog` status while any child is open and becomes `Done` when every
child is `Done` or `Cancelled`; `ChildTaskCount` excludes cancelled children, so a goal whose only
children were cancelled still closes. The board never derives a second display status and never
changes the persisted status. For placement it projects a `Backlog` goal into In progress when the
snapshot contains at least one child task row of that goal in `Running` or `Review`; a `Backlog`
goal whose children are only `Backlog`/`Ready` stays Queued. A top-level goal whose persisted status
is `Blocked` lands on Failed like any other blocked top-level row, even if a child is active.

| `WorkItemStatus` | Normal top-level task | Goal with open children in Backlog/Ready only | Goal with a Running/Review child | Row pill |
| --- | --- | --- | --- | --- |
| `Backlog` | **Queued** | **Queued** | **In progress** | `Backlog` |
| `Ready` | **Queued** | **Queued** | **Queued** | `Ready` |
| `Running` | **In progress** | **In progress** | **In progress** | `Working` |
| `Review` | **In progress** | **In progress** | **In progress** | `Review` |
| `Blocked` | **Failed** | **Failed** | **Failed** | `Blocked` |
| `Done` | **Done** | **Done** | **Done** | `Done` |
| `Cancelled` | **Done** | **Done** | **Done** | `Cancelled` |

Canonical placement function (single source for the four lists, the search pool and the entry
points). Child activity is read from the same project snapshot's child task rows
(`candidate.ParentTaskId == goal.Id`), never from `ChildTasksRunning`, run evidence or a heuristic:

```text
TabOf(task, snapshotTasks):        // precondition: task.ParentTaskId is null
  if task.Status == Backlog
     and any child row in snapshotTasks with ParentTaskId == task.Id
         and Status in { Running, Review } -> "progress"
  if task.Status in { Backlog, Ready }   -> "queued"
  if task.Status in { Running, Review }  -> "progress"
  if task.Status == Blocked              -> "failed"
  if task.Status in { Done, Cancelled }  -> "done"
```

Passing a child row to `TabOf` is a programming error and must never happen in the board code.
`TopLevelTasks`, the counts, search selection (`SelectTaskFromSearchAsync`), task submission and
intake (`OnTaskSubmittedAsync`, `SendIntakeAsync`) all call this one function with the current
snapshot tasks, so they cannot drift.

Invariants the implementation and its tests must hold:

1. **Exactly one tab per top-level task.** `task.ParentTaskId is null` rows are partitioned by
   `TabOf`; no row appears twice and no row is dropped.
2. **Counts add up.** `QueuedTasks.Count + ProgressTasks.Count + FailedTasks.Count +
   DoneTasks.Count` equals the number of top-level tasks in the snapshot (including cancelled
   work).
3. **Children never own a tab.** Only top-level rows are counted, sorted and rendered as board
   cards. A child row renders only when its goal is expanded, exactly as today, including a child
   step whose activity projected its Backlog goal into In progress.
4. **Done contains only finished work.** A goal is `Done` only after every child is closed by the
   parent-goal rule; the board never moves a `Backlog` goal into Done by looking at its children.
   A `Backlog` goal with a `Running`/`Review` child projects only to In progress and keeps its
   persisted `Backlog` pill.
5. **Failed contains only Blocked work.** Do not derive membership from attempts, run evidence or
   a UI-side failure heuristic; a blocked top-level row stays Failed even when it has active
   children.
6. **No extra bucket.** There is no "Other", "Archived" or "Unassigned" tab. A persisted status
   outside the seven enum values is a bug; do not hide it in a fifth list.

### 2.1 Goal rows and child progress

- A goal is a top-level row. A `Backlog` goal with only `Backlog`/`Ready` children is in Queued; a
  `Backlog` goal with a `Running` or `Review` child projects into In progress; when every child is
  closed the goal persists as `Done` and lands on Done; a blocked top-level goal lands on Failed and
  shows the persisted `Blocked` pill.
- The row pill is `data-display-status` equal to the persisted status (an active-child goal in
  In progress still shows `Backlog`). The UI no longer derives a `Delegated` label, and `Done` means
  the children are finished.
- The `Goal n/m` badge and the `Working · n steps` badge remain child progress evidence; the tab
  projection does not change their values.
- The `Goal n/m` badge and the `Working · n steps` badge remain child progress evidence.
- A goal with open children is not terminal, so its priority is editable like any other Backlog
  or Running row. A Blocked row on Failed is also non-terminal and editable; a completed Done goal
  is read-only.
- Its expanded steps are the non-cancelled children, ordered by `Priority`, `CreatedAt` (existing
  `ChildTasksOf`). Cancelled children remain hidden; expanded child steps are unchanged by tab
  placement and survive tab switches.

## 3. Ordering

All lists are rebuilt from the live snapshot on every refresh. Ordering never changes on a refresh
unless the underlying data changes; there is no client-side drag order and no persisted order
column.

### 3.1 Queued (tab 1)

```text
Priority ASC, CreatedAt ASC, Id ASC
```

- `BoardOrdering.Sort(IEnumerable<TaskCard> tasks, Func<TaskCard, int> leadingRank)` orders by
  `leadingRank`, then `Priority`, `CreatedAt`, `Id`; `Sort(tasks)` is `Sort(tasks, _ => 0)`. The
  dashboard read model and the queue share this priority-first contract.
- **Do not apply `StatusRank` here.** A P1 `Backlog` task sorts above a P3 `Ready` task. `Home`
  calls `BoardOrdering.Sort(QueuedTasks, _ => 0)`.
- `StartedAt` never participates: a released or recovered task must return to its queue position.
- `AvailableAt`, attempts/back-off and role eligibility do not reorder the board; they only decide
  claimability, which is the supervisor's business.

### 3.2 In progress (tab 2)

```text
Band 0: Status == Review, or a Backlog goal with a Review child step
Band 1: Status == Running, or a Backlog goal whose active child steps are only Running
then Priority ASC, CreatedAt ASC, Id ASC
```

- Review leads regardless of priority: it is an open approval gate, not a failure. A `Backlog`
  goal whose snapshot children include a `Review` step joins band 0; a `Backlog` goal with only
  `Running` active children joins band 1.
- `ProgressRank(task, snapshotTasks)` returns `0` for a persisted `Review` row or a `Backlog` goal
  with a `Review` child, and `1` otherwise; `Home` calls
  `BoardOrdering.Sort(ProgressTasks, task => ProgressRank(task, snapshotTasks))`. Blocked work is
  not in this tab and never receives a rank here.
- Within a band, priority then age matches the queue/priority contract in
  `docs/BOARD_PRIORITY_SEARCH.md`. A priority change can reorder inside a band but never crosses
  band 0/1 (Review stays above Running).
- The **Needs attention** panel above the tabs is unchanged and independent of the tab: it lists
  every `Blocked` task (children included) and its Retry action. A blocked top-level task therefore
  appears both in that panel and in the Failed tab; that duplication is intentional.

### 3.3 Failed (tab 3)

```text
Priority ASC, CreatedAt ASC, Id ASC
```

- Only `Blocked` top-level rows belong here. `Home` calls
  `BoardOrdering.Sort(FailedTasks, _ => 0)`.
- The order is the queue order so a person can scan stuck work by priority and age.
- Row pills stay `Blocked`; the tab label is never rendered as the row status.
- Retrying a blocked task moves it out of Blocked, so it leaves Failed (and the Needs attention
  panel) on the next refresh; cancelling moves it to Done.

### 3.4 Done (tab 4)

```text
(LatestRun.EndedAt ?? CreatedAt) DESC, Priority ASC, Id ASC
```

- Newest finished work first, by the end time of the newest run; a task with no run (or a run
  without `EndedAt`) falls back to `CreatedAt`, so it still has a stable place.
- `Cancelled` rows are included and use the same key; a cancelled task with a run sorts by that
  run's end. A task cancelled before it ever ran sorts by `CreatedAt`.
- `Priority` is only a tie-break; the tab is a recency list, not a work queue.
- No `StatusRank`. A goal with open children is `Backlog`; it never reaches this list.

### 3.5 Nested steps

Unchanged: expanded goal steps are `ChildTasksOf(goal)` = non-cancelled children ordered by
`Priority`, `CreatedAt`. A child's own status does not create sub-groups inside the expansion.

## 4. Counts and empty states

### 4.1 Count badges

| Tab | Count test id | Value |
| --- | --- | --- |
| Queued | `board-tab-queued-count` | number of top-level rows in Queued |
| In progress | `board-tab-progress-count` | number of top-level rows in In progress |
| Failed | `board-tab-failed-count` | number of top-level rows in Failed |
| Done | `board-tab-done-count` | number of top-level rows in Done |

Rules:

- Count **top-level rows only**. Never count children, and never count a task twice.
- Render the badge even when the value is `0`; no conditional hiding.
- Text is the invariant integer, no thousands separator, no word "tasks".
- The badge updates on the same 3-second snapshot refresh as the rows. Do not add `aria-live` to a
  count badge; announcing four numbers every refresh is noise. The selected tab's `aria-selected`
  and the panel contents carry the state.
- The **Needs attention** panel and the four header stats (`Active agents`, `In flight`,
  `Needs you`, `Spend today`) are independent of the badges and are unchanged by this task.

### 4.2 Empty states

The panel renders the selected tab's empty copy when its list is empty. Keep the existing single
dashed, centered empty box (`data-testid="board-empty"`; the exact text is the contract).

| Tab | English empty copy | Czech empty copy | English hint next to the tab strip | Czech hint next to the tab strip |
| --- | --- | --- | --- | --- |
| Queued | `Nothing queued yet.` | `Zatím nic nečeká ve frontě.` | `Backlog and ready work · priority first` | `Backlog a připravené · nejprve priorita` |
| In progress | `Nothing in progress.` | `Nic není v průběhu.` | `Review first · then running` | `Nejprve revize · potom běžící` |
| Failed | `Nothing is stuck right now.` | `Nic se nezaseklo.` | `Blocked work · retry or resolve` | `Zablokovaná práce · zkusit znovu nebo vyřešit` |
| Done | `Nothing has shipped yet.` | `Zatím nic nebylo dokončeno.` | `Newest first · shipped this cycle` | `Nejnovější první · dokončeno v tomto cyklu` |

- Only the selected tab's empty copy is in the DOM at any time.
- The hint is the existing muted `p` next to the tab list and switches with the tab; it is not a
  second empty state.
- Empty means zero **top-level** rows. A goal with hidden children keeps the tab non-empty.
- Done uses the existing `Nothing has shipped yet.` string so the current copy survives.

## 5. ARIA / tablist contract

The board renders exactly this shape (classes omitted; reuse the existing strip classes):

```html
<div role="tablist" aria-label="Board tasks" data-testid="board-tabs"
     class="flex max-w-full flex-wrap ...">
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
          id="board-tab-failed"
          data-testid="board-tab-failed"
          data-board-tab="failed"
          aria-selected="false"
          aria-controls="board-panel">
    <span aria-hidden="true" class="... bg-[#f87171]"></span>
    <span>Failed</span>
    <span data-testid="board-tab-failed-count" class="...">1</span>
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

1. **Exactly four** elements with `role="tab"` exist in the board section, in order Queued, In
   progress, Failed, Done; the tablist has `aria-label="Board tasks"`.
2. Each tab is a native `<button type="button">` with the exact `id`, `data-testid`,
   `data-board-tab` and count test id values above. `data-testid` and `id` are the same string.
3. `aria-selected` is the literal string `"true"` on the selected tab and `"false"` on the other
   three. Exactly one is `true`. Do not rely on a bool rendering (`True`/`False` is wrong).
4. Every tab has `aria-controls="board-panel"`. The panel's `aria-labelledby` is
   `board-tab-<selected>` and its `data-board-tab` is the selected canonical value.
5. **One panel, one visible list.** Do not render four tabpanels and hide three. The single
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
    four tabs. The tab itself is not persisted across a full page load (§6.4).
11. At 375px width the tabstrip wraps inside the 343px content column; all four tabs remain
    visible and the page has no horizontal overflow.

The old `board-tab-active` id/testid and the old `Active` label are removed. No alias element is
kept.

## 6. Entry points and deep-link behaviour

Canonical tab values are `queued`, `progress`, `failed`, `done`. `SelectBoardTab` is the only
mutator.

### 6.1 `SelectBoardTab`

- Accepts exactly `queued`, `progress`, `failed`, `done`, case-insensitively; stores the lowercase
  canonical value.
- Any other value, including the legacy `active` and `blocked` aliases and arbitrary garbage, is
  ignored: the current tab stays selected, no exception is thrown, no default is applied. External
  callers and old tests are expected to move to the canonical values; a silent alias would hide a
  real bug.
- `IsBoardTab(value)` compares the canonical lowercase value with ordinal comparison.
- All call sites use the four-value set: the four tab buttons, `OpenBoardReviewAsync`,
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
  renders. Review rows are first in that tab, which is the reason for the entry point.
- It does **not** select a task and does **not** expand a goal. With zero or several review tasks
  any selection would be invented (unchanged rationale).
- `Select approval desk` alone only selects the desk in the office; it does not open the board.
- If the project has no Review/Running rows, the board still opens on In progress and shows
  `Nothing in progress.`; it must not fall back to Queued or Done.

### 6.4 URL contract

- This slice does **not** add `?tab=`. The address bar continues to encode only `?project=<id>`
  (and `/office` for the office route), exactly as `ReplaceUrlAsync` does today.
- The tab is component state: a reload, a bookmark or a shared link always opens Queued. Tab
  switches do not push history entries and do not call `pushState`; `ReplaceUrlAsync` is unchanged.
- If a future task adds a tab query parameter, its accepted values are exactly `queued`,
  `progress`, `failed`, `done`; an unknown value falls back to `queued`. That future change is
  explicitly out of scope here, so the current URL tests keep their meaning.

### 6.5 Search → task selection

`TaskSearch.ActiveTasks` is the search pool. It must remain exactly the union of the three
open-work tabs (Queued ∪ In progress ∪ Failed):

```text
include a top-level task t  iff  TabOf(t, snapshotTasks) is "queued", "progress" or "failed"
include a child c of such a t iff  c.Status is not Done and not Cancelled
```

A top-level `Done`/`Cancelled` task is therefore always excluded, because the reconciled status
only becomes terminal when every child is closed. No `Done`/`Cancelled` child is ever included.
Blocked/Failed top-level rows, open goals (including a `Backlog` goal projected to In progress by
an active child) and their non-terminal children remain searchable.

This is what `IsActive` implements (`not Done/Cancelled` for the parent and the child), so a
`Backlog` goal stays in the pool whether it stays Queued or projects to In progress; comments call
it the open-work pool of Queued, In progress and Failed. Do not widen the pool to Done and do not
filter the pool to Running only.

**Visible search copy** must name failed work in both languages. The English strings in
`AtriumText` and the Czech strings in `CzechText` are:

| Location | English string | Czech string |
| --- | --- | --- |
| `Home.razor` Search trigger `title` (`Board.SearchTitle`) | `Search queued, in-progress and failed tasks · Ctrl/Cmd+K` | `Hledat úkoly ve frontě, v průběhu a selhané · Ctrl/Cmd+K` |
| `TaskSearchDialog` `<h2 id="task-search-title">` (`Search.Title`) | `Search queued, in-progress and failed tasks` | `Hledat úkoly ve frontě, v průběhu a selhané` |
| search input `placeholder` (`Search.Placeholder`) | `Search queued, in-progress and failed tasks…` | `Hledat úkoly ve frontě, v průběhu a selhané…` |
| search input `aria-label` (`Search.Title`) | `Search queued, in-progress and failed tasks` | `Hledat úkoly ve frontě, v průběhu a selhané` |
| empty-query hint (`Search.EmptyHint`) | `Type to search queued, in-progress and failed tasks. Try a task title, an agent name or a word from the acceptance criteria.` | `Začněte psát a hledejte úkoly ve frontě, v průběhu a selhané. Zkuste název úkolu, jméno agenta nebo slovo z kritérií přijetí.` |
| no-result hint (`Search.NoResultsQuery`) | `No queued, in-progress or failed task matches "{0}". Done and cancelled tasks are never searched.` | `Žádný úkol ve frontě, v průběhu ani selhaný neodpovídá "{0}". Hotové a zrušené úkoly se nikdy neprohledávají.` |
| generic no-result (`Search.NoResults`) | `No queued, in-progress or failed task matches.` | `Žádný úkol ve frontě, v průběhu ani selhaný neodpovídá.` |
| results listbox `aria-label` (`Search.SuggestionsAria`) | `Queued, in-progress and failed task suggestions` | `Návrhy úkolů ve frontě, v průběhu a selhaných` |

Rules for this copy:

- `in-progress` is hyphenated only as an attributive adjective inside a sentence. The tab label is
  still the exact, unhyphenated `In progress`; do not rename the tab to match the search copy.
- The dialog subtitle `Title, description, acceptance criteria, role, agent or parent goal. Done
  and cancelled work stays out.` is already accurate and stays unchanged.
- Update the XML/doc comments that describe the search pool (`TaskSearch` class and
  `ActiveTasks`, `TaskSearchDialog` header, `Home.SelectTaskFromSearchAsync`) to the
  Queued/In progress/Failed vocabulary. Comments are not user-visible, but leaving stale "Active"
  wording predicts the wrong model to the next implementer.
- The only user-visible search text not listed here is unchanged.

`SelectTaskFromSearchAsync`:

1. Switches the view to the board if it is not already there (existing).
2. Resolves the owning top-level row: for a top-level result that is the task; for a child result
   its `ParentTaskId` row.
3. Sets `_boardTab = TabOf(owner, snapshot.Tasks)` so the row is guaranteed to be rendered. A
   Queued result opens Queued, an In-progress result (including a projected active-child goal)
   opens In progress, a Failed/Blocked result opens Failed. It never opens Done.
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
  2. If found, set `_boardTab = TabOf(task, _snapshot.Tasks)` (normally `queued`; if the
     supervisor already claimed it or an active child projected it, `progress`; if it blocked,
     `failed`), render the new tab (`StateHasChanged`), then `ScrollTaskIntoViewAsync(taskId)`.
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
- `BoardOrdering`'s priority-then-age contract for the queue.
- `TaskSearch` matching and ranking; only the pool's documentation and the visible copy in §6.5
  change.
- The supervisor's claim order and every persisted status transition.

## 8. Implementation and test contract

Implementation surface in `Home.razor`:

- `_boardTab` default `"queued"`; `ClearBoard` and `SelectProjectByIdAsync` reset to `"queued"`.
- `QueuedTasks`, `ProgressTasks`, `FailedTasks` and `DoneTasks` filter top-level rows through
  `TabOf(task, snapshotTasks)`; keep `DoneTasks`'s persisted `Status is Done or Cancelled` filter.
  The helper reads child statuses from the same snapshot's other task rows and never writes a
  persisted status or changes `ParentGoalStatusRule`.
- `BoardTasks`, `BoardEmptyText` and `BoardHint` switch on all four canonical values.
- `ProgressRank(task, snapshotTasks)` returns 0 for a persisted `Review` row or a `Backlog` goal
  with a `Review` child, and 1 for Running rows and goals with only Running active steps (no
  Blocked); Queued and Failed use a constant 0 rank.
- `SelectBoardTab` whitelist, `OpenBoardReviewAsync`, `SelectTaskFromSearchAsync`,
  `SendIntakeAsync`, `OnTaskSubmittedAsync`, `SelectProjectByIdAsync`, `ClearBoard` and the
  tab/panel markup per §5/§6.
- The §6.5 visible search copy in `AtriumText`/`CzechText` (rendered by `Home.razor` and
  `TaskSearchDialog.razor`); no user-visible "active" wording remains in the board/search surface.
- `TabOf` is the only placement helper; the lists, counts, search selection, task submission and
  new-task selection call it with the same snapshot tasks, so they cannot drift.

Tests that pin the four-tab contract:

| Test | Asserts |
| --- | --- |
| `Home_BoardTabs_RenderQueuedByDefaultWithFourTabsAndCounts` | four `role=tab`, ordered ids/testids/`data-board-tab`, `flex-wrap`, one `aria-selected="true"`, four count ids |
| `Home_BoardTabs_EveryTopLevelTaskAppearsInExactlyOneTab` | all four tabs; sum of counts equals top-level rows; no duplicate id in the union |
| `Home_BoardTabs_EachStatusLandsOnItsOnlyTab` | parameterized over all seven statuses including `Blocked -> failed` and `Review -> progress` |
| `Home_BoardTabs_GoalWithRunningChildStepLandsInProgressAndKeepsChildExpandable` | Backlog goal with a Running child row is counted/rendered on In progress, absent from Queued, keeps the `Backlog` pill and still expands its child step without changing counts |
| `Home_BoardTabs_GoalWithReviewChildStepLandsInProgressInTheReviewBand` | Backlog goal with a Review child row lands on In progress in band 0 ahead of a Running root row |
| `Home_BoardTabs_GoalWithOnlyBacklogOrReadyChildrenStaysInQueued` | Backlog goal whose child rows are only Backlog/Ready stays counted/rendered on Queued and absent from In progress |
| `Home_BoardTabs_GoalWithAllDoneOrCancelledChildrenStaysInDone` | persisted Done goal with Done/Cancelled child rows stays on Done, expands only the non-cancelled step and is absent from the other tabs |
| `Home_BoardTabs_IndependentRootTasksKeepCurrentPlacement` | all seven root statuses keep their existing tab counts and rendered placement |
| `Home_BoardTabs_BlockedGoalLandsOnFailedWhileBacklogChildGoalStaysQueued` | blocked top-level goal appears on Failed with the `Blocked` pill even with an active child, while a Backlog goal with only a Ready child stays Queued |
| `Home_BoardTabs_QueuedOrdersByPriorityThenAge` | P1 Backlog above P3 Ready; equal priority by `CreatedAt` |
| `Home_BoardTabs_ProgressOrdersReviewBeforeRunning` | Review band before Running, priority inside bands, Blocked absent from In progress and present on Failed |
| `Home_BoardTabs_FailedOrdersByPriorityThenCreatedAt` | Failed lists only Blocked rows ordered priority, creation, id |
| `Home_BoardTabs_FailedShowsOnlyBlockedTasksAndKeepsTheCounts` | Failed tab shows only Blocked rows, row pill stays `Blocked`, all four counts remain visible |
| `Home_BoardTabs_DoneOrdersNewestRunEndFirstAndKeepsCancelled` | `EndedAt` desc, `CreatedAt` fallback, complete `Cancelled` rows still present |
| `Home_BoardTabs_RenderTheEmptyStateOfTheSelectedList` | exact empty strings for all four tabs one at a time, `0` counts still rendered |
| `Home_BoardTabs_FailedCopyIsLocalizedInEnglishAndCzech` | EN/CS Failed label, hint and empty state render; search trigger title mentions failed |
| `Home_BoardTabs_SwitchingKeepsTheSelectedRunEvidenceAndExpandedGoal` | four-way round trip preserves selection, sidebar run evidence, row highlight and expanded goals |
| `Home_BoardTabs_ClearBoardResetsToQueued` | project disappearance/ClearBoard resets the next readable board to Queued |
| `Home_ProjectSwitcher_ListsEveryProjectAndLoadsTheSelectedBoard` | a project switch resets Failed back to Queued |
| `Home_BoardTabs_SelectBoardTabAcceptsOnlyCanonicalValues` | `failed`/`progress`/`queued`/`done` work case-insensitively; `active`/`blocked`/garbage ignored without throwing |
| `TaskSearchTests.Search_OnlyReturnsTheOpenWorkSetIncludingGoalChildrenAndBlockedAndNeverDoneOrCancelled` | parent, Blocked task and non-terminal child included; Done/Cancelled top-level and Done child excluded |
| `TaskSearchTests.ActiveTasks_MatchesTheOpenWorkSetAndKeepsGoalChildrenVisible` | search pool includes Blocked and excludes Done/Cancelled |
| `BoardPrioritySearchTests.Search_MatchesOnlyTheOpenWorkSetAcrossTitleDescriptionCriteriaAndRole` | multi-field matching over open work including a Blocked/Failed row; Done/Cancelled excluded |
| `BoardPrioritySearchTests.Search_CopyMentionsQueuedInProgressAndFailedAndNeverSaysActive` | trigger title, dialog heading, placeholder, aria-label and both hints mention failed and never say active |
| `BoardPrioritySearchTests.Search_SelectingFailedResultOpensFailedTabAndSelectsRow` | selecting a Failed/Blocked result opens Failed, selects and scrolls the row |
| `Home_BoardTabs_SearchSelectionOpensTheOwningTab` | Queued opens Queued, child opens parent's tab and expands it, Failed opens Failed, focus returns to Search |
| `Home_BoardTabs_OfficeReviewEntryOpensProgressWithoutSelection` | `OpenBoardReviewAsync` selects In progress, no task id, sidebar absent; blocked row not shown there |
| `Home_BoardTabs_NewTaskLandsOnTheCreatedGoalsTab` | successful intake selects the created goal's tab and scrolls it into view |
| `Home_BoardTabs_NeedsAttentionStaysIndependent` | Blocked panel visible in all four tabs; only Failed shows the Blocked row in the list |
| `LocalizationCatalogTests.CzechCatalog_TranslatesTheVisibleChrome` | every EN/CS tab label, hint, empty state and search pool string |
| `LocalizationRenderingTests.Board_RendersCzechAndEnglishChrome` | rendered EN/CS tab labels and search trigger copy |

Existing tests that pin the old tab count (`HomeLiveRenderingTests`, `TaskPriorityRenderingTests`,
`BoardPrioritySearchTests`, `TaskSearchTests`, `GoalRowViewRenderingTests`,
`TaskCardViewRenderingTests`) are updated to the four-tab contract.

No open questions. Where this document and any older board text disagree, this document wins.
