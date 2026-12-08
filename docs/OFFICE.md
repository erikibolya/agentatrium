# Pixel office

Status: **integrated into Home** as the Office tab. `/office-preview` remains a standalone
preview of the same component for layout work and for links that already point at it. There is
only one office implementation.

The floor uses **AgentAtrium Office Pack v2**. The room layout, desks, plaques, state chrome and
characters are original AgentAtrium work; the floors, rugs, furniture and windows are composed from
the purchased **Cozy Office & Workplace** pack by Coppercrumb and credited in
[THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md). The source, licence, attribution and file
hashes are in [OFFICE_ASSETS.md](OFFICE_ASSETS.md) and [ASSET_LICENCES.md](ASSET_LICENCES.md). The
meeting room is decoration; see [MEETING.md](MEETING.md).

The first floor's coordinates are frozen in [OFFICE_LAYOUT.md](OFFICE_LAYOUT.md): the 1440 x 810
canvas, the six desk slots, the meeting room, the shared approval desk for the human review gate,
the status rings, the hit targets, the responsive/accessibility rules and the tests that pin them.
Where an older document disagrees with it about geometry, the layout contract wins for the
implemented floor; the one-desk-per-agent invariant in
[OFFICE_V2_SPEC.md](OFFICE_V2_SPEC.md) section 4.1 always wins over a layout wording.

## Components

- `Components/Pages/Home.razor` — owns the board/office mode, `IDashboardService` reads, the
  `PeriodicTimer`, the last-good snapshot, `live|paused|unknown` read state and shared selection.
  Board and Office render the same `ProjectPanel` on the left; in office mode only the board and
  run-detail sidebars are hidden and `PixelOfficeView` fills the rest under the shared header.
- `Components/Dashboard/ProjectPanel.razor` — the one left project/team/loop panel (320 px):
  project card with the honest read-state badge, the team list with shared agent selection, the
  real `LoopPanel` and the OpenCode card. Board and Office render this same component.
- `Components/Layout/AppHeader.razor` — the one fixed-height header used by Board, Office, Runs and
  the run detail: brand, `AppNavigation`, project switcher, GitHub and account block.
- `Components/Office/PixelOfficeView.razor` — canvas host, lifecycle bridge, bottom toolbar
  (Fit, zoom and live state), the accessible desk roster and the decoration legend. It is
  canvas-only; it owns no project panel and no navigation links. Parameters: `Snapshot`,
  `SnapshotAt`, `LiveState`, `SelectedAgentId`, `OnSelectAgent`.
- `Components/Office/OfficeDisplay.cs` — labels and Tailwind tones shared by the panel, toolbar,
  desk and preview.
- `Components/Office/OfficeFloor.cs` — deterministic floor model: one desk per agent, desk grid
  row/column, state pose and the seeded idle plan.
- `Components/Office/DeskView.razor` — the live desk close-up for one persisted agent.
- `Components/Pages/OfficePreview.razor` — `/office-preview`, the same `PixelOfficeView`, the same
  `AppHeader` with a `Preview` badge, the same shared left project panel and the same read
  contract: first-failure screen, empty database screen, paused last-good snapshot.
- `Components/Pages/OfficePage.razor` — `/office`, the shared navigation entry point. It renders
  `Home` with `InitialView="office"`; there is still one board/office implementation.
- `Components/Layout/AppNavigation.razor` — Board / Office / Runs on every page. It always renders
  the same anchors; on Home, Board and Office prevent the default navigation and switch in place.
- `web/src/office-pixel.ts` — asset scene, sprites, camera, input and JS payload consumption.
  Bundled by `npm run build:js` to `wwwroot/js/office-pixel.js`.
- `web/src/office-assets.ts` — the runtime sprite and animation-sheet list, mirrored by the
  manifest and checked by the Node asset test.
- `web/src/office-animation.ts` — stepped 4–8 fps frame timing and reduced-motion freeze.
- `web/src/office-idle.ts` — presentation-only idle slot selection, the state→pose table and the
  activity/sprite mapping.
- `web/tools/import-coppercrumb-assets.py` — composes the v2 scene assets from the purchased
  Coppercrumb pack. The raw pack stays outside the repository.
- `web/tools/generate-office-assets.py` — legacy v1 procedural generator for the fallback art.
  The v2 scene uses only its `--characters-only` path, which writes `characters.png` and nothing
  else. Do not run the default path over the v2 assets; it would revert the pack composition.

The old `OfficeView.razor`, `web/src/office.ts`, `wwwroot/js/office.js` and
`OfficeViewRenderingTests` are removed. There is no second canvas path.

## JS contract

