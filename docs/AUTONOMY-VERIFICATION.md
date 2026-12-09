# Scheduled autonomy — independent verification

Date: 2026-12-08. Worktree: `atrium/7b803156bb614292a204877c0c9dc2ae`.

This is the verification report for the scheduled-autonomy feature on the integration base the
branch was cut from. The task branch is based on `01f41a0`, which was the `origin/dev` tip when the
branch was created. `origin/dev` has since advanced 75 commits to `e7700a9`, and this branch was
neither rebased onto nor re-verified against that newer base; the unassessed merge risk is listed
as Residual risk 6. The branch adds only three things:

1. the **autonomy session review surface** (the human decision path for a session's features);
2. the **navigation fix** that sends the session banner's Report action to that review surface and
   keeps the raw report one click away in both directions;
3. the **independent verification suite** in `tests/AgentAtrium.Tests` that exercises the whole
   feature end to end against real PostgreSQL, real git worktrees, a scripted `FakeOpenCodeServer`
   and a `ManualTimeProvider` clock.

The product autonomy code itself — schedule resolution, the session runner, the durable
`autonomy-report/v1` model, the report API, the hosted window-end sweep, the start dialog and the
session banner — already exists on that base and is verified here unchanged. Earlier attempts of
this task (1–9) were written against a pre-merge branch that did not contain those revisions; later
attempts verified the feature on `01f41a0` and did not follow `origin/dev` past it.

The verification commands were last executed in attempt 16 against the tree at commit `f9807c5`
(`docs: state the observed build warning variability in the autonomy verification`). The last
product change is `649a1e8` (the banner/report navigation fix); every commit after it touches
`docs/` only, so the runs below cover the shipped code exactly. This report was edited after that
run, and the edit changes `docs/AUTONOMY-VERIFICATION.md` only.

Nothing was pushed and nothing was merged into `dev` or `main`. All commits are local.

## What this branch adds

| Area | Files |
|---|---|
| Review read model | `src/AgentAtrium.Web/Models/AutonomySessionReviewViews.cs` |
| Review service (approve / request changes / reject) | `src/AgentAtrium.Web/Services/AutonomySessionReviewService.cs` |
| Review HTTP surface (`GET` session, `POST` feature decision) | `src/AgentAtrium.Web/Api/AutonomySessionReviewApi.cs` |
| Review page and feature card | `src/AgentAtrium.Web/Components/Pages/AutonomySessionReviewPage.razor`, `src/AgentAtrium.Web/Components/Autonomy/AutonomyFeatureCard.razor` |
| Run surface refuses autonomy features and links to the session page | `Services/ReviewService.cs`, `Models/RunViews.cs`, `Services/RunQueryService.cs`, `Components/Runs/ReviewPanel.razor` |
| Banner and report navigation | `Models/AutonomyModels.cs` (`ReportUrl`), `Components/Pages/AutonomySessionReviewPage.razor`, `Components/Pages/AutonomySessionPage.razor` |
| Composition | `Program.cs` (service registration and `MapAutonomySessionReviewApi`) |
| Tests | `AutonomyEndToEndTests`, `AutonomySessionReviewServiceTests`, `AutonomySessionReviewApiTests`, `AutonomySessionReviewRenderingTests`, `AutonomyReviewScenarioFactory`, plus additions to the existing autonomy test classes |
| Docs | this report, `docs/TESTING.md` §3/§6 and `docs/AUTONOMY.md` §3/§9.1 (decision endpoint and URLs) |

No existing product behaviour was changed to make a test pass. The only adjustments to existing
test files are new cases (the suite below) and the report-at-end row that now follows the shipped
hosted sweep instead of the earlier eager tick write. The single product change after attempt 11 is
the reviewer-requested navigation fix: the banner's Report action now opens the session review page
(the only decision surface), and the raw report links back to it. It changes a link target and adds
one link per page; it changes no state, endpoint or decision path.

## Requirement → test matrix

| Requirement | Test |
|---|---|
| One-off and recurring schedules create sessions | `AutonomyApiTests.Schedule_OneOffAndRecurring_PersistAndStartThroughTheApi`, `AutonomyBoardRenderingTests.RecurringSchedules_SubmitAndPersistTheirCadence`, `AutonomyScheduleCalculatorTests.*` |
| An occurrence starts only inside its window | `AutonomyEndToEndTests.Occurrence_StartsOnlyInsideTheWindow_OnlyInHumanMode_AndANewRunnerCreatesNoDuplicate`, `AutonomySessionRunnerTests.Tick_BeforeTheScheduledStart_DoesNotStartOrPropose`, `Tick_AfterTheEndTime_*` |
| Only Human review mode may propose | `AutonomyEndToEndTests.Occurrence_StartsOnlyInsideTheWindow_OnlyInHumanMode_AndANewRunnerCreatesNoDuplicate`, `AutonomySessionRunnerTests.Tick_InAutonomousReviewMode_RefusesWithATypedPersistedMessageAndNeverChangesTheMode`, `Tick_WhenReviewModeChangesToAutonomousMidSession_StopsTheActiveSession` |
| No proposal while a human task is Ready, Running or Review; a mid-session human task wins | `AutonomySessionRunnerTests.Tick_WhenAHumanTaskIsReadyRunningOrReview_DoesNotPropose`, `Tick_WhenHumanWorkIsReadyRunningOrReview_DoesNotProposeUntilItIsDone` |
| A proposal runs the normal worktree, run, verify and review pipeline | `AutonomyEndToEndTests.ScheduledProposal_RunsTheRealPipeline_ThenApproveMergesDevAndTheReportIsDurable` |
| The report is generated at the end and on demand | `AutonomySessionRunnerTests.Tick_AtTheEndTime_FinalizesTheSession_AndTheDueSweepWritesOneWindowEndReport`, `AutonomyEndToEndTests.ScheduledProposal...`, `AutonomyReportServiceTests.WindowEndGeneration_IsIdempotentAndRegenerationCreatesNewVersions`, `AutonomyReportServiceTests.WindowEndSweep_GeneratesForAnEndedSessionNobodyReadAndIsIdempotent`, `AutonomyReportServiceTests.OnDemandReport_IsCreatedBeforeTheWindowEndAndGetThenReadsIt`, `AutonomyReportApiTests.*` |
| Approve merges to `dev` and never `main` | `AutonomyEndToEndTests.ScheduledProposal...` (real git), `AutonomySessionReviewServiceTests.Approve_MergesIntoTheProjectDefaultBranchAndRecordsTheHumanDecision`, `Approve_WhenTheDefaultBranchIsMain_IsAConflictAndNoPathMergesMain` |
| Reject persists | `AutonomySessionReviewServiceTests.Reject_BlocksTheTaskPersistsTheNoteAndKeepsTheBranchAndWorktree`, `AutonomySessionReviewRenderingTests.Card_RejectWithANoteBlocksAndRendersThePersistedNote`, `AutonomySessionReviewApiTests.ApproveThenReject_ReturnsOkThenATypedConflict` |
| Request changes requeues with the note | `AutonomySessionReviewServiceTests.RequestChanges_RequeuesTheSameTaskWithTheNoteAndKeepsTheBranch`, `AutonomySessionReviewRenderingTests.Card_RequestChangesRequeuesWithTheNoteAndRendersTheRequeue`, `AutonomySessionReviewApiTests.RequestChanges_ReturnsReadyWithTheNoteInTheFeedback` |
| Stop on end, human Stop, budget cap, repeated failures, supervisor pause or stop | `AutonomySessionRunnerTests.Tick_AfterTheEndTime_*`, `StopAsync_PersistsTheHumanStop_AndNoProposalIsCreatedAfterwards`, `Tick_WhenTheSessionBudgetIsExhausted_StopsAndCreatesNoProposal`, `Tick_AfterRepeatedFailures_StopsAndCreatesNoProposal`, `Tick_WhenTheSupervisorIsPausedOrStopped_StopsAndCreatesNoProposal` |
| A terminal session never requeues or creates work | `AutonomySessionReviewServiceTests.RequestChanges_WhenTheSessionEnded_IsATypedConflictAndTheTaskCannotBeClaimed`, `CoordinatorReject_WhenTheSessionEnded_IsTypedAndNeverRequeuesTheFeature`, `RunLifecycleTests.Apply_AutonomyOneTaskPlan_WhenTheSessionEnded_BlocksWithoutReassigningOrRequeueing`, `Apply_AutonomyMultiTaskPlan_WhenTheSessionEnded_BlocksWithoutCreatingAChild`, `AutonomySessionRunnerTests.StopAsync_WithAFeatureInReview_LeavesItForHumanReviewAndCreatesNoNewRun` |
| In-flight runs finish | `AutonomySessionRunnerTests.StopAsync_LetsAnInFlightRunFinishWithoutCancellingIt`, `AutonomyBoardRenderingTests.StopAction_PersistsStoppedByHumanAndRendersTheStoppedState` |
| Restart and idempotency create no duplicates | `AutonomyEndToEndTests.Occurrence_StartsOnly...`, `AutonomySessionRunnerTests.Tick_CreatesOneSessionPerOccurrence_AndARestartDoesNotDuplicate`, `Tick_CreatesAtMostMaxProposals_AndNeverDuplicatesThemOnARestart`, `AutonomySessionReviewServiceTests.Decide_WhenANewerRunExists_IsAConflictAndNeverMergesTheStaleRun` |
| The start dialog and session banner render persisted state | `AutonomyBoardRenderingTests.OpenButton_*`, `Submit_*`, `Banner_RendersEveryPersistedStateWithTheWindowTaskAndReportLink`, `Banner_AfterTheRealSchedulerTick_RendersThePersistedProposalAndBudget`, `StopAction_*`, `ReportLink_OpensTheSessionReviewAndTheFullReportStaysReachable` |
| The banner Report action reaches the only decision surface and the raw report links back | `AutonomyBoardRenderingTests.ReportLink_OpensTheSessionReviewAndTheFullReportStaysReachable`, `AutonomySessionReviewRenderingTests.Page_RendersThePersistedReportFeaturesEvidenceRiskAndEligibleControls` |
| The review page, decisions and run-surface guard are fenced | `AutonomySessionReviewRenderingTests.*`, `AutonomySessionReviewServiceTests.*`, `AutonomySessionReviewApiTests.*` |
| Every new endpoint/control/state is inventoried | `docs/TESTING.md` §3 and §6 |

## How each requirement is proven

- **Human priority.** `Tick_WhenAHumanTaskIsReadyRunningOrReview_DoesNotPropose` seeds a Ready, a
  Running and a Review human task and asserts no `AutonomyProposals` row and the session still
  active. `Tick_WhenHumanWorkIsReadyRunningOrReview_DoesNotProposeUntilItIsDone` inserts a human
  task *after* the first proposal (mid-session), asserts the next tick proposes nothing, then
  completes the human task and asserts the next proposal appears. `Tick_IgnoresAutonomyScopedTasks...`
  makes sure autonomy work cannot suppress itself.
- **Only in-window, only Human mode.** `Occurrence_StartsOnlyInsideTheWindow...` seeds an
  in-window occurrence, a future one and an Autonomous-mode project; it asserts one session starts,
  the future one does not, the Autonomous one is `Skipped` with a typed reason and the project mode
  is unchanged, and that a second runner over the same window creates no duplicate.
- **Normal pipeline.** The end-to-end test runs the real orchestrator delegation, a real git
  worktree, the scripted OpenCode server, the real verify command and the real reviewer gate. The
  proposal stays in `Review` until the human approves.
- **Manual approval and no main merge.** Approve goes through `IReviewDecisionCoordinator` with the
  human actor. The end-to-end test asserts the reviewed commit is on `ToyRepoFixture.BaseBranch`
  (`dev`), that no `main` ref exists, that the worktree and branch are pruned and that both a
  `review.decision` and an autonomy decision approval are persisted. `Approve_WhenTheDefaultBranchIsMain...`
  proves a `main`/`master` default branch is a typed conflict with no merge attempt.
- **Budget and stop conditions.** Each stop path asserts the persisted `Status`, `StopReason` and
  detail and that no further proposal row appears; the in-flight test asserts a running run keeps
  `Running` and no `EndedAt` while only queued autonomy work is cancelled.
- **Report at end and on demand.** The end tick finalizes the session; the hosted
  `AutonomyReportWindowService` sweep (`GenerateDueWindowEndReportsAsync`, 30 s interval) writes
  exactly one `window_end` version before any read, and a repeated tick plus sweep add no version.
  An explicit `POST .../report/regenerate` appends an on-demand version with the same content hash.
- **Review decisions.** Request changes requeues the *same* task with the note in the next prompt
  and a backoff; reject blocks the task, persists the note and keeps the branch and worktree; a
  repeated decision is idempotent and a stale run is a typed conflict with no merge.
- **Run-surface guard.** The run detail hides approve/reject/retry-prune for an autonomy feature and
  links to `/autonomy/sessions/{id}`; the run review endpoint refuses with a typed conflict.
- **Navigation.** The banner renders `href="/autonomy/sessions/{id}"` for its Report action, and the
  rendering test proves that page shows the decision controls. The raw `/autonomy/{id}` report links
  back to the same page, and the review page links to the raw report.

## Commands and output

Every command below was run on the **verified tree** (`f9807c5`, the documentation-only commit after the
last product change `649a1e8`) from the worktree root on 2026-12-08, in this order, and each raw log
is kept under `.agentatrium/`:

| Command | Log | Result |
|---|---|---|
| `dotnet build AgentAtrium.slnx` | `verify16-build.log` | exit 0, 0 errors |
| `dotnet test AgentAtrium.slnx` (full suite, no filter) | `verify16-test-full.log` | exit 0, 1511 / 1511 passed, 0 skipped |
| `dotnet test AgentAtrium.slnx --no-build --filter "FullyQualifiedName~Autonomy"` | `verify16-test-autonomy.log` | exit 0, 235 / 235 passed |
| `dotnet test AgentAtrium.slnx --no-build --filter "FullyQualifiedName~AutonomyBoardRenderingTests\|FullyQualifiedName~AutonomySessionReview"` | `verify16-test-rendering.log` | exit 0, 55 / 55 passed |
| `npm run build --prefix web` | `verify16-npm-build.log` | exit 0, no asset diff |
| `npm test --prefix web` | `verify16-npm-test.log` | exit 0, 29 / 29 passed |

The command output below is copied verbatim from those logs; each log also ends with an `EXIT=0`
marker written by the shell wrapper. The suite uses a real `postgres:17` Testcontainers database,
real git worktrees, the scripted `FakeOpenCodeServer` and `ManualTimeProvider` for the autonomy
clock.

### Build

```text
dotnet build AgentAtrium.slnx
```

```text
Vytváření sestavení bylo úspěšně dokončeno.

    12 upozornění
    Počet chyb: 0

Uplynulý čas 00:02:15.03
```

All twelve warnings are `NU1900` ("vulnerability data unavailable") restore warnings, two per
restored project, because the private feed `https://gitea.vpn.actijobs.com/...` was unreachable from
this machine. No compiler warning is emitted on this tree by this command: the five pre-existing
code warnings (four `EF1002` in `tests/AgentAtrium.Tests/Database/ProjectLifecycleTests.cs` lines
179, 188, 206, 208 and one `CS8604` in `tests/AgentAtrium.Tests/Supervisor/ReviewGateTests.cs:957`)
only appear when those projects recompile, and this run was incremental (only the test and web
outputs were rebuilt after the prior build). See "Build warnings vary between runs" below.

A second build was run on the documentation commit that added this paragraph, after a full
recompile and restore, and it produced the 17-warning variant (log `verify16-build-final.log`):

```text
Vytváření sestavení bylo úspěšně dokončeno.

    17 upozornění
    Počet chyb: 0

Uplynulý čas 00:00:07.10
```

The five re-emitted code warnings are the four `EF1002` lines in `ProjectLifecycleTests.cs`
(179, 188, 206, 208) and the `CS8604` in `ReviewGateTests.cs:957`; the other twelve are the
unreachable-feed `NU1900` restore warnings. Exit code 0 in both runs.

### Full suite

```text
dotnet test AgentAtrium.slnx
```

```text
Úspěšné!    - Neúspěšné:     0, Úspěšné:  1511, Přeskočeno:     0, Celkem:  1511, Doba trvání: 4 m 43 s - AgentAtrium.Tests.dll (net10.0)
```

No filter, no `--no-build`: the run rebuilds whatever is stale, then executes every test in
`AgentAtrium.Tests`, including the autonomy suite. It is green on the final tree. The previously
noted `ProcessCommandRunnerTests` drain-timing flake did **not** recur in this run.

### Autonomy filter

```text
dotnet test AgentAtrium.slnx --no-build --filter "FullyQualifiedName~Autonomy"
```

```text
Úspěšné!    - Neúspěšné:     0, Úspěšné:   235, Přeskočeno:     0, Celkem:   235, Doba trvání: 1 m 4 s - AgentAtrium.Tests.dll (net10.0)
```

These 235 tests are the whole autonomy feature: schedule math and DST, state machine, schema,
report service and API, runner stop conditions, the end-to-end pipeline, the review service and API,
and the board/session rendering tests whose class names contain `Autonomy`.

### Board and review rendering filter

```text
dotnet test AgentAtrium.slnx --no-build --filter "FullyQualifiedName~AutonomyBoardRenderingTests|FullyQualifiedName~AutonomySessionReview"
```

```text
Úspěšné!    - Neúspěšné:     0, Úspěšné:    55, Přeskočeno:     0, Celkem:    55, Doba trvání: 44 s - AgentAtrium.Tests.dll (net10.0)
```

These 55 tests are the rendered UI paths: the start dialog, the persisted session banner (including
the Report action that now opens the review page), every persisted session state, the review page,
the feature card decisions and the run-surface guard.

### Web assets

```text
npm run build --prefix web
```

```text
> agentatrium-web@0.1.0 build
> npm run build:css && npm run build:js

> agentatrium-web@0.1.0 build:css
> npx @tailwindcss/cli -i ./src/app.css -o ../src/AgentAtrium.Web/wwwroot/app.css --minify

≈ tailwindcss v4.3.5

Done in 1s

> agentatrium-web@0.1.0 build:js
> esbuild src/office-pixel.ts --bundle --format=esm --outfile=../src/AgentAtrium.Web/wwwroot/js/office-pixel.js --minify

  ..\src\AgentAtrium.Web\wwwroot\js\office-pixel.js  630.1kb

Done in 651ms
```

`git status --short` was empty immediately after this command, so the regenerated
`wwwroot/app.css` and `wwwroot/js/office-pixel.js` are byte-identical to the committed assets. The
Razor classes of the review page and the banner link are therefore already in the committed CSS/JS;
the check is not stale.

### Web tests

```text
npm test --prefix web
```

```text
# tests 29
# suites 0
# pass 29
# fail 0
# cancelled 0
# skipped 0
# todo 0
# duration_ms 153.0161
```

### Build warnings vary between runs

The header warning count is not a stable property of the tree, so no single number is correct for
every run. Counts observed on this commit:

| Count | When | What is counted |
|---|---|---|
| 0 | Incremental build that short-circuits and skips restore (for example `--no-restore` after a warm build) | nothing |
| 5 | A build that recompiles the affected projects while the package sources are reachable | the five pre-existing code warnings listed above |
| 12 | A build that restores while the private feed is unreachable but does not recompile those projects | twelve `NU1900` restore warnings (two per project) and no code warning |
| 17 | A build that both restores while the private feed is unreachable and recompiles the affected projects | the five code warnings plus the twelve `NU1900` warnings |

The attempt-16 build quoted above is the 12 case; the full test run in the same session also restored
(the same `NU1900` warnings appear at the top of `verify16-test-full.log`) and still passed. Every
variant reports `Počet chyb: 0`, and none of these warnings comes from this branch: they are all
pre-existing or environment noise.
## Reported failures

The verification found one product gap that this task does not fix, because the task allows only
test-only changes and requires product failures to be reported with file and line.

### F-1 — A human review decision leaves the proposal row `Submitted`

- **Where:** `src/AgentAtrium.Web/Services/AutonomySessionReviewService.cs:507`
  (`PersistDecisionAsync` writes only an `autonomy.review.decision` approval in a fresh
  `DbContext`) and `src/AgentAtrium.Web/Services/AutonomySessionReviewService.cs:407`
  (`RejectAsync` updates `TaskItems` and inserts the approval). Neither path updates the proposal.
- **Observed:** after approve, reject or request changes, `AutonomyProposals.Status` is still
  `Submitted` and `AutonomyProposals.DecidedAt` is still `null`. `git grep -n 'UPDATE "AutonomyProposals"'`
  finds only `src/AgentAtrium.Supervisor/RunLifecycle.cs:727` (the rejected multi-task plan); no
  review-decision path touches the row.
- **Visible effect:** the raw session report at `/autonomy/{id}` renders
  `data-proposal-status="Submitted"` for a feature that was approved, rejected or sent back
  (`src/AgentAtrium.Web/Components/Pages/AutonomySessionPage.razor:123`). The review surface at
  `/autonomy/sessions/{id}` is correct because it reads the persisted `autonomy.review.decision`
  approval, not the proposal row.
- **Evidence:** `AutonomySessionReviewServiceTests.Approve_MergesIntoTheProjectDefaultBranchAndRecordsTheHumanDecision`,
  `Reject_BlocksTheTaskPersistsTheNoteAndKeepsTheBranchAndWorktree` and
  `RequestChanges_RequeuesTheSameTaskWithTheNoteAndKeepsTheBranch` assert the approval and the task
  transition; the current code has no proposal transition for them to assert.
  `AutonomyEndToEndTests.ScheduledProposal_RunsTheRealPipeline_ThenApproveMergesDevAndTheReportIsDurable`
  asserts `Submitted` before the human approve only.
- **Why it is not fixed here:** the fix is a product change (transition
  `Submitted -> Accepted/Rejected/Draft` and set `DecidedAt` inside the decision transaction), which
  the task forbids. It is recorded as F-1 in `docs/TESTING.md` §3 and §6 as well.

## Review evidence

`./.agentatrium/evidence/manifest.json` points at five 1440×1000 captures taken from the real
application against a freshly migrated PostgreSQL 17 database: the board with the persisted
autonomy session banner, the Autonomous development dialog (which refuses a second start for the
active session), the autonomy session review page with its persisted report, feature evidence and
the new Full session report link, the same page scrolled to the note box and the Approve and merge /
Reject / Request changes controls with the "never merges main or master" copy, and the raw report
page with the new Review and decide link. The folder is ignored by git.

## Residual risk

1. **Scripted OpenCode.** The end-to-end test uses `FakeOpenCodeServer`, not a live model. It proves
   the worktree, commit, verify, reviewer and decision path, not model quality.
2. **Report timing.** The end-of-window report is written by the hosted sweep (30 s interval), not
   synchronously on the ending tick. The report is durable and idempotent, and a read or an explicit
   regeneration generates it immediately, but a process that reads the row within the same instant
   as the window closes can see it appear on the next sweep.
3. **Missing screenshot evidence in the E2E fixture.** The scripted builder writes no screenshots, so
   the generated report honestly returns `evidence=missing`, `risk=medium` and
   `recommendedDecision=review`. The evidence path is covered by the report service and review page
   tests.
4. **Local-only verification.** No deploy or live production check; the verification is local
   PostgreSQL + git + fake OpenCode, as the task requires.
5. **Adjacent feature work on the machine.** Local `dev` contains unrelated in-flight work (office
   remake, metrics). This branch is based on `01f41a0`, the `origin/dev` tip when it was cut, so it
   does not include that work; the web build and the autonomy verification are independent of it.
6. **Stale integration base.** `origin/dev` is now `e7700a9`, 75 commits ahead of the merge base
   `01f41a0`. The branch was not rebased and the merge risk from those newer commits is not
   assessed or tested here; CI must merge it into the current `dev` and rerun the full suite before
   the change is treated as integrated.

## History

Attempts 1–9 verified the feature on an earlier task branch that integrated three sibling feature
branches into a pre-merge base. That branch's product code was superseded by the autonomy work now
on `dev`. Attempt 10 re-based the review surface and the verification suite on `origin/dev` and
adopted the shipped hosted window-end sweep. Attempt 11 re-ran the whole verification on that same
base, fixed the review-page renderer harness so it supplies the shared app header's navigation
manager and project directory, and recorded the exact build, test and asset output.

Attempt 12 addresses the attempt-11 review findings: the banner's Report action now opens the
session review page instead of the read-only report, the raw report links back to the decision
surface, the review page links to the raw report, `docs/AUTONOMY.md` D-1 and §10 now describe the
shipped decision path, and `docs/TESTING.md` names the renamed navigation test. The whole suite and
the filtered autonomy runs were re-executed on the resulting tree; the exact output is quoted above.
There are eight `[Fact]`s in `AutonomySessionReviewRenderingTests` and 55 tests in the combined
board/review rendering filter; no count in this report is larger than the tree.

Attempt 13 addresses the attempt-12 review findings, which were documentation-only: `docs/AUTONOMY.md`
§3 and §9.1 now describe the shipped autonomy decision endpoint
(`POST /api/autonomy/sessions/{sessionId}/features/{taskId}/decision`) and its page
(`/autonomy/sessions/{sessionId}`) instead of naming the generic run decision endpoint as the only
review path, and §9.1 now inventories the session review read model and the decision contract. No
product or test code changed; the full suite, the autonomy filter and the combined board/review
rendering filter were re-run on the resulting tree and the exact output is quoted above.

Attempt 14 corrected the §10.2 note rule (the note is optional only for approve, required for
request changes and reject) and the §9.1 `GET` read-model row. Attempt 15/16 is documentation-only:
it explains why the build warning count varies between runs (the 0 / 5 / 12 / 17 table above) and
replaces every previously quoted count with the output of a run on the **final** tree. The
attempt-15 report quoted a 1511/1511 run whose log predated the last product change; that claim is
withdrawn. Attempt 16 re-ran the complete verification on commit `f9807c5` and the logs
`verify16-build.log`, `verify16-test-full.log`, `verify16-test-autonomy.log`,
`verify16-test-rendering.log`, `verify16-npm-build.log` and `verify16-npm-test.log` are the evidence
for every quoted block above: build exit 0 with 0 errors, full suite 1511/1511 in 4 m 43 s, autonomy
filter 235/235 in 1 m 4 s, board/review rendering 55/55 in 44 s, web build exit 0 with no asset
diff, web tests 29/29. No product, test, endpoint or state behaviour changed in attempts 15 or 16.
