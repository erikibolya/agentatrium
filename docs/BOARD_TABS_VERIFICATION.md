# Independent verification — four-tab board

Date: 2026-12-15
Verifier: Builder (verification task; this branch changes only this report, `docs/TESTING.md` and
the evidence under `docs/evidence/board-tabs-four/` — no production file, test or migration is touched)

## Result: **FAIL — the four-tab implementation is not present in this tree**

The task expected the board after the four-tab implementation (Queued, In progress, Failed, Done)
had merged. The checked worktree HEAD is `0c85c822d3427a2c9a58a5849cf9badeab19b109` (`dev`,
`chore: merge reviewed run atrium/37aa5e8c9fa44252b20cbdfebb7dbfc6`), and that tree still contains
the **three-tab** board:

- `src/AgentAtrium.Web/Components/Pages/Home.razor` (lines 244–290) renders exactly three tab
  buttons: `queued`, `progress`, `done`. There is no `board-tab-failed`,
  `data-board-tab="failed"`, Failed count or Failed panel.
- `Home.razor` `TabOf` (lines 1612–1624) still maps `WorkItemStatus.Blocked` to `progress`, and
  `SelectBoardTab` (lines 2880–2890) accepts only `queued`, `progress` and `done`.
- `AtriumText` / `CzechText` define only `QueuedTab`, `ProgressTab` and `DoneTab`; there is no
  Failed tab label, hint or empty-state string in either language.
- No commit in the repository refs adds `board-tab-failed` or `FailedTab` (`git log --all
  -S'board-tab-failed'` and `-S'FailedTab'` returned no commits). The four-tab implementation
  branch has not landed in this worktree's base. `docs/BOARD_TABS.md` and the board-tab rows in
  `docs/TESTING.md` also still describe the three-tab contract.

All four-tab browser checks therefore fail on the missing surface, even where the existing
three-tab behaviour still passes. The full automated suite is green because this tree also has no
four-tab tests yet; see the test inventory in `docs/TESTING.md`.

## Browser method

- Browser: Google Chrome **159.0.8154.59** on Windows 11 x64, launched as the real installed
  Chrome (`chromium.launch(channel="chrome")`) through Playwright, headless, device pixel ratio 1.
  The configured `browse` relay returned 401 (`Missing or invalid browse relay token`) in this
  session, so Playwright drove the installed Chrome directly.
- Viewports: **1440 × 900** (desktop) and **375 × 667** (narrow).
- Routes: `/` (board), `/office` (approval desk) and `/account` (Preferences language switcher).
- Authenticated as the seeded bootstrap-admin account `verify@example.local`; every view used
  the real rendered UI.
- App start: `dotnet run --no-build --project src/AgentAtrium.Web --no-launch-profile --urls
  http://127.0.0.1:8091` with `ConnectionStrings__Atrium` pointing at an isolated PostgreSQL 17
  container `agentatrium-verify4-db` on port **5461** (not the shared Compose database on 5433),
  `OpenCode__BaseUrl=http://127.0.0.1:9`, `ASPNETCORE_ENVIRONMENT=Development` and
  `AgentAtrium__Security__BootstrapAdmin__Enabled=true`. The demo seed plus a deterministic fixture
  were used; the project loop was stopped with `StoppedByHuman` so the supervisor could not claim
  work while the screens were checked.
- A separate empty verification project (`Empty Verification`, id
  `44444444-4444-4444-8444-444444444444`) was added to the isolated database to verify the
  empty-state copy without changing product code.

### Persisted fixture rows (14 top-level rows + 2 child steps)

| Expected four-tab placement | Row | Status | Priority | Notes |
| --- | --- | --- | --- | --- |
| Queued | Verify goal · invoice intake end to end | Backlog | P1 | Goal with one Running and one Done child; `Goal 1/2`, `Working · 1 step` |
| Queued | Design the office view | Ready | P1 | demo seed |
| Queued | Add the review gate | Ready | P2 | demo seed |
| Queued | Write supervisor integration tests | Backlog | P2 | demo seed |
| Queued | Add budget guards | Backlog | P3 | demo seed |
| In progress | Review the database schema | Review | P2 | demo seed, run `97f9d6e4-737e-49a3-83aa-daadb79ecdd1` |
| In progress | Wire the OpenCode event stream | Running | P1 | demo seed |
| In progress | Plan the supervisor loop | Running | P1 | demo seed |
| Failed | Verify blocked · receipt parser verify failure | Blocked | P1 | persisted `Blocked` pill, failed run exit 1 |
| Failed | Verify blocked · OCR worker lane offline | Blocked | P2 | persisted `Blocked` pill, failed run exit 1 |
| Done | Verify cancelled · retired vendor export | Cancelled | P3 | added fixture |
| Done | Draft the README | Done | P3 | demo seed |
| Done | Set up Postgres, EF Core and migrations | Done | P3 | demo seed |
| Done | Scaffold the AgentAtrium solution | Done | P3 | demo seed |
| Child step | Verify goal step · parse a scanned receipt | Running | P1 | child of the verification goal, run `bb000001-0000-4000-8000-000000000002` |
| Child step | Verify goal step · store the parsed line items | Done | P2 | child of the verification goal |

