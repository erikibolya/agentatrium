# Office layout — first top-down floor

Status: **layout contract for the first office slice**. This document is additive to
[docs/OFFICE_V2_SPEC.md](OFFICE_V2_SPEC.md): the v2 spec keeps the product, art and honesty
direction, and this document fixes the first floor's coordinates, the meeting-room copy, the
approval desk, the status rings, the click targets and the tests that must pin them. The
implementation lands with this contract; the feature-to-test inventory is in
[docs/TESTING.md](TESTING.md).

Companions: [docs/MEETING.md](MEETING.md) (the meeting room is decoration), [docs/OFFICE.md](OFFICE.md)
(the integrated office as it is today), [docs/SPEC.md](SPEC.md) section "Office",
[docs/OFFICE_V2_SPEC.md](OFFICE_V2_SPEC.md) sections 4 and 6, and
[docs/UI_POLISH.md](UI_POLISH.md) for the surrounding chrome.

## 0. Precedence and what is implemented

When two documents disagree about geometry, the order below applies. It never overrides the
honesty rules: the floor is a projection of the persisted `DashboardSnapshot`, and it never invents
an agent, task, run or meeting.

| Question | Binding source | Rule |
|---|---|---|
| Canvas size | this document + `web/src/office-pixel.ts` | **1440 x 810** is the implemented design canvas. It supersedes the v2 spec's 1280 x 720 direction and `UI_POLISH.md`'s v1 1600 x 900 description for the floor. |
| Desk count | `docs/OFFICE_V2_SPEC.md` section 4.1 | **One desk per persisted agent** wins over every layout wording. `desks.length === Snapshot.Agents.length`, including zero. |
| Desk arrangement | this document + `OfficeFloor.DeskColumns` | **Four columns**, row-major, wrapping into more rows. This wins over the v2 spec's "3 x 2 pod" wording (section 4.3); the pod was a composition suggestion, not an invariant. |
| Meeting room | `docs/MEETING.md` | Decoration only, exact copy, never clickable, never a meeting record. |
| Approval desk | this document | A human review gate on the floor: not an agent desk, not in the desk invariant, never approves or rejects. |
| State rings and chips | this document + `docs/OFFICE_V2_SPEC.md` section 6 | The ring never replaces the chip label; state is never colour-only. |

What exists in the current code and what this contract adds:

| Element | Current code | This contract |
|---|---|---|
| 1440 x 810 canvas, four-column desk grid, six seeded agents | Implemented in `web/src/office-pixel.ts` (`DESIGN_WIDTH`, `DESIGN_HEIGHT`, `DESK_WIDTH`, `DESK_GAP`, `DESK_ROW_STEP`, `DESK_TOP`, `MAX_COLUMNS`) and `OfficeFloor.cs` | Freeze the six slot rectangles and the room field in sections 1 and 5. |
| Meeting room placement and `MEETING · DECORATION` label | Implemented at `FURNITURE` / `drawRoomLabels` | Add the exact accessible sentence and legend from `MEETING.md`; keep the room non-clickable (section 2). |
| Approval desk | Not implemented | Full contract in section 3. |
| Per-state status rings | Only the lime selection ring is implemented | Complete seven-state table plus selection in section 4. |
| Task bubble | Not drawn by the current v2 canvas; the selection strip carries the task | Reserved rect and hit rule in section 5. No invented bubble text. |
| Hit targets | One large rect per desk (`x - 8, y - 64, 316, 182`) | Split desk, plaque/chip, character and bubble targets with a layer-resolution rule in section 5. |
| Accessible desk roster | `office-floor-roster` with name, role, state and idle actions | Add the task, keyboard selection, the approval row, the exact meeting description and the polite live region in section 7. |

The rest of this document therefore distinguishes **implemented** coordinates from **contract**
behaviour. Do not mark a contract item done in a code review until the test named in section 8
exists.

## 1. Canvas, desk field and room field

### 1.1 Design canvas and fit

| Constant | Value | Notes |
|---|---|---|
| `DESIGN_WIDTH` | 1440 | logical px |
| `DESIGN_HEIGHT` | 810 | 16:9 |
| `PIXEL` | 2 | fills are snapped to a 2 px grid; camera translation is rounded to whole device px |
| `desk` cell | 300 x 108 | one cell per desk |
| horizontal gap | 45 | between cells in a row |
| row step | 110 | cell top to next cell top |
| first desk top | 430 | top of the first row |
| maximum columns | 4 | `MAX_COLUMNS` / `OfficeFloor.DeskColumns` |

The scene is fitted with `scale = min((stageWidth - 48) / 1440, (stageHeight - 48) / 810)`,
clamped at 0.12, and centred. It is height-constrained and pillarboxed on wider stages, and
letterboxed on taller/narrower stages. The camera never crops a desk out of the fitted view.

Slot layout is generated, not hard-coded:

```
columns = min(4, agentCount)
rows    = ceil(agentCount / columns)
totalWidth = columns * 300 + (columns - 1) * 45
x0      = (1440 - totalWidth) / 2
slot(seat) = { x: x0 + column * 345, y: 430 + row * 110, width: 300, height: 108 }
```

For the six seeded agents the roster is ordered by `DeskIndex` then `Id` and the seats are
row-major. The field is `x = 52.5 .. 1387.5`, `y = 430 .. 648`: `4 * 300 + 3 * 45 = 1335` wide,
52.5 px of floor on each side. Half-pixel layout values are intentional; the renderer snaps drawn
fills to the 2 px grid, so a plaque or chip may land on 52/54, not 52.5. Tests assert the layout
values, not the rounded raster.

### 1.2 Six seeded desk slots

