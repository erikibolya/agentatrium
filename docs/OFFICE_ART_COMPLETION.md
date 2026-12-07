# Office art completion — decision contract

Status: **decided**. Decision date: 2026-12-07. This is the contract for the remaining art pass of
the Office v2 remake. It settles the character question, inventories the environment, publishes the
pose map and the animation storyboard, and defines how the result is accepted.

It is a documentation decision. It does not change the room layout, the persisted state model, the
task/review loop, the meeting decision or the 3D roadmap, and it adds no agent state, meeting, task,
run, route, schema field or client-invented activity.

Relationship to the other documents:

- `docs/OFFICE_V2_SPEC.md` remains the product/architecture direction. This document resolves the
  art-completion points in its sections 2.2, 2.4, 2.5, 2.7, 3.5 and 6. Its §6 pose table is the
  old pose contract; the rows listed below are replaced by section 3 of this document.
- `docs/OFFICE.md` remains the behaviour and component contract; its scene list is extended by
  section 2 of this document (doors, copier, server rack, desk props, six strips).
- `docs/OFFICE_ASSETS.md` remains the provenance, modification and hash registry.
- `docs/ASSET_LICENCES.md` remains the licence registry. This pass adds no licence row: every new
  file is composed from the already-recorded purchased Coppercrumb pack or is original
  AgentAtrium art.
- `docs/MEETING.md` remains binding: the meeting room is decoration and never receives an agent,
  bubble, count or state.

Companion decision: `docs/MEETING.md`.

### 0.1 Superseded pose text — the one pose contract

Two documents still describe the old poses. So the implementer has a single pose source, the lines
below are superseded by section 3. **This documentation pass changes only this file; the
implementation pass updates the two source documents in the same change as the code.** Until then
`docs/OFFICE.md` and `docs/OFFICE_V2_SPEC.md` still read the old text below. No other sentence in
those files changes, and nothing else in them is re-opened.

| File | Current text (verbatim fragment) | Replaced by |
|---|---|---|
| `docs/OFFICE.md`, "Scene and behaviour" | "WaitingForApproval and Error raise a hand" | Section 3.2: `WaitingForApproval` keeps the raised hand (column 4); `Error` uses both hands on the head (column 16). |
| `docs/OFFICE_V2_SPEC.md` §6, `Offline` row | "Slow `Zzz` bob." | Section 3.2: `Zzz` is drawn in the frame; the pose is static, no bob. |
| `docs/OFFICE_V2_SPEC.md` §6, `Idle` row | "Coffee steam / action loop; 4–8 fps." | Sections 3.2 and 3.4: the seated idle is static; only the six activities travel; a machine animates only while the character is visibly at it. |
| `docs/OFFICE_V2_SPEC.md` §6, `Working` row | "Typing hands, cursor blink on the monitor." | Sections 3.2 and 4.2: two typing frames at 4 fps plus the pack monitor strip; no invented cursor text. |
| `docs/OFFICE_V2_SPEC.md` §6, `Error` row | "Seated, head down or hand on the desk, red accent." | Section 3.2: both hands on the head, red eyes and a red `!` (column 16). |
| `docs/OFFICE_V2_SPEC.md` §6, `Done` row | "Seated or a brief stand-and-stretch, green accent." | Section 3.2: both arms up with the green check (column 5). |

`OFFICE_V2_SPEC.md` §6 rows for `Thinking` and `WaitingForApproval` already agree with section 3
and are not edited. §5.3 lists eight catalogue actions; the committed plan
(`web/src/office-idle.ts`, `IdleActivityId`) has six, and section 3.4 covers exactly those six.
This contract adds no seventh activity and deletes none.

## 1. Decision: keep the AgentAtrium chibi characters

**AgentAtrium keeps its own 32 × 48 chibi character sheet. The Coppercrumb pack characters
(40 premade characters × 10 animations) are not used for the office floor.**

Reasons, in order of weight:

1. **The idle life needs poses the pack does not have.** The six persisted idle activities are
   coffee, newspaper in the lounge, the fridge, table tennis, the water cooler and the window.
   The chibi sheet already has a column for every one of them. The pack kit's ten animations
   (`idle`, `walk`, `sit`, `carry`, `run`, `wave`, `cheer`, `phone`, `sleep`, `pickup`) contain no
   drinking, reading, fridge, racket, cup or window-gaze pose. Switching would turn every activity
   into a generic walk plus a floating prop, which is less honest than the current art and would
   weaken the only visible difference between "Idle at the desk" and "Idle on an activity".
2. **The sheet is one file that already matches the renderer.** It is 15 columns × 3 rows of
   32 × 48 cells, drawn at 2× (64 × 96) on a 300 px pod with the desk at 96 × 64 and the plaque
   below. Replacing it changes the character proportion, the desk proportion, the plaque
   clearance and every geometry assertion for no product gain.
3. **The two real pose gaps are fixable inside the sheet.** Offline and Error only share a frame
   today because the sheet has no column for them. This contract adds two columns
   (`offline`, `error`) rather than swapping the whole character system (section 3).
4. **Ownership and coherence.** The chibi sheet is original AgentAtrium MIT art, drawn with the
   same palette as the plaques, chips and state chrome. The pack characters are licensed and
   allowed, but their 16 px adult proportion and separate action sheets would read as a second
   art style inside one room.
5. **Cost.** The pack path means 40 character sheets (or an atlas plus a stable picker), a
   per-character action-sheet lookup, a new 24 × 32 seated action frame grid, a new desk/character
   proportion, and re-baselined geometry and visual tests. The chibi path means two new columns
   and six animation strips. The recommendation in the task brief is the chibi sheet; this
   contract adopts it.

The pack is **not** rejected on licence grounds. It stays the source for floors, rugs, windows,
furniture, machines and desk props, and it will source the new door and the two new machines. The
walls and the room shell stay AgentAtrium work (section 2.2). The costed reversal is in Appendix A
so a later decision does not have to rediscover it.

## 2. Environment inventory

Every element the room draws has exactly one source: an exact Coppercrumb sprite name (composed
into a committed runtime file) or **AgentAtrium original** (repository MIT art or canvas code).
Nothing is "unknown" or "to be decided".

### 2.1 Canvas, grid, scale and light

| Rule | Value |
|---|---|
| Design canvas | 1440 × 810 logical px, 16:9. The camera fits it into the stage; the stage is pillarboxed or letterboxed, never cropped. |
| Pixel grid | Sprite placements are whole pixels and chrome rectangles round to 2 px; floor and rug tiles are baked at 3× = 48 px. |
| Sprite scales | `1×` = native committed pixels, `2×` = each source pixel is a 2 × 2 block. No other scale on a sprite. |
| Filtering | Nearest neighbour on every texture, `antialias: false`, `roundPixels: true`, no mipmaps. Blur is a defect, not a style. |
| Light | One hard key light from the upper left. Shadows are short, hard and dithered to the lower right (the desk shadow strip is the model). No gradients, no soft drops, no photographic texture. |
| Palette | The environment keeps the pack's warm/muted palette (cream wall, honey oak, teal lounge, warm checker kitchen, terracotta recreation, sage meeting). Lime, amber, red, violet, green and slate stay reserved for live/state chrome; environment art never uses a state colour as a fill. |
| Text | Canvas text is the system monospace stack (no bundled font). Labels are uppercase and use `ink`/`inkSoft`. |

One exception is carried over from the committed layout and is not fixed here: `deskLayout()`
centres the desk field, so at four columns the pod origin is `x = 52.5` and desk children sit on
half pixels. At the 2.0 camera step that is still a whole screen pixel (`0.5 × 2 = 1`), which is why
the detail capture is sharp; at 1× or 3× a desk edge can land between device pixels. This pass adds
no new half-pixel placement and does not change the desk grid (section 7).

### 2.2 Walls

| Element | Source | Placement and scale | Animates |
|---|---|---|---|
| Wall band | **AgentAtrium original** — baked into `room-shell.png` | `y = 0…128` across the full width: cream `#f7eede`, a `#ead9be` cap strip at `y = 0…8`, an 8 × 4 plaster tick every 64 px at `y = 10`, a 4 px trim `#b9a483` line at `y = 112…116` and a 4 px base `#d0ba9a` line at `y = 124…128`. | No |
| Wall sign | **AgentAtrium original** canvas chrome | 196 × 54 at `(744, 26)`; project name centred in a green slate board with a lime top edge; the read state (`LIVE` / `PAUSED` / `NO READ`) with `SnapshotAt` time at `y = 90`. Text changes only when the snapshot changes. | No |
| Room labels | **AgentAtrium original** canvas text | `LOUNGE` at `(208, 140)`, `KITCHEN` at `(614, 140)`, `REC` at `(968, 140)`, `MEETING · DECORATION` at `(1262, 140)`; 9–10 px, `inkSoft`, uppercase. | No |
| Decoration legend | **AgentAtrium original** view chrome | The `Meeting room · decoration` line stays in the office chrome, not on the wall. | No |

