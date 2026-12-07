# Independent verification — three board tabs

Date: 2026-12-08
Verifier: Builder (verification task, no production code touched)

## What was verified

The three-tab board delivered by `a76cfd5` — `feat: split the board into queued, in-progress and
done tabs` — on top of `01f41a0` (`origin/dev`), checked out in this worktree for verification and
then returned to the task branch. The task branch itself contains only this report and the
evidence images; no production file, test or migration was changed.

- Browser: Google Chrome 158.0.0.0 on Windows 11 x64 (UA
  `Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36`),
  device pixel ratio 1, driven through the real Chrome instance by the `browse` relay.
- Viewports: 1440 × 900 and 360 × 640 (emulated).
- Routes: `/` (board) and `/office`.

## How the app was started

The worktree's `docker-compose.yml` hard-codes `container_name: agentatrium-db`, and a healthy
`agentatrium-db` from the main checkout is already listening on 5433. Running
`docker compose up -d --wait db` from this worktree would have collided with that container, so
the app was pointed at an **isolated** PostgreSQL 17 container instead; the shared dev database was
not touched.

```bash
# isolated database, own volume, port 5455
docker run -d --name agentatrium-verify-d6fd-db \
  -e POSTGRES_DB=agentatrium -e POSTGRES_USER=agentatrium -e POSTGRES_PASSWORD=agentatrium \
  -p 5455:5432 postgres:17

# app: migrations and seed on first start, then a controlled fixture
ConnectionStrings__Atrium='Host=localhost;Port=5455;Database=agentatrium;Username=agentatrium;Password=agentatrium;Timeout=3' \
OpenCode__BaseUrl='http://127.0.0.1:9' ASPNETCORE_ENVIRONMENT=Development \
dotnet run --project src/AgentAtrium.Web --no-launch-profile --urls http://127.0.0.1:5051
```

The seeded project loop was paused in the isolated database (`StoppedByHuman`) and the OpenCode URL
was a dead port, so the supervisor could not claim work or create a run during the visual checks.
A deterministic fixture was then written into that isolated database:

| Tab | Row | Status | Priority |
| --- | --- | --- | --- |
| Queued | Verify queue · prepare the release notes | Ready | P1 |
| Queued | Verify queue · audit supplier invoices | Ready | P2 |
| Queued | Verify queue · plan the winter backlog | Backlog | P3 |
| In progress | Verify goal · invoice intake end to end (`Goal 1/2`, `Working · 1 step`) | Running (Delegated, incomplete goal) | P1 |
| In progress | Verify progress · review the invoice parser diff | Review | P1 |
| In progress | Verify progress · blocked on the OCR worker lane | Blocked (`HumanBlocked`) | P2 |
| In progress | Verify progress · ingest the supplier invoice batch | Running | P1 |
| Done | Verify done · ship the three-tab board | Done (run ended 5 min ago) | P1 |
| Done | Verify done · harden the queue claim | Done (run ended 2 h ago) | P2 |

The goal has two nested steps: `Verify goal step · parse a scanned receipt` (Running, with run
evidence) and `Verify goal step · store the parsed line items` (Done). The Review, Blocked,
Running goal step and both Done rows carry run evidence.

## Results

| # | Check | Result |
| --- | --- | --- |
| 1 | Three tabs visible with counts, exactly three `role=tab` elements | PASS — `Queued 3`, `In progress 4`, `Done 2` |
| 2 | The old `Active` tab is gone and no empty/dead tab remains | PASS — no `board-tab-active` element in the DOM; three tabs; every count is non-zero |
| 3 | Default tab is In progress | PASS — `aria-selected="true"` on `board-tab-progress`; panel `data-board-tab="progress"` |
| 4 | Queued lists only Backlog/Ready work | PASS — Ready P1, Ready P2, Backlog P3 in exactly that order; hint “Backlog and ready work · ready first, then priority” |
| 5 | In progress lists Running/Review/Blocked work and the goal rows/badges | PASS — goal row (`Goal 1/2`, `Working · 1 step`), Review, Blocked (`HumanBlocked` + stop detail), Running |
| 6 | Done is unchanged and newest-first | PASS — two Done rows, the 5-minute run above the 2-hour run; hint “Newest first · shipped this cycle” |
| 7 | Counts add up to the tasks on screen | PASS — 3 + 4 + 2 = 9 top-level tasks; the two goal steps are nested under the expanded goal and are not counted twice |
| 8 | Tab switching keeps the selected task's detail/run evidence | PASS — review task stayed selected, sidebar kept `run d0000002`, queue→done→progress round trip |
| 9 | Tab switching keeps expanded goal steps | PASS — `goal-steps` with both child rows was still present after returning to In progress |
| 10 | A Search result lands on the tab containing the target | PASS — `release notes` → Queued; `OCR worker` → In progress (Blocked selected); `parse a scanned receipt` → In progress, parent goal expanded, step selected |
| 11 | Search keeps Done work out | PASS — `harden the queue claim` (Done-only) returned `0 RESULTS` |
| 12 | Office “Open board review” lands on the tab containing the target | PASS — office approval desk (1 in review) → visible `Open board review` → board on In progress |
| 13 | Narrow-width layout does not overflow | **FAIL** — see below |