The module exports `init(elementId, state, dotNetRef)`, `update(state)`, `setSelection(id)`,
`zoomIn()`, `zoomOut()`, `fit()` and `destroy()`.

The state payload is built only from the persisted `DashboardSnapshot`:

- `projectName`, `selectedAgentId`, `liveState`, `snapshotAt`;
- `agents`: `id`, `name`, `role`, `state`, `task`, `deskIndex`, `color`, `initials`,
  `stateChangedAt`;
- `desks`: exactly one entry per agent, ordered by `deskIndex` (then id), with `seat`, `row`,
  `column`, `deskIndex`, `agentId`, `name`, `role`, `state`, `atDesk`, `pose`, `task` and `idle`;
- `meeting`: `{ id, label, decoration: true, note }`, the decoration contract from
  [MEETING.md](MEETING.md).

An `idle` plan is `{ seed, epochMilliseconds, slotSeconds, partnerAgentId, slots[] }`, where a
slot is `{ id, label }`. It exists only for agents whose persisted state is `Idle`. The plan is
derived from the stable agent id, the persisted state and the persisted `StateChangedAt` epoch; it
is presentation-only and never changes a task, run, meeting or agent state.

No run history, fake activity or demo data enters the canvas. Persisted run evidence lives on the
board detail sidebar, the office left panel's OpenCode card and `/runs/{id}`, never on the canvas.

## Scene and behaviour

- The room shell, floor tiles, rugs, wall tiles, furniture, doors, machines, desk props and
  characters are loaded from `wwwroot/office/*.png` with nearest-neighbour scaling. The walls,
  floors, rugs, windows, doors, furniture, machines, props and animation strips are composed from
  the credited Coppercrumb pack; the characters, clock, plaques and state chrome are AgentAtrium
  art. The canvas still draws only labels, selection rings, chips and the optional empty-state
  fallback.
- The scene contains a lounge (bookshelf, sofa, coffee table, plant), a kitchen (counter, coffee
  machine, fridge, vending machine, water cooler, copier), a recreation corner with a
  table-tennis table and server rack, a meeting room and plants. The meeting room is visibly
  labelled `MEETING · DECORATION`, with a `Meeting room · decoration` legend in the view chrome
  and an accessible decoration note. Doors sit at the room thresholds and the corridor entrance;
  they are decorative only.
- Every desk carries its props: a single or dual monitor chosen stably from the agent id,
  keyboard, mouse pad, mug, pen cup, phone and papers. The monitor is tinted by the persisted
  state (off/dim/violet/amber/red/green); a Working agent gets the pack typing strip on a single
  monitor and the dual-work strip on a dual monitor.
- **Stepped ambience at 4–8 fps.** Working monitors step at 6 fps, the coffee machine at 5 fps
  while a visible idle activity is at the coffee slot, the water cooler at 4 fps while a visible
  idle activity is at the water slot, and the copier and server rack run at 4 fps as low-rate
  continuous ambience. Under `prefers-reduced-motion: reduce` every strip freezes on frame 0, idle
  agents stay in a still pose, and the scene keeps its state colours.
- **Exactly one desk per agent, no empty desks.** Desks are ordered by `AgentCard.DeskIndex` and
  laid out in up to four columns; the grid wraps into another row as the roster grows (8 agents =
  2 rows, 12 agents = 3 rows). There is no decorative empty desk row and no `OPEN DESK` card.
- Every desk shows the agent name and role on its apron. The canvas may truncate long text at a
  readable width; the full persisted name, role and state are also in the `sr-only` desk roster
  (`data-testid="office-floor-roster"`) for assistive technology and tests.
- Persisted-state poses: Working alternates two typing frames, Thinking uses the thinking frame,
  WaitingForApproval raises a hand, Error uses the distinct hands-on-head red-alert pose, Done uses
  the green-check frame, Offline stays at the desk in the slumped `Zzz` pose, and Idle uses the idle
  plan. Working, thinking, waiting, error, done and offline agents stay at their desks. No state is
  inferred from activity.
- **Deterministic idle life.** The `Idle` plan is seeded by the stable agent id plus the persisted
  state epoch. Its slots include coffee in the kitchen, newspaper in the lounge, the fridge, the
  water cooler and the window; table tennis appears only when a second idle agent exists, paired
  with that agent at the same slot. The plan resets when `AgentState` or `StateChangedAt` changes.
  Idle characters leave the desk to animate these presentation-only actions; the desk, name plaque
  and state chip remain in place. The kitchen coffee machine and water cooler strips follow the
  visible idle slot, so the ambience never claims work.
