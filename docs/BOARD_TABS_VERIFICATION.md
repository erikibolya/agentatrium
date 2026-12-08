# Independent verification — three board tabs

Date: 2026-12-08
Verifier: Builder (verification task; `git show --stat` on this branch lists only this report and
the evidence images — no production file, test or migration is touched)

## What was verified

The three-tab board delivered by the implementation branch tip `3263c0e`
(`docs: describe the in-progress rank shared by incomplete goals`) — the feature commit
`a76cfd5` (`feat: split the board into queued, in-progress and done tabs`) plus the six follow-up
commits that fixed membership, the unknown-tab fallback, office wording and the tests. The worktree
was detached at `3263c0e` for the browser run and the suite, then returned to this verification
branch for the report. This supersedes the earlier `24a1b0e` run.

- Browser: Google Chrome 158.0.0.0 on Windows 11 x64, UA
  `Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36`
  (`navigator.userAgentData`: Google Chrome 158, platform Windows), device pixel ratio 1, driven in
  the real Chrome instance through the `browse` relay.
- Viewports: 1440 × 900; narrow 390 × 844, 375 × 667 and 360 × 640 (device emulation).
- Routes: `/` (board) and `/office` (approval desk).

## How the app was started

`docker-compose.yml` hard-codes `container_name: agentatrium-db`, and a healthy `agentatrium-db`
from the main checkout is already listening on 5433. `docker compose up -d --wait db` from this
worktree would collide with it, so the app was pointed at an isolated PostgreSQL 17 container; the
shared development database was not touched. The container below was already up from the isolated
fixture and was reused:

```bash
docker run -d --name agentatrium-verify3-db \
  -e POSTGRES_DB=agentatrium -e POSTGRES_USER=agentatrium -e POSTGRES_PASSWORD=agentatrium \
  -p 5457:5432 postgres:17

git checkout --detach 3263c0e

ConnectionStrings__Atrium='Host=localhost;Port=5457;Database=agentatrium;Username=agentatrium;Password=agentatrium;Timeout=3' \
OpenCode__BaseUrl='http://127.0.0.1:9' ASPNETCORE_ENVIRONMENT=Development \
dotnet run --project src/AgentAtrium.Web --no-launch-profile --urls http://127.0.0.1:8088
```

The first start applied all migrations and the demo seed. A deterministic fixture was written into
the isolated database on top of that seed: a goal with two steps (one Running, one Done) and a
Blocked QA task with a failed run. The supervisor loop was left Stopped (`StoppedByHuman`) so it
could not claim work while the screens were checked. The persisted rows the browser saw were:

| Tab | Row | Status | Priority |
| --- | --- | --- | --- |
| Queued | Design the office view | Ready | P1 |
| Queued | Add the review gate | Ready | P2 |
| Queued | Write supervisor integration tests | Backlog | P2 |
| Queued | Add budget guards | Backlog | P3 |
| In progress | Verify goal · invoice intake end to end (`Goal 1/2`, `Working · 1 step`) | Running, Delegated | P1 |
| In progress | Review the database schema | Review (`Needs approval`, run `b3380371`) | P2 |
| In progress | Verify blocked · OCR worker lane offline | Blocked (`HumanBlocked`, exit 1, `opencode`) | P2 |
| In progress | Wire the OpenCode event stream | Running | P1 |
| In progress | Plan the supervisor loop | Running | P1 |
| Done | Draft the README | Done (run ended 10:52:51Z) | P3 |
| Done | Set up Postgres, EF Core and migrations | Done (run ended 10:02:51Z) | P3 |
| Done | Scaffold the AgentAtrium solution | Done (run ended 09:32:51Z) | P3 |

The goal has two nested steps: `Verify goal step · parse a scanned receipt` (Running, run
`bb000001-…0002`, summary "Parsing the first scanned receipt.") and `Verify goal step · store the
parsed line items` (Done, succeeded run with `exit 0`). Top-level rows total 4 + 5 + 3 = 12; the
project card shows 14 tasks because the two nested steps are part of the same project.

## Results

| # | Check | Result |
| --- | --- | --- |
| 1 | Three tabs visible with counts | PASS — `Queued 4`, `In progress 5`, `Done 3`; exactly three `role=tab` elements |
| 2 | The old `Active` tab is gone; no empty dead tab | PASS — `#board-tab-active` is absent; exactly three tabs and every count is non-zero |
| 3 | Default tab is In progress | PASS — `aria-selected="true"` on `board-tab-progress`; panel `data-board-tab="progress"` |
| 4 | Queued lists only Backlog/Ready work | PASS — Ready P1, Ready P2, Backlog P2, Backlog P3 in that order; hint “Backlog and ready work · ready first, then priority” (Ready before Backlog, then priority within the status band) |
| 5 | In progress lists Running/Review/Blocked work and the goal rows/badges | PASS — `GOAL 1/2`, `WORKING · 1 STEP`, Review (`NEEDS APPROVAL`), Blocked (`HUMANBLOCKED`, `exit 1`), two Running rows |
| 6 | Done is unchanged and newest-first | PASS — `Draft the README`, then Postgres, then Scaffold; matches the run end times 10:52 / 10:02 / 09:32 (UTC); hint “Newest first · shipped this cycle” |
| 7 | Counts add up to the tasks on screen | PASS — 4 + 5 + 3 = 12 top-level tasks; the two goal steps are nested and counted once in the project's 14. `IN FLIGHT 5` equals the progress count, `NEEDS YOU 2` equals Review + Blocked |
| 8 | Tab switching keeps the selected task's detail/run evidence | PASS — `Review the database schema` stayed selected (the only `aria-pressed="true"` row) and the sidebar kept `run b3380371` across Queued → Done → In progress |
| 9 | Tab switching keeps expanded goal steps | PASS — both `goal-steps` rows were still present, `aria-expanded="true"`, after returning to In progress |
| 10 | A Search result lands on the tab containing the target | PASS — `budget guards` → Queued selects `Add budget guards`; `OCR worker` → In progress selects the Blocked task with `EXIT 1` and failure `opencode`; `parse a scanned receipt` → In progress, parent goal expanded, step selected with run `bb000001-…0002` |
| 11 | Office “Open board review” lands on the tab containing the target | PASS — office canvas approval desk (`1 in review`) → visible overlay `Open board review` → `/` on In progress with the Review and Blocked rows present |
| 12 | Narrow-width layout does not overflow | **FAIL at 360 × 640**; PASS at 390 × 844 and 375 × 667 — see below |