The seeded roster is Aria, Milo, Nova, Iris, Sol and Lina (roles from `AtriumSeeder.cs`). Their
persisted states vary between the demo seed and the deployment seed, so the slot table fixes the
order and geometry, not the state.

| Seat | Desk tag | Seeded agent | Seeded role | Row | Column | `x` | `y` | Slot rect `(x, y, 300, 108)` |
|---|---|---|---|---|---|---|---|---|
| 0 | `D1` | Aria | Orchestrator | 0 | 0 | 52.5 | 430 | `(52.5, 430, 300, 108)` |
| 1 | `D2` | Milo | Programmer | 0 | 1 | 397.5 | 430 | `(397.5, 430, 300, 108)` |
| 2 | `D3` | Nova | Designer | 0 | 2 | 742.5 | 430 | `(742.5, 430, 300, 108)` |
| 3 | `D4` | Iris | Reviewer | 0 | 3 | 1087.5 | 430 | `(1087.5, 430, 300, 108)` |
| 4 | `D5` | Sol | Programmer | 1 | 0 | 52.5 | 540 | `(52.5, 540, 300, 108)` |
| 5 | `D6` | Lina | QA | 1 | 1 | 397.5 | 540 | `(397.5, 540, 300, 108)` |

`Desk tag = DeskIndex + 1`, as the board already shows it. The two remaining positions in the
second row are **not desks and are not drawn**:

| Unused position | Row | Column | Would-be origin | Rule |
|---|---|---|---|---|
| 6 | 1 | 2 | `(742.5, 540)` | No cell, no plaque, no hit target, no `OPEN DESK`, no "vacant" label. |
| 7 | 1 | 3 | `(1087.5, 540)` | Same. The approval desk is not placed here (section 3). |

Adding a seventh agent fills seat 6; adding an eighth fills seat 7. Removing an agent removes its
cell and packs the remaining seats. The floor is never a fixed six-cell board with blank cells.

### 1.3 Desk cell anatomy

All offsets are relative to the slot origin `(x, y)` and are the same for every cell:

| Part | Local rect | Notes |
|---|---|---|
| shadow | `(x + 8, y + 112, 284, 8)` | 12% ink |
| chair | `(x + 134, y - 22, 32, 64)` | sprite is 16 x 32 at 2x |
| character | `(x + 118, y - 54, 64, 96)` | 32 x 48 source at 2x; feet at `y + 42`, centre `x + 150` |
| desk surface | `(x + 102, y, 96, 64)` | 48 x 32 source at 2x |
| name/role plaque | `(x + 8, y + 64, 188, 36)` | name 10 px bold, role 7 px; dark ink on cream/lime |
| state chip | `(x + 204, y + 68, 88, 28)` | state colour at 22% (Idle/Offline) or 92%, label always dark ink |
| selection outline | `(x - 8, y - 64, 316, 178)` | 3 px lime; plus the top marker and the character outline |

The second row is only 2 px below the first row's desk surface (`430 + 108 = 538`, next top `540`),
so the rows share a vertical band: the next row's character starts at `540 - 54 = 486`, which is
above the first row's plaque (`494 .. 530`). That is a real collision in the current drawing order.
The layout contract keeps the implemented 110 px row step and resolves it with two rules:

1. **Plaques are a separate top layer.** Draw every character, chair and desk body first, then all
   plaques and chips. A lower-row character may overlap the upper desk surface, but it can never
   hide an upper-row name, role or chip.
2. **Hit targets are layered, not registration-ordered** (section 5). The upper-row plaque wins over
   the lower-row character; the lower-row character wins over the upper-row desk surface.

This is the smallest correction that keeps the requested geometry. If a later layout wants a clean
separation, it needs a new row step and a new contract; do not silently change 110.

### 1.4 Room field

| Zone | Bounds | Contents / anchors (sprite top-left, rendered at 2x) |
|---|---|---|
| wall band | `0 .. 128` full width | windows `(80, 20)`, `(520, 20)`, `(960, 20)`; clock `(1300, 36)`; project sign `(744, 26)` |
| lounge | `x 40 .. 414`, `y 140 .. 420` | bookshelf `(40, 140)`, sofa `(180, 280)`, coffee table `(235, 356)`, plant `(350, 250)` |
| kitchen | `x 416 .. 870`, `y 140 .. 420` | vending machine `(416, 150)`, water cooler `(456, 258)`, counter `(492, 268)`, coffee machine `(690, 216)`, fridge `(760, 152)` |
| recreation | `x 880 .. 1072`, `y 150 .. 420` | table tennis `(880, 250)`; label `REC` at `(968, 140)` |
| meeting room | `x 1040 .. 1440`, `y 128 .. 420` | whiteboard `(1140, 150)`, meeting table `(1160, 290)`, plants `(1080, 290)` and `(1370, 240)`; label at `(1262, 140)` |
| desk field | `x 52.5 .. 1387.5`, `y 430 .. 648` | six slots in section 1.2 |
| review nook | `x 1080 .. 1380`, `y 680 .. 788` | the approval desk (section 3) |
| floor margins | left/right 52.5, bottom 22 | no furniture, no plaque, no hit target |

```
0                360          720          1080        1440
0 +----------------------------------------------------------+
  | wall: windows / project sign / clock / read state        |
128 +---------------------------+------------------------------+
  | LOUNGE    KITCHEN    REC  | MEETING (decoration)          |
  |                           | x 1040..1440, y 128..420      |
420 +---------------------------+------------------------------+
  | desk field x 52.5..1387.5, y 430..648                     |
  | [D1 52.5] [D2 397.5] [D3 742.5] [D4 1087.5]      y 430    |
  | [D5 52.5] [D6 397.5] [ empty ]  [ empty ]          y 540    |
648 +----------------------------------------------------------+
  | aisle 32 px                                               |
680 |                          [APPROVAL 1080..1380]            |
788 +----------------------------------------------------------+
810
```

