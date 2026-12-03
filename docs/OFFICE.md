# Pixel office

Status: **integrated into Home** as the Office tab. `/office-preview` remains a standalone
preview of the same component for layout work and for links that already point at it. There is
only one office implementation.

The floor uses the original **AgentAtrium Office Pack v1**. Its source, licence, attribution and
file hashes are in [OFFICE_ASSETS.md](OFFICE_ASSETS.md). The meeting room is decoration; see
[MEETING.md](MEETING.md).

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
- `Components/Pages/OfficePreview.razor` — `/office-preview`, the same `PixelOfficeView` and the
  same read contract: first-failure screen, empty database screen, paused last-good snapshot.
- `web/src/office-pixel.ts` — asset scene, sprites, camera, input and JS payload consumption.
  Bundled by `npm run build:js` to `wwwroot/js/office-pixel.js`.
- `web/src/office-idle.ts` — presentation-only idle slot selection and activity/sprite mapping.
- `web/tools/generate-office-assets.py` — deterministic generator for every committed sprite.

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
  `wwwroot/office/*.png` with nearest-neighbour scaling. The canvas still draws only labels,
  selection rings, chips and the optional empty-state fallback.
- The scene contains a lounge (bookshelf, sofa, coffee table, plant), a kitchen (counter, coffee
  machine, fridge, vending machine, water cooler), a recreation corner with a table-tennis table,
  a meeting room and plants. The meeting room is visibly labelled
  `MEETING · DECORATION`, with a `Meeting room · decoration` legend in the view chrome and an
  accessible decoration note.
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
- `OfficeSidebarRenderingTests` — real counts, agents, project, latest run evidence and links,
  verify/failure states, selected highlight and callback, paused/empty states, no invented sections.
- `OfficePreviewPageTests` — the preview route, real persisted snapshot and run evidence, empty
  database, first read failure and paused last-good update.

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
