# Independent verification — four-tab board

Date: 2026-12-15
Verifier: Builder (verification task; this commit changes only this report, `docs/TESTING.md` and
the fresh evidence under `docs/evidence/board-tabs-four/` — no production file, product test or
migration is touched)

## Result: **PASS — all 14 browser checks pass at 1440×900 and 375×667**

The landed four-tab board (Queued, In progress, Failed, Done) was verified in a real headless
Chromium **140.0.7339.16** instance through Playwright against the live app and an isolated
PostgreSQL 17 fixture. Four tabs render in order with top-level counts **Queued 5 / In progress 3
/ Failed 2 / Done 4** (sum 14), Failed contains only `Blocked` rows with the persisted `Blocked`
pill, search lands a Blocked result on Failed, office “Open board review” opens In progress,
all EN/CS copy matches the catalog, and all four tabs wrap visibly at 375 px with no page
horizontal overflow.

The worktree branch originally started at `acbfb75` (base `0c85c82`), where the four-tab
implementation was absent. Before verifying, `dev` (at `3cae53c`, containing the landed
implementation commit `75cf00b feat: add Failed board tab and update open-work search copy`) was
merged into this worktree branch. The verified tree therefore contains the landed four-tab
implementation; this verification commit changes no production source.

## Browser method

- Browser: headless **Chromium 140.0.7339.16** driven by Playwright 1.55 in the task container
  (headless shell, device pixel ratio 1). Every view used real rendered HTML from the running app;
  no product state was mocked in the browser.
- Viewports: **1440 × 900** (desktop) and **375 × 667** (narrow).
- Routes: `/` (board), `/office` (approval desk) and `/account` (Preferences language switcher).
- Authenticated as the seeded bootstrap-admin account `verify@example.local` through the real
  `/login` form.
- App start: `dotnet run --no-build --project src/AgentAtrium.Web --no-launch-profile --urls
  http://127.0.0.1:8091` against an isolated PostgreSQL 17 container `agentatrium-verify4-db`
  (port **5461**), with `OpenCode__BaseUrl=http://127.0.0.1:9`,
  `ASPNETCORE_ENVIRONMENT=Development`, `AgentAtrium:Seed:IncludeDemoData=false` and the bootstrap
  admin enabled from environment variables. Both project loops were persisted as
  `Stopped`/`StoppedByHuman` so the supervisor could not claim work while screens were checked.
- The seeded main project (`AgentAtrium`, id `3cf1240f-1bfd-4f08-b3be-d18cc34f5fca`) received a
  deterministic PostgreSQL fixture (below). A separate empty project (`Empty Verification`, id
  `44444444-4444-4444-8444-444444444444`) verified empty-state copy without changing product code.
- Office check: the approval desk’s `data-approval-select` control is inside the `sr-only`
  accessible roster of the canvas office view; it was activated through its real DOM click
  handler, then the visible `data-office-action="open-board-review"` button was clicked normally.

### Persisted fixture rows (14 top-level rows + 2 child steps)

| Expected four-tab placement | Row | Status | Priority | Notes |
| --- | --- | --- | --- | --- |
| Queued | Verify goal · invoice intake end to end | Backlog | P1 | Goal with one Running and one Done child; `Goal 1/2`, `Working · 1 step` |
| Queued | Design the office view | Ready | P1 | created 08:10 |
| Queued | Add the review gate | Ready | P2 | created 08:20 |
| Queued | Write supervisor integration tests | Backlog | P2 | created 08:30 |
| Queued | Add budget guards | Backlog | P3 | created 08:40 |
| In progress | Review the database schema | Review | P2 | run `97f9d6e4-737e-49a3-83aa-daadb79ecdd1` |
| In progress | Wire the OpenCode event stream | Running | P1 | run `97f9d6e4-737e-49a3-83aa-daadb79ecdd2` |
| In progress | Plan the supervisor loop | Running | P1 | run `97f9d6e4-737e-49a3-83aa-daadb79ecdd3` |
| Failed | Verify blocked · receipt parser verify failure | Blocked | P1 | persisted `Blocked` pill, stop reason `Verify failed`, failed run exit 1 |
| Failed | Verify blocked · OCR worker lane offline | Blocked | P2 | persisted `Blocked` pill, stop reason `Configuration blocked`, failed run `b2000000-0000-4000-8000-000000000002` exit 1, $0.21 |
| Done | Verify cancelled · retired vendor export | Cancelled | P3 | newest run end 10:20 |
| Done | Draft the README | Done | P3 | run end 10:10 |
| Done | Set up Postgres, EF Core and migrations | Done | P3 | run end 10:00 |
| Done | Scaffold the AgentAtrium solution | Done | P3 | run end 09:50 |
| Child step | Verify goal step · parse a scanned receipt | Running | P1 | child of the verification goal; run `bb000001-0000-4000-8000-000000000002` |
| Child step | Verify goal step · store the parsed line items | Done | P2 | child of the verification goal; run `bb000001-0000-4000-8000-000000000003` |

