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
  In office mode the board's project and run-detail sidebars are hidden and `PixelOfficeView`
  fills the space under the app header.
- `Components/Office/PixelOfficeView.razor` — canvas host, lifecycle bridge, bottom toolbar, the
  accessible desk roster, the decoration legend and the office sidebar. Parameters: `Snapshot`,
  `SnapshotAt`, `LiveState`, `ProjectId`, `SelectedAgentId`, `OnSelectAgent`, `OnBackToBoard`.
- `Components/Office/OfficeSidebar.razor` — dark floor sidebar with the read-state badge, counts,
  agents, project, latest tasks with persisted run evidence, system cards and `LoopPanel`.
- `Components/Office/OfficeDisplay.cs` — labels and Tailwind tones shared by the sidebar.
- `Components/Office/OfficeFloor.cs` — deterministic floor model: one desk per agent, desk grid
  row/column, state pose and the seeded idle plan.
- `Components/Office/DeskView.razor` — the live desk close-up for one persisted agent.
- `Components/Pages/OfficePreview.razor` — `/office-preview`, the same `PixelOfficeView` and the
  same read contract: first-failure screen, empty database screen, paused last-good snapshot.
- `Components/Pages/OfficePage.razor` — `/office`, the shared navigation entry point. It renders
  `Home` with `InitialView="office"`; there is still one board/office implementation.
- `Components/Layout/AppNavigation.razor` — Board / Office / Runs on every page. On Home the first
  two switch in place; on the runs pages they link to `/` and `/office`.
- `web/src/office-pixel.ts` — asset scene, sprites, camera, input and JS payload consumption.
  Bundled by `npm run build:js` to `wwwroot/js/office-pixel.js`.
- `web/src/office-idle.ts` — presentation-only idle slot selection and activity/sprite mapping.
- `web/tools/import-coppercrumb-assets.py` — composes the v2 scene assets from the purchased
  Coppercrumb pack. The raw pack stays outside the repository.
- `web/tools/generate-office-assets.py` — legacy v1 procedural generator for the characters and the
  fallback art. Do not run it over the v2 assets; it would revert the pack composition.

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

No run history, fake activity or demo data enters the canvas. The HTML sidebar renders run
evidence separately from `TaskCard.LatestRun`.

## Scene and behaviour

- The room shell, floor tiles, rugs, furniture and characters are loaded from
  `wwwroot/office/*.png` with nearest-neighbour scaling. The floors, rugs, furniture and windows
  are composed from the credited Coppercrumb pack; the characters, clock, plaques and state chrome
  are AgentAtrium art. The canvas still draws only labels, selection rings, chips and the optional
  empty-state fallback.
- The scene contains a lounge (bookshelf, sofa, coffee table, plant), a kitchen (counter, coffee
  machine, fridge, vending machine, water cooler), a recreation corner with a table-tennis table,
  a meeting room and plants. The meeting room is visibly labelled
  `MEETING · DECORATION`, with the required legend `Rooms are decoration. Coordination happens in
  tasks and review.` in the view chrome and an accessible decoration note. The room has no hit
  target and never becomes a meeting record.
- **Exactly one desk per agent, no empty desks.** Desks are ordered by `AgentCard.DeskIndex` and
  laid out in up to four columns; the grid wraps into another row as the roster grows (8 agents =
  2 rows, 12 agents = 3 rows). There is no decorative empty desk row and no `OPEN DESK` card.
- Every desk shows the agent name and role on its apron. The canvas may truncate long text at a
  readable width; the full persisted name, role and state are also in the `sr-only` desk roster
  (`data-testid="office-floor-roster"`) for assistive technology and tests.
- Persisted-state poses: Working alternates two typing frames, Thinking uses the thinking frame,
  WaitingForApproval and Error raise a hand, Done uses the green-check frame, Offline stays at the
  desk in the offline pose, and Idle uses the idle plan. Working, thinking, waiting, error, done
  and offline agents stay at their desks. No state is inferred from activity.
- **Deterministic idle life.** The `Idle` plan is seeded by the stable agent id plus the persisted
  state epoch. Its slots include coffee in the kitchen, newspaper in the lounge, the fridge, the
  water cooler and the window; table tennis appears only when a second idle agent exists, paired
  with that agent at the same slot. The plan resets when `AgentState` or `StateChangedAt` changes.
  Idle characters leave the desk to animate these presentation-only actions; the desk, name plaque
  and state chip remain in place.