The pack wall tiles (`wall_base_cream`, `wall_cap_cream`, `wall_paint_cream`, `wall_tile_white`,
`wall_wood_panel`, `wall_acoustic`, `wall_brick`) are **not** used. The committed shell already
reads as one quiet room; repainting it would re-hash the whole scene and is a repaint, not a
completion. `room-shell.png` stays byte-identical in this pass.

### 2.3 Floors

All baked into `room-shell.png` from the pack at 3× (48 px tiles) by
`web/tools/import-coppercrumb-assets.py`; none animates.

| Zone | Pack tile | Baked rect (design px) |
|---|---|---|
| Main floor | `floor_wood_oak_a` | `(0, 128)` → `(1440, 810)` |
| Lounge | `floor_carpet_teal_a` | `(32, 140)` → `(384, 430)` |
| Kitchen | `floor_tile_warm` | `(404, 140)` → `(824, 400)` |
| Recreation | `floor_terrazzo` | `(848, 140)` → `(1088, 400)` |
| Meeting | `floor_terrazzo` | `(1104, 140)` → `(1416, 430)` |
| Walkway | `floor_carpet_taupe_a` | `(0, 744)` → `(1440, 810)` with a trim edge at `y = 744` and a base line at `y = 806` |
| Thresholds | **AgentAtrium original** 6 px `#d0ba9a` lines | `x = 390`, `832`, `1092`, from `y = 140` to `y = 430` |

### 2.4 Rugs

Baked at 3× into `room-shell.png`; none animates.

| Room | Pack sprite | Baked placement |
|---|---|---|
| Lounge | `rug_persian` | 3× (384 × 240), cropped to 352 × 240 at `(32, 160)` |
| Recreation | `rug_stripe` | 3× (240 × 144) at `(848, 150)` |
| Meeting | `rug_warm_round` | 3× (240 × 144) at `(1140, 250)` |

No other rug (`rug_auto_*`) is used.

### 2.5 Windows

| Element | Source | Placement and scale | Animates |
|---|---|---|---|
| Window × 3 | `window_city` → `window.png` (48 × 32 at 1×, drawn 2×) | `(80, 20)`, `(520, 20)`, `(960, 20)`; 96 × 64 each; inside the wall band, clear of the sign and the clock. | No |

`window_wide`, `window_blinds`, `window_curtains`, `window_interior_blinds` and `window_night` are
not used.

### 2.6 Doors

| Element | Source | Placement and scale | Animates |
|---|---|---|---|
| Corridor door | `door_office` → `door.png` (32 × 48 at 1×, drawn 2×) | `(1176, 16)`; 64 × 96 in the top wall, between the third window (`960…1056`) and the clock (`1300…1356`). | No |

The floor is open plan: the room thresholds stay floor zoning lines, and no free-standing door is
placed on them. The pack `door_office` sprite is used once, in the only real wall. Doors are
decoration: no state, no hotspot, no click target, no pathfinding target. `doormat`, `sign_exit`
and `glass_door` are not used.

### 2.7 Furniture

Composed at 1× (pack pixels) and drawn at 2× unless stated; placement is the sprite's top-left.

| Element | Pack sprite → runtime file | Placement | Size drawn | Animates |
|---|---|---|---|---|
| Desk (one per agent) | `desk_wood` → `desk.png` | `(x + 102, y)` per desk; `x`/`y` from the existing pod grid | 96 × 64 | No |
| Desk chair | `chair_office_back` → `chair.png` | `(x + 134, y − 22)` | 32 × 64 | No |
| Sofa | `sofa_lounge` → `sofa.png` | `(180, 280)` | 128 × 64 | No |
| Bookshelf | `shelf_books` → `bookshelf.png` | `(40, 140)` | 64 × 96 | No |
| Ficus plant × 3 | `plant_ficus` → `plant.png` | `(350, 250)`, `(1080, 290)`, `(1370, 240)` | 64 × 96 | No |
| Coffee table | `table_coffee` → `coffee-table.png` | `(235, 356)` | 64 × 64 | No |
| Kitchen counter | `counter_break` → `counter.png` | `(492, 268)` | 96 × 64 | No |
| Fridge | `fridge_office` → `fridge.png` | `(760, 152)` | 64 × 96 | No |
| Vending machine | `vending_machine` → `vending-machine.png` | `(416, 150)` | 64 × 96 | No |
| Whiteboard | `whiteboard` → `whiteboard.png` | `(1140, 150)` | 128 × 64 | No |
| Meeting table | `table_meeting` → `meeting-table.png` | `(1160, 290)` | 192 × 96 | No |
| Table-tennis table | `ping_pong` → `table-tennis.png` | `(880, 250)` | 128 × 96 | No |

The meeting room keeps its current furniture (whiteboard, long table, plant). Meeting chairs are
**not added** in this pass: the room stays as committed and remains decoration. The table-tennis
table is used by idle life only and never represents a task.

### 2.8 Machines

The still sprite and its animation strip share the same frame size, so a strip replaces the still
at the same top-left with no jump. An untriggered machine and a reduced-motion machine draw the
still sprite. Frame 0 is pixel-identical (decoded RGBA) to the still for `monitor_typing`,
`monitor_dual_work` and `server_rack_blink`; `coffee_machine_brew`, `water_cooler_bubbles` and
`copier_print` differ from their still in 5, 12 and 11 pixels, which are the first steam, bubble,
paper and slot-indicator pixels (section 4.2). Starting or stopping those three adds only that local
motion, never a size or placement change.

| Element | Pack sprite → runtime file | Placement | Size drawn | Animates |
|---|---|---|---|---|
| Coffee machine | `coffee_machine` → `coffee-machine.png` | `(690, 216)` | 32 × 64 | Yes — `coffee-brew` |
| Water cooler | `water_cooler` → `water-cooler.png` | `(456, 258)` | 32 × 96 | Yes — `water-bubbles` |
| Copier | `copier` → `copier.png` | `(484, 144)` | 64 × 96 | Yes — `copier-print` |
| Server rack | `server_rack` → `server-rack.png` | `(1000, 152)` | 64 × 96 | Yes — `server-blink` |

All four stand inside a room zone, never on a desk aisle, threshold or plaque. Both new machines go
on a room's back-wall run, where no idle activity can reach them (section 3.4 for the envelope,
section 2.12 for the checks):

- the copier stands on the kitchen back wall immediately right of the vending machine and behind
  the counter, at `x = 484…548`, `y = 144…240`;
- the server rack stands on the recreation back wall, right of the table-tennis table and left of
  the plant, at `x = 1000…1064`, `y = 152…248`.

`microwave`, `kettle`, `lockers`, `safe_box`, `server_rack_open` and `printer_desk` are not used.

### 2.9 Desk props

One kit per desk, placed relative to the desk origin `(x, y)`. The desk is 96 × 64 at 2×, so the
kit is deliberately small: the monitor occupies the back band (`y + 2…34`) and the rest sits in
the front band (`y + 34…66`), where the plaque card (`y + 64…100`) covers the bottom few pixels of
the keyboard and mug. Draw order per desk: pod shadow strip → chair at `(x + 134, y − 22)` →
character → desk → monitor → keyboard → mouse pad → papers → mug → plaque → chip → selection ring.

| Prop | Pack sprite → runtime file | Placement | Scale | Size | Animates |
|---|---|---|---|---|---|
| Monitor (single) | `monitor` → `monitor.png` | `(x + 118, y + 2)` | 2× | 64 × 32 | Yes — `monitor-typing` |
| Monitor (dual) | `monitor_dual` → `monitor-dual.png` | `(x + 102, y + 2)` | 2× | 96 × 32 | Yes — `monitor-dual-work` |
| Keyboard | `keyboard` → `keyboard.png` | `(x + 136, y + 36)` | 2× | 32 × 32 | No |
| Mouse pad | `mouse_pad` → `mouse-pad.png` | `(x + 170, y + 44)` | 1× | 16 × 16 | No |
| Papers | `desk_papers` → `papers.png` | `(x + 102, y + 34)` | 1× | 32 × 16 | No |
| Mug | `mug_desk` → `mug.png` | `(x + 102, y + 50)` | 1× | 16 × 16 | No |