Furniture never overlaps a desk, plaque, chip or hit target. The room is allowed to look lived-in
in the gaps, but an aisle that carries a click target stays clear.

## 2. Meeting room — decoration, never a meeting

### 2.1 Placement

The meeting room is the top-right room: `x 1040 .. 1440`, `y 128 .. 420`. It holds the whiteboard,
one long table, empty chairs, two plants and the room sign. Its label sits at `(1262, 140)`,
9 px bold, uppercase, `#574b40`, centred. The desk field starts 10 px below the room, so no desk can
enter it. It has no desk, no plaque, no character and no state.

### 2.2 Exact copy

| Surface | Exact copy | Notes |
|---|---|---|
| wall sign, line 1 | `MEETING` | room sign, not an agent plaque |
| wall sign, line 2 | `DECORATION` | visible at Fit, not only on hover |
| compact canvas literal | `MEETING · DECORATION` | the current single-line rendering at `(1262, 140)`; the words and order are fixed. A two-line redraw must use the two lines above. |
| accessible description | `Meeting room — decoration only. AgentAtrium does not schedule or record meetings.` | exact sentence with the em dash; used as the accessible description and the optional hotspot copy |
| office legend | `Rooms are decoration. Coordination happens in tasks and review.` | required by `MEETING.md` 6.1; the current chrome's shorter `Meeting room · decoration` must be reconciled to this sentence |

The middle dot is `·` (U+00B7) with one space on each side. Do not change the capitalisation, the
dash or the sentence order; tests compare the full strings.

### 2.3 Non-clickable rule

- There is **no hit target** for the room, its furniture, the table, the chairs or the sign. A click
  over the room returns `null` and never selects or opens anything.
- There is no pointer cursor, no hotspot, no panel, no list, no count, no action and no hover card.
  The recommended implementation is no hotspot at all. If a hotspot is ever added, activating it
  shows only the accessible sentence above.
- The room is not a selection target, not a detail view, not a pathfinding target and not an idle
  action. No agent ever walks, sits or speaks there.
- No `meeting` value enters `AgentState`, `RunEvent` or `DashboardSnapshot`. The canvas payload's
  `meeting` object is a decoration descriptor (`id`, `label`, `decoration`, `note`); it is not a
  meeting record, count or list.
- The forbidden copy and UI in `MEETING.md` section 6.2 stays forbidden: `No meetings today`,
  `0 meetings`, `Next meeting`, `Upcoming`, `Calendar`, `Schedule`, `Stand-up`, `Minutes`,
  `Attendees`, `Join`, `Start meeting`, `Meeting history`, meeting badges, filters and cards.
- The room's chairs stay empty and the whiteboard stays a generic sketch. Screenshots may show the
  room; the caption calls it decoration.

## 3. Approval desk — the human review gate

The approval desk is a **shared landmark**, not an agent desk and not a second board. It represents
the one human decision the product already has: a task in `WorkItemStatus.Review` waits for a human.
It never approves, rejects, merges or invents a count.

### 3.1 Position and shape

| Property | Value |
|---|---|
| slot | `x = 1080`, `y = 680`, `width = 300`, `height = 108` |
| hit rect | `x = 1072`, `y = 672`, `width = 316`, `height = 124` |
| placement | bottom-right review nook, 60 px from the right edge, 32 px below the desk field, 22 px above the canvas bottom |
| alignment | deliberately **not** a desk slot; it is not at `(742.5, 540)` or `(1087.5, 540)` and never fills the unused positions |
| growth | `y = max(680, deskFieldBottom + 32)`; the world height grows to `max(810, y + 130)`. When the roster adds a third desk row, the approval desk moves down with the world instead of being covered. |

Selected state: the same 3 px lime outline as a desk, around `(1072, 672, 316, 124)`, plus a small
lime marker above the counter. There is no character outline and no state ring because the approval
desk has no agent state.

### 3.2 Label and art direction

- Label line 1: `APPROVAL` (10 px bold).
- Label line 2: `HUMAN REVIEW GATE` (7 px, uppercase, `inkSoft`).
- Count/status line: the exact copy in section 3.4. The canvas may truncate after 28 characters with
  an ellipsis; the full string is in the tooltip and the accessible name, like a desk plaque.
- Art: a standing counter/lectern, not a workstation. Dark teal cabinet (`#23303a`), cream counter
  top (`#f6edd9`), 2 px dark ink outline, hard short shadow, brass plate, a shallow paper tray with
  blank sheets and a small amber lamp. No chair, monitor, keyboard, character, initials, lanyard,
  desk number or agent colour. The blank sheets are a prop, never a visual tally.
- The lamp is lit amber when the persisted count is greater than zero, off at zero, and steady when
  paused/unknown/offline. It may use the same slow 2 s pulse as `WaitingForApproval`; with reduced
  motion it is steady. The text count always carries the meaning, so the lamp is never the only
  signal.
- The counter sits on a small amber-bordered floor mat (`x + 16, y + 112, 268, 8`) so it reads as a
  review station rather than a spare desk.

### 3.3 Persisted source

The only source is the same snapshot the board and floor already use:

```csharp
var reviewTasks = snapshot.Tasks
    .Where(task => task.Status == WorkItemStatus.Review)
    .ToList();
var count = reviewTasks.Count;
```

Rules:

- `TaskCard.Status` is the source, not `TaskCard.LatestRun.Status`. A run can be `Succeeded` while
  its task is still `Review`; count the task.
