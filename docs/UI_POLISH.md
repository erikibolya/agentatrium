# UI polish — operations floor

Status: applied to the board, the office, the run pages and the shared navigation. This document
is the design contract for later work; the palette, card language and office canvas notes below
are tested by `UiPolishContractTests` and by the rendered-class tests.

The visual direction is inspired by the right-hand panel and the floor composition of the
"My Virtual Office" reference screenshot. All code and pixel art are **ORIGINAL** to
AgentAtrium; no AGPL assets, sprites, fonts or code were copied. See `docs/OFFICE.md` for the
licence note.

## Palette

Deep navy chrome, light floor, high-contrast accents. Tailwind 4 tokens live in
`web/src/app.css` (`@theme`) and are mirrored in the office canvas palette.

| Role | Token | Hex |
| --- | --- | --- |
| App background | `--color-atrium-bg` | `#0b1120` |
| Header / sidebar / panel | `--color-atrium-panel` | `#111827` |
| Panel deep | reference `#0f172a` | `#0f172a` |
| Card | `--color-atrium-card` | `#172033` |
| Raised card | `--color-atrium-raised` | `#1e293b` |
| Border | `--color-atrium-line` | `#334155` |
| Soft border | `--color-atrium-line-soft` | `#243044` |
| Primary text | `--color-atrium-text` | `#e2e8f0` |
| Muted text | `--color-atrium-muted` | `#94a3b8` |
| Faint text | `--color-atrium-faint` | `#64748b` |
| Brand / selection | `--color-atrium-cyan` | `#38bdf8` |
| Review / thinking | `--color-atrium-pink` | `#f472b6` |
| Human attention / paused | `--color-atrium-amber` | `#fbbf24` |
| Working / healthy | `--color-atrium-lime` | `#a3e635` |
| Danger | `--color-atrium-danger` | `#f87171` |
| Success / done | `--color-atrium-success` | `#34d399` |

Semantic mapping:

- **Cyan** is the brand, links, active navigation and selected agent/task.
- **Lime** means working or a healthy live connection.
- **Pink** means review or thinking; it is the old violet slot.
- **Amber** means a human is needed, a paused read or a warning.
- **Emerald** means done, verified or approved.
- **Red** means failed, rejected or blocked.

Do not reintroduce lime as the general brand colour; it is reserved for working/healthy state.

## Typography

Everything is one step larger than the pre-polish UI. Sizes are effective CSS pixels.

| Role | Size | Notes |
| --- | --- | --- |
| Section labels | 10–11 px | uppercase, mono, tracking `0.16–0.18em`, muted |
| Body / meta | 12–13 px | `#cbd5e1` or `#94a3b8` |
| Card title / agent name | 15–16 px | semibold, white |
| Stat values | 22–26 px | semibold, white or accent |
| Buttons | 12 px | `atrium-button`, rounded-xl |
| Office canvas plaques | 12-14 px effective | 26 px at the 1600x900 design scale |
| Office canvas task bubbles | 13-14 px effective | 26–28 px at the design scale |

The canvas type contract is met at every office viewport: the canvas owns the full main column, so
it gets the whole width at 1024, 1200, 1280 and 1440. At 1024×768 the 26 px design plaque maps to
about 12.7 px; at 1200×800 to about 13.3 px.

Keep at least 12 px for any text a human must read in the sidebar, cards and run pages. Monospace
is used for identifiers, timestamps, badges and labels; sans is used for prose and titles.

## Spacing and cards

- Cards use `rounded-2xl` (16 px radius) with a 1 px `#334155` border and `#172033` or `#111827`
  fill. Inset panels use the same language as the board detail sidebar.
- Standard card padding is 16–20 px (`p-4` / `p-5`). Section gaps are 12–20 px.
- The shared utilities `.atrium-panel`, `.atrium-card`, `.atrium-label` and `.atrium-button` live in
  `web/src/app.css`; prefer them for new chrome. The board and office both use the same radius,
  border and text tokens.