Top-level rows total **14** (5 Queued + 3 In progress + 2 Failed-expected + 4 Done). The current
board renders counts **Queued 5 / In progress 5 / Done 4**; its counts sum to 14, but the
In progress count includes the two `Blocked` rows that belong in Failed under the requested
four-tab contract, and there is no Failed count. The two child steps are not top-level and are
only rendered inside the expanded goal.

## Browser verification matrix

Every check below was exercised at both viewports. Screenshots are under
`docs/evidence/board-tabs-four/` (see [`manifest.md`](evidence/board-tabs-four/manifest.md)); raw
DOM measurements are in `docs/evidence/board-tabs-four/browser-results.json` and
`empty-results.json`.

| # | Check | 1440 px | 375 px | Observed result and evidence |
| --- | --- | --- | --- | --- |
| 1 | Exactly four tabs visible in order Queued, In progress, Failed, Done, each with its count; counts match top-level rows | **FAIL** | **FAIL** | Exactly **3** `role="tab"` elements exist: `Queued 5`, `In progress 5`, `Done 4`. No `board-tab-failed`. Counts match the three-tab partition of the 14 top-level rows, but not the requested four-tab partition (Failed 2 missing; In progress has 5 instead of 3). `1440-default-queued.png`, `375-default-queued.png`. |
| 2 | Queued shows Backlog/Ready | **PASS** | **PASS** | Five rows, all Backlog or Ready, in order: goal `Backlog` P1, Design the office view `Ready` P1, Add the review gate `Ready` P2, Write supervisor integration tests `Backlog` P2, Add budget guards `Backlog` P3. `1440-default-queued.png`, `375-default-queued.png`. |
| 3 | In progress shows Running/Review (not Blocked) | **FAIL** | **FAIL** | In progress shows all five rows: `Blocked` P1 receipt parser, `Review` P2 schema, `Blocked` P2 OCR lane, `Running` P1 OpenCode stream, `Running` P1 supervisor loop. The two Blocked rows are still in In progress. `1440-progress.png`, `375-progress.png`. |
| 4 | Failed shows only Blocked rows with the persisted Blocked pill | **FAIL** | **FAIL** | No Failed tab or Failed panel exists. The two Blocked rows render in In progress with `data-display-status="Blocked"` and pill text `Blocked`, plus their persisted stop reasons (`Verify failed` / `Configuration blocked`). `1440-progress.png`, `375-progress.png`. |
| 5 | Done shows Done/Cancelled | **PASS** | **PASS** | Four rows: `Verify cancelled · retired vendor export` (`Cancelled`, pill `CANCELLED`), `Draft the README`, `Set up Postgres, EF Core and migrations`, `Scaffold the AgentAtrium solution` (`Done`, pill `DONE`), newest first. `1440-done.png`, `375-done.png`. |
| 6 | Default is Queued | **PASS** | **PASS** | Fresh authenticated load of `/` has panel `data-board-tab="queued"`, exactly one tab with `aria-selected="true"` (`board-tab-queued`), and no selected task. |
| 7 | Switching through all four tabs works | **FAIL** | **FAIL** | Only three tab buttons exist. Queued → In progress → Done → Queued works by click; there is no Failed tab to switch to (`failedTabElementCount = 0`). |
| 8 | Selection, run evidence and expanded goal survive a four-way round trip | **FAIL** | **FAIL** | A four-way round trip is impossible because Failed does not exist. The available three-way round trip Queued → In progress → Done → Queued was measured and passes: expanded goal stayed `aria-expanded="true"` with both child rows; selected `Review the database schema` stayed selected (`aria-pressed="true"`) with run evidence `97f9d6e4-737e-49a3-83aa-daadb79ecdd1`; at 1440 the sidebar run panel kept the same run id. `1440-roundtrip-queued.png`, `375-roundtrip-queued.png`, `1440-progress-selected.png`, `375-progress-selected.png`. |
| 9 | Failed ordering and empty state render correctly | **FAIL** | **FAIL** | No Failed tab, panel, ordering or Failed empty copy exists. A separate empty project verified the existing empty states only: Queued EN `Nothing queued yet.` / CS `Zatím nic nečeká ve frontě.`, In progress EN `Nothing in progress.` / CS `Nic není v průběhu.`, Done EN `Nothing has shipped yet.` / CS `Zatím nic nebylo dokončeno.` — there is no fourth empty state. `1440-empty-en-queued.png`, `1440-empty-cs-queued.png`, `375-empty-en-queued.png`, `375-empty-cs-queued.png`. |
| 10 | In progress order shows Review before Running | **PASS** | **PASS** | Observed row order: Blocked P1 (index 0), Review P2 (index 1), Blocked P2 (index 2), Running P1 Wire (index 3), Running P1 Plan (index 4). Review precedes both Running rows. (The leading/trailing Blocked rows are the defect from checks 3–4; under the four-tab contract they move to Failed.) `1440-progress.png`, `375-progress.png`. |
| 11 | Search finds a Blocked task, selecting the result opens the Failed tab and selects the row | **FAIL** | **FAIL** | Searching `OCR worker` does find `Verify blocked · OCR worker lane offline` (Blocked, LINA, failure `OpenCodeFailed`, exit 1, $0.21). Selecting it closes the dialog, selects the row with persisted `Blocked` pill and run evidence `#1 · Failed · exit 1`, but lands on **In progress** (`data-board-tab="progress"`), not Failed. `1440-search-dialog.png`, `1440-search-landed.png`, `375-search-dialog.png`, `375-search-landed.png`. |
| 12 | Office “Open board review” opens In progress | **PASS** | **PASS** | From a fresh `/office` load, activating the approval desk selection and clicking the visible `Open board review` returns to `/` with panel `data-board-tab="progress"`, no selected row and no sidebar selection. `1440-office-approval-selected.png`, `1440-office-review-landed.png`, `375-office-approval-selected.png`, `375-office-review-landed.png`. |
| 13 | EN and Czech labels/hints/empty states for the four tabs and search copy render correctly in the language switcher | **FAIL** | **FAIL** | Overall FAIL because no Failed label, hint, empty state or copy exists in either language. The existing three tabs and search copy do render in both languages through `/account` Preferences → language switcher: EN labels `Queued` / `In progress` / `Done`, hints `Backlog and ready work · priority first` / `Review and blocked first · then running` / `Newest first · shipped this cycle`; CS labels `Ve frontě` / `V průběhu` / `Hotové`, hints `Backlog a připravené · nejprve priorita` / `Nejprve revize a blokované · potom běžící` / `Nejnovější první · dokončeno v tomto cyklu`. Search copy EN: title `Search queued and in-progress tasks · Ctrl/Cmd+K`, heading `Search queued and in-progress tasks`, placeholder `Search queued and in-progress tasks…`, aria-label `Search queued and in-progress tasks`, suggestions `Queued and in-progress task suggestions`, no-results `No queued or in-progress task matches "zzzz-no-match-xyz". Done and cancelled tasks are never searched.` CS: title `Hledat úkoly ve frontě a v průběhu · Ctrl/Cmd+K`, heading `Hledat úkoly ve frontě a v průběhu`, placeholder `Hledat úkoly ve frontě a v průběhu…`, aria-label `Hledat úkoly ve frontě a v průběhu`, suggestions `Návrhy úkolů ve frontě a v průběhu`, no-results `Žádný úkol ve frontě ani v průběhu neodpovídá "zzzz-no-match-xyz". Hotové a zrušené úkoly se nikdy neprohledávají.` `1440-cs-queued.png`, `1440-cs-progress.png`, `1440-cs-done.png`, `1440-cs-search-dialog.png`, `375-cs-queued.png`, `375-cs-progress.png`, `375-cs-done.png`, `375-cs-search-dialog.png`. |
| 14 | At 1440 px and 375 px all four tabs are reachable/visible with no page horizontal overflow | **FAIL** | **FAIL** | Four-tab visibility fails because the Failed tab does not exist. Horizontal overflow: **PASS** at both widths. 1440: document client/scroll `1440 / 1440`, `main` `720 / 720`, `scrollLeft 0`; three tab buttons span `left 353` to `right 702.55`. 375: document client/scroll `375 / 375`, `main` `375 / 375`, `scrollLeft 0`; tab strip spans `left 20` to `right 365.73`; three tab buttons span `left 25` to `right 360.73`, all inside 375 px. At 375 the tab strip sits below the top fold (tab top `361` after scrolling the strip vertically into view) and is reachable by vertical scroll; no horizontal scroll is needed. `1440-final-queued.png`, `375-final-queued.png`. |