- Do not count agent states. An agent in `WaitingForApproval` is not a task in review, and a task
  can be in review with no agent currently waiting. The board's `InReview` stat
  (`snapshot.Tasks.Count(t => t.Status == WorkItemStatus.Review)`) and this desk must always be equal.
- The snapshot is project-scoped (the selected project). Do not count other projects, archived
  work, `Running`, `Blocked` or `Done` tasks.
- Read the count in the same render from the same `DashboardSnapshot` instance that feeds the board,
  floor and sidebar. No second dashboard read, no demo fallback and no client-side cache that can
  drift.
- Empty means "the snapshot has no `Review` task", not "the database is unreachable". A failed read
  is the paused/offline state, not zero.

### 3.4 Copy

`N` is the exact persisted count. The noun phrase is invariant: `1 in review`, `2 in review`,
never `1 reviews`. `HH:mm:ss` is the last-good snapshot time, formatted like the toolbar's read time.

| Condition | Exact copy | Notes |
|---|---|---|
| live, `N >= 1` | `1 in review` / `{N} in review` | no "+", no "today", no trend |
| live, `N = 0` | `No tasks in review.` | an honest empty state, never the string `0 in review` |
| paused (last refresh failed) | `Paused — {N} in review from the last good snapshot at {HH:mm:ss}.` / `Paused — no tasks in review from the last good snapshot at {HH:mm:ss}.` | the count is from the last good snapshot and is marked stale; the desk never claims live |
| circuit offline | `Desk offline — last read {N} in review at {HH:mm:ss}.` / `Desk offline — last read had no tasks in review at {HH:mm:ss}.` | no polling, no fake live dots |
| before the first successful read | `Review gate — no read yet.` | no `0`, no spinner that implies a count |

The canvas plaque may truncate; the DOM row, tooltip and accessible name carry the full string. The
same copy is used in the approval desk's DOM row (section 7), so a screen reader never gets a
different number from the painting.

### 3.5 Click behaviour — the smallest honest action

The approval desk has exactly one canvas action: **select the approval desk**. It never decides
anything.

- A primary click or `Enter`/`Space` on the approval desk (canvas or DOM row) sets the shared
  selection to the approval target and shows the selection strip with the approval label and the
  exact copy from section 3.4. It does not select an agent, does not open the live desk and does not
  change the board's selected task.
- The selection strip offers one navigation action: `Open board review`. It switches to the board's
  Active tab, where `Review` and `Blocked` already sort first. It does **not** auto-select a task: with zero
  review tasks there is nothing to open, with two or more any choice would be invented. If the board
  later exposes an explicit review filter, the action uses that filter instead of the Active tab.
- If exactly one review task exists and the board already supports direct task selection, selecting
  it is allowed as a later enhancement; the default is still to open the board without guessing.
- The approved/rejected/merge controls stay on the board's run-detail `ReviewPanel` and
  `/runs/{id}`. The approval desk does not render them, does not call the review API, does not write
  a task or `Approval` row, does not merge and does not prune.
- The approval desk is not an `OfficeDesk`: it is excluded from `OfficeFloor.BuildDesks`, from
  `desks.length === Snapshot.Agents.length`, from agent counts, from `DeskIndex`, from state/pose/idle
  planning and from the live-desk eligibility rule. Its DOM row is
  `data-testid="office-approval-desk"` with `data-kind="approval"`, never
  `data-testid="office-desk"`. The agent desk invariant tests keep passing unchanged.
- The canvas click handler must route the `approval` id to the approval selection path, not call
  `SelectAgentAsync("approval")` (which would reject a non-GUID) and not fall through to a desk
  behind it.

The click never invents a count, never changes the number, never increments a "reviewed" tally and
never exposes reviewer findings on the floor. The count is exactly what the snapshot says.

## 4. Status rings

Every agent desk has at most one state ring around the character; the selected target gets the
selection treatment on top. The ring is a glance aid, not the state itself: the chip label, the pose
and the DOM state word remain the authoritative, non-colour signals.

### 4.1 Geometry

| Ring | Local rect | Stroke | Notes |
|---|---|---|---|
| state ring | `(x + 114, y - 58, 72, 104)` | 2 px, rounded radius 6 | around the character; never covers the plaque, role line or chip |
| selection desk ring | `(x - 8, y - 64, 316, 178)` | 3 px lime | outside the cell; same rect as the current selection ring |
| selection character ring | `(x + 114, y - 58, 72, 104)` | 2 px lime | a second, high-contrast outline inside the state ring |
| selection marker | `(x + 140, y - 76, 20, 4)` + `(x + 144, y - 72, 12, 4)` + `(x + 148, y - 68, 4, 4)` | lime fill | the current top marker; keeps the selected desk findable at Fit |

The state ring stays on the desk slot even when an `Idle` agent is away on a seeded idle action: the
desk keeps the plaque and chip, and the ring marks the empty chair rather than following the
character into the kitchen. The idle prop label is decorative and `aria-hidden`.

### 4.2 Complete table

Canvas colours come from the office palette in `web/src/office-pixel.ts`. The HTML chrome may use the
tighter Tailwind tones, but the semantic colour is the same. `Thinking` is **violet** on the floor
(`#a78bfa`, as the canvas already draws it); the chrome's pink `#f472b6` is the review/thinking
chrome token and must be reconciled to the floor token before the rings ship.