- Board and Office share one 320 px project/team/loop panel on the left; the board detail sidebar is
  400 px on the right when a task is selected. The office has no right-hand project panel: the
  canvas owns the rest of the main column at every width. Both panels use the same rounded card
  language.
- The shared header is one fixed 64 px row (`h-16`, `sticky top-0`): brand, navigation, project
  switcher, GitHub and account block in that order on every page.

## Responsive loop controls

The shared project panel is `hidden ... lg:flex`; below `lg` it is not rendered as a column, so
the supervisor loop would otherwise be unreachable. `LoopPanelDrawer` adds a narrow-screen doorway
for both Board and Office:

- A `lg:hidden` "Loop controls" pill sits at the bottom-right of the page and opens a bottom sheet
  (`sm` and up: a 420 px right-side drawer). `lg` is 1024 px, so the doorway is present from 360 px
  up to 1023 px and disappears when the desktop sidebar appears.
- The drawer embeds the real `LoopPanel`, so Start/Pause/Stop and the review gate are the same
  controls and the same `LoopControlService` commands as the desktop panel. The roster capacity is
  read-only evidence; there is no concurrency input on either surface.
- The dialog moves focus to its Close button when it opens, returns focus to the pill when it
  closes, and Escape closes it. It is `role="dialog"` with `aria-modal` and a description, so a
  keyboard or screen-reader user never has to tab through the page behind the overlay.
- The narrow surface uses the `loop-panel-narrow` id and passes `IdPrefix="narrow-"` and
  `ActionPrefix="narrow-"`. Every inner `data-testid` and `data-loop-action` therefore reads
  `narrow-loop-concurrency` (the read-only capacity value), `narrow-pause`, and so on while the
  desktop keeps the unprefixed values, so a page that still has the CSS-hidden desktop panel in the
  DOM never has a duplicate selector.
- The desktop 320 px left project panel and its loop card are the same on Board and Office at `lg`
  and above.

## Navigation

`Components/Layout/AppHeader.razor` is the one header for Board, Office, Runs and the run detail:
brand, `AppNavigation`, project switcher, GitHub link and account block, fixed at 64 px. The
`Components/Layout/AppNavigation.razor` anchors are identical on every page:

- Board → `/`
- Office → `/office` (renders `Home` with `InitialView="office"`)
- Runs → `/runs`

The active item uses a cyan tint and `aria-current="page"`. On the Home page, Board and Office keep
their real href but prevent the default navigation and switch in place, replacing the history entry
(`history.replaceState`), so the URL still says `/` or `/office`; on the runs pages the same anchors
navigate normally. Because the header markup and height do not change, switching category never
moves the navigation or the project switcher. The project switcher filters `/runs` through the
`?project=` query and keeps the same position everywhere. Run pages own their read-only /
review-gate context in the page body, not in the header.

## Office canvas

Design surface: **1600x900**, 4 px grid, crisp `antialias: false`, camera fitted with a small
padding. The canvas is intentionally lower density than the first version.

- Light gray floor (`#d9dde3` / `#cfd4dc`) against a dark slate wall (`#334155` / `#1e293b`).
- Three shallow room bands on the wall: **LOUNGE**, **KITCHEN**, **MEETING**. Large room labels
  (30 px at design scale) sit on cream plates with a cyan accent.
- Two desk pods of four desks (2 × 2). Desks are 268 × 112 at rows 500 and 680 with a 68 px row
  gap and a wide central aisle. Agents are placed by `DeskIndex`; there is no decorative empty-desk
  row.
- One blue rug under the left pod and one orange rug under the right pod. No bookshelf, vending
  machine, loose mugs or other prop clutter; three plants maximum.
- Characters are dark-outlined, brighter-shirted figures. The second-row hair starts at `y - 54`,
  below the first-row plaque bottom, so no name is covered. Name plaques are 26 px cream/white
  plates with dark outlines and state chips; selected plaques use cyan.
- Task bubbles are white with a dark 4 px outline and shadow; selected bubbles are larger and wrap
  the real persisted task title. Waiting/error/done states get an accent stripe and icon.