Top-level rows total **14** (5 Queued + 3 In progress + 2 Failed + 4 Done). The two child steps
are not top-level and render only inside the expanded goal.

## Browser verification matrix

Every check below was exercised at both viewports. Screenshots are under
`docs/evidence/board-tabs-four/` (see [`manifest.md`](evidence/board-tabs-four/manifest.md)); raw
DOM measurements are in `docs/evidence/board-tabs-four/browser-results.json` and
`empty-results.json`.

| # | Check | 1440 px | 375 px | Observed result and evidence |
| --- | --- | --- | --- | --- |
| 1 | Exactly four tabs visible in order Queued, In progress, Failed, Done, each with its count; counts match top-level rows | **PASS** | **PASS** | Exactly **4** `role="tab"` buttons in order `queued`, `progress`, `failed`, `done`: labels `Queued` `In progress` `Failed` `Done`, counts **5 / 3 / 2 / 4**, sum **14** matching the 14 top-level fixture rows. Every tab is visible with `aria-controls="board-panel"`. At 375 the strip wraps into two rows: Queued + In progress on line 1, Failed + Done on line 2. `1440-default-queued.png`, `375-default-queued.png`. |
| 2 | Queued shows Backlog/Ready | **PASS** | **PASS** | Five rows in priority-first order: `Verify goal · invoice intake end to end` (`Backlog`, P1), `Design the office view` (`Ready`, P1), `Add the review gate` (`Ready`, P2), `Write supervisor integration tests` (`Backlog`, P2), `Add budget guards` (`Backlog`, P3). Hint `Backlog and ready work · priority first`. `1440-default-queued.png`, `375-default-queued.png`. |
| 3 | In progress shows Running/Review (not Blocked) | **PASS** | **PASS** | Three rows: `Review the database schema` (`Review`, P2), `Wire the OpenCode event stream` (`Running`, P1), `Plan the supervisor loop` (`Running`, P1). No Blocked row. Hint `Review first · then running`. `1440-progress.png`, `375-progress.png`. |
| 4 | Failed shows only Blocked rows with the persisted Blocked pill | **PASS** | **PASS** | Two rows, both `data-status="Blocked"` and `data-display-status="Blocked"`, pill text `Blocked` (CSS `text-transform: uppercase`), in priority order: `Verify blocked · receipt parser verify failure` (`P1`, stop reason `Verify failed`, `run #1 · Failed · exit 1 · $0.15`) then `Verify blocked · OCR worker lane offline` (`P2`, stop reason `Configuration blocked`, `run #1 · Failed · exit 1 · $0.21`). Hint `Blocked work · retry or resolve`. `1440-failed.png`, `375-failed.png`. |
| 5 | Done shows Done/Cancelled | **PASS** | **PASS** | Four rows newest first by run end: `Verify cancelled · retired vendor export` (`Cancelled`), `Draft the README` (`Done`), `Set up Postgres, EF Core and migrations` (`Done`), `Scaffold the AgentAtrium solution` (`Done`). Row pills render `Cancelled` / `Done`. Hint `Newest first · shipped this cycle`. `1440-done.png`, `375-done.png`. |
| 6 | Default is Queued | **PASS** | **PASS** | Fresh board load of `/?project=3cf1240f-1bfd-4f08-b3be-d18cc34f5fca` renders panel `data-board-tab="queued"`, exactly one tab with `aria-selected="true"` (`board-tab-queued`), and zero selected rows (`aria-pressed="true"` count 0). |
| 7 | Switching through all four tabs works | **PASS** | **PASS** | Clicking `Queued → In progress → Failed → Done → Queued` set panel `data-board-tab` and the single selected tab to `queued`, `progress`, `failed`, `done`, `queued` in order at both widths. |
| 8 | Selection, run evidence and expanded goal survive a four-way round trip | **PASS** | **PASS** | Expanded the Queued goal: `aria-expanded="true"`, `Goal 1/2`, `Working · 1 step`, two child rows (`parse a scanned receipt` Running run `bb000001…0002`, `store the parsed line items` Done run `bb000001…0003`). Selected `Review the database schema` on In progress: row `aria-pressed="true"`, row evidence `run #1 · Needs approval · exit 0 · $0.37`, run id `97f9d6e4-737e-49a3-83aa-daadb79ecdd1`; at 1440 the sidebar `run-detail` kept the same run id. After Queued → In progress → Failed → Done → Queued the goal is still expanded with both child steps and the same run ids; returning to In progress the selected row and sidebar/row evidence still carry run `97f9d6e4-737e-49a3-83aa-daadb79ecdd1`. At 375 the sidebar is CSS-hidden (`xl:flex`) but selection state, row evidence and expanded goal persist in the DOM. `1440-progress-selected.png`, `375-progress-selected.png`, `1440-roundtrip-queued.png`, `375-roundtrip-queued.png`, `1440-goal-expanded-selected.png`, `375-goal-expanded-selected.png`. |
| 9 | Failed ordering and empty state render correctly | **PASS** | **PASS** | Failed order is P1 receipt parser then P2 OCR lane (priority, creation, id). Empty project (`?project=4444…`) keeps all four counts `0 / 0 / 0 / 0`; Failed empty EN `Nothing is stuck right now.` / CS `Nic se nezaseklo.`; all four empty states are verified in check 13. `1440-failed.png`, `375-failed.png`, `1440-empty-en-failed.png`, `375-empty-en-failed.png`, `1440-empty-cs-failed.png`, `375-empty-cs-failed.png`. |
| 10 | In progress order shows Review before Running | **PASS** | **PASS** | Observed order: `Review the database schema` (`Review`, P2), `Wire the OpenCode event stream` (`Running`, P1), `Plan the supervisor loop` (`Running`, P1). Review leads both Running rows despite lower priority band. `1440-progress.png`, `375-progress.png`. |
| 11 | Search finds a Blocked task, selecting the result opens the Failed tab and selects the row | **PASS** | **PASS** | Typing `OCR worker` returns `Verify blocked · OCR worker lane offline` (`Blocked`, QA, P2, LINA). Selecting it closes the dialog, sets panel `data-board-tab="failed"`, selects task `b1000000-0000-4000-8000-000000000022` (`aria-pressed="true"`) with persisted `Blocked` pill and run evidence `run #1 · Failed · exit 1 · $0.21`; the sidebar run panel (at 1440) and row evidence carry run `b2000000-0000-4000-8000-000000000002`. `1440-search-dialog.png`, `1440-search-landed.png`, `375-search-dialog.png`, `375-search-landed.png`. |
| 12 | Office “Open board review” opens In progress | **PASS** | **PASS** | From `/office?project=…`, activating the approval desk selection and clicking the visible `Open board review` returns to `/?project=…` with panel `data-board-tab="progress"`, zero selected rows, no sidebar run panel, and the three In progress rows (Review first). `1440-office-approval-selected.png`, `1440-office-review-landed.png`, `375-office-approval-selected.png`, `375-office-review-landed.png`. |
| 13 | EN and Czech labels/hints/empty states for the four tabs and search copy render correctly in the language switcher | **PASS** | **PASS** | Via `/account` Preferences → `preferences-language-cs` then back to English. EN labels `Queued` / `In progress` / `Failed` / `Done`; hints `Backlog and ready work · priority first` / `Review first · then running` / `Blocked work · retry or resolve` / `Newest first · shipped this cycle`; empty `Nothing queued yet.` / `Nothing in progress.` / `Nothing is stuck right now.` / `Nothing has shipped yet.` CS labels `Ve frontě` / `V průběhu` / `Selhané` / `Hotové`; hints `Backlog a připravené · nejprve priorita` / `Nejprve revize · potom běžící` / `Zablokovaná práce · zkusit znovu nebo vyřešit` / `Nejnovější první · dokončeno v tomto cyklu`; empty `Zatím nic nečeká ve frontě.` / `Nic není v průběhu.` / `Nic se nezaseklo.` / `Zatím nic nebylo dokončeno.` Search EN: trigger title `Search queued, in-progress and failed tasks · Ctrl/Cmd+K`, heading `Search queued, in-progress and failed tasks`, placeholder `Search queued, in-progress and failed tasks…`, aria-label `Search queued, in-progress and failed tasks`, suggestions `Queued, in-progress and failed task suggestions`, hint `Type to search queued, in-progress and failed tasks. Try a task title, an agent name or a word from the acceptance criteria.`, no-results `No queued, in-progress or failed task matches "zzzz-no-match-xyz". Done and cancelled tasks are never searched.` CS: trigger `Hledat úkoly ve frontě, v průběhu a selhané · Ctrl/Cmd+K`, heading `Hledat úkoly ve frontě, v průběhu a selhané`, placeholder `Hledat úkoly ve frontě, v průběhu a selhané…`, aria-label `Hledat úkoly ve frontě, v průběhu a selhané`, suggestions `Návrhy úkolů ve frontě, v průběhu a selhaných`, hint `Začněte psát a hledejte úkoly ve frontě, v průběhu a selhané. Zkuste název úkolu, jméno agenta nebo slovo z kritérií přijetí.`, no-results `Žádný úkol ve frontě, v průběhu ani selhaný neodpovídá "zzzz-no-match-xyz". Hotové a zrušené úkoly se nikdy neprohledávají.` `1440-cs-queued.png`, `1440-cs-progress.png`, `1440-cs-failed.png`, `1440-cs-done.png`, `1440-cs-search-dialog.png`, `1440-empty-en-queued.png`, `1440-empty-en-failed.png`, `1440-empty-cs-queued.png`, `1440-empty-cs-failed.png`, and the matching `375-*` files. |
| 14 | At 1440 px and 375 px all four tabs are reachable/visible with no page horizontal overflow | **PASS** | **PASS** | **1440:** document `clientWidth/scrollWidth 1440/1440`, body `1440/1440`, `main` `720/720`, `scrollLeft 0`; strip `left 348` to `right 835.45`; tabs span `left 353` to `right 830.45`, all visible (`35 px` high). **375:** document `375/375`, body `375/375`, `main` `375/375`, `scrollLeft 0`; strip `left 20` to `right 355` (335 px wide, 84 px high) wrapping onto two lines: line 1 Queued `25–147.19` + In progress `151.19–287.98`, line 2 Failed `25–129.86` + Done `133.86–235.47`; all four tabs visible and inside 375 px with no horizontal overflow. `1440-final-queued.png`, `375-final-queued.png`. |

