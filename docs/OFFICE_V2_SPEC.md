# Office v2 — art, desks, idle life and the live desk

Status: **direction for implementation**. This document is docs-only; no production code changes
in the task that introduced it. It supersedes the desk, idle and live-desk limitations recorded in
`docs/OFFICE.md` once the implementation lands. `docs/OFFICE.md` remains the record of the v1
office until then.

Companion decision: `docs/MEETING.md` (the meeting room stays decoration).

## 1. Why v2

The v1 office is an honest projection of `DashboardSnapshot`, but four things block it from
becoming the operations floor the product promises:

1. **Desks are fixed at eight.** `web/src/office-pixel.ts` has `DESK_COUNT = 8`, eight
   `DESK_POSITIONS`, and `drawEmptyRow()` draws three decorative desks labelled `OPEN DESK`.
   An agent with a higher `DeskIndex` stays in the sidebar but disappears from the floor. The
   floor therefore contradicts the roster.
2. **A desk says a name and a state, not a role.** The v1 plaque prints the agent name and a state
   chip. The role is only in the sidebar. A viewer cannot tell a Programmer from a Reviewer at the
   floor.
3. **Idle is one pose.** Idle agents get coffee steam, but there is no idle life, no seeded,
   replayable behaviour, and no rule that keeps idle animation from being mistaken for work.
4. **A working agent cannot be inspected in place.** The board has run evidence; the office has a
   selection ring and a task bubble. To see what the agent is actually doing, a person leaves the
   office for the board or `/runs/{id}`.

v2 fixes those four things without turning the office into a simulation. The floor remains a
projection of persisted state. The only new data read is the run detail and transcript for the
session that the same snapshot already points at.

### Non-goals

- 3D, isometric rotation, a furniture editor, pets, visitors, weather or a day/night cycle.
- A general chat product. The live desk has no message input.
- Meeting orchestration. See `docs/MEETING.md`.
- A second dashboard read, a demo fallback, or client-invented agent states.
- Unlicensed or unreviewed external sprite packs. The default build may use a licensed pack only
  when its commercial-use and distribution terms are recorded in `docs/ASSET_LICENCES.md` and it is
  credited. The current build uses the purchased Coppercrumb pack for floors, rugs, furniture and
  windows; characters and state chrome remain AgentAtrium.

## 2. Art direction

### 2.1 Visual language

The floor is a **warm retro operations room**, not a game level:

- Cream plaster walls, honey-oak desks, dark teal lounge, terracotta rugs, muted plants and blue
  windows. The lime accent stays reserved for live/selection; amber for "needs you"; red for
  error; violet for thinking; green for done; slate for idle; grey for offline.
- A single light from the upper left. Shadows are hard, short and dithered; no soft gradients.
- The canvas is flat 2D with a slight top-down/front elevation for furniture (the current v1
  approach). No perspective rotation.
- The dark Tailwind app shell stays outside the canvas. Do not paint rounded cards, blurred
  glass or Tailwind surfaces inside the scene.
- The room is calm. A viewer should be able to find an agent, read its name and role, and see its
  state in under two seconds at Fit.

### 2.2 Pixel rules

- Design canvas: 1280 x 720 logical pixels, 16:9, scaled to the viewport. Scene coordinates stay
  on a 4 px grid; camera translation is rounded to whole device pixels.
- PixiJS is created with `antialias: false`, `roundPixels: true` and integer zoom steps for the
  toolbar (+ / -). Wheel zoom may be continuous but must settle on a sharp scale.
- The AgentAtrium chrome, characters and state accents keep the existing palette. The licensed
  Coppercrumb environment art keeps its own palette; it is credited, and the composition stays
  warm and muted so the room reads as one scene. No photographic textures, gradient meshes or blur.
- Characters are small chibi sprites, roughly 16 x 24 design pixels, with a 1 px dark outline on
  the silhouette. Skin and hair variants are seeded from the agent id (as in v1); the agent's
  `AgentCard.Color` appears only as a small accent (scarf, mug, desk mat), never as the whole body.
- Furniture silhouettes are generic office archetypes: desk, monitor, keyboard, chair, sofa,
  bookshelf, coffee table, kitchen counter, fridge, coffee machine, whiteboard, meeting table,
  plant, rug, water cooler, table-tennis table. The current licensed pack supplies the floor,
  rug, furniture and window sprites; do not reproduce a third-party sprite outside that recorded
  licence. See section 3.
- No emoji inside the canvas. State chips, plaques and labels use a pixel-friendly monospace face.
  The default build uses the system monospace stack; a bundled pixel font requires a licence row
  under section 3 first.
- Motion is stepped at 4–8 fps, not interpolated at 60 fps: typing hands, monitor blink, coffee
  steam, dots, walking legs, newspaper page turns. A still screenshot must read as a complete
  scene.

### 2.3 Rooms and composition

Top band, left to right: wall with windows, wall clock fed by `SnapshotAt`, project sign with the
read state (`LIVE`, `PAUSED`, `NO READ`). Below it, the social rooms:

- Kitchen: counter, sink, coffee machine, fridge, water cooler, mugs.
- Lounge: sofa, bookshelf, coffee table, rug, plants, newspaper rack.
- Game corner: table-tennis table (idle life only; never a task).
- Meeting room: whiteboard, long table, six chairs, plant. **Decoration only**; the label and copy
  are fixed by `docs/MEETING.md`.

The desk field occupies the rest of the floor. Social rooms never overlap desks and never cover a
plaque. Plants and rugs are placed in the gaps, not on the aisles. The room is allowed to be
asymmetric and lived-in; it is not a grid of identical cells.

The meeting room is kept because a believable office needs a meeting room and because removing it
would leave a hole in the composition. It never receives an agent, a bubble, a count or a state.

### 2.4 Characters, plaques and state

Every desk has exactly one character and one plaque:

- **Name** on line one, bold, 8 px at Fit for a 12-desk floor. Ellipsis after 16 characters; the
  full name is in the tooltip and accessible name.
- **Role** on line two, 6–7 px, in `inkSoft`. Ellipsis after 18 characters; the full role is in
  the tooltip and accessible name. The role line is never replaced by the state chip.