- Selected agents get a pulsing lime ring, a marker and an accessible selection strip with the
  persisted task (or `No current task`). Clicking the canvas or the shared left team panel selects
  the same agent. The canvas never invents a task title, run result, meeting or work state.
- **Approval desk.** The bottom-right review nook carries the shared human review gate, not an
  agent desk. Its only source is `Snapshot.Tasks.Count(Status == Review)` from the same snapshot as
  the board; the copy is `{N} in review` above zero, `No tasks in review.` at zero, and the exact
  paused/offline/no-read variants. The desk is anchored 32 px below the grown desk field
  (`y = max(680, deskFieldBottom + 32)`) and the world height grows to `max(810, y + 130)`, so a
  third or fourth desk row pushes it down instead of drawing over it. A click or `Enter` selects
  the desk and offers `Open board review`; it never approves, rejects, merges, writes or
  auto-selects a task. The canvas hides the numeral when no read has completed.
- **State rings.** Every persisted `AgentState` has one documented ring around the character and
  one chip label/glyph: Offline is a dashed grey ring, Idle a low-alpha grey ring, Thinking violet
  with three staggered dots, Working lime, WaitingForApproval amber with a 2 s double-line pulse,
  Error a 1 px/50% outer plus 2 px inner line with one 300 ms entry flash, and Done green with one
  400 ms check draw. The lime selection ring is drawn last and stays on top; reduced motion freezes
  every pulse, flash and check at its resting frame. The chip label, glyph, pose and DOM state word
  always carry the state, so it is never colour-only.
- **Hit targets.** Desk, plaque, chip, character and selected bubble are separate half-open,
  layer-ordered rects; the plaque wins over a lower-row character, and the approval desk wins over
  anything behind it. The meeting room and unused seats have no target.
- **Type floor.** The 1440 x 810 floor is a spatial overview. The v1 12 px canvas-type floor was
  retired with the shorter 26 px design font; at the 1024 fit the 10 px plaque type is about 6 px.
  The `sr-only` roster and the shared left panel are the readable text surface, per
  `OFFICE_LAYOUT.md` 6.1.
- Wheel zoom, drag pan, Fit, +/− and resize are handled by the module. The canvas starts fitted.

## Real data only

The office reads the same `DashboardSnapshot` as the board and shows:

- project name, branch, path and task counts;
- agent names, roles, initials, colours, desks, states and current tasks;
- latest tasks with their newest persisted `TaskCard.LatestRun` on the board detail sidebar and
  `/runs/{id}`: run status, attempt, verify badge (`verified` / `verify failed` / `no verify`),
  branch, short commit, failure reason and a link to the run page;
- OpenCode health, message and active session count;
- supervisor in-memory status and the real `LoopPanel` Start/Pause/Resume/Stop, queue depth and
  persisted loop state.

The shared left panel shows the project card, team, supervisor and OpenCode. The office body has no
second feed, no leaderboard, meetings feed, chat, standup or invented activity.

There is no demo fallback. `IDashboardService` returns `null` for an empty database, throws for a
failed read, and never substitutes rows. A task without a run says `No run yet`. Empty agents,
tasks and project states are explicit. The office and its panel have no leaderboard, meetings feed,
chat, standup, achievements or invented activity.

## Live and paused

`Home` computes `LiveState` from the last read:

- `live` after a successful read with a snapshot time;
- `paused` when the last refresh failed; the last good snapshot stays on screen with the error
  banner;
- `unknown` before any successful read or for an empty database.

The shared left panel badge, the canvas toolbar badge and the canvas wall sign all use that state.
A paused board never claims Live. The component also updates the canvas when only `LiveState`
changes, so a failed refresh reaches the scene without a new snapshot.

## Testing

- `HomeLiveRenderingTests` — office full-bleed with the shared left panel, board sidebars hidden,
  shared canvas selection, paused state reaching the canvas and the office refresh preserving the
  board selection.
- `ShellLayoutRenderingTests` — Board and Office render the identical left panel, the office has no
  right project panel, the header markup/geometry is identical on Board/Office/Runs/run detail and
  switching views does not move the header or project controls.
- `PixelOfficeViewRenderingTests` — one init with the payload/live state, update on snapshot or
  live-state changes, `setSelection`, JSInvokable click, zoom/Fit/back callback, destroy on dispose,
  one desk per agent for 0/1/8/12 agents, no empty desks, ordered wrapping rows, full name/role in
  the roster, deterministic idle plans, idle reset on state epoch, paired table tennis only with a
  second idle agent, solo activities, non-idle agents at their desks with persisted state, no
  invented task/run/meeting payload, and the meeting decoration label.