### Narrow width — reproducible failure at 360 px

Measured from the live DOM with the board column at horizontal offset 0 (do **not** call
`scrollIntoView` first: in Chrome it also scrolls the overflowed column sideways and hides the
problem):

| Viewport | Document | `main` client / scroll | Tab list left → right | Done tab right | Result |
| --- | --- | --- | --- | --- | --- |
| 1440 × 900 | 1440 / 1440 | 710 / 710 | — | — | no overflow |
| 390 × 844 | 390 / 390 | 380 / 380 | 20 → 373.3 | 368.3 | all three tabs inside the viewport; no horizontal scroll — PASS |
| 375 × 667 | 375 / 375 | 365 / 373 | 20 → 373.3 | 368.3 | all three tabs inside the 375 px viewport; the column has 8 px of internal scroll because the 10 px vertical scrollbar narrows its content box, but no tab is clipped by the viewport — PASS |
| 360 × 640 | 360 / 360 | 350 / 373 | 20 → 373.3 | 368.3 | 23 px internal overflow; the Done tab right edge is 8.3 px past the 360 px viewport — **FAIL** |

**Steps to reproduce**

1. Start the app on `3263c0e` as above and open `http://127.0.0.1:8088/`.
2. Emulate a 360 × 640 viewport (Chrome device toolbar or CDP `Emulation.setDeviceMetricsOverride`).
3. Scroll the page/board column down so the tab strip is visible. Ensure `main.scrollLeft === 0`.
4. Measure `#board-tab-done`. Its `getBoundingClientRect().right` is `368.27` against
   `innerWidth = 360`; `main.clientWidth` is `350` and `main.scrollWidth` is `373`.
5. Observe the Done tab and its count badge cut off at the right edge; `main.scrollLeft` ranges
   0 → 23 and a sideways scroll is needed to reveal it.

**Expected:** all three tabs, including the Done count, fit inside the 360 px viewport without a
horizontal scroll. `docs/UI_POLISH.md` treats 360 px as the small-screen baseline (“the doorway is
present from 360 px”).

**Actual:** the fixed `inline-flex` tab strip is 353.3 px wide; with the 20 px left inset it ends at
373.3 px. The board column is only 350 px wide inside 360 px because of the vertical scrollbar, so
the Done tab is clipped by 8.3 px (and the column overflows by 23 px internally). The tab still
works after a 23 px sideways scroll (`board-narrow-360-scrolled.png`), but the initial layout does
not meet the baseline. No production code was changed by this verification task; a fix would need
the tab strip to wrap or shrink (for example smaller padding/labels at `< 375 px`), which is left
to the implementation branch.

At 390 and 375 px all three tabs are fully visible and the document itself never scrolls
horizontally; screenshots `board-narrow-390-tabs.png`, `board-narrow-375-tabs.png` and
`board-narrow-360-tabs.png` show the three tab strips.

### Counts and the attention panel

The Blocked task also appears in the red **Needs attention** panel above the board (with its
`RETRY` action). That panel is a separate action surface, not a fourth board list; it is why the
screen shows the blocked row twice. It is not counted in any tab.

## Commands and output

### Full suite (on the verified commit `3263c0e`)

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

Úspěšné!    - Neúspěšné:     0, Úspěšné:  1488, Přeskočeno:     0, Celkem:  1488, Doba trvání: 3 m 55 s - AgentAtrium.Tests.dll (net10.0)
EXIT=0
```

1488 passed, 0 failed, 0 skipped (the previous attempt recorded 1487 on `24a1b0e`; the later
commits add `Home_BoardTabs_...` coverage).

### Verify command (on the report commit, docs-only branch)

```text
$ dotnet build AgentAtrium.slnx
    17 upozornění
    Počet chyb: 0
Uplynulý čas 00:00:08.21
EXIT=0
```

0 errors. The 17 warnings are the `NU1900` restore warnings for the unreachable
`https://gitea.vpn.actijobs.com/...` NuGet feed plus the pre-existing `CS8604`/`EF1002` test
warnings; none comes from production code changed by the board tabs. This is the final full run of
the verify command on the committed report tree, quoted verbatim from the log. Warning counts depend
on whether NuGet restore and compilation actually run; an up-to-date incremental verify build of the
same tree can report 0 warnings. Every run exited 0.

## Evidence

Screenshots and captions: [`docs/evidence/board-tabs/manifest.md`](evidence/board-tabs/manifest.md).
The same images with a JSON manifest are in `.agentatrium/evidence/` for the review UI.

## Deviations

- The app was started against an isolated PostgreSQL container on port 5457 instead of
  `docker compose up -d --wait db`, because the compose container name is already in use by the
  main checkout's database on port 5433.
- The demo seed plus a small deterministic fixture were used so that every tab, a Blocked row and
  a goal with expanded steps are present without the supervisor claiming work.
- Check 12 is reported as **FAIL at 360 × 640**. This is a real, reproducible layout limitation of
  the implementation branch; no production or test file was modified by this task.
