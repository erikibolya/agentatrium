# Office remake — independent verification (attempt 3)

Status: **PASS**, with the limitations in §7.
Date: 2026-12-07. Worktree: `D:\dev\agentatrium\.atrium\worktrees\987f5383335d4be3a5b2b817fb3b15fa`.
Base: `dev` at `f19c9e8` (the remake). Two local commits: the implementation `fix:` commit, then
this read-only verification `docs:` commit.

This run verifies the **rendered** office, the four commands, the asset manifest and the docs on
this machine. The screenshots come from a live Blazor circuit against the healthy local
`agentatrium-db` container; they are not mock-ups or resized asset sheets.

## 0. What changed in this attempt, and why

The previous attempt was rejected on four points. All four are addressed:

| Review finding | Fix in this attempt |
|---|---|
| The Node geometry test only exercised a six-item roster, so the 1..8 loop never tested seven or eight desks. | `web/test/office-geometry.test.mjs` now uses an **eight-agent roster** (`aria`…`vera`), asserts the real row-1 x positions (`53/398/743/1088`), checks same-column clearance for **all four columns**, and clicks plaque/character/desk/chip for all eight desks. |
| The desk state-frame swap ignored `reduceMotion`, and the 1.2 s reduced-motion interval could alias the 4 fps pair. | `web/src/office-idle.ts` adds `poseFrame(state, seconds, reducedMotion)`; the desk character uses it, so Working advances live and holds frame 0 under the preference. The previous code also indexed the plan object (`frames[…]`) instead of `frames.frames[…]`, which froze the typing pair completely. A regression test asserts both behaviours. Reduced motion is re-captured as a **9 s / 136-frame 15 fps video (0 changed pixels)** — 9 s is 36 frames at 4 fps, so it cannot alias — plus a live control pair (20 817 changed pixels in 66 ms). |
| The verification run itself edited implementation and contract tests. | The implementation and contract-test fixes are isolated in the **`fix:` commit before this one**. This `docs:` commit touches only `docs/evidence/office-remake/` and no source, test or built asset. The verification commands were then re-run on that fixed tree. |
| The Fit PNG was called "the canvas element" but included the DOM legend chips, and the natural layout was not explained. | §3 explains both captures exactly: the natural 1440 x 900 page has a 1080 x 781 canvas; the Fit image is a **canvas-only 1440 x 810 capture with the canvas host forced to 1440 x 810 and the DOM chrome hidden**. The viewport PNG shows the real page with the chips and the selection strip. |

The implementation fixes in the `fix:` commit:

| Fix | File |
|---|---|
| Replaced the stale 1600x900 eight-pod constants with the shipped 1440x810 four-column layout; 200 px row step; one row-tall hit box; shared plaque/character/ring rects. | `web/src/office-geometry.ts`, `web/src/office-pixel.ts` |
| `office-pixel.ts` imports the geometry contract instead of duplicating constants; the desk character uses `poseFrame`, so the typing pair advances live and holds still under reduced motion. | `web/src/office-pixel.ts`, `web/src/office-idle.ts` |
| Reduced motion freezes the ring pulse, the desk-character bob, the idle clock and every strip on frame 0. | `web/src/office-pixel.ts` |
| The idle table-tennis left spot moved from `x=900` to `x=826`, clear of the row-0 seated character; regression test. | `web/src/office-idle.ts`, `web/test/office-geometry.test.mjs` |
| The Node tests exercise the real 1440x810 module and the eight-desk layout, and assert the typing pair under both motion preferences. | `web/test/office-geometry.test.mjs`, `web/test/office-state.test.mjs` |
| Contract docs and tests record the 1440x810 / 200 px layout. | `tests/AgentAtrium.Tests/Web/UiPolishContractTests.cs`, `docs/ARCHITECTURE.md`, `docs/OFFICE.md`, `docs/UI_POLISH.md`, `docs/TESTING.md` |
| Built `office-pixel.js` and `app.css` regenerated from the sources. | `src/AgentAtrium.Web/wwwroot/js/office-pixel.js`, `src/AgentAtrium.Web/wwwroot/app.css` |

No assertion threshold, screenshot or feature was weakened to obtain a pass.

## 1. Commands and exact results

All commands ran in the worktree root on Windows, Git Bash, with the local database up.

