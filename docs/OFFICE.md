# Pixel office preview

Status: **temporary standalone preview** at `/office-preview`. It is intentionally not wired into
the Home board yet. The existing office mode (`Components/Dashboard/OfficeView.razor` and
`web/src/office.ts`) is untouched so this work can land in parallel with the live-board work.

## What it is

A full-viewport, bright pixel-art operations floor drawn procedurally with PixiJS 8. The layout is
16:9 and scales to the available canvas. The right sidebar and bottom toolbar are ordinary
Blazor/Tailwind chrome; only the floor and the characters live in the canvas.

- `Components/Pages/OfficePreview.razor` — `/office-preview`, loads `DashboardService`, refreshes
  every 3 seconds, keeps the selected agent across refreshes, and cancels its timer on dispose.
- `Components/Office/PixelOfficeView.razor` — canvas host, lifecycle bridge, toolbar and the
  sidebar. Parameters: `Snapshot`, `SnapshotAt`, `SelectedAgentId`, `OnSelectAgent`.
- `Components/Office/OfficeSidebar.razor` — the dark operations sidebar.
- `Components/Office/OfficeDisplay.cs` — state/task labels and tones shared by the sidebar.
- `web/src/office-pixel.ts` — the scene, sprites, camera, input and payload contract. It is bundled
  by `npm run build:js:pixel` to `wwwroot/js/office-pixel.js`.

The JS module exports `init(elementId, state, dotNetRef)`, `update(state)`, `setSelection(id)`,
`zoomIn()`, `zoomOut()`, `fit()` and `destroy()`. The payload is only `projectName`,
`selectedAgentId`, `agents` (`id`, `name`, `role`, `state`, `task`, `deskIndex`, `color`,
`initials`) and `snapshotAt`.

## Scene and layout

- Tiled warm floor, a light top wall, three blue windows, a wall clock and a project plaque.
- Lounge (top-left): bookshelf, sofa, coffee table, mug, rug and a plant.
- Kitchen (top-centre): counter, sink, coffee machine, mugs, fridge, vending machine and plant.
- Meeting room (top-right): whiteboard, long table, six chairs and a plant.
- Two desk pods (four desks each, eight indexed desks) with wood tops, dark monitors, keyboards,
  mugs, chairs, name tags and state chips. Two of the eight desks are empty in the seeded data.
- A decorative row of empty desks along the bottom, plus plants and patterned rugs.
- Agents are drawn from their real `deskIndex`. Working agents type with alternating arms,
  Thinking agents float dots, WaitingForApproval and Error agents raise a hand, Done agents get a
  green marker, and Idle agents have a steaming coffee. Selected agents get a lime ring, a marker
  and a larger speech bubble with the persisted `CurrentTask`.
- Click a desk to select its agent. Wheel zooms around the cursor, dragging pans, and Fit/resize
  re-centres the whole floor. All drawing uses integer coordinates on a 4 px grid and
  `antialias: false`; the scene is drawn with `Graphics` primitives and `Text`, not sprites.

## What is real

Only `DashboardSnapshot` values are shown:

- Project name, repository path, default branch, agent count and task counts.
- Agent name, role, initials, colour, desk, state and `CurrentTask`.
- Task title, status and assigned agent in Latest tasks.
- OpenCode health, its message and active session count.
- Supervisor in-memory status, worker last tick and the persisted active task title.
- The existing `LoopPanel` with the real Start / Pause / Resume / Stop controls. It reads and writes
  the persisted project-loop row; this preview does not add optimistic state.

Derived values (online count, the four stat tiles, task counts) are simple counts over those
fields and are labelled as such.

## What is deliberately not shown

There is no leaderboard, chat, meetings feed, standup, achievements, invented branch, fake
activity item or fabricated run history. The reference dashboard has some of those; this page
does not. The only activity list is **Latest tasks**, restricted to rows in the snapshot. When
there are no agents or tasks the sidebar says so explicitly instead of filling the space.

If `DashboardSnapshot.IsDemo` is true, the sidebar and the canvas overlay both show a **Demo
snapshot** badge. The page never presents the demo fallback as persisted state.

## Original art and licence

AgentAtrium is MIT-licensed. The implementation here is original work: every shape, character,
room, rug and piece of furniture is drawn procedurally with PixiJS `Graphics` in
`web/src/office-pixel.ts`. The design takes only general layout and UX inspiration from the
"My Virtual Office" dashboard screenshot (AGPL-3.0). No code, sprite sheets, images, fonts or
other assets from that project were copied, and no Tailwind-style rounded card UI is drawn inside
the canvas.

## Testing

- `OfficeSidebarRenderingTests` — real counts, agent names/states, project/branch/task counts,
  OpenCode and supervisor values, selected highlight, demo badge, empty states and the absence of
  invented sections.
- `PixelOfficeViewRenderingTests` — one `init` with the payload, `update` on a snapshot change,
  `setSelection` on a selection-only change, zoom/fit forwarding, destroy-on-dispose and the
  `[JSInvokable]` click callback through `OnSelectAgent`.
- `OfficePreviewPageTests` — the `/office-preview` route, the real database snapshot path, the
  sidebar and canvas rendering through `HtmlRenderer`, and the honest demo fallback.

The JS bundle is built with `npm run build --prefix web`; it is not type-checked by a separate
compiler because the repository has no TypeScript type-check dependency. CSS is regenerated in
the same command.

## Follow-up integration work

1. Wire `PixelOfficeView` into the Home "Office" mode and remove the temporary route once the
   live-board contract is agreed.
2. Use the M2.14 live/paused state instead of the page-local 3-second timer; keep the selection
   and no-overlap rules.
3. Show latest-run evidence (run status, exit code, verify result) from the run read model when
   that contract is available, instead of only the task's current status.
4. Decide mobile behaviour for the sidebar (collapsible drawer or a compact stat strip).
5. Add visual regression coverage for the canvas once the office is part of the main board.
