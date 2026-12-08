# Independent verification — three board tabs

Date: 2026-12-08
Verifier: Builder (verification task; `git show --stat` on this branch lists only this report and
the evidence images — no production file, test or migration is touched)

## What was verified

The three-tab board delivered by the implementation branch tip
`24a1b0e` — `fix: rank queued goals by status and finish the board tab docs` — which contains the
feature commit `a76cfd5` (`feat: split the board into queued, in-progress and done tabs`) on top of
`01f41a0` (`origin/dev`). The worktree was detached at `24a1b0e` for the browser run, then returned
to the verification branch for this report.

- Browser: Google Chrome 158.0.0.0 on Windows 11 x64, UA
  `Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36`,
  device pixel ratio 1, driven in the real Chrome instance through the `browse` relay.
- Viewports: 1440 × 900; narrow 390 × 844, 375 × 667 and 360 × 640 (device emulation).
- Routes: `/` (board) and `/office` (approval desk).

## How the app was started

`docker-compose.yml` hard-codes `container_name: agentatrium-db`, and a healthy `agentatrium-db`
from the main checkout is already listening on 5433. `docker compose up -d --wait db` from this
worktree would collide with it, so the app was pointed at an isolated PostgreSQL 17 container; the
shared development database was not touched.

```bash
docker run -d --name agentatrium-verify2-db \
  -e POSTGRES_DB=agentatrium -e POSTGRES_USER=agentatrium -e POSTGRES_PASSWORD=agentatrium \
  -p 5457:5432 postgres:17

git checkout --detach 24a1b0e

ConnectionStrings__Atrium='Host=localhost;Port=5457;Database=agentatrium;Username=agentatrium;Password=agentatrium;Timeout=3' \
OpenCode__BaseUrl='http://127.0.0.1:9' ASPNETCORE_ENVIRONMENT=Development \
dotnet run --project src/AgentAtrium.Web --no-launch-profile --urls http://127.0.0.1:8088
```

The first start applied all migrations and the demo seed. The supervisor treats a stopped loop with
no stop reason as an empty-queue stop and restarted it; the loop was therefore re-stopped with
`StopReason = StoppedByHuman` and the one accidental claim was reset before the visual run, so no
run could be claimed while the screens were being checked.

A deterministic fixture was written into the isolated database on top of the seeded demo data:
a goal with two steps (one Running, one Done) and a Blocked QA task with a failed run. The
persisted rows the browser saw were:

| Tab | Row | Status | Priority |
| --- | --- | --- | --- |
| Queued | Design the office view | Ready | P1 |
| Queued | Add the review gate | Ready | P2 |
| Queued | Write supervisor integration tests | Backlog | P2 |
| Queued | Add budget guards | Backlog | P3 |
| In progress | Verify goal · invoice intake end to end (`Goal 1/2`, `Working · 1 step`) | Running, Delegated | P1 |
| In progress | Review the database schema | Review (`Needs approval`) | P2 |
| In progress | Verify blocked · OCR worker lane offline | Blocked (`HumanBlocked`) | P2 |
| In progress | Wire the OpenCode event stream | Running | P1 |
| In progress | Plan the supervisor loop | Running | P1 |
| Done | Draft the README | Done (run ended 70 min ago) | P3 |
| Done | Set up Postgres, EF Core and migrations | Done (run ended 2 h ago) | P3 |
| Done | Scaffold the AgentAtrium solution | Done (run ended 2.5 h ago) | P3 |

The goal has two nested steps: `Verify goal step · parse a scanned receipt` (Running, run evidence)
and `Verify goal step · store the parsed line items` (Done, succeeded run with `exit 0`).

## Results

| # | Check | Result |
| --- | --- | --- |
| 1 | Three tabs visible with counts | PASS — `Queued 4`, `In progress 5`, `Done 3`; exactly three `role=tab` elements |
| 2 | The old `Active` tab is gone; no empty dead tab | PASS — no `#board-tab-active` in the DOM; three tabs, every count non-zero |
| 3 | Default tab is In progress | PASS — `aria-selected="true"` on `board-tab-progress`; panel `data-board-tab="progress"` |
| 4 | Queued lists only Backlog/Ready work | PASS — Ready P1, Ready P2, Backlog P2, Backlog P3 in that order; hint “Backlog and ready work · ready first, then priority” |
| 5 | In progress lists Running/Review/Blocked work and the goal rows/badges | PASS — `GOAL 1/2`, `WORKING · 1 STEP`, Review, Blocked (`HUMANBLOCKED`), two Running rows |
| 6 | Done is unchanged and newest-first | PASS — `Draft the README`, then Postgres, then Scaffold; hint “Newest first · shipped this cycle” |
| 7 | Counts add up to the tasks on screen | PASS — 4 + 5 + 3 = 12 top-level tasks; the two goal steps are nested under the expanded goal and are not counted twice. `IN FLIGHT 5` equals the progress count, `NEEDS YOU 2` equals Review + Blocked, and the project card's `14 TASKS` is 12 top-level + 2 steps |
| 8 | Tab switching keeps the selected task's detail/run evidence | PASS — the Review task stayed selected and the sidebar kept `run 99479432` across Queued → Done → In progress |
| 9 | Tab switching keeps expanded goal steps | PASS — both `goal-steps` rows were still present after returning to In progress |
| 10 | A Search result lands on the tab containing the target | PASS — `budget guards` → Queued selected; `OCR worker` → In progress, Blocked selected with the failed-run evidence; `parse a scanned receipt` → In progress, parent goal expanded and the step selected |
| 11 | Office “Open board review” lands on the tab containing the target | PASS — office approval desk (`1 in review`) → visible `Open board review` → `/` on In progress with Review and Blocked present |
| 12 | Narrow-width layout does not overflow | PASS at 390 × 844 and 375 × 667; at 360 × 640 the board column overflows — see below |