| State | Canvas colour | Ring shape and width | Pulse / motion | Chip label (canvas uppercase) | Non-colour glyph | Pose |
|---|---|---|---|---|---|---|
| `Offline` | `#64748b` | dashed rounded rect, 2 px, dash 4/4, 55% alpha | none | `OFFLINE` | `-` | slumped, grey, `Zzz` bob |
| `Idle` | `#94a3b8` | solid rounded rect, 2 px, 40% alpha | none | `IDLE` | `z` | seated or the seeded idle action |
| `Thinking` | `#a78bfa` | solid rounded rect, 2 px, 85% alpha, plus three 2 px dots above the head | dots stagger; ring steady | `THINKING` | `?` | hand near chin |
| `Working` | `#b8f36b` | solid rounded rect, 2 px, 90% alpha | none; the typing hands carry the motion | `WORKING` | `>` | both hands on keys |
| `WaitingForApproval` | `#fbbf24` | solid rounded rect, 2 px, plus a 1 px inner offset line | alpha 0.55 ↔ 0.95, 2 s; no walking | `NEEDS YOU` | `!` | one hand raised |
| `Error` | `#f87171` | double line: 1 px outer at 50% + 2 px inner | one 300 ms flash on entry, then steady | `ERROR` | `x` | head down / hand on desk |
| `Done` | `#34d399` | solid rounded rect, 2 px | one 400 ms check draw on entry, then steady | `DONE` | `+` | check pose, then calm |
| **Selection** (overlay) | `#b8f36b` | desk ring 3 px + character ring 2 px + marker | alpha 0.45 ↔ 0.95, 1.257 s (the current `sin(seconds * 5)` loop); reduced motion is solid 0.9 | not a chip; the strip says `Selected` | `*` in the strip | the persisted pose |

Rules:

- Every chip prints its label. The glyph is an additional cue, not a replacement. A greyscale
  screenshot must still distinguish every state by label, glyph, pose and ring shape.
- `Offline` and `Idle` use a low-alpha fill; their dark ink label stays at full opacity. `Working`,
  `WaitingForApproval`, `Error` and `Done` use the accent at 92%; the label stays dark ink. Never
  use the state colour as the text colour on a light plaque.
- The ring does not change the character scale, the plaque size or the hit target.
- `WaitingForApproval` never walks; `Thinking` never prints invented thought text; `Error` never
  prints invented stderr; `Done` never loops confetti.
- Unknown or unparseable states fall back to the `Offline` ring and the accessible word
  `Unknown state`; never guess `Working`.
- The selection ring is drawn after the state ring, so lime is the topmost outline; the state ring
  remains visible inside it. The chip still reports the state, so selection is not mistaken for
  `Working`.
- Reduced motion: all pulses freeze at their resting alpha, the `Error` flash becomes a static double
  line, the `Done` check is drawn immediately, and the idle arm of section 5.6/`OFFICE_V2_SPEC.md`
  becomes a still prop at the desk. The selection outline is solid lime.

## 5. Hit targets and click resolution

### 5.1 Target rectangles

All coordinates are world/design px relative to the slot origin `(x, y)` and are transformed by the
camera before the hit test. The `D1` and `D5` columns are worked examples; substitute each origin
from section 1.2.

| Target | Rect (local) | `D1` at `(52.5, 430)` | `D5` at `(52.5, 540)` | Owner / id | Layer |
|---|---|---|---|---|---|
| `desk` cell | `(x - 8, y, 316, 110)` | `(44.5, 430, 316, 110)` | `(44.5, 540, 316, 110)` | agent id | 4 (lowest) |
| `plaque` | `(x + 8, y + 64, 188, 36)` | `(60.5, 494, 188, 36)` | `(60.5, 604, 188, 36)` | agent id | 2 |
| `chip` | `(x + 204, y + 68, 88, 28)` | `(256.5, 498, 88, 28)` | `(256.5, 608, 88, 28)` | agent id | 2 (same as plaque) |
| `character` | `(x + 114, y - 58, 72, 104)` | `(166.5, 372, 72, 104)` | `(166.5, 482, 72, 104)` | agent id | 3 |
| `bubble` (selected only) | width 270 normal / 330 selected; height 68 / 96; `x = clamp(x + 150 - width / 2, 16, 1424 - width)`; `y = row 0 ? y - 156 (selected) / y - 128 : y + 116`; hit includes a 12 px tail | e.g. selected `(37.5, 274, 330, 96)`, hit `(37.5, 274, 330, 108)` | e.g. selected `(37.5, 656, 330, 96)`, hit `(37.5, 644, 330, 108)` | selected agent id | 1 (highest) |
| `approval` desk | absolute `(1072, 672, 316, 124)` | — | — | `approval` | 5 (separate; no overlap) |
| `meeting` room and furniture | **none** | — | — | — | no target |
| unused seats 6 and 7 | **none** | — | — | — | no target |

The desk cell starts at the row top, not at `y - 64` as the current single rect does. That is what
keeps a lower-row target from overlapping the upper row's desk target. The character extends above
its cell and intentionally overlaps the upper band; the plaque layer wins (section 1.3).

The bubble is selected-only and is not implemented in the current canvas; when it is added it
carries the persisted `CurrentTask` title (or the selected state's copy from `OFFICE_V2_SPEC.md`
section 6), never invented text. It is clamped to the canvas and suppressed if it would cover the
approval desk. For the six-agent floor, the only second-row agents are at `D5` and `D6`; their
bubbles end at x `367.5` and `712.5`, clear of `approval` at `1072`. If a later roster puts a
second-row desk at column 3, its bubble is suppressed for that selection instead of hiding the
approval desk.

### 5.2 Resolution rule

Hit testing is explicit, not "last registered wins":

1. Transform the pointer into world coordinates with the current camera. Reject points outside
   `0 .. 1440` / `0 .. 810`; the fitted scene never selects outside the canvas. Rects are half-open
   (`x <= px < x + width`, `y <= py < y + height`), so a point on a shared row boundary belongs to
   exactly one target.