## Commands and output

Exact commands run in this worktree after merging `dev`:

### Build

```text
$ dotnet build AgentAtrium.slnx
...
Build succeeded.
    47 Warning(s)
    0 Error(s)
Time Elapsed 00:00:13.08
BUILD_EXIT=0
```

0 errors. Warnings are the existing NuGet vulnerability notices (NU1902/NU1903) and pre-existing
compiler/analyzer/test warnings; none comes from this docs-only verification commit.

### Targeted four-tab tests

```text
$ dotnet test tests/AgentAtrium.Tests/AgentAtrium.Tests.csproj --no-build --filter "FullyQualifiedName~HomeLiveRenderingTests|FullyQualifiedName~BoardPrioritySearchTests|FullyQualifiedName~LocalizationCatalogTests|FullyQualifiedName~LocalizationRenderingTests|FullyQualifiedName~TaskSearchTests"
Test run for .../tests/AgentAtrium.Tests/bin/Debug/net10.0/AgentAtrium.Tests.dll (.NETCoreApp,Version=v10.0)
A total of 1 test files matched the specified pattern.

Passed!  - Failed:     0, Passed:   168, Skipped:     0, Total:   168, Duration: 13 s - AgentAtrium.Tests.dll (net10.0)
TARGETED_TEST_EXIT=0
```