| # | Command | Result |
|---|---|---|
| 1 | `dotnet build AgentAtrium.slnx` | Exit 0. `Počet chyb: 0` (0 errors). The build emits the 4 pre-existing `EF1002` warnings in `ProjectLifecycleTests`; they are unrelated to this change. |
| 2 | `dotnet test AgentAtrium.slnx` | Exit 0. `Úspěšné! - Neúspěšné: 0, Úspěšné: 1233, Přeskočeno: 0, Celkem: 1233, Doba trvání: 4 m 48 s` — 1233 passed, 0 failed, 0 skipped. |
| 3 | `npm test --prefix web` | Exit 0. `# tests 23 / # pass 23 / # fail 0` — 23 Node tests (22 before this attempt; the new `poseFrame` regression test is the 23rd). |
| 4 | `npm run build --prefix web` | Exit 0. Tailwind CLI `Done in 191ms`, esbuild `wwwroot/js/office-pixel.js 621.6kb`, `Done in 272ms`. |

The four commands were re-run on the fixed tree after the implementation commit. No test was
skipped or ignored.

## 2. Manifest, hashes, docs ledger, licences, raw pack

Checked with a local Python script (kept in the ignored `.agentatrium/` capture folder) against
`src/AgentAtrium.Web/wwwroot/office/office-assets.json`:

- **35 manifest entries, 35 committed PNGs, 0 missing, 0 extra.** Every SHA-256 and every
  width × height matches the bytes in the repository.
- **`docs/OFFICE_ASSETS.md` has the same 35 rows**, and every file's dimensions and SHA-256 match
  the runtime manifest exactly. The source map records a source for **walls, floors, rugs,
  windows, doors, furniture, machines, desk props, animation strips, the clock and characters**
  (characters and the clock are original AgentAtrium; the rest are composed from Coppercrumb).
- `docs/ASSET_LICENCES.md` and `THIRD_PARTY_NOTICES.md` both credit **Coppercrumb — Cozy Office &
  Workplace** and record the purchased licence, the source URL and the attribution line.
- **No raw pack is committed.** `git ls-files` contains no pack folder, atlas, `.aseprite` or loose
  tile set; the only tracked Coppercrumb-named file is the composing script
  `web/tools/import-coppercrumb-assets.py`. The office folder is exactly the 35 PNGs plus
  `office-assets.json`.
- Live network capture on `/office-preview`: **35 requests to `/office/*.png`, 35 responses, 0
  failures** — exactly the 35 committed files, so no sprite fell back to the grey `addSprite`
  rectangle.

## 3. Camera, canvas and scene quality

- Viewport 1440 x 900. The natural page puts the office beside the 360 px sidebar: the canvas is
  **1080 x 781** at `(0, 61.5)`, fit scale `(1080-48)/1440 = 0.7167`. At that natural size the
  plaque type is about **7 px (name) / 5 px (role)** in CSS pixels, which is why the 2x crops are
  the readable evidence for plaque text.
- For the Fit capture the canvas host was set to exactly **1440 x 810** in the page (the app's own
  `ResizeObserver` and Pixi resize re-fit the camera), and the three DOM legend chips and the DOM
  selection strip were hidden so the PNG is the **canvas element**, not a page screenshot. Fit
  scale is `(810-48)/810 = 0.9407`, so the scene is centred with 42.7 px side margins and 24 px
  top/bottom margins. `office-fit-1440x810.png` is a true 1440 x 810 canvas image.
- `office-fit-viewport-1440x900.png` is the **real 1440 x 900 page** with the canvas panel, the
  DOM legend chips, the accessible roster and the selection strip. It is the honest companion to
  the canvas-only Fit.
- The 2x evidence is **true 2x, not an upscale**: viewport 3000 x 1800, canvas host 2928 x 1668, so
  the fit scale is exactly `2.0` and each design pixel is 2 screen pixels. Crops are by design
  coordinates; the PNGs are 2x nearest-neighbour output. Plaque type becomes **18.8 / 13.2 px**.
  The sprites are crisp; there is no blur or bilinear filtering (the renderer runs with
  `antialias: false` and nearest sampling).
- **No missing texture and no fallback rectangle** appears in any capture. Every visible object is
  a composed pack sprite or a generated character; the network capture confirms all 35 assets
  answered.