2. Test the selected desk's `bubble` first, if one is drawn.
3. Test `plaque` and `chip`.
4. Test `character`.
5. Test the `desk` cell.
6. Test the `approval` desk. Its rect and the desk rects never overlap; the test in section 8
   enforces that.
7. `meeting` and the unused seats have no target. If nothing matches, the gesture is a camera
   pan/drag; the selection does not change.

Within a layer, rects for different owners must not overlap. The upper-row plaque and the lower-row
character do overlap in the shared band; the plaque layer resolves it deterministically, so a click
on `D1`'s name never selects `D5`. A click on the approval counter never selects a desk behind it.

The current implementation registers one rect per desk (`x - 8, y - 64, 316, 182`) in seat order and
tests it in reverse order. That makes a lower-row character or desk steal the upper-row plaque's
clicks in the overlap. This document supersedes that behaviour; the target split and the layer order
are the contract, and the current single rect is a known gap until the named test lands.

### 5.3 Cursor and feedback

- Over any target: `pointer`; over the canvas background: `grab`; while dragging: `grabbing`.
- Clicking a desk selects the agent, exactly as the board does. A `Working` agent still uses the
  existing live-desk entry rule; the approval desk is never a live-desk entry.
- Clicking the approval desk selects the approval target and never calls the agent selection path.
- The selection strip reports the target and the persisted task/count; it never shows a fake action.

## 6. Responsive, reduced motion and accessibility

### 6.1 Responsive

- Reference pages: **1440 x 900** and **1024 x 768**. The 16:9 scene is fitted with 24 px padding,
  height-constrained and pillarboxed on wide pages, letterboxed on tall/narrow pages. No crop hides
  a desk, plaque, the meeting sign or the approval desk.
- At `xl` and above (1280 px) the office sidebar is a 360 px column (380 px at `2xl`). Below `xl` the
  sidebar stacks under the canvas (canvas 70 vh, sidebar 50 vh); it is not hidden. The toolbar
  scrolls horizontally rather than dropping controls.
- Stage examples with the fit formula: a 1440 x 810 stage gives about 0.94; a 1024 x 538 stacked
  canvas gives about 0.60; a 1440 x 760 stage gives about 0.88. At 0.60, the desk cell hit target is
  about 190 x 66 CSS px (above the 44 px touch minimum) and the plaque text is small; the floor is a
  spatial overview and the DOM roster/sidebar carry the readable text. Do not shrink the plaque
  below the point where it can be read at Fit; if a viewport cannot fit the scene legibly, the
  sidebar and roster are the reading surface, not a cropped canvas.
- The approval desk stays in the fitted scene; its count line wraps/truncates on the canvas but the
  DOM row and tooltip keep the full copy.
- Touch: one-finger drag pans, pinch/wheel zooms, tap selects. DOM actions have at least 44 x 44 CSS
  px targets. No hover-only copy for the meeting room or the approval desk.

### 6.2 Reduced motion

With `prefers-reduced-motion: reduce`:

- all ring pulses freeze at their resting alpha; selection is a solid lime ring;
- the `Error` flash is a static double line; the `Done` check is already drawn;
- typing hands, monitor blink, coffee steam, idle walking, newspaper page turns and the table-tennis
  rally become still props at the desk;
- the approval lamp is steady (lit/off by count only);
- the scene still shows every state chip, plaque, count and the meeting copy. A still frame is
  complete and unambiguous.
- The DOM mirror and `aria-live` announcements keep working; reduced motion is never a reason to
  hide text or a control.

### 6.3 DOM mirror and accessibility

The canvas is visual only. The DOM mirror is the accessibility source of truth for the roster; it
is not a second visual floor.

- `ul[data-testid="office-floor-roster"]` is `sr-only` and contains exactly one
  `li[data-testid="office-desk"]` per persisted agent, in seat order, with:
  `data-desk-index`, `data-seat`, `data-row`, `data-column`, `data-agent-id`, `data-state`,
  `data-at-desk`, `data-pose`; the full name, full role, `Desk {DeskIndex + 1}`, the state label and
  the persisted current task (or `No current task`). Canvas truncation never reaches the mirror.
- Each row has a keyboard-selectable control (a button or a row-level button) that selects the same
  agent as a canvas click. `Enter`/`Space` select. `Tab` order is roster, approval desk, toolbar.
  Focus is visible; do not rely on a pointer.
- The approval row is `li[data-testid="office-approval-desk"]` with `data-kind="approval"`,
  the exact copy from section 3.4, and a real `Open board review` link/button. It has no agent id,
  no desk index, no state and no live-desk action. It is excluded from every agent count.
- The meeting description is exactly the sentence in section 2.2, in an `sr-only` paragraph
  (`data-testid="office-meeting-decoration"`). It is not a button, link or hotspot.
- State changes and count changes are announced politely (`aria-live="polite"`), for example
  `Aria is now Working.` and `Review gate: 2 in review.` Idle ambience, ring pulses and the approval
  lamp are not announced.
- The canvas host is visual; the interactive wrapper has an accessible name such as
  `Office floor. Use arrow keys to pan, plus and minus to zoom, 0 to fit.` Do not put meaningful
  text only inside the canvas.
- Text on plaques, chips, bubbles and the approval counter meets 4.5:1 against its own fill; focus
  indicators meet 3:1. State is never conveyed by colour alone: the chip label, glyph, pose and the
  DOM state word are always present.
- The DOM selection strip mirrors the canvas selection for both an agent and the approval desk; it
  says `Selected` and never claims a task, run or decision that is not persisted.

## 7. Growth and large rosters