All six placements are disjoint or touching; none is under a monitor or another prop. The mouse
pad, papers and mug are the only 1× sprites in the scene: at 2× they would each be as wide as the
keyboard and would crowd the 96 × 64 desk, so their finer pixel grid is a deliberate size decision,
not a scaling mistake. The 2× detail capture (section 6.2) is where that reads as "small prop"
rather than as a density clash; if it does not, delete the mouse pad first — never enlarge the mug
or papers past 1×, because then they collide with the keyboard and the plaque.

- The monitor variant is seeded from the stable agent id and never changes between renders:
  `dual = hash(agentId) % 2 == 0`, else single. This is the same class of decision as the
  skin/hair variant; it is not state.
- The monitor is the only state-carrying prop. A non-Working desk draws its still monitor plus a
  state tint (section 3.2). A Working desk draws the strip (section 4).
- The plaque is AgentAtrium, not the pack `nameplate`. `phone_desk`, `pen_cup`, `lamp_desk`,
  `plant_desk`, `notes_wall`, `poster_*`, `photos_wall`, `calendar_wall`, `corkboard`, `trash_bin`,
  `bins_recycle`, `coat_rack`, `pc_tower` and `router` are not used, to keep the desk readable at
  Fit. One monitor plus four small props per desk is the maximum; do not add a fifth without
  moving the plaque.

### 2.10 Clock

| Element | Source | Placement and scale | Animates |
|---|---|---|---|
| Wall clock | **AgentAtrium original** — `clock.png` 28 × 28, drawn 2× (56 × 56) | `(1300, 36)`; hands drawn procedurally from `SnapshotAt` with the centre at `(1328, 64)`; hour hand 10 px, minute hand 16 px, 4 px hub. | No. The hands move only when the snapshot time changes; the clock never ticks on its own and never uses `Date.now()`. |

The pack `clock_office` sprite is not used; the original clock carries the real read time.

### 2.11 Not used

The pack's characters, pets, seasonal set, lighting overlays, items/UI, emotes, RPG Maker layout,
demo maps, previews, atlas, `shadow/*` overlays, `floor_server`, `rug_auto_*`, the wall tiles and
the remaining sprites are not part of the scene. They stay outside the repository; only the
composed runtime files are committed.

### 2.12 Placement rules

The completion does not redesign the room and moves nothing that already exists. It adds elements
into floor space that is already empty:

- the single door fills a gap in the top wall between the third window and the clock;
- the copier (`484, 144`) stands on the kitchen back wall right of the vending machine, clear of
  every idle activity footprint (section 3.4);
- the server rack (`1000, 152`) stands on the recreation back wall right of the table-tennis table
  and left of the plant, above every table-tennis footprint (which starts at `y = 324`);
- the desk monitor and four small props sit within the existing 96 × 64 desk's pod, with the
  documented 4 px keyboard and 2 px mug spill covered by the plaque.

The two new machines are placed from the idle envelope, not by eye. The character is a 64 × 96
sprite anchored at its feet and the activity tag is a 92 × 14 strip above its head; a coffee
character spans `x = 572…732` and its tag `x = 558…746`, so the earlier `(690, 300)` copier was
inside that envelope for most seeds. The chosen rects and their clearances:

| New element | Footprint | Nearest idle footprint (section 3.4) | Clearance |
|---|---|---|---|
| Copier | `484…548 × 144…240` | water-cooler tag `408…596 × 242…280`; water-cooler character `422…582 × 264…384` | 2 px above the tag, 24 px above the character |
| Server rack | `1000…1064 × 152…248` | table-tennis right tag `1002…1094 × 302…316`; right player `1016…1080 × 324…420` | 54 px above the tag, 76 px above the player |
| Door | `1176…1240 × 16…112` | window 3 `960…1056 × 20…84`; clock `1300…1356 × 36…92` | 120 px from window 3 to the door, 60 px from the door to the clock |
| Desk props | inside the 300 px pod | neighbouring pod (45 px gap) | no pod is entered |

Invariants for the implementer:

1. Apart from the declared depth overlaps, no new still sprite overlaps another still sprite's
   footprint (touching edges are allowed). The declared depth overlaps are: the chair under the desk
   and behind the seated character; the desk over the seated character's lower body and over the
   chair's lower half; the monitor, keyboard, mouse pad, papers and mug over the desk top; an idle
   character (and its tag) in front of the machine or furniture it uses; and the plaque card over
   the bottom pixels of the keyboard and mug. The committed furniture overlaps in section 6.4 are
   carried over unchanged; this pass adds none. A new element may never sit inside an idle
   character's footprint; the committed idle/furniture overlaps are exactly the allowlist in section
   6.4 and this pass changes none of them. No tag may cover a plaque, a chip or another desk's row.
2. Every prop stays inside its own 300 px pod and never enters a neighbouring pod, a plaque's name,
   role or chip. Within the pod, the desk sprite's front edge is at `y + 64`; the keyboard's bottom
   4 px and the mug's bottom 2 px fall below it and are covered by the plaque card (chrome). That
   is the only prop/desk spill and it is deliberate.
3. No prop sits on a threshold line (`x = 390`, `832`, `1092`, `y = 140…430`), in the walkway band
   (`y ≥ 744`) or over the `MEETING · DECORATION` label.
4. Nothing is added to the meeting room except its existing furniture.
5. The room shell is not regenerated with a different wall, floor or rug composition.
6. Draw order is: shell → wall dressing → back-wall machines (vending, copier, fridge, coffee) →
   free-standing furniture (counter, water cooler, sofa, tables, rack, plants) → room labels →
   idle characters → desks. Nothing new is drawn over the copier or the rack.

Known constraints carried over unchanged (layout, not art): the desk grid is still 4 columns ×
300 + 45 gap at `y = 430` with a 110 px row step, and the third row can reach into the walkway
band. A non-idle second-row character can therefore reach into the row above, and the current
draw order lets it overlap that row's plaque. Fixing the row step or the walkway overlap is a
separate layout task: this contract must not change the grid, must not add a draw-order trick that
hides the condition, and must not hide it in evidence. The reference capture uses the committed
demo seed, whose second row is idle (section 6.1).

## 3. Pose map

### 3.1 Character sheet contract

The sheet stays AgentAtrium's own procedural chibi sheet. It grows from 15 to **17 columns** and
stays 3 rows:

- committed file `src/AgentAtrium.Web/wwwroot/office/characters.png`;
- cell 32 × 48; the committed sheet is 480 × 144 today and becomes **544 × 144**;
- rows are the three appearance variants (skin/hair/shirt) selected stably from the agent id;
- columns are appended, so no existing index changes:

| Index | Column | Index | Column |
|---|---|---|---|
| 0 | `idle` | 9 | `table-tennis` |
| 1 | `working-a` | 10 | `fridge` |
| 2 | `working-b` | 11 | `water-cooler` |
| 3 | `thinking` | 12 | `window-gaze` |
| 4 | `waiting` | 13 | `walk-a` |
| 5 | `done` | 14 | `walk-b` |
| 6 | `coffee` | **15** | **`offline`** (new) |
| 7 | `newspaper-a` | **16** | **`error`** (new) |
| 8 | `newspaper-b` | — | — |

The sheet is regenerated only through the characters-only path
(`python web/tools/generate-office-assets.py --characters-only`), which must write `characters.png`
and nothing else. The full legacy run still exists for v1 fallbacks and must never be pointed at
`wwwroot/office`.

**New pose `offline` (column 15).** Drawn over the shared base body: replace the top of the shirt
with a 14 × 3 slumped shoulder bar at `(9, 20)` in `#788492`; close the eyes by painting skin over
each 2 × 2 eye at `(12, 11)` and `(18, 11)` and a 2 × 1 dark line at `y = 12`; a 4 × 1 grey mouth
at `(14, 16)`; a three-glyph grey `Zzz` ascending to the upper right in `#94a3b8` (large Z at
`23,3` 5 × 1 with its diagonal at `26,4`, `25,5`, `24,6` and a 5 × 1 base at `23,7`; middle z at
`27,9` 4 × 1 with `29,10`, `28,11` and a 4 × 1 base at `27,12`; small z at `23,13` 3 × 1 with
`24,14` and a 3 × 1 base at `23,15`). Arms stay down. It must read as asleep, not as idle.