- The room reads as one 1440 x 810 scene: the 128 px wall with three windows, the clock, the
  corridor door and three threshold doors; the lounge (sofa, rug, bookshelf, plants); the kitchen
  (vending machine, water cooler, counter, fridge, coffee machine, copier); the recreation corner
  (table tennis, server rack); the meeting decoration (table, chairs, whiteboard, plants); two desk
  rows with monitors, props, plaques and state chips; and the floor walkway. No element floats on
  a grey placeholder.
- Composition notes (not missing assets): the coffee machine stands beside the break counter and
  the copier stands on the kitchen floor; the idle agents occasionally stand in front of a machine
  or its tag. The three legend chips are page chrome, not canvas textures.

## 4. Persisted states, poses and idle life

Decision doc: `docs/OFFICE_V2_SPEC.md` §6. Code: `STATE_FRAME_PLANS` and `poseFrame` in
`web/src/office-idle.ts`. Tests: `web/test/office-state.test.mjs`.
Rendered proof: `office-state-poses-rendered.png` (eight labeled tiles cropped from the two 2x row
captures), `office-detail-2x-states-top.png`, `office-detail-2x-states-second.png`.

| Persisted state | Rendered pose | Chip | Evidence |
|---|---|---|---|
| `Working` (Aria) | typing pair on the dual monitor, animated screen | WORKING, lime | states-top / montage |
| `Thinking` (Milo) | hand-to-chin pose, violet screen | THINKING, violet | states-top / montage |
| `WaitingForApproval` (Nova) | one hand raised, amber screen | NEEDS YOU, amber | states-top / montage |
| `Error` (Iris) | hands on the head, red eyes, red screen | ERROR, red | states-top / montage |
| `Done` (Sol) | stand-and-stretch with the green check, green screen | DONE, green | states-second / montage |
| `Offline` (Lina) | slumped shoulders, closed eyes, `Zzz`, dark screen | OFFLINE, slate | states-second / montage |
| `Idle` (Theo, Vera) | away on the seeded idle action; the desk keeps its plaque and dim screen | IDLE, slate | states-second / montage |

- All seven states map to a visible pose. **Offline and Error are distinct** (slumped/`Zzz` vs
  hands-on-head/red eyes); the montage shows both side by side. The new `poseFrame` test also
  asserts the Working pair advances live and every state holds its first frame under reduced
  motion.
- All six idle activities are mapped in `IDLE_ACTIVITY_FRAMES`: `coffee`, `lounge` (newspaper),
  `fridge`, `tableTennis`, `waterCooler`, `windowGaze`, asserted by `office-state.test.mjs` and
  `OfficeV2IdleAcceptanceTests.IdleCatalogue_CoversTheRoomsAndNeverInventsAMeeting`. The 78 s
  capture spans 6.5 twelve-second slots, so the idle agents rotate through all six; the committed
  idle crop shows the pair on the table-tennis action, and the reduced-motion still shows the
  lounge/coffee pair. Idle labels are presentation only; the chip and roster always say `Idle`.
- **No invented state, task or meeting.** Plaques and the roster show only persisted names, roles,
  `DeskIndex` and states; the selection strip shows the persisted `CurrentTask` (“Verify the office
  remake”). The meeting room is a labelled decoration (`MEETING · DECORATION`) and the DOM node is
  `data-decoration="true"` with “Decoration. No meeting data is read or shown.”; it contains no
  attendees, counts or state.

## 5. Plaques, accessible roster and selection

Geometry: `DESK_ROW_STEP = 200`, `DESK_HIT_HEIGHT = 200`, hit box from `y - 80` to `y + 120`.
The plaque (`y + 64..100`), character (`y - 54..42`), chip and selection ring (`y - 64..114`) all
sit inside their own hit box; the next row starts 200 px lower, so no two hit boxes overlap.

Rendered click matrix on the live canvas at the 1440 x 810 Fit (each click read back from
`[data-testid="office-selection"]`):

| Seat | Agent | Click (page px) | Result |
|---|---|---|---|
| 0 | Aria | (188, 506) | ARIA, Working |
| 1 | Milo | (513, 506) | MILO, Thinking |
| 2 | Nova | (838, 506) | NOVA, WaitingForApproval |
| 3 | Iris | (1162, 506) | IRIS, Error |
| 4 | Sol | (188, 694) | SOL, Done |
| 5 | Lina | (513, 694) | LINA, Offline |
| 6 | Theo | (838, 694) | THEO, Idle |
| 7 | Vera | (1162, 694) | VERA, Idle |