- The desk grid grows by `DeskIndex`; seats are row-major four columns. A gap or duplicate index is
  ordered by `(DeskIndex, Name, Id)`, packed without filler and warned in the sidebar; the renderer
  never renumbers.
- The world height grows with the desk field: `worldHeight = max(810, lastDeskBottom + 170)`. The
  approval desk is anchored to the bottom of the desk field with the formula in section 3.1, so a
  third or fourth row pushes it down rather than drawing over it.
- The camera Fit includes every desk and the approval desk. Very large rosters make the fitted scene
  small; the DOM roster and the close-up remain the full, readable list. Do not hide agents, add a
  paged floor or reintroduce a fixed interactive cap.
- The meeting room never moves into the desk field and never receives a desk, bubble or count.

## 8. Tests the implementation must add

None of these exist yet except where explicitly noted. Add them with the implementation; a docs
change is not a substitute for the test. When they land, add their rows to the office section of
`docs/TESTING.md`, as the repository's testing policy requires.

### 8.1 .NET layout and contract

| Test | File | What it pins |
|---|---|---|
| `SixSeededDesks_MatchTheDocumentedSlotRectangles` | `tests/AgentAtrium.Tests/Web/OfficeLayoutContractTests.cs` | six agents with `DeskIndex` 0..5 produce the six origins in section 1.2: `52.5/397.5/742.5/1087.5` at `430`, `52.5/397.5` at `540`; cell 300 x 108; gap 45; row step 110; four columns. |
| `DeskField_IsCentredAndTheRoomFieldIsClear` | same | `x0 = 52.5`, right edge `1387.5`; the desk rects do not intersect the meeting room, the approval desk or each other. |
| `SeventhAndEighthAgents_FillTheTwoUnusedSeats` | same | 6 agents -> seats 0..5 only; 7 -> seat 6 at `(742.5, 540)`; 8 -> seat 7 at `(1087.5, 540)`; no slot before the agent exists; no `OPEN DESK`. |
| `MeetingRoom_HasTheExactCopyAndNoHitTarget` | same | the literal `MEETING · DECORATION`, the exact accessible sentence and legend; hit testing the room returns `null`; no meeting count/list/route. |
| `ApprovalDesk_IsNotPartOfTheAgentDeskInvariant` | `tests/AgentAtrium.Tests/Web/ApprovalDeskRenderingTests.cs` | `OfficeFloor.BuildDesks` count equals `Snapshot.Agents` count for 0/1/6/8 agents; the approval row exists once and is not `data-testid="office-desk"`; it has no `DeskIndex`/state/pose/idle. |
| `ReviewCount_EqualsTasksInReviewOnly` | same | a snapshot with tasks in `Review`, `Running`, `Done`, `Blocked` and `Ready` counts only `Review`; an agent in `WaitingForApproval` with zero review tasks shows `No tasks in review.`; two review tasks show `2 in review` and equal the board's `InReview` stat. |
| `ApprovalDesk_EmptyAndPausedCopy_AreExact` | same | the exact strings in section 3.4 for `N=0`, `N=1`, `N=3`, paused with a last-good time, offline and no read. No `0 in review` anywhere. |
| `ApprovalDesk_Click_SelectsAndNeverDecides` | same | a click/Enter selects the approval target; no `SelectAgentAsync` call, no `IReviewService` decision, no task status change, no `Approval` write; `Open board review` switches to the board Active tab without selecting a task. |
| `ApprovalDesk_PausedSnapshot_KeepsTheLastGoodCount` | same | a failed refresh keeps the last-good count, marks it paused and never claims live. |

### 8.2 Rings, canvas payload and rendering

| Test | File | What it pins |
|---|---|---|
| `EveryAgentState_HasTheRingAndChipContract` | `tests/AgentAtrium.Tests/Web/OfficeRingContractTests.cs` | a theory over all seven `AgentState` values: colour, ring shape/width, pulse and non-empty label + glyph from section 4.2. |
| `Selection_IsLimeAndPulsesUnlessReducedMotion` | same | the selection descriptor is lime, the desk/character rings and marker exist, the pulse period/alpha match, and `prefers-reduced-motion` returns solid strokes. |
| `StateIsNeverColourOnly` | same | every state descriptor has a label and a glyph; the chip text differs for all seven; the DOM state label is present. |
| `UnknownState_FallsBackToOfflineNeverWorking` | same | an unparseable state renders the offline ring and `Unknown state`. |
| `PixelOfficeView_PayloadCarriesTheApprovalTargetAndNoAgentDeskForIt` | `tests/AgentAtrium.Tests/Web/PixelOfficeViewRenderingTests.cs` | the payload has the approval target/copy from the same snapshot; the approval row is not in the agent desk payload; the meeting descriptor is decoration-only. |
| `PixelOfficeView_RosterCarriesFullTextAndKeyboardSelection` | same | each roster row has the full name, role, desk, state and task; Enter/Space selects the same id; the approval row and meeting description are present; no duplicate visual floor. |
| `ApprovalDesk_AndMeeting_AreNotInTheCanvasHitPayload` (or the JS equivalent) | same / `web/test/office-layout.test.mjs` | the approval id is `approval`, the meeting id is absent, and the canvas click handler routes the approval to the approval path. |

### 8.3 Browser geometry (`web/test`)

Add `web/test/office-layout.test.mjs` (or extend `office-geometry.test.mjs`; the current file is the
v1 1600 x 900 geometry and must be replaced or clearly separated, not silently kept as the 1440
contract):