**New pose `error` (column 16).** Drawn over the shared base body: both arms raised to the head —
4 × 12 shirt at `(4, 12)` and `(24, 12)`, 4 × 4 skin at `(4, 8)` and `(24, 8)`; the eyes become a
red line (skin over each 2 × 2 eye at `(12, 11)` and `(18, 11)`, then a 2 × 1 `#c9735f` line at
`y = 11`); a red alert mark above the head — 2 × 4 at `(14, 0)` and 2 × 2 at `(14, 5)` in
`#c9735f`. It must read as frustration/alert, not as the `waiting` raised hand (which is one hand
at `x = 22…26`) and not as the `thinking` chin hand (which is at `x = 20…24`).

These two columns are the whole fix for the current gaps. No other column changes.

### 3.2 Seven persisted states

The pose is a pure function of the persisted `AgentState`. There is no client-set state, no
"looks busy" override and no animation that outlives its state. "Chip" is the desk apron chip; the
sidebar and the accessible roster always show the same persisted label.

| `AgentState` | Pose id | Sheet column | Visible pose | Loop | Monitor | Chip | Selected bubble |
|---|---|---|---|---|---|---|---|
| `Working` | `working-type` | 1 ↔ 2 at 4 fps | Both hands on the keys, two typing frames (the desk hides the forearms; the monitor strip is the visible work cue) | 2 frames, 4 fps | `monitor-typing` or `monitor-dual-work`, no tint | `Working`, lime `#b8f36b` | Persisted current-task title, if selected |
| `Thinking` | `thinking-chin` | 3 | Hand at the chin | Static pose; three violet dots step at 4 fps | Violet screen tint `#a78bfa` at 0.25, plus three abstract 1 px lines | `Thinking`, violet | Dots only, never invented thought text |
| `WaitingForApproval` | `waiting-hand` | 4 | One hand raised, palm out | Static pose; 4-step amber pulse on the chip's 5 × 5 marker at 4 fps (alpha 0.55/0.75/0.95/0.75) | Amber tint `#fbbf24` at 0.28 with a 3 px amber status bar | `Needs you`, amber | `Waiting for approval` plus the persisted task title |
| `Error` | `error-alert` | 16 | Both hands on the head, red eyes, red `!` | Static pose; one 0.5 s red monitor flash on entry, then still | Red tint `#f87171` at 0.32 with a 3 px red status bar; the entry flash brightens the bar, then it stays red and still | `Error`, red | `Error` plus the persisted `LatestRun.FailureReason` when present |
| `Done` | `done-check` | 5 | Both arms up with the green check | One 1.2 s green check draw on the monitor, then the still frame | Green tint `#34d399` at 0.25 with a 3 px green bar | `Done`, green | `Done` plus the persisted task title |
| `Idle` | `idle-seated` | 0 | Seated, calm | Static at the desk; the six idle activities take over when the plan sends the agent to a prop | Slate tint `#94a3b8` at 0.18, screen dim | `Idle`, slate chip at 0.22 fill | None |
| `Offline` | `offline-slump` | 15 | Slumped shoulders, closed eyes, grey `Zzz` | Static (`Zzz` is in the frame, no bob) | Near-black tint `#0b1116` at 0.62; screen off | `Offline`, slate chip at 0.22 fill with a 1 px slate outline; plaque dimmed to 0.65 | None; a persisted failure reason belongs to the sidebar, not the floor |

Monitor tint geometry, so the implementer does not guess it: draw the still monitor at its table
position, then add the tint over the lit screen only — never over the bezel, the stand or the
plaque. The lit screen is the pack's native `x = 9…22`, `y = 2…11` (14 × 10 native pixels), which
at 2× is **28 × 20 design px**. The single monitor is drawn at `(x + 118, y + 2)`, so its screen
rect is `(x + 136, y + 6, 28, 20)`. The dual monitor is drawn at `(x + 102, y + 2)` and has two lit
screens at native `x = 9…22` and `x = 25…38`, so the rects are `(x + 120, y + 6, 28, 20)` and
`(x + 152, y + 6, 28, 20)`. Use width 28, not 30: a 30 px rect covers one native column of bezel on
the right and contradicts "screen only".

The state colour fills those rects at the alpha in the table; `Working` draws the strip and no
tint. The 3 px status bar is the bottom three pixels of the lit screen — `(x + 136, y + 23, 28, 3)`
for a single monitor and `(x + 120, y + 23, 28, 3)` plus `(x + 152, y + 23, 28, 3)` for a dual —
drawn on both screens of a dual monitor. `Thinking` adds its three abstract 1 px lines inside the
first lit screen at `y + 11`, `y + 15` and `y + 19`, each starting 4 px in from that screen's left
edge (`x + 140` single, `x + 124` dual) with widths 14, 9 and 12. The tint never enlarges the
sprite or moves a plaque pixel.

The three chrome motion points the table promises, with exact geometry (all AgentAtrium original,
`aria-hidden`, never text):

- **Thinking dots.** Three 4 × 4 px violet `#a78bfa` squares at the character's upper right:
  `(x + 172, y − 62)`, `(x + 180, y − 66)` and `(x + 188, y − 62)` from the desk origin. One dot is
  at alpha 1.0 and the others at 0.6/0.3; the bright dot advances one place per 4 fps step. Static
  under reduced motion.
- **Waiting pulse.** The chip's existing 5 × 5 marker `(chipX + 5, y + 79, 5, 5)` steps its alpha
  0.55 → 0.75 → 0.95 → 0.75 at 4 fps. Static at 0.75 under reduced motion.
- **One-shot phases.** `Done` reveals its check inside the first lit screen in three 2 px stroke
  segments over five 4 fps frames: `(sx + 8, sy + 10) → (sx + 14, sy + 16) → (sx + 24, sy + 4)`,
  where `(sx, sy)` is that screen's top-left; it stays drawn afterwards. `Error` steps its status
  bar alpha 0.9 → 0.55 → 0.32 over three 6 fps frames, then holds at the table's 0.32. Both phases
  read `StateChangedAt` (section 3.5) and land on the settled frame when it is null or older than
  5 minutes.

`docs/OFFICE.md` currently says "WaitingForApproval and Error raise a hand". Section 0.1 lists that
sentence and the `OFFICE_V2_SPEC.md` §6 rows as superseded: `Error` moves to both hands on the head
(column 16) and `WaitingForApproval` keeps the single raised hand (column 4). No other sentence of
either document's behaviour contract changes.

The code path is small and must be explicit. `stateFrames()` in `web/src/office-pixel.ts` today
groups `case "WaitingForApproval": case "Error":` into one branch and sends `Offline` to `default`
→ `idle`. After this change it has seven cases: `Working` → 1/2 at 4 fps, `Thinking` → 3,
`WaitingForApproval` → 4, `Error` → 16, `Done` → 5, `Idle` → 0, `Offline` → 15. No `default` may
return `idle` for a persisted state; `default` is the unknown-state fallback (15 plus `UNKNOWN`).
`CHARACTER_POSES` in `web/src/office-idle.ts` gains `offline: 15` and `error: 16`, and because
`buildCharacterFrames()` derives the column count from `Object.keys(CHARACTER_POSES).length`, the
committed sheet must be 17 columns (544 px) in the same change or the two new frames slice past the
texture's right edge.

Unknown or unparseable state values fall back to the `offline-slump` visual and the chip
`UNKNOWN`; the accessible text is `Unknown state`. Never guess `Working`.

### 3.3 The two gaps this fixes

| Gap today | Fix |
|---|---|
| `Offline` falls through to the `idle` column, so an offline agent looks like a calm idle agent | Dedicated `offline` column 15 (slumped shoulders, closed eyes, `Zzz`), near-black screen, slate outline chip, dimmed plaque. Distinguishable from `Idle` at Fit and at 2×. |
| `Error` renders the `waiting` column, so an error looks like an approval request | Dedicated `error` column 16 (both hands on the head, red eyes, red `!`), red screen bar, red chip. Distinguishable from `WaitingForApproval` (one raised hand, amber) and from `Done` (green check, both arms up). |

The seven pose ids are therefore pairwise distinct columns: 1/2, 3, 4, 16, 5, 0, 15. A test must
assert exactly that, so a later edit cannot silently collapse two states onto one column.