### Narrow width

Measured from the live DOM after scrolling the tab strip into view:

| Viewport | `main` client / scroll width | Tab list left → right | Result |
| --- | --- | --- | --- |
| 1440 × 900 | 710 / 710 | — | no overflow |
| 390 × 844 | 390 / 390 | 20 → 373.3; Done tab right 368.3 | three tabs inside the viewport, no horizontal scroll |
| 375 × 667 | 375 / 375 | 20 → 373.3; Done tab right 368.3 | three tabs inside the viewport, no horizontal scroll |
| 360 × 640 | 360 / 373 | 20 → 373.3; Done tab right 368.3 | 13 px overflow; Done tab 8.3 px past the viewport until the board is scrolled 13 px sideways |

At 390 and 375 px — the common modern phone widths — the three-tab strip fits and the document,
body and board column all equal the viewport width. The 360 px case is a reproducible edge below
that: the strip is a fixed `inline-flex` row (≈353 px) inside the board column, so the third tab is
clipped at 360 px. It is a layout-only limitation; every tab works after the 13 px sideways scroll.
Screenshots `board-narrow-390-tabs.png` and `board-narrow-360-tabs.png` show both cases.

### Counts and the attention panel

The Blocked task also appears in the red **Needs attention** panel above the board (with its
`RETRY` action). That panel is a separate action surface, not a fourth board list; it is why the
screen shows the blocked row twice. It is not counted in any tab.

## Commands and output

### Full suite (on the verified commit `24a1b0e`)

```text
$ dotnet test AgentAtrium.slnx
  AgentAtrium.Core -> ...\src\AgentAtrium.Core\bin\Debug\net10.0\AgentAtrium.Core.dll
  AgentAtrium.Infrastructure -> ...\src\AgentAtrium.Infrastructure\bin\Debug\net10.0\AgentAtrium.Infrastructure.dll
  AgentAtrium.Supervisor -> ...\src\AgentAtrium.Supervisor\bin\Debug\net10.0\AgentAtrium.Supervisor.dll
  AgentAtrium.Worker.Core -> ...\src\AgentAtrium.Worker.Core\bin\Debug\net10.0\AgentAtrium.Worker.Core.dll
  AgentAtrium.Web -> ...\src\AgentAtrium.Web\bin\Debug\net10.0\AgentAtrium.Web.dll
  AgentAtrium.Tests -> ...\tests\AgentAtrium.Tests\bin\Debug\net10.0\AgentAtrium.Tests.dll
Testovací běh pro ...\AgentAtrium.Tests.dll (.NETCoreApp,Version=v10.0)
Celkový počet testovacích souborů, které odpovídají zadanému vzoru: 1

Úspěšné!    - Neúspěšné:     0, Úspěšné:  1487, Přeskočeno:     0, Celkem:  1487, Doba trvání: 5 m 27 s - AgentAtrium.Tests.dll (net10.0)
```

The wrapper recorded `EXIT=0`. 1487 passed, 0 failed, 0 skipped. (The previous attempt's suite had
1486 tests; `24a1b0e` adds `Home_BoardTabs_QueuedGoalRanksByStatusInsteadOfJumpingTheQueue`.)

### Verify command (on the verification branch)

```text
$ dotnet build AgentAtrium.slnx
Vytváření sestavení bylo úspěšně dokončeno.
    5 upozornění
    Počet chyb: 0
Uplynulý čas 00:00:05.86
EXIT=0
```

## Evidence

Screenshots and captions: [`docs/evidence/board-tabs/manifest.md`](evidence/board-tabs/manifest.md).
The same images with a JSON manifest are in `.agentatrium/evidence/` for the review UI.

## Deviations

- The app was started against an isolated PostgreSQL container on port 5457 instead of
  `docker compose up -d --wait db`, because the compose container name is already in use by the
  main checkout's database on port 5433.
- The demo seed plus a small deterministic fixture were used so that every tab, a Blocked row and
  a goal with expanded steps are present without the supervisor claiming work.
- No production code or test was modified by this task.