## Defect — four-tab board not present

**Steps to reproduce (from the worktree HEAD `0c85c822d3427a2c9a58a5849cf9badeab19b109`)**

1. Start the app against the isolated fixture database as described above and sign in as
   `verify@example.local`.
2. Open `http://127.0.0.1:8091/`. Open DevTools and query
   `document.querySelectorAll('[role="tab"]').length`; it returns `3`, not `4`.
   `getElementById('board-tab-failed')` and `querySelector('[data-board-tab="failed"]')` are
   `null`; the tab strip only shows `Queued 5`, `In progress 5`, `Done 4`.
3. Click `In progress`. Both `Blocked` fixture rows (`Verify blocked · receipt parser verify
   failure` and `Verify blocked · OCR worker lane offline`) render in the In progress panel with
   their persisted `Blocked` pills instead of in a Failed tab.
4. Click `Search`, type `OCR worker`, and click the Blocked result. The dialog closes, the row is
   selected with its failed-run evidence, and `[data-testid="board-panel"]` has
   `data-board-tab="progress"` instead of `failed`.
5. Inspect `src/AgentAtrium.Web/Components/Pages/Home.razor:244-290` (three tab buttons),
   `Home.razor:1612-1624` (`TabOf` maps Blocked to `progress`), `Home.razor:2880-2890`
   (`SelectBoardTab` whitelist) and `src/AgentAtrium.Web/Localization/AtriumText.cs` /
   `CzechText.cs` (only three tab keys and three hints/empty states).