- Selected agents get a pulsing lime ring, a marker and an accessible selection strip with the
  persisted task (or `No current task`). Clicking the canvas or the sidebar selects the same shared
  agent. The canvas never invents a task title, run result, meeting or work state.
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
  The `sr-only` roster and the sidebar are the readable text surface, per `OFFICE_LAYOUT.md` 6.1.
- Wheel zoom, drag pan, Fit, +/− and resize are handled by the module. The canvas starts fitted.

## Real data only

The office reads the same `DashboardSnapshot` as the board and shows:

- project name, branch, path and task counts;
- agent names, roles, initials, colours, desks, states and current tasks;
- latest tasks with their newest persisted `TaskCard.LatestRun`: run status, attempt, verify badge
  (`verified` / `verify failed` / `no verify`), branch, short commit, failure reason and a link to
  `/runs/{id}`;
- OpenCode health, message and active session count;
- supervisor in-memory status, last tick and active task;
- the real `LoopPanel` Start/Pause/Resume/Stop, queue depth and persisted loop state.

The sidebar's **Activity** section is the latest persisted task/run evidence, not a generated event
feed. It shows the newest four tasks and their `TaskCard.LatestRun` rows (verify state, attempt,
status, branch, commit, review/decision and failure reason).

There is no demo fallback. `IDashboardService` returns `null` for an empty database, throws for a
failed read, and never substitutes rows. A task without a run says `No run yet`. Empty agents,
tasks and project states are explicit. The sidebar has no leaderboard, meetings feed, chat,
standup, achievements or invented activity.

## Live and paused

`Home` computes `LiveState` from the last read:

- `live` after a successful read with a snapshot time;
- `paused` when the last refresh failed; the last good snapshot stays on screen with the error
  banner;
- `unknown` before any successful read or for an empty database.

The toolbar badge, sidebar badge and canvas wall sign all use that state. A paused board never
claims Live. The component also updates the canvas when only `LiveState` changes, so a failed
refresh reaches the scene without a new snapshot.

## Testing

- `HomeLiveRenderingTests` — office full-bleed, board sidebars hidden, shared canvas selection,
  paused state reaching the canvas and the office refresh preserving the board selection.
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
  ring legend renders in the sidebar, and the lime selection ring stays on top.
- `web/test/office-geometry.test.mjs` — the six slot rectangles, the plaque/character/desk hit
  order, the 12-agent approval-desk growth and disjoint hits at 1024/1440, the non-clickable
  meeting room and empty seats, the bubble suppression, the seven ring contracts including the
  Error flash and Done check, the shared one-shot/pulse helpers the renderer actually calls, and
  the documented retirement of the 12 px canvas type floor.
- `HomeDeskNavigationTests`, `DeskTranscriptServiceTests`, `DeskTranscriptClientTests` and
  `DeskViewRenderingTests` — the live desk navigation, persisted session read, transcript
  projection, honest offline/error/no-run/no-session states and bounded polling.
- `OfficeSidebarRenderingTests` — real counts, agents, project, latest run evidence and links,
  verify/failure states, selected highlight and callback, the shared card/type language, paused and
  empty states, no invented sections.
- `OfficePreviewPageTests` — the preview route, real persisted snapshot and run evidence, empty
  database, first read failure and paused last-good update.
- `OfficeAssetManifestTests` — the v2 pack name, credit, file dimensions and SHA-256 for every
  committed scene sprite.
- `UiPolishContractTests` — the palette/typography doc, generated CSS tokens, canvas dimensions,
  split hit regions and the `/office` route.
- `web/test/office-geometry.test.mjs` — real click resolution per pod row (desk, plaque and bubble),
  no row overlap, plaque/character geometry and the 1024/1200/1280/1440 effective type scale.

The JS bundle is built by esbuild; the repository has no separate TypeScript type-check
dependency. CI verifies `wwwroot/app.css` and `wwwroot/js/office-pixel.js` exist after the build.

## Limitations and follow-up

- The floor draws every agent in the roster and wraps into more rows. Very large rosters will
  eventually shrink the fitted scene; a paged/zoomed overflow view is a later improvement.
- The sidebar is hidden below the `lg` breakpoint; the canvas and toolbar remain.
- The 16:9 scene is pillarboxed on wider viewports (height-constrained with side margins);
  taller/narrower viewports letterbox it vertically.
- Run evidence in the sidebar is a compact projection; the full timeline remains at `/runs/{id}`.
- Visual regression coverage for the canvas is still planned; the asset generator and payload
  assertions keep the current scene deterministic.

## Desk close-up

Clicking a `Working` agent (canvas or sidebar) switches `Home` to `DeskView` for that same persisted
agent. The app header, project context and the same `DashboardSnapshot` stay in place; the back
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
