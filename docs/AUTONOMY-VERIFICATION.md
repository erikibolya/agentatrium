# Scheduled autonomy — independent verification

Date: 2026-12-08. Worktree: `atrium/7b803156bb614292a204877c0c9dc2ae`.

This is the verification report for the scheduled-autonomy feature on the **current** integration
base. The task branch starts at `origin/dev` (`01f41a0`) and adds only three things:

1. the **autonomy session review surface** (the human decision path for a session's features);
2. the **navigation fix** that sends the session banner's Report action to that review surface and
   keeps the raw report one click away in both directions;
3. the **independent verification suite** in `tests/AgentAtrium.Tests` that exercises the whole
   feature end to end against real PostgreSQL, real git worktrees, a scripted `FakeOpenCodeServer`
   and a `ManualTimeProvider` clock.

The product autonomy code itself — schedule resolution, the session runner, the durable
`autonomy-report/v1` model, the report API, the hosted window-end sweep, the start dialog and the
session banner — already exists on `origin/dev` and is verified here unchanged. Earlier attempts of
this task (1–9) were written against a pre-merge branch that did not contain those revisions; this
attempt re-bases the verification on the current `dev` and re-runs everything.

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

Run from the worktree root on 2026-12-08, in this order. Exact output is quoted below after the
final run (see "Post-run output").

```text
dotnet build AgentAtrium.slnx
dotnet test AgentAtrium.slnx
npm run build --prefix web
npm test --prefix web
```

The suite uses a real `postgres:17` Testcontainers database, real git worktrees, the scripted
`FakeOpenCodeServer` and `ManualTimeProvider` for the autonomy clock.

### Attempt 14 re-verification

Attempt 14 changed documentation only (the §10.2 note rule and the §9.1 `GET` read-model row). The
same tree was re-verified on 2026-12-08:

- `dotnet build AgentAtrium.slnx` — build succeeded, 0 errors. The warning count varies between
  runs (0, 5 or 17) because it counts restore-time feed warnings as well as compiler warnings; see
  "Build warnings vary between runs" under Post-run output.
- `dotnet test AgentAtrium.slnx --no-build` — the first run was 1510/1511 because the pre-existing
  timing test `ProcessCommandRunnerTests.RunAsync_ChildHoldingPipes_ReturnsPartialOutputWithinBoundedDrainTimeout`
  measured 1246 ms against its 300–1200 ms window while the full suite was loading the host. It
  passed alone in 635 ms, and the full rerun was green at 1511/1511 (7 m 4 s); the 235 autonomy
  tests were green in that same run.
- `npm run build --prefix web` — same output as below; `git status` showed no change to
  `wwwroot/app.css` or `wwwroot/js/office-pixel.js`.

Residual risk: the drain-timing test is host-load-sensitive on Windows and can exceed its upper
bound under a loaded full-suite run; it is unrelated to autonomy and unchanged by this task.

### Post-run output

Exact output from attempt 13 on this tree. The filtered re-runs reuse the full build's output and
therefore pass `--no-build`. The build block is one observed run; see "Build warnings vary between
runs" for why the warning count is not stable.

```text
dotnet build AgentAtrium.slnx
```

```text
Vytváření sestavení bylo úspěšně dokončeno.
    5 upozornění
    Počet chyb: 0

Uplynulý čas 00:00:09.87
```

All five code warnings are pre-existing on `origin/dev`: four `EF1002` interpolated-SQL warnings in
`tests/AgentAtrium.Tests/Database/ProjectLifecycleTests.cs` (lines 179, 188, 206, 208) and one
`CS8604` nullable warning in `tests/AgentAtrium.Tests/Supervisor/ReviewGateTests.cs:957`. No warning
comes from this branch. The elapsed time varies slightly per run.

#### Build warnings vary between runs

The header warning count is not a stable property of the tree, so no single number is correct for
every run. Three counts were observed on the same commit:

| Count | When | What is counted |
|---|---|---|
| 0 | Incremental build that short-circuits and skips restore (for example `--no-restore` after a warm build) | nothing |
| 5 | Restore runs and the package sources are reachable | the five pre-existing code warnings above |
| 17 | Restore runs while the private feed `https://gitea.vpn.actijobs.com/...` is unreachable | the five code warnings plus twelve `NU1900` "vulnerability data unavailable" warnings, two per restored project |

The twelve `NU1900` lines are environment noise (a private NuGet feed is offline), not code
warnings, and they disappear when that feed is reachable. A build that prints `0 upozornění` is a
short-circuited rebuild of exactly the same tree and also reports `Počet chyb: 0`. The attempt-15
re-run on 2026-12-08 with an unreachable feed printed:

```text
Vytváření sestavení bylo úspěšně dokončeno.
   17 upozornění
    Počet chyb: 0

Uplynulý čas 00:02:20.21
```

and the 17 warnings were exactly the five code warnings above plus twelve `NU1900` restore warnings
for `AgentAtrium.Supervisor`, `AgentAtrium.Worker.Core`, `AgentAtrium.Worker`,
`AgentAtrium.Infrastructure`, `AgentAtrium.Web` and `AgentAtrium.Tests` (two each).

```text
dotnet test AgentAtrium.slnx
```

```text
Úspěšné!    - Neúspěšné:     0, Úspěšné:  1511, Přeskočeno:     0, Celkem:  1511, Doba trvání: 7 m 40 s - AgentAtrium.Tests.dll (net10.0)
```

```text
dotnet test AgentAtrium.slnx --no-build --filter "FullyQualifiedName~Autonomy"
```

```text
Úspěšné!    - Neúspěšné:     0, Úspěšné:   235, Přeskočeno:     0, Celkem:   235, Doba trvání: 1 m 30 s - AgentAtrium.Tests.dll (net10.0)
```

```text
dotnet test AgentAtrium.slnx --no-build --filter "FullyQualifiedName~AutonomyBoardRenderingTests|FullyQualifiedName~AutonomySessionReview"
```

```text
Úspěšné!    - Neúspěšné:     0, Úspěšné:    55, Přeskočeno:     0, Celkem:    55, Doba trvání: 1 m 18 s - AgentAtrium.Tests.dll (net10.0)
```

```text
npm run build --prefix web
```

```text
> agentatrium-web@0.1.0 build
> npm run build:css && npm run build:js

> agentatrium-web@0.1.0 build:css
> npx @tailwindcss/cli -i ./src/app.css -o ../src/AgentAtrium.Web/wwwroot/app.css --minify

≈ tailwindcss v4.3.5

Done in 165ms

> agentatrium-web@0.1.0 build:js
> esbuild src/office-pixel.ts --bundle --format=esm --outfile=../src/AgentAtrium.Web/wwwroot/js/office-pixel.js --minify

  ..\src\AgentAtrium.Web\wwwroot\js\office-pixel.js  630.1kb

Done in 206ms
```

The build writes no diff in `wwwroot/app.css` or `wwwroot/js/office-pixel.js`, so the committed
assets match the current Razor classes and the review page's utility classes were already built.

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
# duration_ms 227.4995
```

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
   remake, metrics). This branch is based on `origin/dev` instead, which keeps the web build and the
   autonomy verification independent of that work.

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
request changes and reject) and the §9.1 `GET` read-model row. Attempt 15 is documentation-only and
addresses the attempt-14 reviewer nit: the attempt-14 note claimed the build emitted "the same five
pre-existing warnings", while the reviewer's run of the same command printed 0. Both observations
are correct for different states of the build, so the note now states that the warning count varies
between runs and a new "Build warnings vary between runs" table explains the 0 / 5 / 17 counts. The
verify command `dotnet build AgentAtrium.slnx` was re-run on this tree and succeeded with 0 errors
(17 warnings: the five pre-existing code warnings plus twelve unreachable-feed `NU1900` warnings).
`dotnet test AgentAtrium.slnx --no-build` on the same tree passed 1511/1511 (0 skipped, 10 m 30 s).
No product, test, endpoint or state behaviour changed in attempt 15.