### 3.4 Six idle activities

The idle plan is unchanged: it is seeded server-side from the stable agent id, the persisted
`Idle` state and `StateChangedAt`, and it never writes or fetches. The canvas only maps the current
slot to a column and a floor spot. All six activity poses already exist; no new art is added for
them.

| Plan slot id | Floor tag | Sheet column | Spot `(x, y)` (feet) | Notes |
|---|---|---|---|---|
| `coffee` | `COFFEE` | 6 `coffee` | `(620, 372)` | Mug in hand; the coffee machine brews while the agent is present (section 4.2) |
| `lounge` | `LOUNGE` | 7 `newspaper-a` → 8 `newspaper-b` | `(250, 388)` | Sits on the sofa; switches to `newspaper-b` after 50 % of the slot (page turn); no third frame |
| `fridge` | `FRIDGE` | 10 `fridge` | `(800, 372)` | In front of the fridge's right edge; the copier is on the back wall, not here (section 2.8) |
| `tableTennis` | `TABLE TENNIS` | 9 `table-tennis` | left `(900, 420)`, right `(1048, 420)` | Only with a second `Idle` agent; `partnerAgentId` picks the end deterministically; never invents a person |
| `waterCooler` | `WATER COOLER` | 11 `water-cooler` | `(470, 372)` | Cup in hand; the cooler bubbles while the agent is present |
| `windowGaze` | `WINDOW` | 12 `window-gaze` | `(150, 300)` | Stands at the left window; static |

Travel uses columns 13 `walk-a` and 14 `walk-b` for the first 12 % of the slot. The frame is
selected by the slot index parity (`current.index % 2`), not by progress, so one slot walks on one
frame for the whole 12 % walk-in; the committed behaviour is kept unchanged. The activity tag sits
above the character at `(feet.x − 46, feet.y − 118)`; under reduced motion the character does not
travel and the tag uses the desk-adjacent rect in section 4.3. The desk keeps the plaque, the state
chip and the dimmed monitor, and the lanyard badge travels with the character. The persisted label
is always `Idle`; the activity tag is decorative and `aria-hidden`.

The spot in the table is the feet base. The existing stable jitter and the `flip` bit (hashed from
`seed|agentId|face`) are kept unchanged; this contract does not re-derive, narrow or remove them.
The x jitter is **not** ±16: the committed code is
`stableOffset(seed|agentId|activity|x, 97) − 16`, so the offset is **−16 … +80 px**.
Only y is symmetric: `stableOffset(…|y, 25) − 12` gives **−12 … +12 px**. The table-tennis seats are
not jittered at all — `idleSpot()` returns the seat directly.

With a 64 × 96 sprite anchored at its feet `(0.5, 1)`, a jittered character's footprint is
`[feet.x − 32, feet.x + 32] × [feet.y − 96, feet.y]`, and its activity tag (92 × 14 chrome, drawn
above the head) is `[feet.x − 46, feet.x + 46] × [feet.y − 118, feet.y − 104]`. The unions over all
seeds are the placement envelope every static element this pass adds must respect:

| Slot | Base feet | Jittered feet x | Sprite union | Tag union |
|---|---|---|---|---|
| `coffee` | `(620, 372)` | 604…700 | `572…732 × 264…384` | `558…746 × 242…280` |
| `lounge` | `(250, 388)` | 234…330 | `202…362 × 280…400` | `188…376 × 258…296` |
| `fridge` | `(800, 372)` | 784…880 | `752…912 × 264…384` | `738…926 × 242…280` |
| `tableTennis` left | `(900, 420)` | 900 (fixed) | `868…932 × 324…420` | `854…946 × 302…316` |
| `tableTennis` right | `(1048, 420)` | 1048 (fixed) | `1016…1080 × 324…420` | `1002…1094 × 302…316` |
| `waterCooler` | `(470, 372)` | 454…550 | `422…582 × 264…384` | `408…596 × 242…280` |
| `windowGaze` | `(150, 300)` | 134…230 | `102…262 × 192…312` | `88…276 × 170…208` |

Every static element this pass adds is outside those unions; there is no exception. The existing
machine an activity uses is committed furniture and deliberately overlaps its own activity
footprint: the coffee character stands in front of `coffee_machine`, the water character in front of
`water_cooler`, and the fridge character in front of `fridge_office`. The other committed furniture
overlaps are listed in section 6.4 and are carried over unchanged. No character may overlap the
copier, the server rack, a door, a desk or a plaque. Section 2.12 carries the numbers and section
6.4 makes the new-element fence a test.

### 3.5 Rules

- A real state change wins in the same render: cancel the activity, restore the agent to its desk
  and draw the new pose. Never leave an agent in the kitchen while the chip says `Working`.
- `StateChangedAt` sets one-shot phase only (`Done` check, `Error` flash), clamped to
  `[0, 5 minutes]`. A null timestamp is phase 0, never `Date.now()`.
- Selection: a lime plaque, a lime ring around the desk, a marker and a pulsing lime outline on the
  character (the ring and outline are chrome, not a pose). Under reduced motion both are solid.
- The lanyard badge stays in the persisted agent colour at the character's chest.
- The bubble is selected-only, bounded to two lines, escaped, never invented.

### 3.6 Tests for the pose map

- One render/table assertion per state: pose id, sheet column, chip label and colour, monitor tint,
  bubble text.
- The seven columns are pairwise distinct; `Offline = 15`, `Error = 16`, `Idle = 0`,
  `WaitingForApproval = 4`.
- Unknown state maps to the Offline visual and `UNKNOWN`.
- A state change from each state to every other state cancels the previous idle activity and
  renders the new pose in the same render.
- The character sheet is 544 × 144 with 17 columns; the manifest and `OfficeAssetManifestTests`
  agree.

## 4. Animation storyboard

### 4.1 Stepped clock

One shared rule, in one small module used by the canvas and the Node tests:

```
fps      = clamp(round(sheet.fps), 4, 8)
frame    = floor(max(0, elapsedSeconds) * fps) mod sheet.frameCount
```

- 4–8 fps, integer, never interpolated: a still frame must be complete and unambiguous.
- Loop phase is the canvas session's elapsed seconds: it starts at 0 when the session is created and
  keeps running across scene rebuilds, so a selection or snapshot update does not restart a strip
  mid-step. One-shot phases use elapsed since `StateChangedAt` (section 3.5).
- `prefers-reduced-motion: reduce` installs no strip and keeps the still sprite; section 4.2 explains
  why frame 0 is not the resting image for three of the six strips. The scene listens for a change
  of the media query and updates without a rebuild.
- The ticker pauses while `document.visibilityState === "hidden"` and resumes with one immediate
  frame; no animation runs in a background tab.
- No animation starts, stops or changes speed because of a click, hover or camera move.

### 4.2 The six strips

Every strip is a horizontal 1× sheet composed from the pack's animation PNG and committed as its
own runtime file. Frame zero is the leftmost column. All six pack sheets are 4 frames at the pack's
native 6 fps (`animations` in `metadata/assets.json`) and all six run at **6 fps** here — inside the
4–8 clamp, and no frame is dropped or doubled. The manifest records `frameWidth`, `frameHeight`,
`frames` and `fps` per strip, and the asset test asserts `frames × frameWidth == png width` and
`4 ≤ fps ≤ 8` (section 6.4).

A strip is installed only while its trigger is active. Untriggered and reduced-motion draw the
still sprite, never a strip frame. Frame 0 is pixel-identical (decoded RGBA) to the still for
`monitor_typing`, `monitor_dual_work` and `server_rack_blink`; it is not identical for the three
strips whose first animation step already contains the moving element. The exact per-pixel
differences are:

| Strip | Frame 0 vs still: differing RGBA pixels | Differing-pixel bbox `(x0, y0, x1, y1)`, half-open | What the difference is |
|---|---|---|---|
| `monitor_typing` | 0 | — | — |
| `monitor_dual_work` | 0 | — | — |
| `coffee_machine_brew` | 5 | `(4, 21, 11, 23)` | first steam/drip pixels above the cup; the still has none |
| `water_cooler_bubbles` | 12 | `(6, 15, 11, 23)` | first bubble cluster in the bottle |
| `copier_print` | 11 | `(5, 15, 24, 20)` | first sheet at the output slot and the slot's right indicator |
| `server_rack_blink` | 0 | — | — |