The four-tab Web rendering/search/localization coverage is green (168 passed, 0 failed, 0 skipped).

Re-confirmed on the unchanged tree before final verification: `dotnet build AgentAtrium.slnx` exited 0
with 0 errors, and the same targeted four-tab filter exited 0 with 168 passed, 0 failed, 0 skipped.

### Full suite

The builder session did not run the full `dotnet test AgentAtrium.slnx` command because the
supervisor owns the official project verify after this run (`dotnet build AgentAtrium.slnx &&
dotnet test AgentAtrium.slnx --no-build`). The build above exits 0 on the same tree and the
targeted four-tab suite exits 0; see the supervisor run record for the full-suite count.

## Deviations and observations

- The task worktree branch was based on the stale `0c85c82` tree, which lacked the prerequisite
  four-tab implementation despite it being landed on `dev` (`75cf00b`). The branch merged `dev`
  (`3cae53c`) before verification; no production file was edited by this verification commit.
- The browser is headless Chromium 140.0.7339.16 in the container through Playwright rather than
  a Windows desktop Chrome 159. The verification still drove the real installed browser against
  the live ASP.NET Core app and PostgreSQL fixture at both viewports with no mocked product state.
- Two expected pre-auth browser console errors (`401` / circuit negotiation JSON parse) occurred on
  the login page before authentication; all board, search, office and language flows completed
  without product errors.
- No product defect was observed in the four-tab verification matrix.

## Evidence

- Screenshots and captions: [`docs/evidence/board-tabs-four/manifest.md`](evidence/board-tabs-four/manifest.md).
- Raw browser measurements: [`docs/evidence/board-tabs-four/browser-results.json`](evidence/board-tabs-four/browser-results.json)
  and [`empty-results.json`](evidence/board-tabs-four/empty-results.json).
- The same selected images with a JSON manifest are in `.agentatrium/evidence/` for the review UI.
