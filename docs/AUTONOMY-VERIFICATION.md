# Scheduled autonomy — independent verification

Date: 2026-12-08. Worktree: `atrium/7b803156bb614292a204877c0c9dc2ae`.

This is the verification report for the scheduled-autonomy feature on the **current** integration
base. The task branch starts at `origin/dev` (`01f41a0`) and adds only two things:

1. the **autonomy session review surface** (the human decision path for a session's features);
2. the **independent verification suite** in `tests/AgentAtrium.Tests` that exercises the whole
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
| Composition | `Program.cs` (service registration and `MapAutonomySessionReviewApi`) |
| Tests | `AutonomyEndToEndTests`, `AutonomySessionReviewServiceTests`, `AutonomySessionReviewApiTests`, `AutonomySessionReviewRenderingTests`, `AutonomyReviewScenarioFactory`, plus additions to the existing autonomy test classes |
| Docs | this report and `docs/TESTING.md` §3/§6 |

No existing product behaviour was changed to make a test pass. The only adjustments to existing
test files are new cases (the suite below) and the report-at-end row that now follows the shipped
hosted sweep instead of the earlier eager tick write.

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
| The start dialog and session banner render persisted state | `AutonomyBoardRenderingTests.OpenButton_*`, `Submit_*`, `Banner_RendersEveryPersistedStateWithTheWindowTaskAndReportLink`, `Banner_AfterTheRealSchedulerTick_RendersThePersistedProposalAndBudget`, `StopAction_*`, `ReportLink_*` |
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

### Post-run output

Filled in from the final verification run; see the commit message for the same figures.

```text
dotnet build AgentAtrium.slnx
```

```text
Vytváření sestavení bylo úspěšně dokončeno.
    0 upozornění
    Počet chyb: 0

Uplynulý čas 00:00:04.44
```

A clean build also emits the four pre-existing `EF1002` interpolated-SQL warnings in
`tests/AgentAtrium.Tests/Database/ProjectLifecycleTests.cs`; the final incremental build quoted
above recompiles nothing and prints zero warnings and zero errors.

```text
dotnet test AgentAtrium.slnx
```

```text
Úspěšné!    - Neúspěšné:     0, Úspěšné:  1511, Přeskočeno:     0, Celkem:  1511, Doba trvání: 6 m 44 s - AgentAtrium.Tests.dll (net10.0)
```

```text
dotnet test AgentAtrium.slnx --no-build --filter "FullyQualifiedName~Autonomy"
```

```text
Úspěšné!    - Neúspěšné:     0, Úspěšné:   235, Přeskočeno:     0, Celkem:   235, Doba trvání: 1 m 29 s - AgentAtrium.Tests.dll (net10.0)
```

```text
npm run build --prefix web
```

```text
WEB_Vytváření sestavení bylo úspěšně dokončeno.
    0 upozornění
    Počet chyb: 0

Uplynulý čas 00:00:04.44
```

```text
npm test --prefix web
```

```text
WEB_Úspěšné!    - Neúspěšné:     0, Úspěšné:  1511, Přeskočeno:     0, Celkem:  1511, Doba trvání: 6 m 44 s - AgentAtrium.Tests.dll (net10.0)
```

## Review evidence

`./.agentatrium/evidence/manifest.json` points at four 1440×1000 captures taken from the real
application against a freshly migrated PostgreSQL 17 database: the board with the persisted
autonomy session banner, the Autonomous development dialog (which refuses a second start for the
active session), the autonomy session review page with its persisted report and feature evidence,
and the same page scrolled to the note box and the Approve and merge / Reject / Request changes
controls with the "never merges main or master" copy. The folder is ignored by git.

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
on `dev`. Attempt 10 re-bases the review surface and the verification suite on `origin/dev`, adopts
the shipped hosted window-end sweep, and re-runs the whole suite; the earlier attempt notes are no
longer applicable to this tree and were replaced by this report.