The reviewer's old failing coordinate on Aria's first-row plaque, **(142, 512)** in the natural
1440 x 900 layout, now selects **ARIA**. The accessible roster is a real
`<ul aria-label="Office desk roster">` with one `<li>` per agent (`data-desk-index`, `data-seat`,
`data-row`, `data-column`, `data-agent-id`, `data-state`, `data-pose`, `data-idle-actions`, full
name/role/state text); the selection strip carries the agent, state and persisted task title.
`office-detail-2x-selection.png` shows the lime plaque, ring, marker and chip, with the role line
uncovered.

## 6. Stepped animations and reduced motion

A 78 s / 1168-frame, 15 fps native capture of the Fit canvas was analysed frame by frame. For each
object only the pixels that actually change in the committed strip are diffed (computed from the
sheet, mapped through the sprite's 2x draw), so an idle agent or its tag is not counted:

| Object | Manifest fps | Frame pair changed px (contact sheet) | Max changed px in a pair | Pairs with change |
|---|---|---|---|---|
| Monitor typing (Aria) | 6 | 328 | 335 | 443 |
| Coffee brew | 5 | 63 | 315 | 62 |
| Water bubbles | 4 | 196 | 720 | 100 |
| Copier print | 4 | 279 | 539 | 300 |
| Server blink | 4 | 188 | 430 | 299 |

`office-animation-frame-pairs.png` is the A | B contact sheet for the five objects, with the
changed-pixel counts and 8x nearest-neighbour crops. All five objects step at 4–8 fps; none is a
60 fps interpolation. The coffee machine and water cooler only run while a visible idle activity
uses them; the capture covers 6.5 slots so both run at least once.

Reduced motion (`prefers-reduced-motion: reduce`) was emulated in Chrome and captured as a **9 s,
136-frame, 15 fps video**: every frame is pixel-identical to the first across the whole
1440 x 810 canvas — **0 changed pixels** in all 135 comparisons. A 9 s window is 36 frames at 4 fps
and 54 at 6 fps, so it cannot alias the stepped animations. Two stills 2.0 s apart are also
**0 changed pixels** (`office-reduced-motion-freeze.png`): the Working character holds its typing
pose, the ring is solid, the strips stay on frame 0, the idle agents do not walk and the clock
hands do not advance. The live control pair, two frames 66 ms apart with no preference, changes
**20 817 pixels** (`office-motion-control-frame-pair.png`), proving the same scene animates when
the preference is off.

## 7. Findings and limitations

- **OpenCode is only partly reachable from this workstation.** `GET /global/health` answers 200,
  but `GET /api/info` answers **401**, so the office cannot list live OpenCode sessions. The
  office, the assets and all four commands do not depend on it; the sidebar reports the real
  `OpenCodeFailed`/offline state rather than inventing activity.
- The seeded roster is **six** agents; the verification fixture adds **Theo** and **Vera** so the
  eight-desk scene has all seven states and two idle agents. The 1440 x 810 floor fits two rows of
  four; rosters larger than eight were not exercised.
- The animation diff regions are the strip-changing pixels. The water cooler bubbles are visible
  beside the idle agent (the spot jitter keeps the agent off the bottle); when an agent's spot
  overlaps a machine, the character is drawn on top, as in the real scene.
- The coffee machine/copier placement and the DOM legend chips are composition observations, not
  missing textures; every element is committed pack art.
- The verification database **`atrium_office_verify3`** was created inside the existing healthy
  `agentatrium-db` container, seeded with `AgentAtrium:Seed:IncludeDemoData=false`, then the office
  fixture was applied. The supervisor loop stayed stopped, so the snapshot was stable during
  capture. No repository data was changed.
- The app ran on `http://localhost:5112`; OpenCode probing was the only failing dependency and it
  does not affect the canvas.
- No push, merge, rebase, tag or repository setting was changed.

## 8. Evidence

All paths are relative to the repository root. Every image was captured from the running app in
this run.

| File | Caption |
|---|---|
| `docs/evidence/office-remake/office-fit-1440x810.png` | Canvas-only Fit at a 1440 x 810 host. Aria selected; all eight desks, seven states and two idle agents; second-row characters clear the first-row plaques and the lime ring. |
| `docs/evidence/office-remake/office-fit-viewport-1440x900.png` | The real 1440 x 900 page: 1080 x 781 canvas, DOM legend chips, accessible roster and the selection strip. |
| `docs/evidence/office-remake/office-detail-2x-states-top.png` | True 2x row 1: Working, Thinking, Needs you, Error; plaques and chips readable. |
| `docs/evidence/office-remake/office-detail-2x-states-second.png` | True 2x row 2: Done, Offline, Idle, Idle; plaques clear the row above. |
| `docs/evidence/office-remake/office-state-poses-rendered.png` | Eight labeled tiles from the rendered 2x captures: the seven persisted states plus the two idle agents. |
| `docs/evidence/office-remake/office-detail-2x-selection.png` | True 2x: lime plaque, ring, marker, chip and the uncovered role line. |
| `docs/evidence/office-remake/office-detail-2x-machines.png` | True 2x: vending machine, water cooler, counter, fridge, coffee machine, copier, table tennis and server rack. No fallback rectangles. |
| `docs/evidence/office-remake/office-idle-slots-2x.png` | True 2x idle life: the two persisted-idle agents on the table-tennis action; chips stay IDLE. |
| `docs/evidence/office-remake/office-animation-frame-pairs.png` | A | B frame pairs for monitor, coffee, water, copier and server, with fps and changed pixels in §6. |
| `docs/evidence/office-remake/office-motion-control-frame-pair.png` | Live control: two frames 66 ms apart, 20 817 changed pixels. |
| `docs/evidence/office-remake/office-reduced-motion-freeze.png` | Reduced motion: two frames 2.0 s apart, 0 changed pixels; the 136-frame 9 s capture is also 0. |

## 9. Reproduction

```bash
# 1. Four commands (all run in the worktree root)
dotnet build AgentAtrium.slnx
dotnet test AgentAtrium.slnx
npm test --prefix web
npm run build --prefix web

# 2. Database and app (agentatrium-db is already healthy on host port 5433)
docker exec agentatrium-db psql -U agentatrium -d postgres -c "CREATE DATABASE atrium_office_verify3;"
cd src/AgentAtrium.Web
ConnectionStrings__Atrium="Host=localhost;Port=5433;Database=atrium_office_verify3;Username=agentatrium;Password=agentatrium;Timeout=5" \
  AgentAtrium__Seed__IncludeDemoData=false ASPNETCORE_URLS="http://localhost:5112" \
  ASPNETCORE_ENVIRONMENT=Development dotnet bin/Debug/net10.0/AgentAtrium.Web.dll
# in another shell, apply the verification fixture
docker exec -i agentatrium-db psql -U agentatrium -d atrium_office_verify3 -v ON_ERROR_STOP=1 \
  < .agentatrium/office-fixture.sql
# open http://localhost:5112/office-preview at 1440 x 900

# 3. Canvas capture
#    Fit: set #pixel-office-canvas to position:fixed 1440x810, hide the DOM chrome, click Fit,
#    then screenshot the 1440x810 region.
#    2x:  set the host to 2928x1668 at devicePixelRatio 1; the fit scale is exactly 2.0, so a
#    design crop of w x h is a 2w x 2h screenshot, not an upscale.
#    Motion: record 78 s at 15 fps; reduced motion: emulate reduce and record 9 s at 15 fps.
```

## 10. Files touched

- `fix:` commit (implementation): `web/src/office-geometry.ts`, `web/src/office-pixel.ts`,
  `web/src/office-idle.ts`, `web/test/office-geometry.test.mjs`,
  `web/test/office-state.test.mjs`, `tests/AgentAtrium.Tests/Web/UiPolishContractTests.cs`,
  `docs/ARCHITECTURE.md`, `docs/OFFICE.md`, `docs/UI_POLISH.md`, `docs/TESTING.md`,
  `src/AgentAtrium.Web/wwwroot/js/office-pixel.js`, `src/AgentAtrium.Web/wwwroot/app.css`.
- `docs:` commit (this verification): `docs/evidence/office-remake/*` only. No implementation,
  contract test, built asset or licence file was edited in the verification commit.