- `ApprovalDeskRenderingTests` — the approval desk is not an agent desk for 0/1/6/12 agents, the
  six-agent floor renders six desks plus one approval desk and the meeting record, the review count
  is `Review` tasks only (0 and 3), the exact empty/paused/offline/no-read copy, the no-read payload
  hides the numeral, and the click selects and opens the board without writing.
- `OfficeRingContractTests` — every `AgentState` has its documented ring, chip label and glyph, the
  ring legend dialog renders every state plus the lime selection, and the lime selection ring stays
  on top.
- `OfficeRingLegendDialogTests` — the shared left panel no longer carries the ring legend, the
  office info button (`aria-label="Status ring legend"`) opens the complete dialog outside the
  panel, and the dialog closes by button, Escape and backdrop with focus returned to the trigger.
- `web/test/office-geometry.test.mjs` — the six slot rectangles, the plaque/character/desk hit
  order, the 12-agent approval-desk growth and disjoint hits at 1024/1440, the non-clickable
  meeting room and empty seats, the bubble suppression, the seven ring contracts including the
  Error flash and Done check, the shared one-shot/pulse helpers the renderer actually calls, and
  the documented retirement of the 12 px canvas type floor.
- `HomeDeskNavigationTests`, `DeskTranscriptServiceTests`, `DeskTranscriptClientTests` and
  `DeskViewRenderingTests` — the live desk navigation, persisted session read, transcript
  projection, honest offline/error/no-run/no-session states and bounded polling.
- `OfficePreviewPageTests` — the preview route, the canvas-only office body, empty database, first
  read failure and paused last-good update.
- `OfficeAssetManifestTests` — the v2 pack name, credit, file dimensions and SHA-256 for every
  committed scene sprite, the exact PNG inventory (no loose pack files), the six animation strips
  and their 4–8 fps frame metadata, the 17 character poses including Offline and Error, every
  sprite and animation referenced by `office-pixel.ts`, and the seven-state/six-activity pose map.
- `web/test/office-assets.test.mjs` — the runtime sprite list, manifest hashes and every
  sprite/animation name referenced by `office-pixel.ts`; no raw pack file is committed.
- `web/test/office-state.test.mjs` — all seven persisted states map to a visible pose, Offline and
  Error are distinct, and all six idle activities keep their frames.
- `web/test/office-animation.test.mjs` — stepped frame advance/wrap, 4–8 fps clamping and the
  reduced-motion first frame.
- `UiPolishContractTests` — the palette/typography doc, generated CSS tokens, canvas dimensions,
  split hit regions and the `/office` route.
- `web/test/office-geometry.test.mjs` — the shipped 1440x810 layout, real click resolution per pod
  (plaque, character, desk and chip), no row or hit-rect overlap, the ring/plaque bounds and the
  1024/1200/1280/1440 effective type scale.

The JS bundle is built by esbuild; the repository has no separate TypeScript type-check
dependency. CI verifies `wwwroot/app.css` and `wwwroot/js/office-pixel.js` exist after the build.

## Limitations and follow-up

- The floor draws every agent in the roster and wraps into more rows. Very large rosters will
  eventually shrink the fitted scene; a paged/zoomed overflow view is a later improvement.
- The shared left panel is hidden below the `lg` breakpoint; the canvas, toolbar and the
  `LoopPanelDrawer` doorway remain.
- The 16:9 scene is pillarboxed on wider viewports (height-constrained with side margins);
  taller/narrower viewports letterbox it vertically.
- Run evidence lives on the board detail sidebar, the left panel's OpenCode card and `/runs/{id}`;
  the office body is canvas-only.
- Visual regression coverage for the canvas is still planned; the asset generator and payload
  assertions keep the current scene deterministic.

## Desk close-up

Clicking a `Working` agent (canvas or shared team list) switches `Home` to `DeskView` for that same
persisted agent. The app header, project context and the same `DashboardSnapshot` stay in place; the back
button returns to the office with the shared selection intact.

`DeskView` reads `IDeskTranscriptService`, which selects the agent's newest active persisted `Run`
(`Starting`, `Running` or `WaitingForApproval`) by `AgentInstanceId` and reads only that row's
`OpenCodeSessionId`. The OpenCode adapter normalizes user/assistant messages, reasoning/thinking,
tool calls with their reported status and generated images that carry a real URL or path. Image
parts without a usable source render an explicit unavailable state.

The view is honest about its data: no active run, no session id, an unknown session, an offline
OpenCode, a paused board and a protocol error are separate states. Polling runs only while the desk
is visible and OpenCode is online, and it stops on back, dispose or an offline snapshot. The newest
40 messages are shown; the client bounds the request and never fabricates a session or content.