The comparison is over decoded RGBA pixel tuples. Do **not** use
`ImageChops.difference(...).getbbox()` without `alpha_only=False`: the alpha masks match in all six
pairs, so the default alpha-only bbox is `None` even where RGB differs. That is why the first
attempt's "all six identical" claim was false. Section 5.1 makes the exact counts a build gate.

| Id | Pack sheet → runtime file | Frame | Frames | FPS | Trigger (persisted state or visible idle activity) |
|---|---|---|---|---|---|
| `monitor-typing` | `animations/monitor_typing.png` → `monitor-typing.png` | 32 × 16 | 4 | 6 | That desk's persisted state is `Working` and its seeded monitor is single |
| `monitor-dual-work` | `animations/monitor_dual_work.png` → `monitor-dual-work.png` | 48 × 16 | 4 | 6 | That desk's persisted state is `Working` and its seeded monitor is dual |
| `coffee-brew` | `animations/coffee_machine_brew.png` → `coffee-brew.png` | 16 × 32 | 4 | 6 | An `Idle` agent's current visible slot is `coffee` and the character has arrived at the machine (past the 12 % walk-in) |
| `water-bubbles` | `animations/water_cooler_bubbles.png` → `water-bubbles.png` | 16 × 48 | 4 | 6 | An `Idle` agent's current visible slot is `waterCooler` and the character is at the cooler |
| `copier-print` | `animations/copier_print.png` → `copier-print.png` | 32 × 48 | 4 | 6 | At least one agent is in persisted `WaitingForApproval`; duty cycle 4 s on / 8 s off from scene elapsed, still in the off window |
| `server-blink` | `animations/server_rack_blink.png` → `server-blink.png` | 32 × 48 | 4 | 6 | At least one agent is in persisted `Working` or `Thinking`; otherwise the still rack |

**Storyboard, frame by frame.** Each strip replaces its still at the same top-left and the same
footprint, so the trigger never moves a sprite. Because frame 0 already contains the first moving
pixels in three strips, "stop" and "reduced motion" draw the still sprite, not frame 0: that is the
resting image, and it is what the untriggered machine shows. The documented 5/12/11-pixel deltas
above are the first steam, bubble, paper and slot-indicator pixels, not a size or placement change.

- `monitor-typing` (32 × 16, 4 frames) — one screen holding an abstract text block: teal, pink and
  amber runs change row and length one step per frame (two runs in f0 and f1, three in f2 and f3),
  so the block reflows rather than scrolls. No glyph is a real word; this is not a cursor blink and
  never shows real output. Frame 0 is the still.
- `monitor-dual-work` (48 × 16, 4 frames) — the left screen repeats the same re-flowing text block;
  the right screen holds a three-bar mini chart (native columns 27–34) whose bar heights and colours
  change one step per frame. Both lit screens keep their 28 × 20 px rect (section 3.2), so a tint or
  status bar never bleeds onto the bezel. Frame 0 is the still.
- `coffee-brew` (16 × 32, 4 frames) — the machine body, panel and cup are identical in all four
  frames; a five-pixel steam/drip cluster between the spout and the cup moves across the four
  positions inside the native bbox `(3, 20, 12, 23)`. The still has no steam, which is the 5-pixel
  frame-0 difference. No scrolling column, no glow.
- `water-bubbles` (16 × 48, 4 frames) — the bottle outline, the taps and the cabinet are identical;
  three bubble clusters in the bottle (native rows 13–22) step down one position per frame, and
  frames 1 and 3 add one cup-well pixel at `(5, 33)`. No water level changes, so the machine never
  "empties".
- `copier-print` (32 × 48, 4 frames) — the cabinet body and the display are identical; a sheet steps
  out of the output slot from native `x = 5…8` at rows 18–19 to `x = 17…20`, and from frame 1 a
  settled stack appears at rows 26–27. The sheet never leaves the 32 px frame and never covers the
  display.
- `server-blink` (32 × 48, 4 frames) — the rack body, the doors and the vents are identical; the LED
  pairs beside the six unit rows change pattern each frame (a lit run in one bay moves to another
  bay) inside the native bbox `(9, 11, 14, 38)`. No fan motion, no glow, no colour outside the
  sprite. Frame 0 is the still.

Trigger semantics:

- A trigger reads only the same `DashboardSnapshot` the floor already has, plus the seeded idle
  plan. It never fetches, never calls `dotNet`, never writes and never uses a wall clock to choose
  an activity.
- The copier is a duty-cycled ambience, not a claim that a person printed something: it runs while
  a run waits for a human decision. The server rack runs while compute is in flight. Both stop the
  same render the state changes.
- The coffee machine and the water cooler run only while the character is visibly at the prop; if
  no idle agent is there, they show the still sprite. They never invent a visitor.
- `Idle` at the desk does not start any machine.
- A desk that is `Idle` but away keeps its dim monitor; its monitor strip is not running.

### 4.3 Reduced motion and honesty

`prefers-reduced-motion: reduce`:

- no strip is installed: each untriggered or reduced-motion machine draws its still sprite, so a
  reduced-motion machine is indistinguishable from an untriggered one. Frame 0 is identical to the
  still for `monitor_typing`, `monitor_dual_work` and `server_rack_blink`, and differs by the
  documented 5/12/11 pixels for coffee, water and copier (section 4.2), which is why the still is
  drawn instead of frame 0;
- `Working` shows `working-a` only, no typing alternation;
- the `Thinking` dots and the `WaitingForApproval` pulse are static;
- `Done` and `Error` show their settled frame, no entry one-shot;
- `Idle` agents stay at their desk in `idle-seated`. The activity tag keeps its 92 × 14 paper strip
  (2 px trim top, 7 px label) but moves to the desk-adjacent rect `(x + 8, y + 50)`, i.e.
  `x + 8…x + 100 × y + 50…y + 64`, immediately above the plaque card and left of the desk; the
  label is centred at `(x + 54, y + 57)`. There is no travel and there are no walk frames;
- the selection ring is solid;
- the clock, the plaque and the chip keep their persisted values.

None of this changes a state. The office is read-only; the canvas never writes a run, a task, a
meeting or an agent state, and the sidebar/mirror never show an activity as a status.

### 4.4 Non-strip motion (kept)

- `Working` typing pair: 2 frames at 4 fps (already in the sheet).
- Selection ring pulse: chrome only.
- Clock: static per snapshot.
- No other looping canvas motion. No confetti, no weather, no walk loops outside an idle activity.

### 4.5 Tests for the storyboard

- `animationFrame` steps at exactly the sheet fps, wraps, returns 0 when reduced motion is set and
  clamps an invalid fps into 4–8; under reduced motion the scene keeps the still sprite instead of
  installing the strip.
- Each strip's manifest record matches its PNG width (`frames × frameWidth`), its fps is an integer
  in 4–8, and the importer asserts the exact frame-0-vs-still pixel counts from section 4.2:
  0/0/5/12/11/0 for typing, dual, coffee, water, copier and server.
- Monitor strips run only on `Working`; coffee/water only with a visible matching activity;
  copier only with `WaitingForApproval`; server only with `Working`/`Thinking`.
- A state change turns a running strip back into the still sprite in the same render.
- Reduced motion keeps the still sprite for all six and leaves idle agents at the desk with the
  desk-adjacent activity tag.

## 5. Asset pipeline, provenance and manifest

This pass adds runtime files but no licence row: every new image is either composed from the
already-recorded `coppercrumb-office` pack or generated by AgentAtrium's own MIT scripts.

New runtime files (all in `src/AgentAtrium.Web/wwwroot/office/`):

| Group | Files |
|---|---|
| Doors | `door.png` |
| Machines | `copier.png`, `server-rack.png` |
| Desk props | `monitor.png`, `monitor-dual.png`, `keyboard.png`, `mouse-pad.png`, `papers.png`, `mug.png` |
| Strips | `monitor-typing.png`, `monitor-dual-work.png`, `coffee-brew.png`, `water-bubbles.png`, `copier-print.png`, `server-blink.png` |
| Changed | `characters.png` becomes 544 × 144 |
| Unchanged | `room-shell.png` and every existing furniture/machine file |

Requirements:

1. `web/tools/import-coppercrumb-assets.py` gains a strip map and the new sprite map, composes the
   files at 1×, and leaves `build_shell()` unchanged so the shell hash does not move. It writes the
   same manifest records, adds `offline` and `error` to the `characterCell` pose list, and adds an
   `animations` array with `frameWidth`, `frameHeight`, `frames` and `fps` for the six strips. For
   each strip it asserts `frames × frameWidth` equals the sheet width, `fps` is an integer in 4–8,
   and the exact count of decoded RGBA pixels that differ between frame 0 and the committed still
   (`src/AgentAtrium.Web/wwwroot/office/<still>.png`, the 1× pack sprite): **0** for
   `monitor_typing`, `monitor_dual_work` and `server_rack_blink`; **5** for `coffee_machine_brew`;
   **12** for `water_cooler_bubbles`; **11** for `copier_print`. The check is a per-pixel
   tuple/byte comparison, not `ImageChops.difference(...).getbbox()` (the alpha masks match, so its
   default alpha-only bbox is `None` for all six). A mismatch aborts the run instead of writing a
   manifest.
2. `web/tools/generate-office-assets.py` gains `--characters-only`, the two new pose branches and
   the 17-pose list. With the flag it writes only `characters.png` — no manifest, no other sprite.
   Without the flag it keeps its current full legacy v1 behaviour; that run is not used for the v2
   scene because it would overwrite the composed furniture. The regeneration order is fixed: run
   `python web/tools/generate-office-assets.py --characters-only`, then
   `python web/tools/import-coppercrumb-assets.py` (which re-hashes `characters.png` into
   `office-assets.json`), then `npm run build:js`.
3. `docs/OFFICE_ASSETS.md` is updated in the same change: pack version 2.1.0, the 17-column
   character sheet, one hash row per new file and the character sheet, the animation metadata
   table with the trigger column from section 4.2, and the regeneration commands. The credit line
   is unchanged.
4. `docs/ASSET_LICENCES.md` needs no new row; the existing `coppercrumb-office` glob covers the
   composed files. The raw pack is still not redistributed.
5. `THIRD_PARTY_NOTICES.md` keeps the existing Coppercrumb credit; no new attribution is required.
6. `src/AgentAtrium.Web/wwwroot/office/office-assets.json` is regenerated by the tool, not edited
   by hand.
7. `OfficeAssetManifestTests` is updated for the new file list, the 544 px character width and the
   new hashes. The existing assertions for the pack name, credit and `2.0.0` version move to
   `2.1.0` together with the manifest.
8. The JS bundle `wwwroot/js/office-pixel.js` is rebuilt from source by `npm run build:js`; the
   committed bundle is the build output.

## 6. Visual acceptance plan

### 6.1 Capture recipe

Preconditions, in order: `npm ci --prefix web`, `npm run build --prefix web` (assets and bundle),
`dotnet build AgentAtrium.slnx`, `dotnet test AgentAtrium.slnx`, the local Postgres container
healthy, `dotnet run --project src/AgentAtrium.Web`, then `http://localhost:5051/office` (or the
port the launch profile prints).

- Browser viewport exactly **1440 × 810 CSS px**, device pixel ratio 1, Office mode.
- Use the committed demo seed as the reference roster where the local database allows it: six
  agents with at least one `Working`, one `Thinking`, one `WaitingForApproval` and two `Idle`. The
  two idle agents exercise the activity poses and leave the second desk row clear, so the known
  110 px row-step constraint (section 2.12) does not mask a plaque in the reference capture. If
  the local roster differs, capture what the app really shows and never fabricate a state.
- Wait for one successful live read and at least two animation steps (≥ 500 ms) before capturing.
- Captures are images of the running application. Never draw, edit, recreate or upscale a
  screenshot and present it as a render.
- Store the images with their captions in the implementation task's evidence folder, not in the
  repository.

### 6.2 The two mandatory captures

| File | Camera | What it proves |
|---|---|---|
| `office-fit-1440x810.png` | `Fit` at 1440 × 810, whole office stage in frame | Composition: every desk with name, role and chip; the four social zones (lounge, kitchen, recreation, meeting); doors, windows, clock, machines and desk props in place; one coherent room; no missing or fallback sprite anywhere. |
| `office-detail-2x.png` | Camera at the exact **2.0** integer step, 640 × 360 CSS px clip centred on one `Working` desk | Detail: monitor frame, character, keyboard, mouse pad, mug, desk and plaque at 2×; whole-pixel blocks, no blur, no fallback rectangle, the plaque not covered. |

Zoom note: `OFFICE_V2_SPEC.md` §2.5 already requires the toolbar's integer steps
(0.5, 0.75, 1, 1.5, 2, 3). The detail capture uses the 2.0 step; if the toolbar does not expose it
yet, that is a blocker to fix, not a reason to upscale the Fit image.

Optional extra when the local roster actually contains the missing states: a seven-state contact
sheet captured the same way, with real persisted agents only. Never seed a fake state in production
code, the seeder or the snapshot to produce a screenshot.

### 6.3 Acceptance checklist (Fit and 2×)

1. **No missing textures.** No `#3b4850` 64 × 64 fallback rectangle and no `#64748b` 28 × 56
   character fallback anywhere; every expected prop, machine, door and strip is drawn.
2. **No blur.** At the 2.0 step every sprite pixel is a whole screen-pixel block (4 × 4 screen px
   for a 2×-drawn sprite, 2 × 2 for a 1× prop) with hard edges and no partial pixels; the Fit
   capture is the documented fractional Fit (currently ≈ 0.717 at a 1080 × 643 stage) and is
   judged for composition, not pixel sharpness. No smoothing anywhere.
3. **No occlusion of information.** Every plaque's name, role and chip are readable in the captured
   frame; no new prop or animation covers a plaque or another desk's information. The copier and the
   server rack are fully visible at Fit: the server rack is never behind a table-tennis player (its
   base is at `y = 248`, the players start at `y = 324`) and the copier is never behind a coffee,
   water or fridge character (section 3.4). The 110 px desk row step is the known layout constraint
   from section 2.12 and is not changed here.
4. **One coherent room.** Cream wall, honey oak floor, the four room floor zones (three pack tile
   types), three rugs, the single door, three windows, the clock and the four machines sit inside
   their zones; one light from the upper left; the state colours appear only in chrome; no gradient,
   blur or photographic texture; no prop on an aisle or a threshold.
5. **States are distinct.** Each state present on the floor has its own pose and chip; `Offline` is
   not a bare idle and `Error` is not the waiting hand; `Thinking`, `WaitingForApproval` and `Done`
   show their own monitor tone.
6. **Animation is stepped.** Two captures 250 ms apart at the 2× step differ in the monitor contents
   (no interpolation, no 60 fps shimmer); the coffee/water machines move only while an idle
   character is visibly there.
7. **Reduced motion.** With the media emulation set to `reduce`, no strip runs: each machine draws
   its still sprite, idle agents stay at their desks with the desk-adjacent activity tag, and the
   ring is solid; the chip and plaque still read.
8. **Honesty.** No invented task, run, meeting, greeting, count or activity text anywhere on the
   canvas; the meeting room still says `MEETING · DECORATION` and has no agent.

### 6.4 Automated gates

The remake is not done until these exist and pass:

- `web/test/office-assets.test.mjs` — every runtime sprite and strip named by the canvas exists in
  `office-assets.json` with the documented dimensions and SHA-256; the character sheet is 17
  columns × 3 rows; each strip is `frameWidth × frames` wide; every fps is 4–8.
- `web/test/office-animation.test.mjs` — the stepped clock at 4–8 fps, wrap, reduced motion and
  invalid-fps clamping.
- `web/test/office-geometry.test.mjs` (extended) — the **new-element envelope fence**. It builds the
  seven idle character/tag unions from section 3.4 and asserts that each static rect **this pass
  adds** is disjoint from all of them: the door `1176…1240 × 16…112`, the copier
  `484…548 × 144…240`, the server rack `1000…1064 × 152…248`, and each desk's prop union
  `x + 102…x + 198 × y + 2…y + 68` (monitor, keyboard, mouse pad, papers and mug; the plaque covers
  the bottom 4 px of the keyboard and 2 px of the mug). There are no exceptions: none of these new
  rects is a machine an activity uses. It also asserts the two new placements literally: the copier
  is `484…548 × 144…240` and the server rack `1000…1064 × 152…248`. The old `(690, 300)` copier
  (`690…754 × 300…396`) intersects the coffee character (`572…732 × 264…384`) and must fail this
  test, so the regression cannot come back.

Existing committed furniture is deliberately outside that zero-intersection set. The six activity
spots sit on or at it, so a fence that requires every static rect to clear every idle footprint
fails on the committed scene and must not be written. These are the committed overlaps, in design
px; this pass changes none of them:

| Existing element | Rect | Idle footprints whose union it overlaps |
|---|---|---|
| Bookshelf | `40…104 × 140…236` | windowGaze char, windowGaze tag |
| Sofa | `180…308 × 280…344` | lounge char, lounge tag, windowGaze char |
| Coffee table | `235…299 × 356…420` | lounge char |
| Lounge plant | `350…414 × 250…346` | lounge char, lounge tag, waterCooler tag |
| Vending machine | `416…480 × 150…246` | waterCooler tag |
| Water cooler | `456…488 × 258…354` | waterCooler char, waterCooler tag |
| Counter | `492…588 × 268…332` | coffee char, coffee tag, waterCooler char, waterCooler tag |
| Coffee machine | `690…722 × 216…280` | coffee char, coffee tag |
| Fridge | `760…824 × 152…248` | fridge tag |
| Table-tennis table | `880…1008 × 250…346` | fridge char, fridge tag, tableTennis left char, tableTennis left tag, tableTennis right tag |
| Recreation plant | `1080…1144 × 290…386` | tableTennis right tag |

If the geometry test also checks the committed scene, it must assert exactly this allowlist, not
zero intersections; the required gate is the new-element fence above.

- `web/test/office-state.test.mjs` (or the C# pose-map tests) — the seven distinct columns, the two
  new poses, the unknown-state fallback and the six activity columns.
- `OfficeAssetManifestTests` — pack credit, version, every composed file, characters 544 × 144.
- `PixelOfficeViewRenderingTests` — the payload and the desk props stay deterministic; the monitor
  variant is stable per agent; a state change updates the pose in one render.
- The existing office suite (`OfficeV2AcceptanceTests`, `HomeLiveRenderingTests`,
  `OfficeSidebarRenderingTests`, `OfficePreviewPageTests`, `UiPolishContractTests`,
  `web/test/office-geometry.test.mjs`) stays green.
- `dotnet build AgentAtrium.slnx` and `dotnet test AgentAtrium.slnx` are green.

### 6.5 Definition of done

- [ ] The chibi sheet is the chosen character system and the seven states use seven distinct
      columns, with `offline` and `error` added.
- [ ] Every environment row in section 2 exists on the floor with the named source and placement.
- [ ] The six strips exist with the documented sheet, frame count, 4–8 fps and trigger, and reduced
      motion keeps the still sprite (the documented 0/5/12/11 frame-0 deltas are not presented as
      identical).
- [ ] The Fit 1440 × 810 screenshot and the 2× detail crop are captured from the running app and
      pass the section 6.3 checklist.
- [ ] The manifest, `docs/OFFICE_ASSETS.md`, the character sheet and the asset tests agree.
- [ ] No state, meeting, task, run, route, schema field or 3D feature is added.

## 7. Explicitly not changed

- **States.** Exactly `Offline`, `Idle`, `Thinking`, `Working`, `WaitingForApproval`, `Error`,
  `Done`. No new state, no "busy", no "meeting", no "away", no "on break".
- **Meetings.** The room stays decoration. No attendee, count, bubble, history, endpoint or idle
  action targets it (`docs/MEETING.md`).
- **Tasks and runs.** No invented work, no demo activity, no client-written state. The canvas
  remains a projection of the same `DashboardSnapshot`.
- **3D.** Flat 2D with a slight front elevation only.
- **Layout.** The desk grid, pod order, plaque positions, room rects and thresholds stay as
  committed. Nothing that already exists moves; section 2.12 only adds elements into empty floor.
- **Routes and data.** No new page, endpoint, table, column or background service.

## 8. Implementation touchpoints

For the reviewer, the touched files are expected to be:

- `web/tools/generate-office-assets.py` — two poses, 17-pose list, `--characters-only`.
- `web/tools/import-coppercrumb-assets.py` — doors, machines, desk props, six strips, manifest
  `animations`, shell untouched.
- `src/AgentAtrium.Web/wwwroot/office/*.png` and `office-assets.json` — regenerated composition.
- `web/src/office-idle.ts` — the 17 columns and the state/activity maps.
- `web/src/office-animation.ts` (new) — the stepped clock and reduced-motion reader.
- `web/src/office-assets.ts` (new) — the sprite and strip manifest view.
- `web/src/office-pixel.ts` — doors, machines, desk props, the six strips and the trigger rules.
- `web/package.json` — the new Node tests in `npm test`.
- `tests/AgentAtrium.Tests/Web/OfficeAssetManifestTests.cs` — file list, character size, version.
- `tests/AgentAtrium.Tests/Web/PixelOfficeViewRenderingTests.cs` — pose and prop assertions.
- `docs/OFFICE.md`, `docs/OFFICE_ASSETS.md`, `docs/TESTING.md` — the scene list, provenance and
  test inventory rows.

## Appendix A — if the pack characters were chosen (costed, not chosen)

This is the reversal plan the task asks for, recorded so a later decision can be priced. It is
**not** part of this completion.

Keeping plaques, the state chip, the accessible roster and the seven-state rule, the pack sheets
(`characters/premade/<name>.png`, 96 × 1280, 16 × 32 frames, 40 rows = 10 animations × 4
directions, plus `office_actions/sheets/<name>.png` with seated typing, seated talking and carrying
files at 24 × 32) would map as follows. "fps used" is clamped into the office's 4–8 range; the
native rate is in brackets where the clamp changes it, and it comes from `characters.json` and
`office_actions/office_actions.json`.

| Persisted state | Pack animation | Frames | fps used | Gap that needs art or an overlay |
|---|---|---|---|---|
| `Offline` | `sleep` (rows 32–35) | 4 | 4 (native 3) | Grey tint and a `Zzz` overlay; the pack has none |
| `Idle` (at desk) | `sit` (rows 8–11) | 1 | — (native 1) | No idle-at-desk variation |
| `Thinking` | `phone` (rows 28–31) | 4 | 4 | The pack has no thought pose; keep the canvas violet dots |
| `Working` | `office_actions` seated typing (`type`) | 4 | 8 (native 8) | Use `monitor_typing` / `monitor_dual_work` strips as in section 4 |
| `WaitingForApproval` | `wave` (rows 20–23) | 4 | 7 (native 7) | One hand; keep the amber chip |
| `Error` | `sit` | 1 | — (native 1) | No error pose; a red overlay would be the only signal |
| `Done` | `cheer` (rows 24–27) | 4 | 7 (native 7) | Good fit; keep the green check chrome |

The seated typing sheet is 6 columns × 12 rows at 24 × 32 and its `type` animation is 4 frames at
**8 fps**, the top of the office clamp — not 6. That is the only fps figure the first reversal draft
got wrong.

Because `Idle` and `Error` would both use `sit`, the reversal must add the red error overlay, the
red chip and the alert chrome on top of the pack frame; the pack alone cannot satisfy the
seven-distinct-states rule. That is a requirement of the reversal, not an optional gap.

| Idle activity | Pack animation | Frames | fps used | Gap |
|---|---|---|---|---|
| `coffee` | `walk` + `carry` (mug prop) | 6 + 6 | 8 (native 10) | No pour or sip frame; the mug prop must be drawn |
| `lounge` | `walk` + `sit` | 6 + 1 | 8 (native 10) / — | No newspaper or page turn; a paper prop and a flip overlay are needed |
| `fridge` | `walk` + `carry` | 6 + 6 | 8 (native 10) | No door-open or snack frame |
| `tableTennis` | `walk` + `carry` (racket prop) | 6 + 6 | 8 (native 10) | No paddle or rally frame; the rally would read as carrying |
| `waterCooler` | `walk` + `carry` (cup prop) | 6 + 6 | 8 (native 10) | No fill, drink or rinse frame |
| `windowGaze` | `walk` + `idle` | 6 + 4 | 8 (native 10) / 4 (native 4) | Good fit |

What else would change: a per-agent character picker over 40 sheets (or an atlas), a 24 × 32
seated frame grid and a 16 × 32 standing grid, a smaller character on a 96 × 64 desk (the height
drops from 96 px to 64 px at 2×), re-baselined plaque clearance and character geometry, new visual
baselines and new asset-manifest rows for 40 sheets. The six idle poses the chibi sheet already
has would become prop overlays. That cost, plus the loss of the coffee/newspaper/fridge/table
tennis/water/window poses, is why the chibi sheet is kept.