| Test | Pins |
|---|---|
| `sixDeskSlotsMatchTheContract` | exported slot rects exactly match section 1.2, using `x0 = 52.5` and row step 110. |
| `hitTargetsResolvePlaqueBeforeCharacterBeforeDesk` | a click at `(200, 512)` — inside `D1`'s plaque, `D5`'s character and `D1`'s desk — returns `D1`; a click at `(200, 485)` inside `D5`'s character above the plaque band returns `D5`; a click at `(320, 520)` on `D1`'s desk surface, outside `D5`'s character, returns `D1`. |
| `deskAndApprovalHitTargetsDoNotOverlap` | for six agents, every desk rect and the approval rect are disjoint; the approval rect is inside the canvas. |
| `theMeetingRoomHasNoHitTarget` | a point in `x 1040..1440, y 128..420` returns `null`; the room is never a target. |
| `emptySeatsHaveNoHitTarget` | points at `(742.5, 540)` and `(1087.5, 540)` return `null` for six agents. |
| `selectedBubbleDoesNotCoverTheApprovalDesk` | the selected `D5`/`D6` bubbles are clear of the approval rect; a simulated second-row column-3 bubble is suppressed, not drawn over the approval desk. |
| `reducedMotionReturnsSolidRings` | every state and the selection return no pulse and a solid stroke under reduced motion. |

### 8.4 Documentation and live-state regression

| Test | File | What it pins |
|---|---|---|
| `OfficeLayoutDoc_IsLinkedFromOfficeAndSpec` | `tests/AgentAtrium.Tests/Web/UiPolishContractTests.cs` (or a docs contract test) | `docs/OFFICE.md` and the Office section of `docs/SPEC.md` link `OFFICE_LAYOUT.md`; the doc contains `1440 x 810`, the six origins, `No tasks in review.`, the exact meeting sentence and the tests above. |
| `PausedBoard_NeverReportsALiveReviewCount` | `tests/AgentAtrium.Tests/Web/HomeLiveRenderingTests.cs` | a failed refresh keeps the last-good approval count with the exact paused copy and no live badge. |
| `OfficeV2DeskAcceptanceTests` (existing) | `tests/AgentAtrium.Tests/Web/OfficeV2AcceptanceTests.cs` | still green: `desks.Count === agents.Count` at 0/1/6/8/12/24 and no `OPEN DESK`; the approval desk must not change these assertions. |

## 9. Current gaps and follow-ups

These are known drifts between the documents/code; this document names them so a later task can fix
them without guessing.

1. **Canvas size in older docs.** `OFFICE_V2_SPEC.md` section 2.2 says 1280 x 720;
   `UI_POLISH.md` says 1600 x 900; the code is 1440 x 810. For the floor, 1440 x 810 wins. Update the
   older docs when their sections are next touched; `UiPolishContractTests` currently asserts
   `1600x900` in `UI_POLISH.md`, so changing that line needs the test updated in the same change.
2. **"3 x 2 pod".** `OFFICE_V2_SPEC.md` section 4.3's 196 x 80 cell, 24 gap, 128 row gap and 64 pod
   gap are not the implemented layout. The four-column grid in section 1 wins; the one-desk-per-agent
   invariant in section 4.1 is the higher rule.
3. **Approval desk and per-state rings are implemented.** `OfficeFloor.BuildApprovalDesk`,
   `OfficeDisplay` and `web/src/office-geometry.ts`/`office-pixel.ts` carry the contract; pinned by
   `ApprovalDeskRenderingTests`, `OfficeRingContractTests` and `web/test/office-geometry.test.mjs`
   (see `docs/TESTING.md`). The approval desk's y is derived from the desk field (section 3.1), so a
   third row pushes it down instead of drawing over it.
4. **Hit-test overlap is fixed.** The layered targets in section 5 replace the single desk rect;
   the 12-agent geometry test proves every plaque and desk cell still resolves to its agent with no
   approval overlap at 1024 and 1440.
5. **Meeting copy.** The canvas has `MEETING · DECORATION`; the exact accessible sentence and the
   `Rooms are decoration. Coordination happens in tasks and review.` legend are still required by
   `MEETING.md`. The compact literal is allowed at Fit; the full copy belongs in the DOM.
6. **Thinking colour.** The canvas uses violet `#a78bfa`; the chrome uses pink `#f472b6`. The floor
   contract is violet; reconcile the chrome token rather than making the ring pink.
7. **Bubble.** No task bubble is drawn today; the selection strip carries the persisted task. If the
   bubble returns, the rect and suppression rule in section 5 apply. Never invent a task title.
8. **Row-step collision.** The 110 px step deliberately packs two rows into the desk field. Plaques
   must be drawn last and the layered hit rule must hold; a future redesign that increases the step
   needs a new layout contract.

## 10. Acceptance checklist for this document

- [ ] The six slot rectangles and the room field are exactly the table in section 1.
- [ ] The meeting room placement and all three exact copy strings are present; the room has no target.
- [ ] The approval desk has a position, label, art direction, persisted source, count/empty/paused/
      offline/unknown copy and a click that selects or opens the board review path only.
- [ ] The approval desk is outside `OfficeFloor.BuildDesks`, the agent count, the desk count, the
      state/pose/idle model and the live-desk rule.
- [ ] The ring table covers Offline, Idle, Thinking, Working, WaitingForApproval, Error and Done, plus
      selection, with colour, shape, width, pulse and a non-colour chip label.
- [ ] The hit-target table covers desk, plaque, chip, bubble, approval and the meeting room, with the
      layer resolution rule.
- [ ] Responsive, reduced-motion and DOM-mirror/accessibility rules are stated.
- [ ] The tests in section 8 are named with files and assertions.
- [ ] `docs/OFFICE.md` and the Office section of `docs/SPEC.md` link this document.
- [ ] No production code changes; `dotnet build AgentAtrium.slnx` stays green.
