# Pixel office

Status: **integrated into Home** as the Office tab. `/office-preview` remains a standalone
preview of the same component for layout work and for links that already point at it. There is
only one office implementation.

## Components

- `Components/Pages/Home.razor` — owns the board/office mode, `IDashboardService` reads, the
  `PeriodicTimer`, the last-good snapshot, `live|paused|unknown` read state and shared selection.
  In office mode the board's project and run-detail sidebars are hidden and `PixelOfficeView`
  fills the space under the app header.
- `Components/Office/PixelOfficeView.razor` — canvas host, lifecycle bridge, bottom toolbar and
  the office sidebar. Parameters: `Snapshot`, `SnapshotAt`, `LiveState`, `ProjectId`,
  `SelectedAgentId`, `OnSelectAgent`, `OnBackToBoard`.
- `Components/Office/OfficeSidebar.razor` — dark floor sidebar with the read-state badge, counts,
  agents, project, latest tasks with persisted run evidence, system cards and `LoopPanel`.
- `Components/Office/OfficeDisplay.cs` — labels and Tailwind tones shared by the sidebar.
- `Components/Pages/OfficePreview.razor` — `/office-preview`, the same `PixelOfficeView` and the
  same read contract: first-failure screen, empty database screen, paused last-good snapshot.
- `web/src/office-pixel.ts` — the procedural scene, sprites, camera, input and JS payload.
  Bundled by `npm run build:js` to `wwwroot/js/office-pixel.js`.

The old `OfficeView.razor`, `web/src/office.ts`, `wwwroot/js/office.js` and
`OfficeViewRenderingTests` are removed. There is no second canvas path.

## JS contract

The module exports `init(elementId, state, dotNetRef)`, `update(state)`, `setSelection(id)`,
`zoomIn()`, `zoomOut()`, `fit()` and `destroy()`.

The state payload is only:

- `projectName`
- `selectedAgentId`
- `liveState` (`live`, `paused`, `unknown` or the component's local `offline` after a
  disconnected circuit)
- `snapshotAt`
- `agents`: `id`, `name`, `role`, `state`, `task`, `deskIndex`, `color`, `initials`

No run history, fake activity or demo data enters the canvas. The HTML sidebar renders run
evidence separately from `TaskCard.LatestRun`.

## Scene and behaviour

- Bright 16:9 floor on a 4 px grid with `antialias: false`.
- Tiled floor, light wall with blue windows, wall clock and project sign. The sign also shows the
  real read state (`LIVE`, `PAUSED`, `NO READ`) and snapshot time.
- Lounge with bookshelf, sofa, coffee table, rug and plants.
- Kitchen with counter, sink, coffee machine, fridge, vending machine and mugs.
- Meeting room with whiteboard, table, chairs and plant. It is decoration; no invented meeting is
  reported.
- Two desk pods with eight indexed desks and a decorative empty desk row. Agents are placed by
  `AgentCard.DeskIndex`.
- State poses: Working types with animated hands, Thinking floats dots, WaitingForApproval and
  Error raise a hand, Done gets a green check, Idle has coffee steam. Name plaques and state chips
  sit on the desk apron so both pod rows stay readable.
- Selected agents get a pulsing lime ring, a marker and a larger bubble with the persisted task
  title. Clicking the canvas or the sidebar selects the same shared agent.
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

## Original art and licence

AgentAtrium is MIT-licensed. Every shape, character, room, rug and piece of furniture is original
procedural pixel art drawn with PixiJS `Graphics` in `web/src/office-pixel.ts`. The design takes
only general layout and UX inspiration from the "My Virtual Office" dashboard screenshot
(AGPL-3.0). No code, sprite sheets, images, fonts or other assets from that project were copied,
and no Tailwind-style rounded card UI is drawn inside the canvas.

## Testing

- `HomeLiveRenderingTests` — office full-bleed, board sidebars hidden, shared canvas selection,
  paused state reaching the canvas and the office refresh preserving the board selection.
- `PixelOfficeViewRenderingTests` — one init with the payload/live state, update on snapshot or
  live-state changes, `setSelection`, JSInvokable click, zoom/Fit/back callback, destroy on dispose.
- `OfficeSidebarRenderingTests` — real counts, agents, project, latest run evidence and links,
  verify/failure states, selected highlight and callback, paused/empty states, no invented sections.
- `OfficePreviewPageTests` — the preview route, real persisted snapshot and run evidence, empty
  database, first read failure and paused last-good update.

The JS bundle is built by esbuild; the repository has no separate TypeScript type-check
dependency. CI verifies `wwwroot/app.css` and `wwwroot/js/office-pixel.js` exist after the build.

## Limitations and follow-up

- Eight interactive desk positions. Agents with higher `DeskIndex` values remain in the sidebar but
  are not drawn on the floor.
- The sidebar is hidden below the `lg` breakpoint; the canvas and toolbar remain.
- The 16:9 scene is pillarboxed on wider viewports (height-constrained with side margins); taller/narrower viewports letterbox it vertically.
- Run evidence in the sidebar is a compact projection; the full timeline remains at `/runs/{id}`.
- Later follow-up: a mobile sidebar drawer, overflow-desk representation, and visual regression
  coverage for the canvas. The board and office already share one selection and one read policy.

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