- **State chip** on the apron, right-aligned, with the persisted state label and colour. It is
  separate from the name and role, so all three are readable at once.
- **Desk number** as a small `D3` corner tag, derived from the persisted `DeskIndex + 1`.
- Selected desk: lime plaque, lime ring around the desk, lime marker and a pulsing lime outline on
  the character. The selection ring must not cover the role line.

The character's pose comes only from `AgentCard.State`; section 6. The plaque is part of the desk,
not a floating label that can drift over another desk.

### 2.5 Camera, light and motion

- Open fitted to the whole floor. Wheel zooms around the pointer; drag pans; `Fit` returns to the
  fitted view. Arrow keys pan when the canvas has focus; `+` / `-` zoom; `0` fits.
- Integer zoom steps for the toolbar: 0.5, 0.75, 1, 1.5, 2, 3. Wheel/pinch may pass between steps
  but the final frame snaps to a sharp scale.
- Clamp the camera so at least one desk is always visible and the floor cannot be lost off-screen.
- No rotation, no 3D, no camera shake, no parallax.
- Pause the ticker when the tab is hidden. Rebuild the scene only when the snapshot, roster,
  selection or live state changes; animate on the ticker, do not rebuild every frame.
- Reduced motion (`prefers-reduced-motion: reduce`): freeze walk cycles and monitor blink, keep
  the pose and the state chip, replace idle travel with a still prop at the desk, and disable the
  pulsing selection ring (use a solid ring).

### 2.6 Responsive and accessible

- Reference viewports: 1440 x 900 and 1024 x 768. The 16:9 scene is height-constrained and
  pillarboxed on wider screens; it letterboxes on taller/narrower screens. No crop that hides a
  desk.
- The shared left project panel is hidden below `lg`; the floor and toolbar remain. The live desk stacks the
  monitor above the transcript below `lg`.
- The canvas has a DOM mirror (`office-agent-list`) with one row per agent: name, role, desk,
  state, current task and an "Open live desk" action when eligible. Screen readers and keyboard
  users never depend on the canvas. The mirror is the accessibility source of truth for the
  roster; it is not a second visual floor.
- State changes are announced politely in the mirror (`aria-live="polite"`), never the idle
  ambience.
- All canvas text meets a 4.5:1 contrast ratio against its plaque or bubble. State is never
  conveyed by colour alone: the chip always has a label and an icon/glyph.

### 2.7 Originality

The office is an original implementation. Layout and UX may take general inspiration from "My
Virtual Office" (AGPL-3.0), but no code, sprite, tile, furniture, font, sound, layout file or
screenshot from it may be copied, traced, recoloured or used as a reference layer. The meeting
research in `docs/MEETING.md` is factual reading only. The licence policy in section 3 is binding
for every new file.

## 3. Asset licence policy

This policy applies to every file that is not source code written for AgentAtrium: images,
sprites, tiles, sprite sheets, fonts, sounds, music, icons, layout files, 3D models, textures,
palettes, sample data and screenshots used as assets.

### 3.1 Allowed licences

An asset may enter the repository only when **all** of these are true:

1. The licence permits **commercial use**, **modification** and **redistribution** as part of an
   MIT-licensed application.
2. It is one of:
   - **CC0-1.0** or an equivalent public-domain dedication;
   - **MIT** (or an equally permissive OSI licence: ISC, BSD-2-Clause, BSD-3-Clause, Zlib,
     Apache-2.0 with its NOTICE file);
   - a **commercial-use licence** that has been read and recorded, and that grants the three
     rights above. A custom or marketplace licence is allowed only after review; "free" without
     terms is not a licence.
3. For fonts only: **SIL OFL 1.1** is allowed when the reserved font name is respected and the
   font is embedded, not sold. CC0 fonts are preferred. The default build ships no external font.
4. The source URL, author, licence id and version, retrieval date, attribution text and a content
   hash are recorded in the registry (section 3.3) in the same change as the asset.
5. The asset does not contain a third-party logo, trademark, recognisable person, ripped game
   art, fan art or unclear AI-training provenance.

### 3.2 Prohibited licences and sources

The following are **not allowed**, without exception:

- **AGPL-3.0** and any AGPL variant. AgentAtrium is MIT; an AGPL asset or code would relicense the
  product. This explicitly covers all of **My Virtual Office** (`eliautobot/my-virtual-office`).
- **GPL, LGPL, SSPL, Commons Clause** and any other copyleft or source-available licence that
  imposes obligations on the application.
- **Non-commercial** licences: CC BY-NC, CC BY-NC-SA, "personal use only", "hobby use only",
  "free for non-commercial projects", evaluation/demo licences.
- **No-derivatives** (CC BY-ND) and **share-alike** (CC BY-SA) assets. Share-alike is commercial,
  but it would force the derived art (and potentially the repository) under the same terms.
- **All My Virtual Office assets**, including its code, sprites, tiles, furniture, characters,
  UI, fonts, sounds, office layouts, screenshots, README images and demo data. The project is
  AGPL-3.0 and its art is not ours to use. Do not copy, trace, recolour, crop or "recreate the
  same sprite with different colours".
- Paid asset packs without a written redistribution right, marketplace "extended" licences that
  forbid redistribution in source form, and assets whose licence cannot be produced.
- Assets with no author or no source, random images from search engines, social media or
  screenshots of other products.
- AI-generated art with unclear provider terms, or generated in the style of a named living
  artist or a specific commercial game.

The purchased Coppercrumb pack is the recorded exception: the author granted written permission for
modification, derivative works and public distribution, and the pack licence permits use and
distribution as part of the project. The raw pack is not redistributed. See
`docs/ASSET_LICENCES.md` and `docs/OFFICE_ASSETS.md`.

When in doubt, do not add the asset. The default is original procedural art, which has no licence
question at all.

### 3.3 Registry fields

The registry is `docs/ASSET_LICENCES.md` (create it with the first external asset). One row per
asset or per pack:

| Field | Required content |
|---|---|
| `id` | Stable slug used by the code that loads the asset. |
| `file` | Repository path (or glob for a pack). |
| `source` | Exact source URL, not a search result or a homepage. |
| `author` | Person or organisation. |
| `licence` | SPDX id and version, e.g. `CC0-1.0`, `MIT`, `OFL-1.1`. |
| `licence_url` | URL of the licence text actually read. |
| `retrieved` | ISO date the licence and asset were retrieved. |
| `attribution` | Exact credit line to display. `None required` only for CC0/MIT if true. |
| `sha256` | Hash of the vendored file, so a later upstream change cannot silently alter it. |
| `notes` | Modifications, font reserved name, NOTICE obligations, review name/date. |

The registry is the source of truth. If a row is missing, the asset is not licensed, even if the
file is already in the tree. The reviewer checks the row before approving; a later CI gate should
fail when an image/font/audio file exists without a matching row, or when a row contains a denied
licence token (`AGPL`, `GPL`, `NC`, `ND`, `SA`, `non-commercial`, `personal use`).

### 3.4 Process

1. Prefer procedural art in `web/src/office-pixel.ts`; no registry row is needed for original code.
2. For an external asset: read the licence at the source, download the exact file, hash it, record
   the row, add the attribution to `THIRD_PARTY_NOTICES.md` (or the in-app credits if the licence
   requires display), and commit the asset and the registry in one change.
3. Vendor the file into the repository; never hotlink a URL at runtime. A remote URL can change,
   disappear or start serving different terms.
4. If a licence is later challenged or the upstream terms change, remove the asset and fall back
   to procedural art. Do not ship a release with an unverified asset.
5. No asset enters through a screenshot, a copied canvas, a browser cache or a generated image
   that is itself derived from a prohibited source.

### 3.5 Current inventory

| id | file | source | author | licence | attribution |
|---|---|---|---|---|---|
| `office-original` | `src/AgentAtrium.Web/wwwroot/office/characters.png`, `clock.png`, `web/src/office-pixel.ts` | original | AgentAtrium contributors | MIT (repository licence) | none |
| `coppercrumb-office` | `src/AgentAtrium.Web/wwwroot/office/*.png` (composed scene assets) | https://coppercrumb.itch.io/cozy-office-workplace | Coppercrumb | `LicenseRef-Coppercrumb-Purchased` | “Furniture, floors and props: Cozy Office & Workplace by Coppercrumb (https://coppercrumb.itch.io/cozy-office-workplace), used under the purchased licence. Re-composed for AgentAtrium.” |
| `app-ui` | `src/AgentAtrium.Web/**`, `web/src/app.css` | original | AgentAtrium contributors | MIT | none |

The office now uses the purchased Coppercrumb pack for floors, rugs, furniture and windows. The
characters, clock, plaques and state chrome remain AgentAtrium art. The raw pack is not
redistributed; only the composed scene assets are committed. `docs/ASSET_LICENCES.md` is the
registry, and `docs/OFFICE_ASSETS.md` carries the per-file hashes and modification record.

### 3.6 Attribution

- The application stays MIT. `LICENSE` is the repository licence.
- External assets that require attribution get an exact line in `THIRD_PARTY_NOTICES.md` and, when
  the licence requires it, a visible credit in the app (an About/Credits surface; not inside the
  canvas unless the licence demands it).
- The current Coppercrumb credit is in `THIRD_PARTY_NOTICES.md`, `docs/ASSET_LICENCES.md` and the
  runtime manifest even though the licence marks credit as appreciated rather than required.
- Do not bury an attribution in a commit message or a code comment only.

## 4. Desk layout rule

### 4.1 Invariants

The floor is a roster view, not a room with spare furniture.

1. **Desk count equals the agent roster count.** `desks.length === Snapshot.Agents.length` for
   every snapshot, including zero. Never a decorative desk, never a hot desk, never a "future
   hire" desk.
2. **Every agent has exactly one desk.** No agent is hidden, merged or drawn twice.
3. **Every desk has a name and a role** (section 4.4), plus the state chip.
4. **Desks grow by `DeskIndex`.** The layout is generated from the sorted roster, so adding an
   agent adds one desk at the next slot; removing an agent removes its desk. The layout is not a
   fixed eight-position map.
5. **No empty desk for a missing index.** A gap in persisted `DeskIndex` values does not create a
   gap on the floor; the floor packs the agents that exist.
6. **No fixed interactive cap.** The v1 "eight interactive desks, the rest in the sidebar"
   limitation is removed. If the roster is large, the floor grows and the camera fits; no agent
   is dropped from the canvas.

The v1 `DESK_COUNT = 8`, `DESK_POSITIONS[8]` and `drawEmptyRow()` / `OPEN DESK` row are deleted.
`docs/OFFICE.md`'s "decorative empty desk row" and "eight interactive desk positions" are v1
limitations, not v2 rules.

### 4.2 DeskIndex contract

- Persisted `DeskIndex` is 0-based, unique per project, and should be contiguous
  `0..Agents.Count-1`. The seed and the agent-creation path assign the next free value
  (`max + 1`); removing an agent compacts the remaining indexes in one write so the invariant
  holds.