**Expected:** four tabs `Queued`, `In progress`, `Failed`, `Done`; Blocked rows only in Failed;
Search selecting a Blocked row opens Failed; a Failed label/hint/empty state exists in EN and CS;
all four tabs fit at 1440 and 375. **Actual:** only three tabs exist; Blocked rows remain in
In progress; search lands in In progress; no Failed copy exists. No production code was changed
by this verification task; the implementation branch must be merged before the four-tab contract
can pass.

## Commands and output

### Full build

```text
$ dotnet build AgentAtrium.slnx
    46 upozornění
    Počet chyb: 0

Uplynulý čas 00:00:22.21
BUILD_EXIT=0
```

0 errors. Warnings are the existing NuGet vulnerability/restore notices (NU1902/NU1903) and
pre-existing compiler/analyzer warnings in product/test code; none comes from this docs-only
verification branch.

### Full test suite

```text
$ dotnet test AgentAtrium.slnx --no-build
Testovací běh pro ...\AgentAtrium.Tests.dll (.NETCoreApp,Version=v10.0)
Celkový počet testovacích souborů, které odpovídají zadanému vzoru: 1

Úspěšné!    - Neúspěšné:     0, Úspěšné:  3191, Přeskočeno:     0, Celkem:  3191, Doba trvání: 20 m 57 s - AgentAtrium.Tests.dll (net10.0)
TEST_EXIT=0
```

3191 passed, 0 failed, 0 skipped (duration 20 m 57 s). The suite is green on this tree because it
tests the existing three-tab board; there are no four-tab tests in this tree (see the note in
`docs/TESTING.md`).

## Deviations

- The `browse` relay returned `401 Missing or invalid browse relay token`, so the browser checks
  used Playwright driving the installed Google Chrome 159 directly; no product state was mocked.
- The app was started with an isolated PostgreSQL 17 container (`agentatrium-verify4-db`, port
  5461) because `docker-compose.yml` hard-codes `container_name: agentatrium-db` and the shared
  database on port 5433 is already in use. An earlier launch in this session inherited the
  default connection string from `appsettings.json` (port 5433) and applied the pending
  `AddWorkerTestSuiteCapacity` migration before it was stopped; all browser evidence and the
  fixture above come from the isolated port-5461 database.
- The demo seed plus the deterministic fixture and an empty verification project were used so
  that every status (Backlog, Ready, Running, Review, Blocked, Done, Cancelled), a goal with
  expandable steps, and empty states are present without the supervisor claiming work.

## Evidence

- Screenshots and captions: [`docs/evidence/board-tabs-four/manifest.md`](evidence/board-tabs-four/manifest.md).
- Raw browser measurements: [`docs/evidence/board-tabs-four/browser-results.json`](evidence/board-tabs-four/browser-results.json)
  and [`empty-results.json`](evidence/board-tabs-four/empty-results.json).
- The same selected images with a JSON manifest are in `.agentatrium/evidence/` for the review UI.