### Failure — narrow width (360 × 640)

Reproducible steps:

1. Open `http://127.0.0.1:5051/` at a 360 × 640 viewport (Chrome device emulation, DPR 1).
2. Scroll the board panel to the tab row and keep the panel's horizontal scroll at 0.
3. Observe the tab row and the scrollbar.

Expected: three tabs fully visible at 360 px and no horizontal overflow.

Actual:

- The board `<main>` has `clientWidth = 350` but `scrollWidth = 373` (23 px overflow).
- The tab list is 353.3 px wide starting at x = 20, so its right edge is at 373.3. The Done tab's
  right edge is 368.3 — about 8.3 px outside the 360 px viewport.
- The Done tab and its count are clipped (`board-narrow-360-tabs-clipped.png`) and a horizontal
  scrollbar appears at the bottom of the board. Scrolling the board sideways by 20 px reveals it
  (`board-narrow-360-tabs-visible.png`).
- At the same width the “In progress” label wraps to two lines, making the tab row 60 px tall.

Effect: on a 360 px phone the third tab is partly cut off until the user scrolls the board
sideways. The tab behaviour itself is correct after scrolling; this is a layout/overflow defect, not
a data or state defect.

### Non-blocking observation (outside this task's acceptance criteria)

After choosing a search result, focus returns to the Search button (`data-testid="search-button"`),
not to the selected row. `docs/BOARD_PRIORITY_SEARCH.md` §9.2 asks for focus on the row's
`task-row-select`; only `scrollIntoView` is implemented (`wwwroot/js/task-search.js`). The tab
landing and selection themselves are correct, so this does not fail the current verification task.

## Commands and output

### Build (verify command)

```text
$ dotnet build AgentAtrium.slnx
...
Vytváření sestavení bylo úspěšně dokončeno.

... 5 upozornění
    Počet chyb: 0

Uplynulý čas 00:00:08.46
```

### Full suite

```text
$ dotnet test AgentAtrium.slnx
  AgentAtrium.Core -> ...\src\AgentAtrium.Core\bin\Debug\net10.0\AgentAtrium.Core.dll
  AgentAtrium.Infrastructure -> ...\src\AgentAtrium.Infrastructure\bin\Debug\net10.0\AgentAtrium.Infrastructure.dll
  AgentAtrium.Worker.Core -> ...\src\AgentAtrium.Worker.Core\bin\Debug\net10.0\AgentAtrium.Worker.Core.dll
  AgentAtrium.Supervisor -> ...\src\AgentAtrium.Supervisor\bin\Debug\net10.0\AgentAtrium.Supervisor.dll
  AgentAtrium.Web -> ...\src\AgentAtrium.Web\bin\Debug\net10.0\AgentAtrium.Web.dll
  AgentAtrium.Tests -> ...\tests\AgentAtrium.Tests\bin\Debug\net10.0\AgentAtrium.Tests.dll
Testovací běh pro ...\AgentAtrium.Tests.dll (.NETCoreApp,Version=v10.0)
Celkový počet testovacích souborů, které odpovídají zadanému vzoru: 1

Úspěšné!    - Neúspěšné:     0, Úspěšné:  1486, Přeskočeno:     0, Celkem:  1486, Doba trvání: 6 m 36 s - AgentAtrium.Tests.dll (net10.0)
```

The wrapper recorded `EXIT=0`; the suite is green (1486 passed, 0 failed, 0 skipped).

## Evidence

Screenshots and captions: [`docs/evidence/board-tabs/manifest.md`](evidence/board-tabs/manifest.md).
The same images with a JSON manifest are in `.agentatrium/evidence/` for the review UI.