- `DeskIndex` is the **order** and the **display number**: the plaque tag shows `DeskIndex + 1`
  (the board's "Desk 3" stays consistent).
- The renderer never rewrites persisted data. If it receives a duplicate or a gap, it still draws
  every agent exactly once:
  - order by `(DeskIndex, Name, Id)`;
  - duplicate indexes: both desks are drawn side by side and the sidebar shows a small
    "duplicate desk index" data warning. Do not merge, hide or renumber;
  - gaps: no filler desk. The agents are packed in order, and the tag keeps the persisted
    number. The warning names the gap.
- A snapshot with zero agents draws no desks and shows the copy `No agents on this floor yet.`
  in the floor centre and the sidebar empty state. It does not draw an empty pod.

### 4.3 Slot generation

Slots are generated, not hard-coded:

- A **pod** is 3 desks wide by 2 rows deep, six desks. Desk cell: 196 x 80 design px; horizontal
  gap 24 px; vertical row gap 128 px (the character and bubble live above the desk); pod gap
  64 px.
- Pod slot order is row-major: top-left, top-middle, top-right, bottom-left, bottom-middle,
  bottom-right. That is the `DeskIndex` order.
- Pods are placed left-to-right, then top-to-bottom, in the desk field below the social rooms.
  The first six agents form pod A; agents 6–11 form pod B; and so on.
- The world size is `max(1280, podsPerRow * podWidth + margins)` and grows downward as needed.
  Fit includes every pod. At large rosters the default Fit may require panning; the DOM mirror
  and the close-up remain the accessible full list.
- Aisles are kept clear: no plant, rug, chair or meeting furniture overlaps a desk, plaque or hit
  area. Hit areas for neighbouring desks must not overlap.
- Empty slots at the end of the last pod do not exist. The pod is sized to the agents it holds;
  it is not a six-cell board with blank desks.

### 4.4 Name and role plaques

Every desk renders:

```
+--------------------------------------+
| Ada                [ WORKING ]       |   name 8 px bold, chip right
| Programmer                           |   role 6-7 px, inkSoft
| D3                                   |   desk tag
+--------------------------------------+
```

- Name and role are always present, including when the agent is away on an idle action: the desk
  keeps the plaque, the monitor dims and the character is at the prop.
- Name and role are DOM-mirrored with their full text. Canvas truncation adds an ellipsis but
  never removes the role line; the tooltip and accessible name carry the full strings.
- The selected plaque turns lime but keeps dark text for contrast; the state chip stays readable.
- A desk with no agent is not drawn, so there is no "vacant" plaque state.

### 4.5 What the floor must never show

- `OPEN DESK`, `Available`, `Hot desk`, `Reserved`, `Future hire`.
- A desk for an agent that is not in `Snapshot.Agents`.
- A desk count that differs from the roster count, including after a filter or a search.
- An agent in the sidebar but not on the floor (or the reverse).
- A desk label that says only a state or only a number.

### 4.6 Tests for this rule

When implemented, tests must cover:

- `N = 0, 1, 2, 6, 7, 8, 12, 13, 24`: `desks.length === agents.length`; no `OPEN DESK` literal;
  every desk has name + role; every agent id appears exactly once.
- A gap (`DeskIndex` 0 and 3) and a duplicate (`DeskIndex` 1 twice): all agents drawn, warning
  present, no filler desk.
- Removing an agent removes exactly one desk and the remaining names/roles stay on their desks.
- At 1440 x 900 and 1024 x 768 the plaque name and role are rendered (text nodes or canvas text
  commands) and do not overlap the state chip.
- A zero-agent floor shows the empty copy and no desk geometry.

## 5. Idle action catalogue

### 5.1 Contract

Idle life is **presentation only**. It is a deterministic, seeded animation choice for an agent
whose persisted state is `Idle`. It is not a state, a task, an activity record, a meeting or a
model call.

Hard rules:

- Only `AgentState.Idle` agents are eligible. `Offline` gets the grey Zzz pose, not an idle action.
- The idle action is chosen on the client from the snapshot; it never calls `dotNet` to write,
  never calls `fetch`, never touches the supervisor, the queue, `CurrentTask`, `CostToday`,
  `AgentState` or `StateChangedAt`, and never emits a `RunEvent`.
- The persisted status shown in the sidebar, the plaque chip, the close-up and the DOM mirror is
  **Idle**, not "playing table tennis" or "at the coffee machine". The ambience is visual only.
- A real state change always wins. On `AgentState` or `StateChangedAt` change, cancel the action,
  restore the agent to its desk and render the new pose in the same frame. No cross-fade that
  leaves an agent in the kitchen while the chip says Working.
- The same snapshot produces the same action on every render and after a reload. No
  `Math.random()`, no time-of-day selection, no server call.
- Reduced motion keeps the seeded choice as a still prop/icon at the desk; it does not walk.

### 5.2 Seed and reset

```
seed = `${agent.id}|${agent.state}|${agent.stateChangedAt ?? "null"}`
index = fnv1a32(seed) % catalogue.length
```

- `agent.stateChangedAt` is the snapshot value serialised in UTC with millisecond precision, or
  the literal `null` when the snapshot has no timestamp. Two renders of the same snapshot produce
  the same string and therefore the same action.
- The action is fixed for the whole idle period. It may loop while the agent stays Idle; it does
  not re-roll every few seconds. A re-roll only happens when `AgentState` or `StateChangedAt`
  changes, which starts a new idle period.
- If the same idle period is restored after a reload, the same action returns.
- Animation phase may use elapsed local time for the walk/typing cycle; phase never influences
  selection.
- The seed does not use `CurrentTask`, cost or the wall clock. Those change for reasons unrelated
  to an idle period and would make the floor flicker.

### 5.3 Catalogue

Eight actions, selected by the seed:

| id | room / prop | what happens | nominal loop | pairing |
|---|---|---|---|---|
| `coffee-kitchen` | kitchen counter and coffee machine | Walk to the machine, pull a mug, pour, sip, carry the mug back. Steam prop. | 10–14 s | solo |
| `lounge-newspaper` | lounge sofa and newspaper rack | Sit, unfold the newspaper, read, turn a page, fold it, return. | 12–18 s | solo |
| `fridge-snack` | kitchen fridge | Open the fridge, take a snack, close the door, eat at the counter, return. | 8–12 s | solo |
| `table-tennis` | game corner table | Walk to the table, pick up a paddle, rally. A second Idle agent may play; otherwise a ball machine. | 12–20 s | second Idle agent or solo |
| `water-cooler` | kitchen water cooler | Fill a cup, drink, rinse, return. | 8–12 s | solo |
| `plant-watering` | lounge plant | Carry a watering can, water the plant, wipe a leaf, return. | 10–14 s | solo |
| `window-gaze` | wall window | Stand at the window, look out, stretch, return. | 8–14 s | solo |
| `desk-stretch` | at the desk | Stand, stretch arms and back, sit down again. No walking. | 6–10 s | solo |

The catalogue is a typed constant in the office module. Adding an action requires: a unique id, a
prop/room target that exists in the scene, an eligibility rule, a deterministic selection slot, a
reduced-motion still, and a test. The catalogue has no `meeting` or `standup` entry.

### 5.4 Table tennis with a second idle agent

This is the only social action, and it must not invent a person:

1. Resolve all Idle agents' seeded actions in one central pass, not per character.
2. Collect the agents whose seed is `table-tennis`, sorted by `(DeskIndex, Id)`.
3. Pair adjacent entries: 1st with 2nd, 3rd with 4th, and so on. Both must still be Idle. They
   walk to opposite ends of the table and rally.
4. If exactly one is left and another Idle agent exists, it invites the Idle agent with the
   nearest `DeskIndex` (tie by `Id`). Both play. The invitation is presentation-only and does not
   change the partner's persisted state; the partner's own seeded action is overridden for this
   idle period by the central pass.
5. If no other Idle agent exists, the leftover plays against the ball machine. The machine is a
   prop, never a character, and the plaque still says `Idle`; there is no fake agent name or
   bubble.
6. If either player's state or `StateChangedAt` changes, the rally ends immediately: the changed
   agent renders its real pose, the other returns to its desk and stays there for the rest of its
   idle period. No new partner is invented mid-rally.

The pairing result is deterministic from the roster and seeds, so a reload produces the same pair.

### 5.5 Presentation-only proof

The implementation must make this checkable:

- The idle module has no `fetch`, no `dotNet.invokeMethodAsync`, no `WebSocket`, no mutation of
  the state object.
- The test harness renders the office with two Idle agents, spies on `fetch` and `dotNet`, and
  asserts zero calls.
- The snapshot object is deep-frozen in the test; rendering must not throw and must not change it.
- The DOM mirror and sidebar still report `Idle`; no idle action name appears as a status.
- No `RunEvent` or `AgentState` row is written by the office. The office is read-only, as it is
  today.

### 5.6 Reduced motion and accessibility

- With `prefers-reduced-motion: reduce`: no walking, no page turns, no rally; the prop and a
  static state glyph appear at the desk. The seed is still chosen, so the scene is stable.
- The ambience is not announced as a state. The accessible row says `Idle`; the visual action is
  decorative and `aria-hidden`.
- Do not use flashing or rapidly changing props; a still frame must be unambiguous.

### 5.7 Tests for this rule

- The same agent id + state + `StateChangedAt` yields the same action over 100 evaluations.
- Changing `StateChangedAt` or the state yields a new evaluation; leaving `Idle` cancels the
  action within one render.
- No action id outside the catalogue is ever selected.
- Two Idle agents with table-tennis seeds pair deterministically and use only real roster ids.
- One Idle agent with a table-tennis seed uses the ball machine, not a fake agent.
- Reduced motion renders no travel.
- No writes/network calls during idle; state object unchanged.

## 6. Pose mapping from persisted AgentState

The pose is a pure function of `AgentCard.State`. There is no client-set state, no "looks busy"
override and no animation that outlives its state.

| `AgentState` | Pose | Animation | Office monitor | Chip | Selected bubble |
|---|---|---|---|---|---|
| `Offline` | Seated, slumped, grey palette; `Zzz` glyph. | Slow `Zzz` bob. | Off/dark. | `Offline` (slate). | None; if there is a persisted failure reason, the sidebar shows it, not the floor. |
| `Idle` | Seated at the desk or on the seeded idle action (section 5). | Coffee steam / action loop; 4–8 fps. | Dim, screen off tint. | `Idle` (slate). | None. |
| `Thinking` | Seated, hand near chin, violet accent. | Three floating violet dots, staggered. | Violet reasoning lines (abstract, not text). | `Thinking` (violet). | Dots only, no invented thought text. |
| `Working` | Seated at the keyboard, both hands on keys. | Typing hands, cursor blink on the monitor. | Lime lines + blinking cursor. | `Working` (lime). | Persisted `CurrentTask` title, if selected; otherwise no bubble. |
| `WaitingForApproval` | Seated, one hand raised, amber accent. | Hand held, slow amber pulse; no walking. | Amber status bar. | `Needs you` (amber). | `Waiting for approval` plus the persisted task title, if selected. |
| `Error` | Seated, head down or hand on the desk, red accent. | Short red flash on the monitor, then still. | Red status bar. | `Error` (red). | `Error` plus `TaskCard.LatestRun.FailureReason` when persisted; otherwise just `Error`. |
| `Done` | Seated or a brief stand-and-stretch, green accent. | One check draw, then a calm idle-at-desk. | Green check bar. | `Done` (green). | `Done` plus the persisted task title, if selected. |

Rules:

- The office monitor is state-coloured and abstract. It never prints invented terminal output.
  The close-up monitor (section 7) is the place for real run data.
- The bubble is selected-only (v1 behaviour), except the small state chip. Bubble text is escaped
  and bounded to two lines; the full title is in the tooltip and the accessible mirror.
- `StateChangedAt` only sets the animation phase: `elapsed = now - StateChangedAt`, clamped to
  `[0, 5 minutes]` for a pose loop. A null timestamp uses phase 0, not `Date.now()`.
- A state transition updates the chip, pose, monitor and bubble in the same render. The old
  idle action is cancelled, not finished.
- `Done` settles after a short celebration; it does not loop confetti or hide neighbouring desks.
- `Thinking` never shows raw chain-of-thought. The close-up shows the persisted reasoning summary
  or an explicit empty state.
- Unknown or unparseable state values fall back to the `Offline` visual and the accessible text
  `Unknown state`; never guess `Working`.

Tests: one render per state asserts the pose id, chip label, monitor tone and bubble text; a state
change from each state to every other state cancels the previous idle action and renders the new
pose; a null `StateChangedAt` does not call the wall clock.

## 7. The live desk

The live desk is the close-up of one agent at work. It answers "what is this agent doing right
now?" without leaving the office shell and without inventing anything.

### 7.1 Entry and exit

- **Entry:** a primary click on a **Working** agent — character, desk, monitor or plaque — selects
  the agent and opens the live desk. This is the required path.
- A click on an agent in any other state only selects it. The shared left team list selects the
  same agent; the close-up is only opened for a Working agent. The close-up's own no-session state
  is still honest when the run has no session.
- Keyboard: focus a desk in the DOM mirror and press Enter/Space. The same Working rule applies;
  the sidebar action is available for other states.
- **Exit:** `Back to office` (top left), `Esc`, or the browser's in-app back control if one exists.
  Return to the floor with the same camera, zoom, selection and scroll position. Focus returns to
  the agent's desk. Do not reload the page, do not switch to the board, do not lose the project.
- No new route is required. The live desk is a view state inside the office mode. If a deep link
  is added later, it must stay inside the same shell and the same snapshot; do not create a
  standalone page that bypasses `Home`.

### 7.2 Preserved shell and project context

The live desk does not replace the application chrome:

- The app header stays: brand, Board/Office/Runs nav, live badge, OpenCode status.
- A project strip stays visible: project name, branch, path, task count. It comes from the same
  `DashboardSnapshot`.
- The office toolbar becomes a context bar: `Back to office`, agent name/role, desk number, live
  badge, `Refresh` (manual), and the same `Fit`/zoom controls where they still make sense.
- The shared left project panel stays at `lg` and above, with the team list and the same
  read-state badge. The close-up stage replaces the floor stage, not the shell. Below `lg` the
  close-up is a single column; the header and project strip remain.
- The page title stays `AgentAtrium — Office`. The URL/project does not change.
- The board/office selection remains shared: opening a desk selects that agent in the board's
  model; going back keeps it selected.

### 7.3 Layout

Desktop (`lg` and above):

```
+ header (brand, nav, live, OpenCode) --------------------------------+
| project strip (name, branch, path)                                  |
+---------------------------------------------+-----------------------+
| Back to office                              | agent rail            |
| +-----------------------------------------+ | name, role, desk      |
| |            large monitor                | | state, changed at     |
| |  real run card, no fake terminal        | | current task          |
| +-----------------------------------------+ | cost today            |
| | character at the desk, name+role plaque | | run card              |
| +-----------------------------------------+ | project card          |
| transcript: Thinking | Tools | Messages | Images                 |
+---------------------------------------------+-----------------------+
```

- Monitor: 16:9, at least 480 px wide at 1440, centred above the character. A bezel, a stand and
  a soft screen glow; the glow colour follows the state, not a random hue.
- Character: the same sprite and pose as the floor, larger, at the same desk with the name+role
  plaque. No new art per state.
- Transcript: below the monitor, or to its right at very wide viewports. The four sections are
  collapsible; each has a count and an empty state. One scroll container, no nested scroll traps.
- Mobile: monitor, character, agent rail (collapsed to a summary), transcript, back button. Touch
  targets at least 44 px. The transcript is readable without horizontal scroll.

### 7.4 Monitor content

The large monitor is a **run card**, not a fake terminal:

- Agent: name, role, desk, state chip, `StateChangedAt` time.
- Task: the persisted current task title (or `No task linked`).
- Run: run id (short), status, attempt, started, elapsed, ended/duration, cost, tokens.
- Git: branch, short commit, worktree path (truncated in the middle, full in the title).
- Verify: command, exit code, duration, `verified` / `verify failed` / `no verify`.
- Latest evidence: the newest persisted `RunEvent` type and time, plus its command/target when the
  payload actually contains one (escaped, one line, 120 characters). Otherwise the type only.
- OpenCode: session id (short), health, active/paused read state.
- No scrolling terminal text, no invented command output, no shell prompt, no "AI is typing"
  unless the persisted run is actually active.

If there is no run or no session, the monitor shows the explicit no-run/no-session copy from
section 7.7 and a link to the board/run evidence. It never fills the screen with samples.

### 7.5 Transcript sections

All four sections are read-only. They are fed by the run detail and the OpenCode transcript for
that run's session. They never accept input and never send a prompt.

#### Thinking

- Show reasoning summaries / reasoning indicators that were actually persisted or returned by the
  adapter. Never raw chain-of-thought, hidden prompts or private model output.
- Prefer the persisted reasoning event/summary. If the adapter only has a reasoning indicator,
  show `Reasoning summary not stored.` rather than inventing text.
- If the run is active and the adapter has a live reasoning summary, mark it `live` and replace it
  with the persisted value when the run ends.
- Empty: `No reasoning summary recorded.`

#### Tool calls

- Show the persisted `RunEvents` of type `tool.*` (for example `tool.read`, `tool.edit`) in
  `(CreatedAt, Id)` order, and any live tool parts from the adapter.
- Each row: tool name/type, target (file/command/site) when present, status, start/end time, and a
  bounded result/error excerpt (2 KB, escaped, monospace).
- The persisted event wins over a live duplicate. A live-only row is marked `live, not yet
  persisted` until it becomes a row. Do not show the same call twice.
- A payload that only has a type shows the type and time; it never fabricates a target.
- Empty: `No tool calls recorded.`

#### Messages

- Show the persisted user prompt (`RunDetail.PromptText`) and the assistant messages from
  `GetMessagesAsync`, with role labels, timestamps and escaped text. This is evidence, not a chat:
  no composer, no send button, no retry, no interrupt.
- Cap each message at 8 KB in the view with `Show more`; cap the section at 100 messages; the full
  transcript remains on `/runs/{id}`.
- Do not show raw user secrets that the page did not already show; the view is read-only, requires
  the first-party cookie session (`docs/AUTH.md`) and stays on the LAN/VPN.
- Empty: `No transcript messages recorded.`

#### Generated images

- Show only images that the run actually produced:
  - file/image parts returned by OpenCode for the session, or
  - persisted run-event artifact references to files written inside the run worktree.
- The server validates the path (inside the run worktree or the run evidence directory), the MIME
  type (PNG, JPEG, WebP), the size (5 MB per image, 24 per run) and a SHA-256. It serves a
  content-addressed copy with `X-Content-Type-Options: nosniff`; it never proxies an arbitrary
  URL and never serves SVG or HTML.
- Thumbnail + full-size + download. Alt text comes from the message/tool context; if there is no
  context, use `Generated image from run {short id}`. Do not invent a description.
- Persist a bounded copy as run evidence **before** the worktree is pruned, so an approved run
  keeps its images. If the worktree was pruned before persistence, show
  `This image is no longer available (the run worktree was pruned).`
- Empty: `No generated images recorded for this run.`

#### Current adapter gap

The present `IOpenCodeRunApi.GetMessagesAsync` projects only `id`, `type`, `text`, `time`,
`outcome` and `error`; it does not expose message parts, tool details, reasoning summaries or file
attachments. The live desk therefore needs an adapter read-model extension before Thinking, Tool
calls and Generated images can show live data. Until that lands:

- show the persisted `RunDetail.Events`, `PromptText`, `Summary`, `DiffStat` and verify evidence;
- show the explicit empty states above for the sections that have no data;
- do not fake a transcript from the prompt or from the summary;
- do not ship a screenshot or a demo image as a placeholder.

This is a documented implementation dependency, not a reason to invent content.

### 7.6 Bounded polling

The live desk is live, not a busy loop:

| Data | When | Interval | Stop | Bound |
|---|---|---|---|---|
| `DashboardSnapshot` | always, via `Home` | 3 s (existing `RefreshInterval`) | page unload | one in flight |
| run detail | close-up open, run active | 3 s | terminal, close, tab hidden, read error | one in flight |
| transcript | close-up open, run active, session id present | 3 s | terminal, close, tab hidden, OpenCode offline | 100 messages, 200 events |
| generated images | on open and when the message/event count grows | 5 s | close, terminal, no session | 24 images, 5 MB each |

- Consecutive failures back off 3 s → 6 s → 12 s → 24 s → 30 s, reset on success. Every request has
  a 15 s timeout and a `CancellationToken` cancelled on close/dispose.
- Pause when `document.visibilityState === "hidden"`; on visible, do one immediate refresh, then
  resume. Pause when the circuit is disconnected (`offline`) or `OpenCode.IsOnline` is false.
- After 30 minutes of an active run, drop to a 15 s poll and show a `Refresh` button; do not poll
  forever at 3 s.
- No overlapping requests. No new SSE stream, no new background service and no second dashboard
  read. The existing `Home` timer remains the only snapshot poll.
- Selecting a different agent cancels the previous run/transcript poll before starting the next.

### 7.7 Offline, error and no-session honesty

Every state has explicit copy. No state is filled with demo data, a spinner that never resolves,
or an optimistic success.

| Condition | Copy | What is shown | What is not shown |
|---|---|---|---|
| First transcript read | `Reading run evidence…` | Skeleton that is visibly a placeholder | Fake messages or terminal lines |
| No run linked to the agent | `No run linked to this agent.` | Agent identity and project context; link to the board | An empty monitor pretending to be live |
| Run has no OpenCode session | `No OpenCode session was recorded for this run.` | Persisted prompt, summary, events, verify, diff | A transcript reconstructed from the prompt |
| OpenCode offline | `OpenCode offline — persisted run evidence only.` | Persisted run detail and events | Live thinking/tool/image sections; a retry storm |
| Session gone (404) | `This session is no longer available in OpenCode.` | Persisted run detail and events | Recreating a session or inventing a transcript |
| Run detail read fails | `Run evidence could not be read.` + `Retry` | The error and the agent/project context | Partial invented evidence |
| Snapshot paused | `Paused — last good snapshot from HH:mm:ss.` | Last good snapshot, marked stale; no `Live` badge | A live claim or a new transcript poll |
| Circuit disconnected | `Desk offline.` | Last state and a reconnect hint | Polling, fake live dots |
| Agent left the snapshot | `This agent is no longer in the current snapshot.` | Back to office | A stale close-up pretending to be current |
| Run terminal | `Run succeeded/failed/timed out at HH:mm:ss.` | Frozen evidence + manual `Refresh` | A typing indicator |
| Thinking empty | `No reasoning summary recorded.` | The section empty state | Invented reasoning |
| Tools empty | `No tool calls recorded.` | The section empty state | A sample timeline |
| Messages empty | `No transcript messages recorded.` | The section empty state | The prompt relabelled as a reply |
| Images empty | `No generated images recorded for this run.` | The section empty state | A stock or demo image |
| Image pruned | `This image is no longer available (the run worktree was pruned).` | The metadata, if persisted | A broken image icon alone |

The close-up's live badge is the page's `LiveState`: `live`, `paused`, `unknown` or the local
`offline`. It never invents `live`. A paused snapshot is not a close-up failure; it is the same
honest pause as the board and the floor.

### 7.8 Same DashboardSnapshot

The close-up is a projection of the same read, not a second dashboard:

- `Home` owns `_snapshot`, `_lastGoodAt`, `LiveState`, `_selectedAgentId` and the 3 s timer. It
  passes the same `Snapshot`, `SnapshotAt`, `LiveState` and selection to the office and to the
  close-up.
- The close-up resolves the agent from `Snapshot.Agents` by id. The run comes from the same
  snapshot. The contract is an additive nullable `AgentCard.ActiveRunId`, populated by the
  existing `IDashboardService` query from data it already loads: it is a field on the existing
  `DashboardSnapshot`, not a second snapshot type and not a second read. A legacy or older
  snapshot without the field falls back to the `Running` task for that agent with the newest
  `LatestRun.StartedAt` (tie by task id), then the newest persisted `LatestRun` for that agent,
  then no run. The fallback is only for compatibility; the explicit id is the contract.
- `IRunQueryService.GetAsync(runId)` is a detail read for the id the snapshot already named. It is
  not a dashboard snapshot and it cannot introduce a different agent or project.
- The transcript call uses `RunDetail.OpenCodeSessionId`. If it is null, no call is made.
- Project name, branch, path, agent state, `StateChangedAt`, current task and cost come from the
  snapshot. The run card's status/attempt/commit/verify come from the run detail that matches the
  snapshot's run id.
- A snapshot refresh updates the close-up in place. If the agent or run disappears, the honesty
  state wins (section 7.7); the view does not pin stale data as if it were current.
- A selection or read-state change must not remount the canvas/close-up; update in place, as v1
  does with `update(state)` and `setSelection(id)`.

### 7.9 Read-only and security

- The live desk is read-only: no composer, no prompt send, no interrupt, no approve/reject, no
  merge, no prune. Those actions stay on the board and `/runs/{id}`.
- No new write endpoint is introduced for the close-up. If the implementation adds an image
  endpoint, it is a read-only, allowlisted artifact endpoint with the validation in section 7.5.
- Transcript text is escaped and rendered as text; no raw HTML, no `dangerouslySetInnerHTML`
  equivalent, no remote iframes. Links, if any, are http(s) and open with `rel="noreferrer"`.
- Images are local, content-addressed and served with `nosniff`; no CDN, no third-party
  thumbnailer, no external URL that could leak a private run.
- The view follows the first-party cookie boundary in `docs/AUTH.md`: an anonymous page request is
  redirected to `/login` and an anonymous API call returns `401`. An operator must not expose the
  close-up publicly without the configured HTTPS cookie policy and the documented sign-in.

### 7.10 Tests for the live desk

- Clicking a Working agent opens the close-up; clicking an Idle agent only selects it; the sidebar
  action is available only when a persisted run/session exists.
- Back and `Esc` return to the floor with the same camera, zoom and selection; the header, project
  strip and page title are unchanged; the board selection is unchanged.
- The close-up receives the same `DashboardSnapshot` instance/values as the floor (assert project,
  agent state, current task, cost and run id); it does not call `IDashboardService` again.
- The run detail is fetched once for the snapshot run id; the transcript once for its session id;
  a null session id makes no transcript call.
- Polling: 3 s cadence, one in flight, stops on terminal/close/hidden/offline, backoff on failure,
  and no call after 30 minutes at the fast cadence.
- Each honesty state renders its exact copy and no invented content (persisted events only).
- Generated images: only allowlisted MIME/size/path, hash matches, no SVG/HTML, pruned image shows
  the explicit copy, empty state when none.
- The close-up has no send/interrupt/approve controls.
- `prefers-reduced-motion` and the DOM mirror keep the close-up usable without animation.

## 8. Implementation sequence (after approval)

1. **Layout and plaques**: replace the fixed desk array and `drawEmptyRow` with generated pods;
   add the role line and desk tag; delete `OPEN DESK`. Add the desk-count tests.
2. **Idle engine**: typed catalogue, FNV seed, central resolution, table-tennis pairing,
   reduced-motion fallback. Add the determinism/no-write tests.
3. **Pose mapping**: one pose table, state-change cancellation, bubble/monitor rules. Add the
   per-state tests.
4. **Live desk shell**: in-place view state, header/project preservation, monitor run card,
   back/Esc focus return, same-snapshot plumbing.
5. **Data plumbing**: `ActiveRunId` in the existing snapshot read; run detail by id; transcript
   by session id; honesty states and bounded polling.
6. **Adapter extension**: reasoning summary, tool parts, file/image parts; persist bounded image
   evidence before worktree prune; serve the read-only artifact endpoint. Until this lands, keep
   the explicit empty states.
7. **Meeting label**: apply the copy and the no-interaction rule from `docs/MEETING.md`.
8. **Polish**: 1440/1024 screenshots, contrast, reduced motion, DOM mirror, keyboard, performance.

Do not start step 6 by adding a schema or endpoint without the security review; the image
endpoint is a read surface over potentially private run output.

## 9. Acceptance criteria for v2

- [ ] Every snapshot renders exactly one desk per agent, at every roster size, with no decorative
      or empty desk and no `OPEN DESK`.
- [ ] Every desk shows the agent's name and role (and a separate state chip) at 1440 x 900 and
      1024 x 768; the DOM mirror carries the full strings.
- [ ] The office has no eight-desk cap and never hides an agent that is in the snapshot.
- [ ] Every asset is original or has a registry row with source, author, licence, attribution and
      hash; AGPL, non-commercial and My Virtual Office assets are rejected by policy.
- [ ] Idle actions are seeded, deterministic across reloads, reset on `AgentState` or
      `StateChangedAt` changes, and presentation-only (no writes, no network, no state change).
- [ ] The catalogue includes coffee/kitchen, lounge/newspaper, fridge, table tennis with a second
      Idle agent, and at least two more actions; table tennis never invents an agent.
- [ ] Every pose is a function of persisted `AgentState`; no client-invented working/thinking
      state and no raw chain-of-thought.
- [ ] Clicking a Working agent opens the live desk close-up with the real monitor and the four
      transcript sections; back returns to the office with the shell, project, camera and
      selection preserved.
- [ ] The close-up uses the same `DashboardSnapshot` as the board and floor; the run detail and
      transcript are keyed by ids from that snapshot.
- [ ] Polling is bounded (3 s snapshot, 3 s active run/transcript, one in flight, backoff, stop on
      terminal/close/hidden/offline, 30-minute slow-down).
- [ ] Offline, error, no-session, paused, gone and empty-section states have exact copy and show
      persisted evidence only.
- [ ] The meeting room is labelled decoration with the copy from `docs/MEETING.md`; no meeting
      state, count, attendee or history is invented.
- [ ] `dotnet build AgentAtrium.slnx` and the repository test suite stay green.

## 10. Open questions

- **DeskIndex compaction on delete**: the recommendation is a single server-side write that
  renumbers the remaining agents, with an audit event. Until then the renderer packs gaps without
  renumbering. Decide before the first delete-path change.
- **Large rosters**: at what N does the default Fit stop being legible? The recommendation is to
  keep every desk and rely on pan/zoom plus the DOM mirror, not to introduce a floor selector or
  hide agents.
- **Bundled pixel font**: the recommendation is no external font in v2. If one is added, it needs a
  registry row and an OFL/CC0 licence; the canvas must not depend on a network font.
- **Generated image retention**: the recommendation is to persist a bounded, content-addressed
  copy as run evidence before prune, not to keep whole worktrees. Decide the retention period
  with the budget/storage policy.
- **Deep link**: the recommendation is no new route in v2. If a route is added later, it must use
  the same `Home` shell and the same snapshot, and it must not become a second office.
- **Idle ambience in the sidebar**: the recommendation is no. The sidebar reports persisted
  `Idle`; the ambience stays visual and `aria-hidden`.