- Hit regions are split: the bubble gets its own rect; the desk rect is clamped to its row
  midpoint, so a top-row plaque or desk click can never resolve to the second row.
- Translucent scene fills use the PixiJS 8 style object (`fill({ color, alpha })`), not the ignored
  second argument to `fill(color, alpha)`.
- The wall sign keeps the real project name, live/paused/offline read state and snapshot time; the
  clock hands use the real snapshot time. No invented activity enters the canvas.
- State accents: working lime, thinking pink, waiting amber, error red, done emerald, idle slate.

## Original art

Every shape is drawn procedurally with PixiJS `Graphics` in `web/src/office-pixel.ts`. The
reference is used only for composition and palette inspiration. Do not add ripped sprite sheets,
screenshots, fonts or AGPL code from the reference project.

## Project and task creation

The operations floor is editable from the app, not only from SQL:

- **New request** opens a chat-style modal with one text composer, image previews and file chips.
  The user can attach up to five files (5 MB each, 10 MB total); the modal shows an image thumbnail
  for images and a file tile for everything else. Sending persists one `Orchestrator` goal and
  writes the attachments to `<repo>/.atrium/intake/<goalId>` on the project worker; Aria receives
  the message and decides automatically: one specialist reassigns the goal itself, while a genuinely
  separable request becomes a goal with nested child tasks. There is no role, priority or
  acceptance form: the orchestrator is always the intake owner. A read-only reviewer runs for every
  task; a separate QA task is created only when the plan needs independent verification.

- **Projects** (`/projects`) lists every persisted project and opens its board, office, runs or
  settings. The **New project** form persists the repository, branch, worker, verify command,
  review mode and budget, and creates the default roster from the global role library: Aria
  (Orchestrator), Milo (Programmer), Nova (Designer), Iris (Reviewer) and Lina (QA). The new
  loop starts Stopped; start it on the board.
- The shared **project switcher** in the Home and Settings headers preserves the current page and
  writes the selected project to `?project=` (or `/settings/{id}`). The old project card remains a
  read-only summary.
- **Goal and feature tasks:** a goal is **one** board row named after the original feature. Its
  pill shows `Goal · 1/3 done` and, until every child is Done, reads **Delegated** and stays in the
  Active list. A chevron expands the row to its individual steps; those steps are not duplicated
  as top-level board rows. Selecting a goal in the detail panel also lists its `Feature tasks`, and
  selecting a child shows a `Part of goal` link back to the parent. The link is persisted in
  `TaskItems.ParentTaskId`.

## Board list

The board is a list, not a four-column Kanban. **Active** and **Done** are tabs with their counts
in the labels. Active contains everything that is not Done/Cancelled, ordered Review/Blocked
first, then Running, Ready and Backlog. Done is newest first. Only the selected tab's rows render,
each with its own empty state; a tab switch keeps the selected task, its run evidence and any
expanded goal. A compact row shows the title, status pill, role, priority, agent, the newest
run/verify/review evidence, and the `Goal`/`From goal` feature link.
Selecting a row opens the same detail sidebar; the full run evidence stays there instead of being
duplicated on every card.

## Settings density

The project form stays a two-column grid. Agents and roles are compact `details` cards: the
summary shows the avatar/initials, name, role, effective model and run count; opening the card
reveals the editable fields. **+ Add agent** is a visible expander instead of a full-width form.
Roles are global (one library shared by every project); the per-project override is the agent's
model. A role edit is the fallback for agents without an override.

## Light mode

The header has a `◐ Theme` toggle. The choice is stored in `localStorage` under `atrium-theme` and
applied before the first paint. `web/src/app.css` defines a light palette under `html.light` and
overrides the dark chrome classes for backgrounds, borders and primary/muted text. Accent colours
(cyan, lime, pink, amber, emerald, red) keep their meaning. The office canvas is already a light
floor with a dark wall; it is intentionally unchanged by the chrome toggle.
