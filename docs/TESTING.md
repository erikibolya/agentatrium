# AgentAtrium — testing

## 1. Policy

- No feature ships without a test of its user-visible path and persisted state.
- No bug fix ships without a test that reproduces the bug on the old code.
- UI tests assert rendered text, classes or geometry, not only "the handler ran".
- The full suite runs in CI on every push and pull request to `dev` and `main`.
- A red, cancelled or skipped required check is never merged.

## 2. Layers

| Layer | Tool | Scope |
|---|---|---|
| Unit | xUnit | State machines, prompt rendering, event normalization, budget math |
| Integration | xUnit + Testcontainers.PostgreSql | Migrations, seed, queue claim, lease expiry |
| Contract | xUnit + fake OpenCode server | Event stream parsing, reconnect, permission projection |
| E2E | Playwright (planned) | Create task, start loop, task reaches Done, diff and run log exist |
| Visual | Playwright screenshot (planned) | Board states and office canvas mount/destroy |

Integration tests use `PostgresFixture` in `tests/AgentAtrium.Tests/Database/`:

- one `postgres:17` container per test assembly, started once with a bounded startup timeout and disposed once;
- one database per xUnit collection on that container, so a parallel collection cannot truncate another collection's rows;
- `PostgresFixture.InitializeAsync` applies migrations with `db.Database.MigrateAsync()` before the first test;
- `CreateRetryingDbContext()` / `CreateRetryingFactory()` produce contexts with the production `EnableRetryOnFailure(3, 2s, null)` policy, so a test can prove that a user-initiated transaction runs through `Database.CreateExecutionStrategy()`;
- `ResetAsync()` builds `TRUNCATE ... RESTART IDENTITY CASCADE` from every table mapped by `AtriumDbContext` (no hard-coded list) and runs it before every test.

Database tests require Docker. There is no skip path: when Docker is not running the tests fail and the run is blocked rather than silently green.

A new database test joins the collection and reuses the base class:

```csharp
[Collection(DatabaseCollection.Name)]
public sealed class TaskQueueTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task TryClaim_SkipsRowsLockedByAnotherTransactionWithoutBlocking()
    {
        await using var db = Database.CreateDbContext();
        // seed, claim, assert persisted state
    }
}
```

`DatabaseTestBase` calls `ResetAsync()` before each test. A test that needs the raw connection string (for Dapper or `SKIP LOCKED` experiments) can read `fixture.ConnectionString`.

Migration tests that need a controlled history use `TemporaryDatabase`: it creates a throwaway database on the shared container, so a test can apply `Initial`, insert old-shaped rows with raw SQL, then apply M2 or run `Down` without disturbing the collection database. `SchemaCatalog` reads `information_schema` and `pg_indexes`, which is the only way to cover indexes that exist in the migration SQL but not in the EF model.

Live-board interaction tests use `ComponentTestRenderer` (a real `Renderer`) with a fake `IDashboardService` that returns snapshot A then B and counts reads. The renderer expands child-component frames, so assertions see the rendered task rows, goal steps and office markup instead of only the page's own frames. `HtmlRenderer` never calls `OnAfterRenderAsync`, so static page tests never start the refresh loop; the interaction tests do, and they wait on rendered state through the bounded `BoundedWait` helper (poll plus hard deadline) instead of fixed sleeps. The office interop contract is asserted with `FakeJSRuntime`/`FakeJSModule`, which records `import`, `init`, `update`, `destroy` and their payloads and can gate or fail a call, so the canvas does not need a browser or a manual smoke check.

The task-search shortcut, focus return and row scroll live in `wwwroot/js/task-search.js`. Renderer tests assert the `import`, `registerShortcut`, `focus` and `scrollToTask` calls through the same fake JS runtime, so the keyboard and focus contract is covered without a browser. The search model itself is pure (`TaskSearch`) and tested directly for matching, scope and ranking.

The temporary-boost dialog's Tab trap and focus return live in `wwwroot/js/boost-dialog.js`. `TemporaryBoostDialogAccessibilityTests.Dialog_TrapsTabAndRestoresFocusToTheOpenerWhenItCloses` asserts the dialog arms the trap with its own element and releases it on Escape; `web/test/boost-dialog.test.mjs` drives the module with a minimal DOM stub for the Tab-at-the-edges wrap and the opener restore.

## 3. Current inventory

| Feature | Test | Status |
|---|---|---|
| Postgres fixture queries an empty database | `PostgresHarnessTests.Fixture_QueriesEmptyProjectsTable` | ✅ |
| Postgres fixture creates contexts from a factory | `PostgresHarnessTests.Fixture_CreatesContextsFromFactory` | ✅ |
| Postgres fixture runs PostgreSQL 17 | `PostgresHarnessTests.Fixture_RunsPostgres17` | ✅ |
| Concurrent fixtures share one container and get distinct databases | `PostgresHarnessTests.ConcurrentFixtures_GetDistinctDatabasesOnOneContainer` | ✅ |
| Concurrent lookups on a cold server return one initialized handle | `PostgresServerColdStartTests.ConcurrentLookups_ReturnOneFullyInitializedHandle` | ✅ |
| Migrations are applied on fixture initialization | `PostgresHarnessTests.Fixture_AppliesInitialMigration` | ✅ |
| M2 migration applies to an empty database and leaves no pending migrations | `QueueSchemaMigrationTests.MigrateAsync_OnAnEmptyDatabase_AppliesAllMigrationsWithoutPending` | ✅ |
| Dependency/scope migration applies to an empty database, adds the jsonb and nullable scope columns and leaves no pending migrations | `QueueSchemaMigrationTests.MigrateAsync_OnAnEmptyDatabase_AppliesAllMigrationsWithoutPending` / `MigratedColumns_KeepTheirDatabaseDefaults` | ✅ |
| Dependency/scope migration backfills existing tasks with an empty dependency array and a null scope | `QueueSchemaMigrationTests.Migration_BackfillsEmptyDependenciesAndNullWorkScopeOnExistingTasks` | ✅ |
| M2 migration preserves Initial rows and backfills one project loop per project | `QueueSchemaMigrationTests.Migration_OnTheInitialSchemaWithRows_PreservesDataAndBackfillsOneLoopPerProject` | ✅ |
| M2 migration renumbers attempts and reconciles `TaskItems.Attempts` | `QueueSchemaMigrationTests.Migration_RenumbersAttemptsWhenATaskAlreadyHasMultipleRuns` | ✅ |
| M2 migration closes older active runs, expires their pending approvals and keeps events | `QueueSchemaMigrationTests.Migration_ClosesOlderActiveRunsBeforeCreatingTheUniqueIndex` | ✅ |
| Equal active-run start times are tie-broken by run id | `QueueSchemaMigrationTests.Migration_UsesIdAsTheTieBreakerWhenActiveRunsStartAtTheSameTime` | ✅ |
| M2 migration upgrades the real demo seed without losing rows | `QueueSchemaMigrationTests.Migration_OnTheRealDemoSeed_PreservesRowsAndCreatesOneLoopPerProject` | ✅ |
| Migrated columns keep their database defaults | `QueueSchemaMigrationTests.MigratedColumns_KeepTheirDatabaseDefaults` | ✅ |
| Existing projects get `ReviewMode=Human` and `ReviewerRoleName=Reviewer` on migration | `QueueSchemaMigrationTests.Migration_FromTheM2Schema_BackfillsReviewDefaultsOnExistingProjects` | ✅ |
| Down migration removes the M2 table, columns, raw indexes and the dependency/scope columns (schema only, not the data repair) | `QueueSchemaMigrationTests.DownMigration_RemovesTheAddedTableColumnsAndIndexes` | ✅ |
| Queue and run indexes exist with their partial predicates | `QueueIndexTests.QueueIndexes_ExistWithTheirPartialPredicates` | ✅ |
| One active run per task is enforced | `QueueIndexTests.ActiveRunIndex_RejectsASecondActiveRunForTheSameTask` | ✅ |
| Attempt numbers are unique per task and advance on retry | `QueueIndexTests.AttemptIndex_RejectsTwoAttemptsWithTheSameNumberAndAllowsTheNextOne` | ✅ |
| Claim takes priority 1 first, then the oldest task, and increments the attempt | `TaskQueueTests.TryClaim_TakesPriorityThenOldestFirstAndIncrementsTheAttempt` | ✅ |
| Two concurrent claimers receive distinct tasks | `TaskQueueTests.TryClaim_TwoConcurrentClaimersReceiveDistinctTasks` | ✅ |
| A row locked by another transaction is skipped without blocking | `TaskQueueTests.TryClaim_SkipsRowsLockedByAnotherTransactionWithoutBlocking` | ✅ |
| A task whose `AvailableAt` is in the future is skipped | `TaskQueueTests.TryClaim_SkipsTasksWhoseAvailableAtIsInTheFuture` | ✅ |
| Claims are scoped to the project | `TaskQueueTests.TryClaim_IsScopedToTheRequestedProject` | ✅ |
| A dependent task waits while its dependency is Ready, Running, Review, Blocked or Cancelled and is claimed only after it is Done | `TaskQueueTests.TryClaim_DoesNotTakeATaskWhileItsDependencyIsNotDone` / `TryClaim_DoesNotTakeADependentTaskUntilItsReadyDependencyIsDone` | ✅ |
| Every dependency must be Done and a missing dependency never satisfies a task | `TaskQueueTests.TryClaim_RequiresEveryDependencyToBeDone` / `TryClaim_DoesNotTakeATaskWhoseDependencyIsMissing` | ✅ |
| Same-scope tasks claim oldest-first even when a newer task has higher priority, and never overlap while the earlier one is Running or Review | `TaskQueueTests.TryClaim_SameScopeClaimsOldestFirstEvenWhenTheNewerTaskHasHigherPriority` / `TryClaim_DoesNotTakeASameScopeTaskWhileAnEarlierOneIsRunningOrInReview` / `TryClaim_TwoConcurrentClaimersInOneScopeReceiveAtMostOneTask` | ✅ |
| Done, Blocked and Cancelled release the next same-scope task | `TaskQueueTests.TryClaim_AfterAnEarlierSameScopeTaskIsReleased_ClaimsTheNextTask` / `TryClaim_AfterAnEarlierSameScopeTaskIsBlockedByTheQueue_ClaimsTheNextTask` | ✅ |
| Tasks in different scopes remain claimable by two concurrent claimers | `TaskQueueTests.TryClaim_TasksInDifferentScopesAreClaimableByTwoConcurrentClaimers` | ✅ |
| A task that exhausted its attempts is not claimed | `TaskQueueTests.TryClaim_DoesNotTakeATaskThatExhaustedItsAttempts` | ✅ |
| Renewing a lease moves `LeaseUntil` for the current owner | `TaskQueueTests.Renew_ExtendsTheLeaseForTheCurrentOwner` | ✅ |
| A stale owner cannot renew, release, requeue or block | `TaskQueueTests.StaleOwner_CannotRenewReleaseRequeueOrBlock` | ✅ |
| A stale attempt with the same owner cannot mutate a newer claim | `TaskQueueTests.StaleAttempt_CannotMutateANewerClaimByTheSameOwner` | ✅ |
| Release returns the task to Ready, clears the lease and start time and allows the next attempt | `TaskQueueTests.Release_ReturnsTheTaskToReadyAndClearsTheLease` | ✅ |
| Release blocks instead of requeueing an exhausted task | `TaskQueueTests.Release_BlocksWhenTheAttemptBudgetIsExhausted` | ✅ |
| Requeue holds the task until `AvailableAt` and clears the start time | `TaskQueueTests.Requeue_ReturnsTheTaskToReadyWithABackoffTime` | ✅ |
| Requeue blocks instead of requeueing an exhausted task | `TaskQueueTests.Requeue_BlocksWhenTheAttemptBudgetIsExhausted` | ✅ |
| Block records reason and detail and clears the lease | `TaskQueueTests.Block_RecordsTheReasonAndClearsTheLease` | ✅ |
| `CountReadyAsync` counts only claimable tasks in the project | `TaskQueueTests.CountReady_CountsOnlyClaimableTasksInTheProject` | ✅ |
| `GetNextReadyAtAsync` returns null when the project has no claimable Ready task | `TaskQueueTests.GetNextReadyAt_WithoutAReadyTask_ReturnsNull` / `GetNextReadyAt_IgnoresAReadyTaskThatExhaustedItsAttempts` | ✅ |
| `GetNextReadyAtAsync` returns the earliest `AvailableAt` across the project's claimable Ready tasks | `TaskQueueTests.GetNextReadyAt_ReturnsTheEarliestAvailableAtOfTheProjectsReadyTasks` | ✅ |
| `GetNextReadyAtAsync` ignores Running, Backlog, Review, Blocked, Done, Cancelled and exhausted Ready rows | `TaskQueueTests.GetNextReadyAt_IgnoresEveryOtherTaskStatusAndExhaustedReadyRows` | ✅ |
| `GetNextReadyAtAsync` returns an already-due time instead of null | `TaskQueueTests.GetNextReadyAt_WithAReadyTaskInThePast_ReturnsThatTimeInsteadOfNull` | ✅ |
| An expired lease is recovered, the orphan run fails, the task is requeued on the infrastructure budget (agent attempt given back) and the agent becomes Idle | `TaskQueueTests.RecoverExpired_ReclaimsTheTaskAndFailsTheOrphanRun` | ✅ |
| An expired task whose latest run is already Failed requeues and resets the agent to Idle | `TaskQueueTests.RecoverExpired_WhenTheLatestRunIsAlreadyFailed_RequeuesAndResetsTheAgent` | ✅ |
| An expired task at the agent budget is not blocked: recovery gives the attempt back and advances the infrastructure counter | `TaskQueueTests.RecoverExpired_WhenTheLatestRunIsAlreadyFailedAtTheAgentBudget_RequeuesOnTheInfrastructureBudget` | ✅ |
| An expired task whose latest run is already Succeeded moves to Review and resets the agent to Idle | `TaskQueueTests.RecoverExpired_WhenTheLatestRunSucceeded_TransitionsToReviewAndNeverRequeues` | ✅ |
| Recovery expires pending approvals on the failed run | `TaskQueueTests.RecoverExpired_ExpiresPendingApprovalsOnTheFailedRun` | ✅ |
| Repeated lease expiry blocks with `InfrastructureFailed` and leaves the agent Idle | `TaskQueueTests.RecoverExpired_RepeatedLeaseExpiry_BlocksWithInfrastructureFailed` | ✅ |
| Lease recovery uses the configured infrastructure budget | `TaskQueueTests.RecoverExpired_UsesTheConfiguredInfrastructureBudget` | ✅ |
| Recovery leaves an agent that still has another active run untouched | `TaskQueueTests.RecoverExpired_DoesNotResetAnAgentWithAnotherActiveRun` | ✅ |
| Demo Running rows without a lease are untouched by recovery | `TaskQueueTests.RecoverExpired_LeavesDemoRunningTasksWithoutALeaseUntouched` | ✅ |
| Lease recovery is scoped to the project | `TaskQueueTests.RecoverExpired_IsScopedToTheRequestedProject` | ✅ |
| Startup lease recovery reclaims an expired lease before the first claim and the next tick runs the new attempt | `SupervisorRecoveryTests.ExecuteAsync_OnStartup_RecoversBeforeTheFirstClaimAndTheNextTickClaimsIt` | ✅ |
| Periodic lease recovery runs at the interval, not before, and does not spin | `SupervisorRecoveryTests.ExecuteAsync_RecoversOnTheIntervalAndNotBefore` | ✅ |
| A Stopped loop still recovers on the interval and never claims the recovered task | `SupervisorRecoveryTests.ExecuteAsync_WhenTheLoopIsStopped_StillRecoversOnTheIntervalButNeverClaims` | ✅ |
| Recovery reclaims only the expired lease and writes the failed run, expired approval and `run.failed` event | `SupervisorRecoveryTests.RecoverAsync_ReclaimsOnlyTheExpiredLeaseAndWritesTheRunEvidence` | ✅ |
| A live lease and an unleased Running row are never taken, and a recovery pass with no expired lease is a no-op | `SupervisorRecoveryTests.RecoverAsync_WithNoExpiredLease_IsANoOp` | ✅ |
| Recovery without a project is a no-op and records a zero count | `SupervisorRecoveryTests.RecoverAsync_WithoutAProject_IsANoOp` | ✅ |
| A throwing recovery keeps the worker alive and retries on the next interval | `SupervisorRecoveryTests.ExecuteAsync_WhenRecoveryThrows_KeepsTheWorkerAliveAndRetries` | ✅ |
| Board lists tasks by ascending priority, then `CreatedAt` | `BoardOrderingTests.Sort_OrdersByPriorityThenCreatedAtAndIgnoresStartedAt` | ✅ |
| Dashboard read model exposes the board order for persisted tasks | `DashboardServiceTests.GetSnapshot_OrdersTheBoardByAscendingPriorityThenOldestFirst` | ✅ |
| Task queue is registered in infrastructure DI | `DependencyInjectionTests.AddAtriumInfrastructure_RegistersTheTaskQueue` | ✅ |
| Project loop creation is idempotent under concurrent contexts | `ProjectLoopStoreTests.GetOrCreate_FromManyConcurrentContexts_CreatesOneLoop` | ✅ |
| Project loop enums are stored as names | `ProjectLoopStoreTests.StopReasonEnums_ArePersistedAsTheirNames` | ✅ |
| Project loop creation writes Stopped/supervisor strings | `ProjectLoopStoreTests.GetOrCreate_PersistsEnumsAsStringsWithTheSupervisorActor` | ✅ |
| Project loop store leaves an existing loop untouched | `ProjectLoopStoreTests.GetOrCreate_ReturnsAnExistingLoopWithoutOverwritingIt` | ✅ |
| Stopping a running loop writes reason/detail/actor/time and is idempotent | `ProjectLoopStoreTests.TryStop_OnARunningLoop_PersistsReasonDetailActorAndTimeAndIsIdempotent` | ✅ |
| Stopping a stopped or paused loop returns false and keeps the human's row | `ProjectLoopStoreTests.TryStop_WhenTheLoopIsNotRunning_ReturnsFalseAndKeepsTheRow` | ✅ |
| Stopping a missing loop row returns false and creates nothing | `ProjectLoopStoreTests.TryStop_WhenTheLoopRowDoesNotExist_ReturnsFalse` | ✅ |
| Starting a stopped loop sets the start, deadline, clears the stop and resets the heartbeat | `ProjectLoopStoreTests.Start_FromStopped_RecordsStartedDeadlineActorAndClearsThePreviousStop` | ✅ |
| Starting a project without a loop row creates and starts it | `ProjectLoopStoreTests.Start_WithoutALoopRow_CreatesOneAndStartsIt` | ✅ |
| Starting a running or paused loop is invalid and keeps the row | `ProjectLoopStoreTests.Start_WhenTheLoopIsNotStopped_ReturnsInvalidStateAndKeepsTheRow` | ✅ |
| Pausing keeps the deadline and records the human reason, actor and time | `ProjectLoopStoreTests.Pause_FromRunning_KeepsTheDeadlineAndRecordsReasonActorAndTime` | ✅ |
| Pausing a stopped or paused loop is invalid | `ProjectLoopStoreTests.Pause_WhenTheLoopIsNotRunning_ReturnsInvalidState` | ✅ |
| Resuming shifts the deadline by the paused duration and clears the stop | `ProjectLoopStoreTests.Resume_FromPaused_ShiftsTheDeadlineByThePausedDurationAndClearsTheStop` | ✅ |
| Resuming a loop without a deadline starts a fresh budget | `ProjectLoopStoreTests.Resume_WithoutADeadline_StartsAFreshBudget` | ✅ |
| Resuming a non-paused loop is invalid | `ProjectLoopStoreTests.Resume_WhenTheLoopIsNotPaused_ReturnsInvalidState` | ✅ |
| Stopping a running or paused loop records `StoppedByHuman`, detail, actor and time | `ProjectLoopStoreTests.Stop_FromRunningOrPaused_RecordsHumanReasonDetailActorTimeAndKeepsHistory` | ✅ |
| Stopping an already stopped loop is invalid and keeps its reason | `ProjectLoopStoreTests.Stop_WhenAlreadyStopped_ReturnsInvalidStateAndKeepsTheReason` | ✅ |
| Concurrent pauses have exactly one winner and persist that actor | `ProjectLoopStoreTests.ConcurrentPauses_OnlyOneActorWinsAndTheRowKeepsTheWinner` | ✅ |
| A conditional update that loses to another actor returns `Conflict` with the winner's row | `ProjectLoopStoreTests.Pause_WhenAnotherActorCommitsBeforeTheConditionalUpdate_ReturnsConflict` | ✅ |
| An empty actor is rejected without touching the row | `ProjectLoopStoreTests.Start_WithAnEmptyActor_ThrowsWithoutTouchingTheRow` | ✅ |
| A fresh seed creates one loop per project | `ProjectLoopStoreTests.Seed_CreatesOneLoopPerSeededProject` | ✅ |
| Supervisor without a project stays idle | `SupervisorLoopTests.ExecuteOnce_WithoutAProject_ReturnsIdle` | ✅ |
| A stopped or paused loop stays idle and never asks for work | `SupervisorLoopTests.ExecuteOnce_WhenTheLoopIsStoppedOrPaused_ReturnsIdleWithoutAskingForWork` | ✅ |
| A project without a loop row gets a Stopped row and stays idle | `SupervisorLoopTests.ExecuteOnce_WithAProjectAndNoLoopRow_CreatesAStoppedRowAndReturnsIdle` | ✅ |
| A running loop with an empty queue stops with `QueueEmpty` and persists reason/detail/actor/time | `SupervisorLoopTests.ExecuteOnce_WithARunningLoopAndNoWork_StopsWithQueueEmpty` | ✅ |
| A running loop with work runs the executor and then the lifecycle, in order, and propagates both values | `SupervisorLoopTests.ExecuteOnce_WithARunningLoopAndWork_RunsTheExecutorThenTheLifecycle` | ✅ |
| Work without a durable claim is logged and never executed | `SupervisorLoopTests.ExecuteOnce_WithWorkButNoClaim_LogsAndReturnsIdleWithoutExecuting` | ✅ |
| The active task is reported while the executor and lifecycle run and cleared afterwards | `SupervisorLoopTests.ExecuteOnce_WhileTheExecutorRuns_ReportsTheActiveTaskAndClearsItAfter` | ✅ |
| Work for another project is ignored, not claimed or stopped | `SupervisorLoopTests.ExecuteOnce_WhenTheSourceReturnsWorkForAnotherProject_IgnoresIt` | ✅ |
| Starting, Running and WaitingForApproval runs all return `NoWork` and keep the loop running | `SupervisorLoopTests.ExecuteOnce_WithAnActiveRunAndNoWork_ReturnsNoWorkAndKeepsRunning` | ✅ |
| Available work wins over an active run | `SupervisorLoopTests.ExecuteOnce_WithWorkAndAnActiveRun_ReturnsRanTask` | ✅ |
| A running loop with only finished runs still stops with `QueueEmpty` | `SupervisorLoopTests.ExecuteOnce_WithOnlyFinishedRuns_StillStopsWithQueueEmpty` | ✅ |
| A Ready task in retry backoff returns `NoWork`, keeps the row Running and does not stop with `QueueEmpty` | `SupervisorLoopTests.ExecuteOnce_WithOnlyARetryBackoffTask_ReturnsNoWorkAndKeepsTheLoopRunning` | ✅ |
| A task in Review is not an empty queue: the loop returns a review wait and stays Running | `ReviewGateTests.ExecuteOnce_Success_LeavesTheTaskInReviewAndPersistsTheReviewerVerdict` | ✅ |
| A due review keeps a reserved reviewer lane, so ready builder work cannot starve the reviewer | `SupervisorPoolTests.TwoAgents_WithAReviewCandidate_StartsTheReviewerWhileBothBuildersRun` / `ReviewerInFlight_DoesNotStopAFreedBuilderSlotFromRefilling` | ✅ |
| A review in flight does not block a queue-empty tick or a freed builder slot, and a second tick never starts a duplicate reviewer | `SupervisorLoopTests.ExecuteOnce_WithAReviewInFlight_DoesNotBlockAQueueEmptyTickOrStartASecondReviewer` / `SupervisorPoolTests.ReviewerInFlight_DoesNotStopAFreedBuilderSlotFromRefilling` | ✅ |
| After the backoff elapses the same loop claims and runs the retry instead of stopping | `SupervisorLoopTests.ExecuteOnce_AfterTheRetryBackoffElapses_RunsTheRetryInsteadOfStopping` | ✅ |
| A due Ready row that the work source did not claim is a wait, not a stop | `SupervisorLoopTests.ExecuteOnce_WhenAReadyTaskIsAlreadyDueButNotClaimed_ReturnsNoWorkInsteadOfStopping` | ✅ |
| An exhausted legacy Ready row is ignored by the claim and the loop still reaches `QueueEmpty` | `SupervisorLoopTests.ExecuteOnce_WithOnlyAnExhaustedReadyTask_StopsWithQueueEmpty` | ✅ |
| The attempt watchdog blocks an exhausted Ready row independently of a stopped loop, leaves a high claim sequence/low agent budget row claimable and ignores archived projects | `AttemptBudgetWatchdogTests.Enforce_BlocksAnExhaustedReadyTaskEvenWhenTheLoopIsStopped` / `Enforce_LeavesAClaimableTaskWhoseClaimSequenceIsAboveTheBudget` / `Enforce_BlocksTheLowClaimSequenceHighAgentBudgetShape` / `Enforce_IgnoresAnArchivedProject` | ✅ |
| The queue enforcement blocks an exhausted Ready row with both counters in the detail and never uses the claim sequence as the budget | `TaskQueueTests.EnforceAttemptBudget_BlocksAnExhaustedReadyRowAndNeverUsesTheClaimSequence` | ✅ |
| The queue enforcement leaves the live final attempt alone and blocks a stale Running row only after its lease and active run are gone, idempotently | `TaskQueueTests.EnforceAttemptBudget_BlocksAStaleExhaustedRunningRowButLeavesALiveFinalAttempt` / `EnforceAttemptBudget_IsIdempotentAndLeavesAnActiveRunAlone` | ✅ |
| A passed deadline stops with `Deadline` before any claim and persists reason/detail/actor/time | `SupervisorLoopTests.ExecuteOnce_WhenTheDeadlinePassed_StopsWithDeadlineBeforeAskingForWork` | ✅ |
| A future deadline does not stop and a missing deadline is never invented | `SupervisorLoopTests.ExecuteOnce_WhenTheDeadlineIsInTheFuture_DoesNotStop` / `ExecuteOnce_WithoutADeadline_DoesNotInventOne` | ✅ |
| Project budget below/equal/above the limit stops only at and above equality | `SupervisorLoopTests.ExecuteOnce_ProjectBudgetGate_StopsAtAndAboveTheLimit` | ✅ |
| Zero is a no-spend budget and a negative budget is invalid and stops with a detail | `SupervisorLoopTests.ExecuteOnce_WithANegativeProjectBudget_StopsWithAnInvalidBudgetDetail` / `LoopBudgetCalculatorTests.ZeroProjectBudget_AllowsNoSpendAndIsExhausted` / `NegativeProjectBudget_IsInvalidAndTreatedAsExhausted` / `NegativeDailyBudget_IsInvalidAndTreatedAsExhausted` | ✅ |
| Daily budget below/equal/above the limit stops only at and above equality; it counts only the UTC day and a null daily budget is ignored | `SupervisorLoopTests.ExecuteOnce_DailyBudgetGate_StopsAtAndAboveTheLimit` / `ExecuteOnce_DailyBudgetGate_CountsOnlyRunsStartedTodayUtc` / `ExecuteOnce_WithNoDailyBudget_IgnoresTodayCost` | ✅ |
| Budget gates count only terminal runs, not an active run's cost | `SupervisorLoopTests.ExecuteOnce_BudgetGate_CountsOnlyTerminalRuns` | ✅ |
| Another project's spend and failures do not trigger this project's gates | `SupervisorLoopTests.ExecuteOnce_IgnoresAnotherProjectsSpendAndFailures` | ✅ |
| Decimal budget boundaries are exact and equality is exhausted | `LoopBudgetCalculatorTests.ProjectBudget_StopsAtAndAboveTheLimit` / `DailyBudget_StopsAtAndAboveTheLimit` / `DecimalPrecision_IsNotRoundedToDouble` | ✅ |
| A per-task budget stops below/at/above the cap and null disables it | `LoopBudgetCalculatorTests.TaskBudget_StopsAtAndAboveTheLimit` / `TaskBudget_WhenNull_IsIgnored` | ✅ |
| A zero task budget is a no-spend cap and a negative one is invalid | `LoopBudgetCalculatorTests.ZeroTaskBudget_AllowsNoSpendAndIsExhausted` / `NegativeTaskBudget_IsInvalidAndTreatedAsExhausted` | ✅ |
| The combined task/project/daily decision reports the narrowest exhausted scope | `LoopBudgetCalculatorTests.Combined_TaskIsCheckedBeforeProjectAndDaily` / `Combined_ProjectIsCheckedBeforeDailyWhenTheTaskIsOpen` / `Combined_DailyFiresWhenTaskAndProjectAreOpen` / `Combined_WithNoOpenLimit_ReturnsNone` | ✅ |
| A claimed task already at its terminal-run budget is blocked without starting a run | `SupervisorLoopTests.ExecuteOnce_ClaimedTaskAtItsOwnBudget_BlocksWithoutExecutingAndKeepsTheLoopRunning` / `RunLifecycleTests.Apply_RunLessBudgetExhausted_BlocksTheClaimedTaskWithoutARunOrRetry` | ✅ |
| A run that crosses the task, project or daily budget is interrupted once, failed with the partial cost and blocked without a retry | `RunExecutorTests.Execute_RunCrossingABudget_InterruptsOnceAndFailsWithThePartialCost` / `RunLifecycleTests.Apply_MidRunBudgetExhausted_BlocksWithoutRetryingAndKeepsThePartialCost` / `SupervisorLoopTests.ExecuteOnce_WhenTheLifecycleBlocksForBudget_StopsTheLoopWithTheBudgetDetail` | ✅ |
| The full supervisor pipeline persists the failed run, blocked task, error agent and stopped loop for a mid-run budget stop | `RunExecutorTests.Execute_ThroughTheSupervisorLoop_MidRunBudgetStopPersistsRunTaskAgentAndLoop` | ✅ |
| The loop panel renders project/daily spend versus limits and the budget stop detail | `LoopPanelRenderingTests.BudgetPanel_RendersProjectAndDailySpendAgainstTheirLimits` | ✅ |
| The board row and the task card render the persisted blocked stop reason and detail | `TaskCardViewRenderingTests.RowView_RendersThePersistedBudgetStopBadge` / `BlockedTask_RendersThePersistedBudgetStopReasonAndDetail` | ✅ |
| The run detail explains a BudgetExhausted failure | `RunPageRenderingTests.RunDetail_WithABudgetExhaustedFailure_ExplainsTheStop` | ✅ |
| Task creation persists an optional budget and rejects a negative one | `TaskServiceTests.CreateAsync_PersistsAReadyTaskWithTheChosenRoleAndPriority` / `CreateAsync_RejectsANegativeTaskBudget` | ✅ |
| The new-task form renders the optional budget, forwards a parsed value, sends null for blank, treats zero as a no-spend cap and rejects a negative cap without calling intake | `HomeLiveRenderingTests.Home_NewTask_RendersTheTaskBudgetFieldWithTheNoCapHint` / `Home_NewTask_SendForwardsTheParsedTaskBudget` / `Home_NewTask_ZeroBudgetForwardsANoSpendCap` / `Home_NewTask_BlankBudgetForwardsNoCap` / `Home_NewTask_NegativeBudgetShowsTheValidationErrorAndDoesNotSend` | ✅ |
| The last `MaxConsecutiveFailures` terminal failures stop with `RepeatedFailure` | `SupervisorLoopTests.ExecuteOnce_WithThreeLatestFailures_StopsWithRepeatedFailure` / `ExecuteOnce_EveryFailureStatusCountsTowardTheStreak` | ✅ |
| The failure streak is scoped to `ProjectLoop.StartedAt`, so a human Start can retry after a repeated-failure stop | `SupervisorLoopTests.ExecuteOnce_AfterRepeatedFailureAndHumanRestart_DoesNotStopOnTheOldStreak` | ✅ |
| A success resets the failure streak, fewer failures than the maximum do not stop, and a non-terminal run is skipped | `SupervisorLoopTests.ExecuteOnce_TwoFailuresThenSuccessThenTwoFailures_DoesNotStop` / `ExecuteOnce_WithFewerFailuresThanTheMaximum_DoesNotStop` / `ExecuteOnce_WithASuccessAfterTheFailures_ResetsTheStreak` / `ExecuteOnce_WithANonTerminalRunAfterTheFailures_SkipsItAndStops` | ✅ |
| A maximum of one failure stops after the first failure | `SupervisorLoopTests.ExecuteOnce_WithTheMaximumSetToOne_StopsAfterOneFailure` | ✅ |
| A non-positive maximum from direct construction disables the gate instead of stopping on an empty streak | `SupervisorLoopTests.ExecuteOnce_WithANonPositiveMaximum_DisablesTheFailureGateInsteadOfStopping` | ✅ |
| Stop order is deadline, then budget, then repeated failure | `SupervisorLoopTests.ExecuteOnce_StopGates_DeadlineWinsOverBudgetAndFailures` / `ExecuteOnce_StopGates_BudgetWinsOverRepeatedFailures` | ✅ |
| A stop that loses to a human pause returns `Idle` and keeps the paused row | `SupervisorLoopTests.ExecuteOnce_WhenTheStopLosesToAHumanPause_ReturnsIdleAndKeepsThePausedRow` | ✅ |
| `QueueWorkSource` claims one ready task, maps task/project/title/owner/attempt/lease, and returns null when empty | `QueueWorkSourceTests.TryGetNext_ClaimsAReadyTaskAndMapsTheClaim` / `TryGetNext_WithAnEmptyProject_ReturnsNull` | ✅ |
| Two `QueueWorkSource` claimants on one project receive five distinct claims and no duplicates | `QueueWorkSourceTests.TryGetNext_TwoSourcesOnTheSameProject_ReturnFiveDistinctClaims` | ✅ |
| A worker tick records worker id, tick time and status, and clears the active task after the pipeline | `SupervisorWorkerTests.TickAsync_RunsThePipelineAndClearsTheActiveTaskAfterwards` | ✅ |
| An idle worker tick clears the active task | `SupervisorWorkerTests.TickAsync_WhenTheLoopIsIdle_ClearsTheActiveTask` | ✅ |
| A worker tick clears a stale Error agent with no active run | `SupervisorWorkerTests.TickAsync_ClearsAStaleErrorAgentWithoutAnActiveRun` | ✅ |
| Worker startup clears a stale Error agent before the first claim | `SupervisorWorkerTests.RunStartupAsync_ClearsAStaleErrorAgentBeforeTheFirstClaim` | ✅ |
| Reconciliation clears stale Error agents without an active run, across projects, and leaves an agent with a Starting/Running/WaitingForApproval run alone | `AgentStateReconcilerTests.Reconcile_ClearsAStaleErrorAgentWithoutAnActiveRun` / `Reconcile_ClearsEveryProjectInOnePass` / `Reconcile_LeavesAnAgentThatStillOwnsAnActiveRunAlone` / `Reconcile_ClearsAnErrorWhoseOnlyRunIsTerminal` / `Reconcile_DoesNotChangeAMatchingAgentWithoutAnActiveRun` / `Reconcile_IsIdempotent` | ✅ |
| A blocked task can be retried into the ready queue with a fresh agent budget and a `task.retried` event, without rewinding the monotonic claim sequence | `TaskRetryServiceTests.RetryBlocked_MovesTheTaskToReadyResetsTheBudgetAndEmitsTheEvent` / `RetryBlocked_LeavesTheIdleAgentUntouched` / `RetryBlocked_RefusesATaskThatIsNotBlockedAndLeavesItUntouched` / `RetryBlocked_Twice_IsAConflictInsteadOfADoubleRetry` / `RetryBlocked_ForAMissingTask_ReturnsARealError` | ✅ |
| A retried exhausted task is claimable at the next attempt and the next run insert does not collide with `ux_runs_task_attempt`; an infrastructure block also clears the infrastructure budget | `TaskRetryServiceTests.RetryBlocked_MakesAnExhaustedTaskClaimableAtTheNextAttempt` / `RetryBlocked_ClearsTheInfrastructureBudgetOnlyForAnInfrastructureBlock` | ✅ |
| Retry audits the old and new attempt counters and repairs a non-positive maximum so the retried row is claimable | `TaskRetryServiceTests.RetryBlocked_MovesTheTaskToReadyResetsTheBudgetAndEmitsTheEvent` / `RetryBlocked_RepairsANonPositiveMaximumSoTheRowIsClaimable` | ✅ |
| A retry starts a loop stopped by the repeated-failure gate, but never lifts a human stop, a budget gate or a deadline gate | `TaskRetryServiceTests.RetryBlocked_StartsALoopStoppedByTheRepeatedFailureGate` / `RetryBlocked_RespectsAHumanStopOnTheLoop` / `RetryBlocked_DoesNotLiftABudgetGate` / `RetryBlocked_DoesNotLiftADeadlineGate` | ✅ |
| R-01: a budget, deadline, human-stop or human-paused block is protected and never calls Retry; a block with no run evidence escalates without spending a retry | `TaskRecoveryCoordinatorTests.ProtectedStop_IsSkippedAndNeverCallsRetry` / `BlockWithoutARun_EscalatesWithoutSpendingARetry` | ✅ |
| R-03: the same failure signature is refused by the service pre-check and by the unique `(TaskId, FailureSignature)` index, and never calls Retry a second time | `TaskRecoveryCoordinatorTests.SecondBlockWithTheSameSignature_IsRefusedAndNeverCallsRetryAgain` / `UniqueIndex_RejectsASecondRecoveryWithTheSameTaskAndSignature` | ✅ |
| R-06 (state): a malformed or oversized plan escalates, leaves the task blocked and spends no retry | `TaskRecoveryCoordinatorTests.MalformedPlan_EscalatesAndDoesNotCallRetry` / `OversizedPlan_EscalatesAndDoesNotCallRetry` | ✅ |
| R-08: the project auto-recovery kill switch and the per-task daily cap skip recovery without touching the task | `TaskRecoveryCoordinatorTests.ProjectKillSwitch_SkipsRecoveryAndLeavesTheTaskBlocked` / `DailyCap_SkipsRecoveryAfterTheConfiguredNumberOfRecoveries` | ✅ |
| R-10: a human Retry still works while a recovery is pending | `TaskRecoveryCoordinatorTests.HumanRetry_StillWorksWhileARecoveryIsPending` | ✅ |
| R-12: a normal unblocked task is skipped and unchanged by recovery | `TaskRecoveryCoordinatorTests.NormalTask_IsSkippedAndUnchanged` | ✅ |
| A valid retry plan resets the task with guidance, emits `recovery.created`, `recovery.plan_accepted` and `recovery.retry_requested`, and wakes the loop through `TaskRetryService` | `TaskRecoveryCoordinatorTests.ValidRetryPlan_ResetsTheTaskWakesTheLoopAndEmitsTheEvents` | ✅ |
| A remediate plan creates Programmer sibling tasks under the blocked task's parent, keeps the original blocked, and retries it only after every remediation is Done; a failed remediation escalates | `TaskRecoveryCoordinatorTests.RemediatePlan_CreatesSiblingTasksAndRetriesOnlyAfterTheyAreDone` / `FailedRemediation_EscalatesWithoutRetryingTheOriginal` | ✅ |
| Cancelling an active recovery stops it, keeps the task blocked and emits `recovery.cancelled` | `TaskRecoveryCoordinatorTests.Cancel_StopsTheRecoveryAndLeavesTheTaskBlocked` | ✅ |
| The board shows a needs-attention panel with the blocked stop reason, detail and a retry action; retry failures are reported | `HomeLiveRenderingTests.Home_BlockedTask_RendersNeedsAttentionWithTheStopReasonAndRetriesIt` / `Home_BlockedTask_RetryFailureIsReportedAndThePanelStays` / `Home_RetryThatRestartsTheGatedLoop_SaysSo` / `Home_WithoutBlockedTasks_DoesNotRenderTheNeedsAttentionPanel` / `TaskCardViewRenderingTests.BlockedRow_ShowsThePersistedStopReasonAndDetail` | ✅ |
| The dashboard projects the blocked stop reason and detail onto the task card | `DashboardServiceTests.GetSnapshot_ProjectsTheBlockedStopReasonAndDetailOnTheTaskCard` | ✅ |
| A verify failure produces a code cause, exit code, bounded stderr and fix/retry actions | `TaskFailureAnalyzerTests.VerifyFailure_IsACodeFailureWithTheExitCodeAndStderr` / `TaskFailureAnalyzerTests.VerifyFailureWithoutOutput_SaysSoInsteadOfInventingLogs` / `TaskFailureExplanationServiceTests.VerifyFailure_ReturnsTheCodeCauseWithExitCodeAndBoundedRedactedStderr` | ✅ |
| A reviewer rejection produces a review cause with the feedback and findings | `TaskFailureAnalyzerTests.ReviewerRejection_IsAReviewFailureAndCarriesTheFeedback` / `TaskFailureExplanationServiceTests.ReviewerRejection_ReturnsTheReviewFeedbackAndFindings` | ✅ |
| Wrong-branch, dirty, behind and diverged checkouts produce the matching branch diagnostic and repair actions | `TaskFailureAnalyzerTests.CheckoutNotReady_DistinguishesTheBranchDiagnostic` / `TaskFailureExplanationServiceTests.WrongBranchCheckout_ReturnsTheBranchDiagnosticAndRepairActions` / `TaskFailureExplanationServiceTests.DirtyCheckout_ReturnsTheDirtyDiagnostic` | ✅ |
| Timeout, budget, infrastructure, reviewer-error and missing-run stops produce distinct causes and actions | `TaskFailureAnalyzerTests.Timeout_IsItsOwnCauseAndSuggestsSplittingTheWork` / `TaskFailureAnalyzerTests.BudgetStop_IsABudgetFailureAndNeverSuggestsAPlainRetry` / `TaskFailureAnalyzerTests.RepeatedInfrastructureFailure_IsAnInfrastructureFailure` / `TaskFailureAnalyzerTests.ReviewerError_IsInfrastructureRatherThanACodeFailure` / `TaskFailureAnalyzerTests.MissingRun_IsReportedAsMissingEvidenceNotAsACause` / `TaskFailureAnalyzerTests.UnexpectedRunFailure_DoesNotClaimASpecificCause` / `TaskFailureExplanationServiceTests.Timeout_ReturnsTheTimeoutCause` / `TaskFailureExplanationServiceTests.BudgetStop_ReturnsTheBudgetCauseAndNeverAPlainRetry` / `TaskFailureExplanationServiceTests.RepeatedInfrastructureFailure_ReturnsTheInfrastructureCause` / `TaskFailureExplanationServiceTests.MissingRunAndVerifyOutput_AreReportedHonestly` | ✅ |
| The failure explanation is scoped to the requested project and viewer, and stale events are bounded and filtered | `TaskFailureExplanationServiceTests.AnotherProjectsTask_IsNotFoundAndCarriesNoRun` / `TaskFailureExplanationServiceTests.ViewerWithoutTheProject_IsForbiddenAndCarriesNoRun` / `TaskFailureExplanationServiceTests.AdminAndGrantedProjectViewers_CanReadTheExplanation` / `TaskFailureExplanationServiceTests.StaleEvents_AreBoundedToTheLatestMeaningfulRunEvents` | ✅ |
| The Needs Attention card and the retry dialog render the one-sentence cause, evidence, next steps and collapsed raw diagnostics; confirmation persists guidance | `HomeLiveRenderingTests.Home_BlockedTask_RendersWhyThisStoppedWithSummaryEvidenceAndActions` / `HomeLiveRenderingTests.Home_RetryAction_OpensTheDialogWithTheExplanationAndPersistsGuidance` / `TaskRetryServiceTests.RetryBlocked_AppendsHumanGuidanceToTheDescriptionAndTheRetryEvent` / `TaskRetryServiceTests.RetryBlocked_WithoutGuidance_LeavesTheDescriptionUnchanged` | ✅ |
| The worker ticks on the poll interval and marks itself stopped on cancellation | `SupervisorWorkerTests.ExecuteAsync_TicksOnThePollIntervalAndMarksStoppedOnCancellation` | ✅ |
| The supervisor schedules every Running project and skips a stopped one | `SupervisorWorkerTests.TickAsync_SchedulesEveryRunningProjectAndSkipsStoppedOnes` | ✅ |
| A queue-empty loop restarts when work appears, but a human stop is respected | `SupervisorKeepAliveTests.RestartAsync_QueueEmptyWithReadyWork_StartsTheLoop` / `RestartAsync_HumanStopWithWork_IsRespected` / `RestartAsync_QueueEmptyWithoutWork_StaysStopped` / `RestartAsync_QueueEmptyWithAReviewTask_StartsSoTheGateCanAdvance` | ✅ |
| A queue-empty loop restarts for a Ready task whose claim count is inflated by infrastructure retries but whose agent budget is not spent | `SupervisorKeepAliveTests.RestartAsync_QueueEmptyWithInfrastructureInflatedClaimCount_StartsTheLoop` | ✅ |
| Recovery reclaims an expired lease in a stopped project too | `SupervisorRecoveryTests.RecoverAsync_RecoversAnExpiredLeaseInAStoppedProject` | ✅ |
| After a `RanTask` tick the worker ticks again immediately until the queue is empty, without a clock advance | `SupervisorWorkerTests.ExecuteAsync_AfterARanTask_TicksAgainImmediatelyUntilTheQueueIsEmpty` | ✅ |
| NoWork waits for the next poll instead of spinning | `SupervisorWorkerTests.ExecuteAsync_WhenNoWorkAndAnActiveRunRemains_DoesNotSpin` | ✅ |
| A backoff NoWork tick keeps the loop Running and the poll timer and control signal still wake the worker | `SupervisorWorkerTests.ExecuteAsync_WhenATaskWaitsForRetryBackoff_KeepsRunningAndStillWakesOnPollAndSignal` | ✅ |
| The immediate burst stops at `MaxTicksPerWake` and resumes on the next poll | `SupervisorWorkerTests.ExecuteAsync_StopsTheImmediateBurstAtTheBound` | ✅ |
| A control signal wakes the worker before the poll interval | `SupervisorWorkerTests.ExecuteAsync_SignalWakesTheWorkerImmediately` | ✅ |
| A signal wakes a pending wait and is held when sent first | `SupervisorSignalTests.Signal_WakesAPendingWait` / `Signal_BeforeTheWait_IsHeldForTheNextCaller` | ✅ |
| A signal wait times out on the injected clock and honours cancellation | `SupervisorSignalTests.Wait_WithoutASignal_TimesOutWhenTheClockAdvances` / `Wait_IsCancelledByTheCaller` | ✅ |
| A supervisor event reaches every subscriber even when one throws | `SupervisorEventsTests.NotifyChanged_InvokesEverySubscriberEvenWhenOneThrows` | ✅ |
| A throwing tick records `error` and the worker keeps polling | `SupervisorWorkerTests.ExecuteAsync_WhenATickThrows_RecordsErrorAndKeepsPolling` | ✅ |
| Two Designer agents allow two Designer tasks, then the third waits; three Programmers allow three; a single-agent role serialises | `RoleCapacityTests.TwoDesigners_AllowTwoDesignerTasks_AndTheThirdWaits` / `ThreeProgrammers_AllowThreeProgrammerTasks` / `SingleAgentRole_SerialisesEveryTask` | ✅ |
| A busy agent is not reused while an idle same-role agent exists, and every-busy leaves the next task Ready | `RoleCapacityTests.BusyAgent_IsNotReusedWhileAnIdleSameRoleAgentExists` | ✅ |
| Ready work for a role with no agent is not counted as claimable and reports the missing role; the loop waits instead of stopping | `RoleCapacityTests.ReadyWorkForARoleWithNoAgent_IsNotClaimableAndNamesTheMissingRole` / `RoleCapacityTests.UnstaffedReady_IsNullWhenEveryReadyRoleHasAnAgent` / `SupervisorLoopTests.ExecuteOnce_WithReadyWorkForAnUnstaffedRole_WaitsAndNamesTheRoleInsteadOfStopping` | ✅ |
| Capacity is read from the persisted roster at the start of a pass and before every refill; a hire widens the live pool inside the running pass, and a third same-role claim starts while two builders run | `SupervisorCapacityTests.Capacity_GrowsAsSoonAsAnAgentIsHired_WithoutARestart` / `SupervisorPoolTests.Worker_ReadsTheRosterCapacityOnEveryPoolPass_WithoutARestart` / `SupervisorPoolTests.HireDuringAPass_StartsAThirdSameRoleClaimWhileTwoBuildersRun` / `SupervisorPoolTests.HireThroughTheSettingsService_WidensTheRunningPoolWithinTheSamePass` | ✅ |
| Capacity is per project: each project's slots are bounded by its own usable agents, a stopped project contributes none, resuming it adds its agents on the next refresh, and a temporary boost adds only to its own project until it ends | `SupervisorCapacityTests.ProjectCapacities_ReportOwnAgentsPerProjectAndExcludeExpiredTemporaryAgents` / `SupervisorFairSharePoolTests.StoppedProject_ContributesNoSlots_AndEachEligibleShareStaysInsideItsOwnAgents` / `SupervisorFairSharePoolTests.ResumingAProject_AddsItsOwnAgentsOnTheNextRefresh` / `SupervisorFairSharePoolTests.TemporaryBoost_AddsSlotsOnlyToItsOwnProject_AndEndingTheBoostRemovesThem` | ✅ |
| The allocator never gives a project more slots than its own agents and leaves unclaimable slots unused; the choice stops when every usable agent is busy | `SupervisorFairShareTests.Allocate_WithProjectCaps_NeverGivesAProjectMoreSlotsThanItsOwnAgents` / `Allocate_WithProjectCaps_LeavesUnclaimableSlotsUnused` / `Allocate_WithProjectCaps_RedistributesASpareSlotToAProjectWithHeadroom` / `ChooseNext_WithProjectCaps_FillsEveryUsableAgentAndThenStops` / `ChooseNext_WithProjectCaps_DoesNotOverclaimAProjectAlreadyAtItsOwnCapacity` | ✅ |
| Archived projects are excluded from capacity and a missing roster still reports one safe slot | `SupervisorCapacityTests.Capacity_IgnoresArchivedProjectsAndNeverDropsBelowOne` | ✅ |
| Two same-role Ready tasks with two idle agents start and overlap; three ready tasks never exceed the roster capacity | `SupervisorPoolTests.TwoSameRoleIdleAgents_ClaimEachTaskOnceBeforeEitherReturns` / `TwoAgents_StartTwoDistinctTasksBeforeEitherReturns` / `ThreeReadyTasks_NeverExceedTheTwoAgentCapacity_AndEachRunsOnce` | ✅ |
| One agent serialises two ready tasks; the second starts only after the first finishes | `SupervisorPoolTests.SingleAgent_SerialisesTwoReadyTasks` | ✅ |
| A running reviewer does not consume a builder slot: a due review starts while both builders run, and a freed builder slot refills while the review is still in flight | `SupervisorPoolTests.TwoAgents_WithAReviewCandidate_StartsTheReviewerWhileBothBuildersRun` / `ReviewerInFlight_DoesNotStopAFreedBuilderSlotFromRefilling` | ✅ |
| A terminal or requeue lifecycle transition clears the claimed agent so the roster shows the agent idle | `RunLifecycleTests.Apply_FailureBelowMaxAttempts_RequeuesWithBackoffAndUpdatesTheAgent` / `Apply_Delegation_CompletesTheGoalInsertsChildrenAndAddsCostOnce` / `Apply_OneTaskPlan_ReassignsTheGoalInsteadOfCreatingAChild` | ✅ |
| No QueueEmpty stop is written while a supervisor pipeline is in flight | `SupervisorPoolTests.NoQueueEmptyStop_WhileAPipelineIsInFlight` | ✅ |
| Pause/Stop lets an in-flight run finish with the same lease and without a second claim | `SupervisorPoolTests.PauseOrStop_LetsAnInFlightRunFinishWithoutASecondClaim` | ✅ |
| The pool runs independent tasks concurrently, waits for dependencies and same-scope predecessors to be Done before claiming their successors, and leaves one active run per task | `SupervisorPoolQueueOrderingTests.IndependentRunTogether_DependentAndSameScopeWait_ThenRun_WithOneActiveRunPerTask` | ✅ |
| The fair-share allocation is deterministic: two projects with capacity 2 get one slot each, capacity 3 gives the older project the spare, more projects than slots leaves the newest waiting (and marked waiting), and a lone project uses every spare slot | `SupervisorFairShareTests.Allocate_TwoProjectsAndCapacityTwo_GivesEveryProjectOneSlot` / `Allocate_CapacityThreeAndTwoProjects_GivesTheOldestTheSpareSlot` / `Allocate_CapacitySmallerThanProjectCount_LeavesTheNewestWaiting` / `ChooseNext_ForALoneProject_UsesEverySpareSlot` | ✅ |
| Spare capacity rotates: with more projects than slots the guaranteed slot moves to the project that waited, a negative/overflowing offset is normalised, and the choice follows the published plan | `SupervisorFairShareTests.Allocate_CapacitySmallerThanProjectCount_RotatesTheGuaranteedSlot` / `Allocate_RotationOffsetMovesTheSpareSlot` / `Allocate_NormalisesANegativeOrOverflowingRotationOffset` / `ChooseNext_WithRotation_ServesTheProjectThatWaited` | ✅ |
| The rotation cursor advances to the project just after the one served last, keeps the next project in line when a decision served nothing, and stays deterministic for an empty plan | `SupervisorFairShareTests.NextRotation_PointsJustAfterTheProjectThatWasServed` / `NextRotation_WhenNothingWasServed_KeepsTheNextProjectInLine` / `NextRotation_WithAnEmptyPlan_ReturnsTheOldestPosition` | ✅ |
| With more ready projects than slots, sustained one-completion-per-decision scheduling serves every project: four ready projects and capacity 2 give each of them a turn instead of letting two renew both slots while the others stay at zero | `SupervisorFairShareTests.WithMoreReadyProjectsThanSlots_EveryWaitingProjectReceivesItsTurn` / `SupervisorFairSharePoolTests.FourProjects_CapacityTwo_EveryProjectGetsItsTurnAcrossCompletions` | ✅ |
| A paused project's in-flight run reserves its slot before the eligible split, so with capacity 3 the two ready projects get one slot each instead of the older project taking both while the newer waits | `SupervisorFairShareTests.Allocate_WithAPausedProjectHoldingASlot_ReservesThatSlotBeforeTheSplit` / `ChooseNext_WithAPausedProjectHoldingASlot_DoesNotStarveTheNewerProject` | ✅ |
| Two projects with Ready work and capacity 2 claim one task each, never both from the older project (seeded with two agents on the older project so the pre-fix pool fails); with capacity 3 the spare slot goes to the older project and the newer one still progresses | `SupervisorFairSharePoolTests.TwoProjectsWithReadyWork_CapacityTwo_ClaimOneEach` / `TwoProjectsWithReadyWork_CapacityThree_BothProgress` | ✅ |
| A single project may occupy every spare slot (three agents and capacity 3 run three tasks at once) | `SupervisorFairSharePoolTests.ASingleProject_UsesEverySpareSlot` | ✅ |
| Pause or Stop releases the paused project's share to the other ready project without cancelling its in-flight run; while the paused run drains the status reports its reserved slot as ineligible, and the slot moves to the ready project when it returns | `SupervisorFairSharePoolTests.PauseOrStop_ReleasesTheShareToTheOtherProject` | ✅ |
| A paused project holding a long run does not let the older ready project take the newer project's share: with capacity 3, two ready projects each keep progressing while gamma's paused run drains | `SupervisorFairSharePoolTests.PausedProjectHoldingARun_DoesNotTakeTheNewerProjectsShare` | ✅ |
| A durable capacity change starts the waiting project on the next scheduling decision while the active run keeps going; with three projects at capacity 2 the new third slot goes to the project that waited (gamma), not to an already-served project | `SupervisorFairSharePoolTests.CapacityIncrease_StartsTheWaitingProject_WithoutInterruptingTheActiveRun` / `CapacityIncrease_WithThreeProjects_GivesTheNewSlotToTheWaitingProject` | ✅ |
| A real roster hire (a persisted `AgentInstance` read through `RosterSupervisorCapacity`) starts the waiting project on the next refresh while the active run keeps going | `SupervisorFairSharePoolTests.DurableRosterHire_StartsTheWaitingProject_WhileTheActiveRunKeepsGoing` | ✅ |
| The review lane still advances a review while builders from two other projects occupy every builder slot | `SupervisorFairSharePoolTests.ReviewLane_StillRunsWhileBuildersFromBothProjectsOccupyThePool` | ✅ |
| With more ready projects than slots, the project that waited receives the next freed slot inside the same pass instead of the oldest project taking it back | `SupervisorFairSharePoolTests.MoreProjectsThanSlots_TheWaitingProjectGetsTheNextFreedSlot` | ✅ |
| When the middle project finishes first, the freed slot goes to the newest project that waited, not back to the middle project, and the status marks the middle project waiting | `SupervisorFairShareTests.ChooseNext_WhenTheMiddleProjectFinishesFirst_ServesTheNewestWaitingProject` / `NextRotation_AfterTheMiddleProjectFinishesFirst_ServesTheNewestWaitingProject` / `SupervisorFairSharePoolTests.MiddleProjectFinishesFirst_TheNewestWaitingProjectGetsTheSlot` | ✅ |
| An equal deficit is broken by rotation position rather than the caller's oldest-first order | `SupervisorFairShareTests.ChooseNext_BreaksAnEqualDeficitByRotationPositionNotCallerOrder` | ✅ |
| A project that already filled every slot before a second project became Running does not renew the monopoly: its extra run is left to finish, the plan marks it over share, and the next freed slot goes to the waiting project | `SupervisorFairShareTests.ChooseNext_WhenOneProjectAlreadyHoldsEverySlot_ReleasesTheNextFreedSlotToTheWaitingProject` / `SupervisorFairSharePoolTests.PreExistingMonopoly_WhenOneRunEnds_TheWaitingProjectGetsTheSlot` | ✅ |
| A deployment drain makes the pool pass report `draining` without reconciling agent state, restarting a stopped loop or claiming work; in-flight runs keep going | `SupervisorWorkerTests.RunPoolOnceAsync_DuringADeploymentDrain_ReportsDrainingWithoutWritesOrClaims` | ✅ |
| The settings endpoint and concurrency input are gone; the loop status reports roster capacity and per-role counts, scoped to the rendered project rather than the process-wide pool | `LoopApiTests.GlobalConcurrencySettingsEndpoint_IsGone_AndCapacityComesFromTheRoster` / `LoopPanelRenderingTests.RunningLoop_RendersRosterCapacityAsReadOnlyEvidence` | ✅ |
| The loop status reports each project's builder slots, active pipelines, waiting flag, over-share flag and whether it is still eligible; an ineligible project's draining run is visible, and the API carries the resolved project name | `LoopWorkerShareResponseTests.From_ProjectsThePerProjectShareAndWaitingFlag` / `From_FlagsAProjectFinishingAboveItsCurrentShare` / `From_CarriesTheResolvedProjectNameFromTheStatusShares` | ✅ |
| The loop panel renders the live pool shares with project names, built from a real `SupervisorFairShare.Allocate` plan: two ready projects hold one slot each, this project waits with zero slots, and a paused project's draining row keeps its reserved slot | `LoopPanelRenderingTests.RunningLoop_RendersThePoolSharePlanWithProjectNames` | ✅ |
| The pool-share panel shows the usable per-project slots and their sum, not a misleading global roster total: Atrium 6 + voice-pilot 5 shows 11 usable slots even when the worker's old width was 16, and a stopped project's agents are absent | `LoopPanelRenderingTests.RunningLoop_PoolSharePanelShowsUsableProjectSlotsNotThePhantomGlobalTotal` | ✅ |
| The loop panel names a project that still holds both pipelines from a wider moment as `over share · 2/1` and the ready project as `waiting · 0/1`, so a human sees why the waiting project has no slot and that the monopolist starts nothing new | `LoopPanelRenderingTests.RunningLoop_RendersAProjectFinishingAboveItsShareAndTheWaitingProject` | ✅ |
| A worker heartbeat reports the active roster as the OpenCode lane capacity, excluding archived projects and expired temporary externalists, and stores the worker's reported run + review + live lane width (a legacy zero does not erase it); a running worker widens its lane to that number and two commands overlap | `WorkerRegistryServiceTests.HeartbeatAsync_ReportsTheActiveRosterAsTheWorkerLaneCapacity` / `WorkerRegistryServiceTests.HeartbeatAsync_StoresTheReportedRunReviewLiveLaneCapacity` / `WorkerRuntimeLivenessTests.OpenCodeLane_WidensToTheRosterCapacityReportedByAHeartbeat` | ✅ |
| The hardware recommendation is the tighter of CPU and RAM for API-model sessions (two sessions per remaining physical core, 1 GiB/session, one core and 4 GiB reserve), ignores the GPU (including a partial report), assumes SMT when physical cores are unknown, respects the hard ceiling, and a real probe reports physical cores on Windows and Linux | `WorkerHardwareCapacityTests.Recommend_UsesTheTighterOfCpuAndRam` / `Recommend_IsRamBoundOnAManyCoreSmallMachine` / `Recommend_AssumesHyperthreadingWhenPhysicalCoresAreUnknown` / `Recommend_IgnoresTheGpuForApiModelSessions` / `Recommend_APartialGpuReportDoesNotChangeCapacity` / `Recommend_RespectsTheHardCeiling` / `Recommend_AWorkerWithoutAProfileGetsTheConservativeDefault` / `WorkerHardwareProbeTests.Probe_ReturnsAConsistentProfileAndNeverAPartialGpu` | ✅ |
| An operator override can only lower the recommendation, including clamping a legacy override stored above it; the helper the page, pool and claim use returns the same fallback | `WorkerHardwareCapacityTests.Recommend_AnOperatorOverrideBeatsTheRecommendation` / `Recommend_AnOverrideAboveTheRecommendationIsClampedInsteadOfOversubscribing` / `EffectiveOrDefault_MatchesTheSchedulerFallbackForAPersistedWorker` / `WorkerRegistryServiceTests.HeartbeatAsync_ClampsALegacyOverrideAboveTheRecommendation` | ✅ |
| A heartbeat persists the hardware profile, the recommended and the effective session capacity; a later heartbeat without hardware keeps the known profile, and an unprobed worker gets the enforced conservative default | `WorkerRegistryServiceTests.HeartbeatAsync_PersistsTheHardwareProfileAndTheRecommendation` / `HeartbeatAsync_KeepsTheKnownProfileForAnOlderWorkerWithoutHardware` / `HeartbeatAsync_WithoutAProfileReportsAndStoresTheConservativeDefault` / `WorkersPageRenderingTests.Page_ShowsTheEnforcedDefaultForAWorkerWithoutAHardwareProfile` | ✅ |
| An operator cap beats a lower recommendation, survives a later heartbeat, can be cleared back to the recommendation, and a value above the recommendation is rejected instead of silently changed | `WorkerRegistryServiceTests.SetCapacityOverrideAsync_BeatsTheRecommendationAndCanBeCleared` / `SetCapacityOverrideAsync_RejectsAnOffsetAboveTheRecommendation` / `WorkersPageRenderingTests.Page_RendersRegisteredWorkersAndCreatesAndRevokesAWorker` | ✅ |
| The queue stops at a worker's effective session capacity, leaves the remaining task `Ready`, skips a full worker in favour of a free same-role agent, enforces the no-profile default, and concurrent claimants never exceed the cap | `WorkerSessionCapacityTests.TryClaim_StopsAtTheWorkersEffectiveCapacityAndLeavesTheRestReady` / `TryClaim_AnAgentOnAFreeWorkerCanStillRunWhenAnotherWorkerIsFull` / `TryClaim_UsesTheConservativeDefaultForAWorkerWithoutAHardwareProfile` / `TryClaim_ConcurrentClaimsNeverExceedTheWorkerCap` | ✅ |
| A full worker makes the supervisor report `waiting for worker lane` and leave the task Ready across ticks without a createSession storm; the loop panel renders that status | `SupervisorLoopTests.ExecuteOnce_WithAReadyTaskOnAFullWorker_WaitsForTheWorkerLaneInsteadOfStartingASession` / `LoopPanelRenderingTests.RunningLoop_RendersTheWaitingForWorkerLaneStatus` | ✅ |
| Two workers add capacity independently, a mixed fleet keeps an unprobed worker at the conservative default, the pool width is the roster capped by the sum, and a revoked worker stops contributing | `WorkerSessionCapacityTests.TryClaim_TwoWorkersAddCapacityIndependently` / `HardwareAwareCapacity_SumsIndependentWorkersAndCapsAtTheRoster` / `HardwareAwareCapacity_MixedFleetKeepsAnUnprobedWorkerAtTheConservativeDefault` / `HardwareAwareCapacity_FallsBackToTheRosterWhenNoWorkerIsOnline` | ✅ |
| The hardware-aware pool also reports the roster per project, trimmed proportionally so the projects it schedules add up to the cluster's session room; with room to spare every project keeps its whole roster | `WorkerSessionCapacityTests.ProjectCapacities_CapTheRosterWithTheClusterRoomAcrossProjects` / `ProjectCapacities_KeepTheWholeRosterWhenTheClusterHasRoom` | ✅ |
| A capacity-capped roster does not shrink the reserved reviewer lane; the reviewer keeps its configured consumers | `WorkerRuntimeLivenessTests.A_HardwareCapacityCappedRoster_DoesNotShrinkTheReservedReviewerLane` | ✅ |
| Reviewer sessions keep a reserved worker lane: the router marks create-session and every later session command, a reviewer command runs while the only run slot is blocked, and an active run plus a completed run needing review both get sessions without the reviewer timing out | `WorkerOpenCodeRouterTests.ReviewSession_IsMarkedForTheReservedReviewerLane` / `WorkerRuntimeLivenessTests.ReviewerCommand_GetsASlotWhileEveryRunLaneSlotIsBusy` / `WorkerRuntimeLivenessTests.WorkerCommandLanes_ReserveReviewerCommandsForTheirOwnLane` / `ReviewGateTests.ActiveRunAndReviewerSession_BothGetSessionsWhenTheOnlyRunLaneIsBusy` | ✅ |
| Hiring persists a unique name, look, model and next desk, and raises the role's agent count | `ProjectSettingsServiceTests.HireAgent_PersistsLookModelAndNextDeskAndRaisesTheRoleCapacity` | ✅ |
| A real hire raises the live roster capacity provider and lets two same-role Ready tasks claim two distinct agents; the third waits | `ProjectSettingsServiceTests.HiringASecondSameRoleAgent_RaisesTheLiveCapacityAndClaimsTwoTasksWithDistinctAgents` | ✅ |
| The Hire flow is reachable from the office: the toolbar renders the hire action and the accessible desk roster, and the action reaches the page callback | `PixelOfficeViewRenderingTests.OfficeToolbar_HireActionAndRoster_AreRenderedAndReachTheHost` | ✅ |
| The Hire modal renders role, look, name, model and a live capacity preview, and emits the chosen input | `HireFlowRenderingTests.HireModal_RendersRoleLookNameModelAndLiveCapacityPreview` / `HireModal_SelectsRoleLookAndName_ThenEmitsTheHireInput` / `HireModal_RejectsADuplicateNameBeforeConfirming` | ✅ |
| A duration boost creates temporary externalists and appears beside the permanent roster; Stop removes them, releases the desks and leaves the permanent role count and hiring view unchanged | `TemporaryBoostServiceTests.StartDuration_CreatesTemporaryAgentsAndStopRemovesThemWithoutTouchingThePermanentRoster` | ✅ |
| Per-role capacity counts active temporary externalists while the permanent role count and hiring view stay at the original roster | `TemporaryBoostServiceTests.RoleCapacity_CountsTemporaryExternalistsButKeepsThePermanentRoleCountSeparate` | ✅ |
| A duration boost past its boundary stops the real queue claim immediately: the reservation is released first so the expired externalist is idle and a Ready task still exists, then the reaper marks it `Expired` and cleans the temporary agents | `TemporaryBoostServiceTests.DurationExpiry_StopsClaimsAndCleansUp` | ✅ |
| A task-set boost ends only when every snapshot task is Done/Blocked/Cancelled, and its temporary agent can claim only snapshot tasks: a higher-priority Ready task created after the snapshot is never claimed, even across a release and a second claim, and the completed boost removes the temporary agent so the late task stays Ready | `TemporaryBoostServiceTests.TaskSet_EndsOnlyWhenTheWholeSnapshotIsTerminal_AndTheQueueNeverClaimsOutsideIt` | ✅ |
| An active boost never leaks into the permanent roster administration: settings expose only the permanent agents, keep the role count and hiring projection unchanged, keep the last-permanent-agent guard, and treat a generated externalist name as free for a permanent hire | `TemporaryBoostServiceTests.ActiveBoost_DoesNotChangeThePermanentRosterProjectionOrTheLastAgentGuard` | ✅ |
| The settings page renders an active boost's externalists in a read-only block beside the roster, while only the permanent agent keeps its editable row | `ProjectLifecyclePageTests.SettingsPage_RendersActiveTemporaryExternalistsReadOnlyBesideThePermanentRoster` | ✅ |
| The Settings "Add an agent" form prefills a desk above every active externalist and the prefilled submit persists, instead of defaulting to a temporary desk and being refused | `ProjectLifecyclePageTests.SettingsPage_AddAgentPrefillSkipsActiveTemporaryDesks` | ✅ |
| An active boost leaves the metrics role agent count, utilization, hiring outcome and the fixed cost baseline unchanged, because hiring evidence is the permanent roster only | `MetricsServiceTests.GetAsync_ActiveTemporaryBoostDoesNotChangeThePermanentCapacityOrCostBaseline` | ✅ |
| The Hire modal ignores temporary externalists in its capacity projection and duplicate-name check but counts their occupied desks, so its desk preview matches the desk a hire is actually persisted on | `HireFlowRenderingTests.HireModal_IgnoresTemporaryExternalistsInCapacityAndNames_ButKeepsTheirDesksOccupied` / `TemporaryBoostServiceTests.HireDuringAnActiveBoost_PersistsTheDeskTheDialogPreviews` | ✅ |
| A boost is capped by the worker's reported run + review + live lane capacity and reports the visible warning and audit event; the reviewer lane is always reserved | `TemporaryBoostServiceTests.WorkerLaneCapacity_CapsTheBoostWithAVisibleWarning` / `TemporaryBoostPlannerTests.Plan_ReservesTheReviewerLaneAndGrantsNothingWhenOnlyThatLaneIsLeft` | ✅ |
| Fair share keeps capacity for another ready project, a second boost cannot exceed the project's share, the plan is additive, the per-project limit applies and role distribution never exceeds the grant | `TemporaryBoostServiceTests.FairShare_KeepsCapacityForAnotherReadyProject_AndReviewerLaneIsNeverConsumed` / `TemporaryBoostPlannerTests.Plan_KeepsAFairShareForAnotherReadyProject` / `Plan_SecondBoostCannotExceedTheProjectsFairShare` / `Plan_IsAdditiveAndNeverTouchesThePermanentRoster` / `Plan_CapsAtTheProjectTemporaryLimit` / `DistributeRoles_NeverExceedsTheGrantedTotalAndPreservesRequestOrder` | ✅ |
| Two concurrent starts serialize on the worker capacity, so one free temporary lane cannot be granted to both requests | `TemporaryBoostServiceTests.ConcurrentStarts_CannotSpendTheSameWorkerLaneTwice` | ✅ |
| A restarted process recovers an active duration boost from persisted state and expires it without memory | `TemporaryBoostServiceTests.RestartRecovery_CompletesAnExpiredDurationBoostFromPersistedState` | ✅ |
| A restarted process keeps a still-active duration boost and its single externalist on the same desk across repeated reaper passes, then expires it at the persisted boundary; no duplicate agent or desk appears | `TemporaryBoostServiceTests.RestartRecovery_KeepsAnActiveBoostAndDoesNotDuplicateAgentsOrDesks` | ✅ |
| A duration boost's temporary externalist claims the second Ready task through the real PostgreSQL queue after the permanent agent takes the first, and Stop removes only the temporary rows | `TemporaryBoostServiceTests.DurationBoost_ClaimsWithATemporaryExternalistWhileThePermanentAgentStaysUntouched` | ✅ |
| Two projects sharing one worker and both holding Ready work each start a duration boost and receive their fair share (two externalists each), leaving the reviewer/live lane and one work lane unused | `TemporaryBoostServiceTests.TwoProjectsWithDurationBoosts_KeepTheirFairSharesAndTheReviewerLane` | ✅ |
| Stop-now is audited and an in-flight run keeps its temporary agent row (deactivated and moved off the permanent desks) | `TemporaryBoostServiceTests.StopNow_IsAudited_AndAnInFlightRunKeepsItsAgentRow` | ✅ |
| Stopping several boosts in one pass parks each retained externalist on a distinct high desk, so the unique `(ProjectId, DeskIndex)` index is never violated | `TemporaryBoostServiceTests.StopManyAtOnce_ParksRetainedExternalistsOnDistinctDesks` / `TemporaryBoostServiceTests.ReaperEndingTwoBoostsAtOnce_ParksEachRetainedExternalistSeparately` | ✅ |
| A boost stopped between the queue claim and run assignment still lets the reserved temporary externalist finish the in-flight run instead of failing the task with `AgentMissing` when the role has no permanent agent | `RunExecutorTests.Execute_WhenTheBoostStopsBetweenClaimAndAssignment_StillRunsTheReservedExternalist` | ✅ |
| The preview/start/stop HTTP surface returns extra slots, reviewer reserve, estimate, the active boost and a stop that removes the temporary agents | `TemporaryBoostApiTests.PreviewStartAndStop_RoundTripThroughTheHttpSurface` | ✅ |
| The board's Boost button opens the dialog with the project's roles; a settings failure shows a visible error instead of a dead click | `TemporaryBoostFlowTests.ClickingTheHeaderBoost_OpensTheDialogWithTheProjectRoles` | ✅ |
| The board renders the active temporary-capacity badge above the task tabs with the aggregate count, duration countdown and task-set progress; an expired duration reads `Expired` at zero minutes, an empty boost list renders no card, and a non-manager sees neither the badge nor the Boost action | `TemporaryBoostFlowTests.Board_RendersTheActiveBoostBadgeWithCountdownAndTaskSetProgress` / `TemporaryBoostBadgeRenderingTests.Badge_ExpiredDurationShowsExpiredInsteadOfANegativeCountdown` / `TemporaryBoostBadgeRenderingTests.Badge_EmptyBoostListRendersNoCapacityCard` / `TemporaryBoostFlowTests.NonManager_SeesNoTemporaryCapacityActionOrBadge` / `TemporaryBoostBadgeRenderingTests.Badge_TaskSetShowsCompletedProgressAndRemainingCount` / `TemporaryBoostBadgeRenderingTests.Badge_NonManager_SeesNoManageOrStopControls` | ✅ |
| The compact badge asks for confirmation before stopping and Keep running cancels it without ending the boost | `TemporaryBoostBadgeRenderingTests.Badge_RendersDurationCountdownAndRoleAndRequiresStopConfirmation` / `TemporaryBoostBadgeRenderingTests.Badge_KeepRunningCancelsTheConfirmationWithoutStopping` | ✅ |
| The dialog renders both modes, the live extra-slot/worker-cap/estimate preview, accessible dialog names and a focusable surface; Escape and a backdrop click close it, Escape cancels the stop confirmation before closing, and closing releases the Tab trap and returns focus to the opening Boost control | `TemporaryBoostDialogAccessibilityTests.Dialog_RendersBothModesThePreviewAndAccessibleNames` / `TemporaryBoostDialogAccessibilityTests.Dialog_EscapeClosesAndBackdropClickCloses` / `TemporaryBoostDialogAccessibilityTests.Dialog_StopNeedsConfirmationAndEscapeCancelsTheConfirmationFirst` / `TemporaryBoostDialogAccessibilityTests.Dialog_TrapsTabAndRestoresFocusToTheOpenerWhenItCloses` / `web/test/boost-dialog.test.mjs` | ✅ |
| The office overlay keeps a compiled fixed 360 px width capped by the canvas, so the badge can never shrink-to-fit across the floor or hide the floor label; the ship artifact contains every utility the badge, dialog and overlay use | `PixelOfficeViewRenderingTests.OfficeActiveBoostOverlay_ShowsTheSameActiveStateAndRequiresStopConfirmation` / `UiPolishContractTests.TemporaryBoostOverlay_HasACompiledFixedWidthAndShrinkCap` / `UiPolishContractTests.GeneratedCss_ContainsTheTemporaryBoostBadgeUtilities` | ✅ |
| The office floats the same active badge over the canvas, exposes the Temporary boost toolbar action, marks temporary externists with their name, role, avatar and TEMP plaque, and removes them when the persisted snapshot no longer contains them; a non-manager sees no boost or hire controls | `PixelOfficeViewRenderingTests.OfficeActiveBoostOverlay_ShowsTheSameActiveStateAndRequiresStopConfirmation` / `PixelOfficeViewRenderingTests.OfficeTemporaryExternalist_DisappearsWhenTheBoostEnds` / `PixelOfficeViewRenderingTests.OfficeNonManager_SeesNoTemporaryCapacityOrHireControls` / `PixelOfficeViewRenderingTests.TemporaryExternalist_CarriesTheTemporaryMarkerInTheCanvasPayloadAndRoster` | ✅ |
| The project panel marks temporary agents with TEMP while the permanent Hire action keeps its own lime control and the temporary boost keeps its amber one | `TemporaryBoostBadgeRenderingTests.ProjectPanel_MarksTemporaryAgentsAndKeepsHireVisuallyDistinct` | ✅ |
| Starting the boost from the dialog creates the temporary externalists and shows the countdown message | `TemporaryBoostFlowTests.StartingTheBoost_FromTheDialog_CreatesTemporaryAgentsAndShowsTheCountdownMessage` | ✅ |
| The dialog exposes duration/task-set modes, the extra-slot preview, worker cap and reviewer reserve; task-set mode starts a persisted snapshot; Stop-now removes the active temporary agents | `TemporaryBoostFlowTests.TaskSetMode_RevealsTheSnapshotControls_AndStartsASnapshotBoost` / `TemporaryBoostFlowTests.StoppingTheBoostFromTheDialog_RemovesTheTemporaryAgents` | ✅ |
| With two boosts active the dialog shows the aggregate temporary capacity and one Stop action ends both, leaving no active boost and no temporary agent | `TemporaryBoostFlowTests.StopAllFromTheDialog_EndsEveryActiveBoost` | ✅ |
| A member may read the boost status but cannot preview, start or stop one (admin-only `HireAgent`), a project the caller cannot see returns 404, and an unauthenticated start or stop returns 401 | `ProjectAuthorizationTests.Admin_ReadsEveryProject_WhileAMemberReadsOnlySharedOnes` / `TemporaryBoostApiTests.AutoStart_WithoutTheHireCapability_IsRefusedAndCreatesNothing` | ✅ |
| Auto mode starts with a duration and a ceiling only, adds exactly the externalists two waiting roles need, and a second pass reuses them instead of creating duplicates | `TemporaryBoostAutoTests.AutoStart_TwoWaitingRoles_CreatesOnlyTheNeededAgentsAndReusesThem` / `TemporaryBoostPlannerTests.DistributeDemand_RoundRobinsAcrossTheWaitingRoles` | ✅ |
| Auto mode with no claimable work creates no agent and completes the boost, leaving no temporary capacity | `TemporaryBoostAutoTests.AutoStart_WithNoReadyWork_CreatesNoneAndCompletes` | ✅ |
| The auto scheduler never exceeds the worker's work lanes after the reviewer reserve, even when both roles still have waiting tasks | `TemporaryBoostAutoTests.AutoReconcile_WorkerCapPreventsOversubscription` | ✅ |
| Two active Auto boosts in one project share the same worker work lanes: the pass staffs the waiting tasks once, and a restarted process reaches the same total instead of doubling the externalists | `TemporaryBoostAutoTests.AutoReconcile_TwoActiveBoosts_ShareTheSameWorkLanesAcrossRestart` | ✅ |
| Auto capacity keeps another ready project's fair share and the reviewer lane; a permanent agent already fills part of this project's share | `TemporaryBoostAutoTests.AutoReconcile_KeepsTheReviewerLaneAndOtherReadyProjectsShare` | ✅ |
| Auto boost stops adding at its persisted deadline, stops adding after a human stop, and cleanup removes the expired/stopped externalists | `TemporaryBoostAutoTests.AutoBoost_StopsAtDeadlineAndCleansUp` / `TemporaryBoostAutoTests.AutoBoost_StopStopsCreatingAndRemovesTheExternalists` | ✅ |
| A restarted process resumes the persisted auto boost, reuses its externalists and staffs only the new demand | `TemporaryBoostAutoTests.RestartRecovery_ResumesThePersistedAutoBoostAndReusesItsAgents` | ✅ |
| An auto boost creates and removes only temporary rows; the permanent agent keeps its id, desk and no boost link | `TemporaryBoostAutoTests.AutoBoost_LeavesThePermanentRosterUntouched` | ✅ |
| The auto preview/start HTTP surface works without a role, requires a ceiling (both preview and start reject a missing ceiling without writing anything), and is refused for a member without `HireAgent` | `TemporaryBoostApiTests.AutoPreviewAndStart_WithoutRole_StaffsOnlyWaitingWork` / `TemporaryBoostApiTests.AutoPreviewAndStart_WithoutACeiling_AreRejectedAndCreateNothing` / `TemporaryBoostApiTests.AutoStart_WithoutTheHireCapability_IsRefusedAndCreatesNothing` | ✅ |
| The dialog's Auto mode exposes duration + ceiling, hides role/count, starts the persisted auto boost, and its active card shows the staffed counts by role plus the work lanes used/free | `TemporaryBoostFlowTests.AutoMode_StartsWithOnlyADurationAndCeiling_AndStaffsTheWaitingRole` | ✅ |
| A zero-work-lane auto boost starts empty and waits, then staffs the waiting role on a later wake after the worker reports more lanes | `TemporaryBoostAutoTests.AutoStart_WithOnlyTheReviewerLane_StartsEmptyAndStaffsOnALaterWake` | ✅ |
| An idle task-set externalist is not counted as available for waiting work outside its snapshot, so the auto boost still adds a general externalist for that role | `TemporaryBoostAutoTests.AutoReconcile_DoesNotCountATaskSetExternalistForWorkOutsideItsSnapshot` | ✅ |
| A duration start and an auto pass racing across two projects that share a worker serialize on the same capacity lock and never open more temporary sessions than the work lanes allow | `TemporaryBoostAutoTests.DurationStart_RacingAnAutoPassAcrossProjectsSharingAWorker_NeverOversubscribes` / `TemporaryBoostServiceTests.ConcurrentStarts_CannotSpendTheSameWorkerLaneTwice` | ✅ |
| Every supervisor wake (the pool pass and the one-shot tick) runs the elastic capacity scheduler before the roster is read, so a newly waitable role is staffed in the same wake | `SupervisorWorkerTests.RunPoolOnceAsync_WakesTheElasticCapacitySchedulerBeforeTheRosterIsRead` / `SupervisorWorkerTests.TickAsync_WakesTheElasticCapacityScheduler` | ✅ |
| The office roster and canvas payload mark a dynamic externalist as temporary | `PixelOfficeViewRenderingTests.TemporaryExternalist_CarriesTheTemporaryMarkerInTheCanvasPayloadAndRoster` | ✅ |
| The office roster and canvas use the persisted look, not an id hash or initials | `OfficeSidebarRenderingTests.RendersRealCountsAgentsProjectTaskAndSystemValues` / `PixelOfficeViewRenderingTests` | ✅ |
| Supervisor DI binds every option and registers the loop, recovery, signal, events, worker, queue source, queue, executor and lifecycle | `SupervisorDependencyInjectionTests.AddAtriumSupervisor_RegistersOptionsLoopWorkerQueueSourceAndPipelineSeams` / `AddAtriumSupervisor_BindsEveryOptionFromConfiguration` / `AddAtriumSupervisor_WithoutConfiguration_UsesTheDocumentedDefaults` | ✅ |
| A pre-registered `IWorkSource`/`IRunExecutor` wins over the production registration | `SupervisorDependencyInjectionTests.AddAtriumSupervisor_WithPreRegisteredSeams_KeepsTheTestOverrides` | ✅ |
| The M2 exit path drains five ready tasks with the real queue, worktree, OpenCode adapter, verify runner, executor and lifecycle | `SupervisorPipelineTests.ExecuteOnce_WithFiveReadyTasks_DrainsThemToDoneAndStopsQueueEmpty` | ✅ |
| A failing task is retried and then blocked through the real loop, which keeps draining and stops only when nothing is claimable | `SupervisorPipelineTests.ExecuteOnce_WhenTheRunFails_AppliesTheLifecycleAndTheLoopKeepsDraining` | ✅ |
| The default 30-second retry backoff makes the loop wait and then run the retry instead of stopping | `SupervisorPipelineTests.ExecuteOnce_WithTheDefaultThirtySecondBackoff_WaitsAndThenRunsTheRetry` | ✅ |
| Invalid supervisor options fail validation at resolve and at host start | `SupervisorDependencyInjectionTests.AddAtriumSupervisor_RejectsInvalidOptions` / `AddAtriumSupervisor_HostStartValidatesOptions` | ✅ |
| New run events use UUIDv7 ids | `RunEventIdTests.NewRunEvent_UsesAUuidVersion7Id` | ✅ |
| Run event sink persists payload, UUIDv7 and strictly increasing injected timestamps | `RunEventStoreTests.Emit_PersistsUuidV7JsonPayloadAndMonotonicInjectedTimestamps` | ✅ |
| Run outcome maps queue/migration reasons and unknown values | `RunOutcomeTests.FromRun_*` | ✅ |
| Run evidence fields round-trip non-null through Postgres | `RunEvidenceTests.RunEvidenceFields_RoundTripThroughPostgres` | ✅ |
| Run history lists persisted runs newest first with task, agent, attempt, status, duration, cost and failure | `RunQueryServiceTests.List_ReturnsNewestFirstWithTaskAgentAttemptStatusDurationAndFailure` | ✅ |
| Run detail maps every evidence field and orders events by `(CreatedAt, Id)` | `RunQueryServiceTests.Get_ReturnsEveryEvidenceFieldAndOrdersEventsByCreatedAtThenId` | ✅ |
| An unknown run id returns no detail | `RunQueryServiceTests.Get_ForAnUnknownRunId_ReturnsNull` | ✅ |
| Blank task or agent fields render the missing marker | `RunQueryServiceTests.BlankTaskAndAgentFields_RenderAsTheMissingMarker` | ✅ |
| Run history page renders persisted runs newest first | `RunPageRenderingTests.RunHistory_RendersNewestFirstWithTaskAgentStatusAndFailure` | ✅ |
| Project-filtered run history filters the table and renders the archived header | `RunPageRenderingTests.RunHistory_ProjectFilterLimitsRunsAndRendersTheArchivedHeader` | ✅ |
| Run detail page renders task, verify exit code, stderr and timeline order | `RunPageRenderingTests.RunDetail_RendersTaskEvidenceExitCodeStderrAndEventOrder` | ✅ |
| Agent avatars render persisted initials and color, not parameter literals | `RunPageRenderingTests.RunHistory_RendersNewestFirstWithTaskAgentStatusAndFailure` / `RunDetail_RendersTaskEvidenceExitCodeStderrAndEventOrder` / `BoardHeader_LinksToTheRunsHistoryAndRendersPersistedAvatars` | ✅ |
| Blank session id and failure reason render `—` with a neutral failure tone | `RunPageRenderingTests.RunDetail_WithBlankOptionalFields_RendersTheMissingMarkerAndNeutralFailureTone` | ✅ |
| Unknown run id navigates to `/not-found` (component decision; HTTP 302 checked manually) | `RunPageRenderingTests.RunDetail_WithAnUnknownId_NavigatesToTheNotFoundRoute` | ✅ |
| Empty run history renders the empty state | `RunPageRenderingTests.RunHistory_WithoutRuns_RendersTheEmptyState` | ✅ |
| Board header links the Runs tab to `/runs` and renders persisted team/panel avatars | `RunPageRenderingTests.BoardHeader_LinksToTheRunsHistoryAndRendersPersistedAvatars` | ✅ |
| Home renders the loop panel for the persisted project and its persisted avatars | `RunPageRenderingTests.BoardHeader_LinksToTheRunsHistoryAndRendersPersistedAvatars` | ✅ |
| Home without a project shows the empty board, never demo data | `RunPageRenderingTests.Home_WithoutAProject_ShowsAnEmptyBoardAndNoDemoData` | ✅ |
| Home renders the loop panel with Start for a persisted Stopped project | `RunPageRenderingTests.Home_RendersTheLoopPanelForThePersistedProject` | ✅ |
| Run pages declare the documented routes, including `/office` | `RunPageRenderingTests.RunPages_DeclareTheDocumentedRoutes` / `UiPolishContractTests.OfficeRoute_ExistsForTheSharedNavigation` | ✅ |
| The one fixed header keeps the same brand, navigation, project switcher and geometry on Board, Office, Runs and run detail | `ShellLayoutRenderingTests.Header_HasTheSameDomAndGeometryOnBoardOfficeRunsAndRunDetail` | ✅ |
| Board and Office render the identical 320 px left project/team/loop panel; the office has no right project panel; switching views does not move the header or project controls | `ShellLayoutRenderingTests.BoardAndOffice_RenderTheSameLeftPanel_AndTheOfficeHasNoRightProjectPanel` / `SwitchingBoardAndOffice_DoesNotMoveTheHeaderOrTheProjectControls` | ✅ |
| Runs header keeps Board, Office and Runs visible on `/runs` and `/runs/{id}` | `RunPageRenderingTests.RunsHeader_KeepsBoardOfficeAndRunsVisibleOnBothRunPages` | ✅ |
| The standalone `/office-preview` route uses the shared header with the Preview badge and the shared left project panel, with no right-hand project panel | `ShellLayoutRenderingTests.OfficePreview_UsesTheSharedHeaderWithThePreviewBadgeAndTheLeftPanel` | ✅ |
| Runs and run detail keep the selected project in the header switcher and carry it through the run links | `ShellLayoutRenderingTests.RunsAndRunDetail_KeepTheSelectedProjectInTheHeaderAndTheRunLinks` | ✅ |
| Board header uses the same Board/Office/Runs navigation | `RunPageRenderingTests.BoardHeader_LinksToTheRunsHistoryAndRendersPersistedAvatars` | ✅ |
| The `/office` route renders Home with the office view on first render and highlights Office | `HomeLiveRenderingTests.Home_OfficeInitialView_RendersTheOfficeForTheSharedOfficeRoute` | ✅ |
| Switching Board/Office replaces the address bar without resetting the live circuit | `HomeLiveRenderingTests.Home_ViewSwitch_ReplacesTheAddressableUrlWithoutANavigation` | ✅ |
| UI polish palette, typography and card utility tokens stay documented and generated | `UiPolishContractTests.UiPolishDoc_RecordsThePaletteTypographyAndOfficeLayout` / `GeneratedCss_ContainsTheSharedPaletteAndCardUtilities` | ✅ |
| Office sidebar uses the shared rounded-2xl card language and larger type | `OfficeSidebarRenderingTests.Sidebar_UsesTheSharedCardLanguageAndLargerReadableType` / `UiPolishContractTests.OfficeSidebar_UsesTheSharedCardLanguageAndReadableType` | ✅ |
| Office layout stacks below xl and keeps the 360/380 px sidebar at xl/2xl | `PixelOfficeViewRenderingTests.OfficeChrome_StacksBelowXlAndUsesTheWideRoundedSidebarPanel` / `UiPolishContractTests.PixelOfficeView_ShowsTheWidePanelAtXlAndStacksBelowIt` | ✅ |
| The canvas uses the shared 1440x810 grid, imports the geometry contract and drops decorative clutter | `UiPolishContractTests.PixelCanvas_UsesTheShared1440x810GridAndDropsTheDecorativeClutter` | ✅ |
| The v2 office manifest credits Coppercrumb, and every committed PNG matches its recorded dimensions and SHA-256 | `OfficeAssetManifestTests.Manifest_RecordsThePackCreditAndEveryCommittedAsset` / `OfficeAssetManifestTests.Docs_CreditThePackAndRecordEverySourceCategory` | ✅ |
| The manifest keeps an exact PNG inventory with no raw pack files | `OfficeAssetManifestTests.Manifest_RecordsThePackCreditAndEveryCommittedAsset` / `web/test/office-assets.test.mjs` ("every committed office PNG…") | ✅ |
| The six animation strips carry 4–8 fps frame metadata and dimensions | `OfficeAssetManifestTests.Manifest_RecordsSteppedAnimationFrameMetadata` | ✅ |
| The character sheet keeps all six idle frames plus distinct Offline and Error poses | `OfficeAssetManifestTests.Manifest_KeepsAllCharacterPosesIncludingOfflineAndError` / `web/test/office-state.test.mjs` | ✅ |
| Every sprite and animation referenced by `office-pixel.ts` resolves in the manifest | `OfficeAssetManifestTests.SceneSource_ReferencesOnlyAssetsThatExistInTheManifest` / `web/test/office-assets.test.mjs` ("every sprite and animation referenced…") | ✅ |
| Frame stepping advances, wraps and freezes on frame 0 under reduced motion | `web/test/office-animation.test.mjs` | ✅ |
| All seven persisted states and all six idle activities keep a visible pose mapping | `OfficeAssetManifestTests.StateAndIdleMapping_CoversAllSevenStatesAndSixActivities` / `web/test/office-state.test.mjs` | ✅ |
| The global project switcher lists persisted projects and preserves the page in the URL | `ProjectSwitcherTests.ProjectSwitcher_RendersPersistedProjectsAndNavigatesWithTheQuery` / `HomeLiveRenderingTests.Home_ProjectSwitcher_ListsEveryProjectAndLoadsTheSelectedBoard` | ✅ |
| Run history filters by the project chosen in the shared header switcher | `RunPageRenderingTests.RunHistory_WithAProjectQuery_ListsOnlyThatProjectsRuns` | ✅ |
| The chat intake persists one Orchestrator goal and stores its attachment | `TaskIntakeServiceTests.CreateAsync_PersistsAnOrchestratorGoalAndStoresTheAttachment` / `HomeLiveRenderingTests.Home_NewTask_ModalSendsTheMessageToAriaAndReloadsTheBoard` | ✅ |
| The orchestrator plan parser accepts a valid plan and rejects unknown roles, blank fields and duplicates | `TaskDelegationParserTests.Parse_AcceptsAFencedPlanAndResolvesRolesCaseInsensitively` / `Parse_RejectsMalformedPlans` / `Parse_RejectsDuplicateTitles` | ✅ |
| The parser accepts already-done, duplicate and blocked dispositions with evidence and rejects a non-work plan that creates tasks | `TaskDelegationParserTests.Parse_AcceptsAlreadyDoneWithoutCreatingTasks` / `Parse_AcceptsNonWorkDispositionsWithoutTasks` / `Parse_RejectsNonWorkDispositionThatCreatesTasks` / `Parse_RequiresEvidenceForNonWorkDisposition` | ✅ |
| The orchestrator prompt lists existing project work and documents the no-work dispositions | `OrchestratorPromptRendererTests.Render_IncludesExistingWorkAndTheNoWorkDispositionContract` / `Render_WithoutExistingTasks_StillExplainsTheDuplicateCheck` | ✅ |
| An orchestrator run produces a plan without a diff, verify or review and leaves the goal for the lifecycle | `RunExecutorTests.Execute_Orchestrator_ReturnsADelegationPlanWithoutAWorktreeOrVerify` | ✅ |
| An already-done, duplicate or blocked goal is closed with evidence and no child tasks, and the cost is added once | `RunLifecycleTests.Apply_AlreadyDone_ClosesTheGoalWithoutChildren` / `Apply_Duplicate_CancelsTheGoalWithoutChildren` / `Apply_Blocked_BlocksTheGoalWithoutChildren` | ✅ |
| Delegation completes the goal, inserts Ready children and adds the run cost once | `RunLifecycleTests.Apply_Delegation_CompletesTheGoalInsertsChildrenAndAddsCostOnce` | ✅ |
| A one-task plan reassigns the goal to the specialist without a child task | `RunLifecycleTests.Apply_OneTaskPlan_ReassignsTheGoalInsteadOfCreatingAChild` | ✅ |
| The chat intake modal explains that Aria owns the request | `HomeLiveRenderingTests.Home_NewTask_ModalExplainsThatAriaOwnsTheIntake` | ✅ |
| The intake composer shows the Ctrl+V hint, the 0/5 · max 10 MB counter, keeps the textarea binding and registers the paste bridge | `HomeLiveRenderingTests.Home_NewTask_ModalShowsThePasteHintAndTheAttachmentCounter` | ✅ |
| A pasted image counts toward the 2/5 counter and renders the existing preview; a pasted file renders the FILE chip with its name | `HomeLiveRenderingTests.Home_NewTask_PasteAddsAnImagePreviewAndAFileChip` | ✅ |
| Removing one attachment drops only that chip, falls back to 1/5, then 0/5 and clears the preview | `HomeLiveRenderingTests.Home_NewTask_RemoveAttachmentDropsItAndUpdatesTheCounter` | ✅ |
| The paste path rejects a sixth attachment with the five-attachment error | `HomeLiveRenderingTests.Home_NewTask_PasteRejectsTheSixthAttachmentWithTheFiveAttachmentError` | ✅ |
| The paste path rejects a file over 5 MB and a total over 10 MB | `HomeLiveRenderingTests.Home_NewTask_PasteRejectsAFileOverFiveMegabytes` / `Home_NewTask_PasteRejectsATotalOverTenMegabytes` | ✅ |
| An empty or text-only paste adds no attachments and leaves the typed message untouched | `HomeLiveRenderingTests.Home_NewTask_EmptyOrTextOnlyPasteAddsNoAttachments` | ✅ |
| Send forwards pasted attachments to `ITaskIntakeService` with their names, content types and bytes | `HomeLiveRenderingTests.Home_NewTask_SendForwardsPastedAttachments` / `TaskIntakeServiceTests.CreateAsync_PersistsAnOrchestratorGoalAndStoresTheAttachment` | ✅ |
| Closing the intake modal destroys the paste bridge and releases its reference | `HomeLiveRenderingTests.Home_NewTask_ClosingTheModalDestroysThePasteBridge` | ✅ |
| The browser paste bridge attaches a file pasted anywhere in the open dialog (not only inside the composer) with name/content type/base64, leaves a text-only paste to the browser default, attaches when the paste target is outside the composer, and `destroy()` removes the document listener | `web/test/intake-paste.test.mjs` (4 cases; `node --test web/test/intake-paste.test.mjs` or `npm test --prefix web`) | ✅ |
| The Blazor circuit accepts the base64 size of a real screenshot or a file above the 5 MB prompt, and the 10 MB total budget, instead of the 32 KB SignalR default | `BlazorCircuitTransportTests.InteractiveServerHub_AcceptsPayloadsLargerThanTheSignalRDefault` / `InteractiveServerHub_AcceptsTheBase64OfTheTotalAttachmentBudgetAndOneOverLimitFile` / `Configuration_IsIdempotent` | ✅ |
| The board maps a goal's child count and a child's parent title from persisted rows | `DashboardServiceTests.GetSnapshot_MapsTheGoalChildCountAndTheParentTitle` | ✅ |
| The read model maps a task's acceptance criteria onto the card so search can rank it | `DashboardServiceTests.GetSnapshot_MapsAcceptanceCriteriaOntoTheTaskCard` | ✅ |
| Search matches title, description, acceptance criteria, role, agent and parent goal case- and diacritics-insensitively, and every term must match | `TaskSearchTests.Search_MatchesCaseAndDiacriticsInsensitivelyAcrossEverySearchableField` / `Search_RequiresEveryTermAcrossFields` | ✅ |
| Search ranks title prefix before title contains before other fields, then priority/created/id | `TaskSearchTests.Search_RanksTitlePrefixThenTitleContainsThenOtherFields` / `Search_TieBreaksByPriorityThenCreatedAtThenId` | ✅ |
| Search only ranks the Queued ∪ In progress pool, including unfinished goal steps and never Done/Cancelled work | `TaskSearchTests.Search_OnlyReturnsTheActiveTabSetIncludingGoalChildrenAndNeverDoneOrCancelled` / `ActiveTasks_MatchesTheActiveTabSetAndKeepsGoalChildrenVisible` | ✅ |
| Search highlights every matched term and keeps the original diacritics | `TaskSearchTests.Highlight_MarksEveryTermAndKeepsTheOriginalText` / `Highlight_MatchesDiacriticsAndReturnsOnePlainSegmentWithoutAQuery` | ✅ |
| The Search button and Ctrl/Cmd+K open the modal with the empty-query hint and register the shortcut | `HomeLiveRenderingTests.Home_Search_OpensFromTheButtonWithTheEmptyQueryHintAndRegistersTheShortcut` | ✅ |
| Typing filters live, shows the result count and highlights the matched title | `HomeLiveRenderingTests.Home_Search_FiltersLiveAndHighlightsMatches` | ✅ |
| The search result list stays in the Queued ∪ In progress scope and searches acceptance criteria and goal steps | `HomeLiveRenderingTests.Home_Search_StaysInTheActiveScopeAndSearchesAcceptanceCriteriaAndGoalSteps` | ✅ |
| ↑/↓ and Enter select a task, close the dialog, scroll the row into view and return focus to the trigger; a click does the same | `HomeLiveRenderingTests.Home_Search_ArrowKeysAndEnterSelectTheTaskCloseAndScrollItIntoView` / `Home_Search_ClickingASuggestionSelectsItAndClosesTheDialog` | ✅ |
| An empty query renders the hint; no matches render the no-results state and Esc closes the dialog | `HomeLiveRenderingTests.Home_Search_ShowsNoResultsAndEscapeClosesTheDialog` | ✅ |
| Selecting a goal step from search expands the owning goal and selects the step | `HomeLiveRenderingTests.Home_Search_SelectingAGoalStepExpandsTheGoalAndSelectsTheStep` | ✅ |
| An independent acceptance test opens search from the button and the Ctrl/Cmd+K bridge, matches multi-term and diacritics-free queries across title/description/acceptance/role, excludes Done and Cancelled work, and asserts live suggestions, ↑/↓/Enter/Esc, the empty query, no results and that selecting a suggestion selects the task and closes the dialog | `BoardPrioritySearchTests.Search_OpensFromTheButtonAndTheShortcutBridge_AndEscapeClosesIt` / `Search_MatchesOnlyTheQueuedAndProgressSetAcrossTitleDescriptionCriteriaAndRole` / `Search_ArrowKeysMoveTheActiveSuggestion_AndEnterSelectsAndCloses` / `Search_EmptyQueryAndNoResults_ShowTheirStatesAndIgnoreEnter` / `Search_ClickingASuggestion_SelectsTheTaskAndClosesTheDialog` | ✅ |
| The search surface uses the Queued/In progress copy in the trigger title, dialog heading, placeholder, aria-label and both hints, and never says active | `BoardPrioritySearchTests.Search_CopyNoLongerSaysActive` | ✅ |
| The board card shows the Goal and From goal badges | `TaskCardViewRenderingTests.GoalAndChildCards_RenderTheFeatureLink` | ✅ |
| An incomplete goal stays In progress as Delegated until its children finish | `TaskCardViewRenderingTests.RowView_ShowsTheStatusAndTheFeatureLink` | ✅ |
| A goal row hides its steps until expanded and shows Delegated until they finish | `GoalRowViewRenderingTests.CollapsedGoal_HidesTheStepsAndShowsDelegatedProgress` / `ExpandedGoal_ShowsEveryStepWithItsOwnStatus` | ✅ |
| The board counts only Running children of a goal, so the collapsed badge stays honest | `DashboardServiceTests.GetSnapshot_CountsOnlyRunningChildrenForTheCollapsedGoalBadge` | ✅ |
| A collapsed goal with a Running child shows the pulsing `Working · N step` badge next to Goal x/y, and hides it otherwise | `GoalRowViewRenderingTests.CollapsedGoal_WithARunningChild_ShowsTheWorkingBadgeNextToTheGoalPill` / `CollapsedGoal_WithoutARunningChild_HidesTheWorkingBadge` | ✅ |
| The board has Queued, In progress and Done tabs with top-level counts; only the selected tab's tasks render | `HomeLiveRenderingTests.Home_BoardTabs_RenderQueuedByDefaultWithThreeTabsAndCounts` / `Home_BoardTabs_ProgressShowsOnlyInProgressTasksAndKeepsTheCounts` / `Home_BoardTabs_DoneShowsOnlyDoneTasksAndKeepsTheCounts` / `TaskCardViewRenderingTests.RowView_ShowsTheStatusAndTheFeatureLink` | ✅ |
| Each of the three board tabs has its documented empty state and keeps all three counts visible | `HomeLiveRenderingTests.Home_BoardTabs_RenderTheEmptyStateOfTheSelectedList` | ✅ |
| Goal rows expand and collapse their nested steps in the In progress and Done tabs | `HomeLiveRenderingTests.Home_BoardTabs_GoalRowsExpandAndCollapseInBothTabs` | ✅ |
| Switching board tabs keeps the selected run evidence, the row highlight and expanded goals across a three-way round trip | `HomeLiveRenderingTests.Home_BoardTabs_SwitchingKeepsTheSelectedRunEvidenceAndExpandedGoal` | ✅ |
| New task and the live refresh keep working after a board tab switch | `HomeLiveRenderingTests.Home_BoardTabs_KeepTheNewTaskButtonAndTheLiveRefreshAfterASwitch` | ✅ |
| Every top-level task appears on exactly one board tab; a terminal incomplete goal stays in In progress and out of Done | `HomeLiveRenderingTests.Home_BoardTabs_EveryTopLevelTaskAppearsOnExactlyOneTab` / `Home_BoardTabs_EachStatusLandsOnItsOnlyTab` (all seven statuses) / `Home_BoardTabs_TerminalIncompleteGoalIsInProgressAndNeverDone` | ✅ |
| The Queued tab orders priority first (P1 Backlog above P3 Ready), In progress keeps Review/Blocked and terminal incomplete goals before Running, and SelectBoardTab accepts only queued/progress/done | `HomeLiveRenderingTests.Home_BoardTabs_QueuedOrdersByPriorityThenAge` / `Home_BoardTabs_ProgressOrdersReviewAndBlockedBeforeRunning` / `Home_BoardTabs_ProgressKeepsARunningIncompleteGoalInTheRunningBand` / `Home_BoardTabs_SelectBoardTabAcceptsOnlyCanonicalValues` | ✅ |
| The Done tab orders by the newest run end, falls back to `CreatedAt` for a task with no ended run, and keeps complete Cancelled rows | `HomeLiveRenderingTests.Home_BoardTabs_DoneOrdersNewestRunEndFirstAndKeepsCancelled` | ✅ |
| The office Open board review entry and a search result selection land on a tab that contains the target, and a successful intake lands on the created goal's tab | `HomeLiveRenderingTests.Home_BoardTabs_OfficeReviewEntryOpensProgressWithoutSelection` / `Home_BoardTabs_SearchSelectionOpensTheOwningTab` / `Home_BoardTabs_NewTaskLandsOnTheCreatedGoalsTab` | ✅ |
| The Needs attention panel stays visible and independent of the selected board tab | `HomeLiveRenderingTests.Home_BoardTabs_NeedsAttentionStaysIndependent` | ✅ |
| Selecting a goal lists its feature children and a child links back to the goal | `HomeLiveRenderingTests.Home_SelectedGoal_ListsItsFeatureChildrenAndTheChildLinksBack` | ✅ |
| The projects page creates a project, its default roster and opens its board | `ProjectServiceTests.CreateAsync_PersistsTheProjectAndTheMappedRoster` / `ProjectsPageTests.ProjectsPage_CreatesAProjectAndOpensItsBoard` | ✅ |
| Settings agents and roles collapse to compact cards with an add-agent panel | `ProjectSettingsServiceTests.SettingsPage_RendersThePersistedProjectAndSavesThroughTheRealFormMethod` / `UiPolishContractTests.LightMode_HasAToggleAndAPaletteOverride` | ✅ |
| Light mode has a persisted toggle and palette overrides | `UiPolishContractTests.LightMode_HasAToggleAndAPaletteOverride` | ✅ |
| A plaque, character, desk or chip click resolves to its own agent on the shipped 1440x810 layout | `web/test/office-geometry.test.mjs` ("a plaque, character, desk or chip click…", "a first-row plaque click…") | ✅ |
| Second-row characters and rings clear the first-row plaque, and row hit regions never overlap | `web/test/office-geometry.test.mjs` ("desk hit regions never overlap…", "second-row characters and rings…") | ✅ |
| Every desk pod and ring stays inside the 1440x810 canvas | `web/test/office-geometry.test.mjs` ("every desk fits inside…", "the ring and plaque stay inside…") | ✅ |
| Idle table-tennis players never cover a seated row-0 character | `web/test/office-geometry.test.mjs` ("a table-tennis player never stands…") | ✅ |
| The 1024/1200/1280/1440 layouts keep canvas type at 12 px or more | `web/test/office-geometry.test.mjs` ("the 1024, 1200, 1280 and 1440 layouts…") | ✅ |
| Translucent canvas fills use the PixiJS 8 style object and blend as pixels | `web/test/office-geometry.test.mjs` ("translucent fills are Pixi style objects…") | ✅ |
| The desk typing pair advances live and holds the still pose under reduced motion | `web/test/office-state.test.mjs` ("the typing pair advances when live and holds the still pose…") | ✅ |
| Board projects the newest run per task and leaves tasks without a run empty | `DashboardServiceTests.GetSnapshot_ProjectsTheNewestRunPerTaskAndLeavesTasksWithoutARunEmpty` | ✅ |
| Board selects the newest run per task in SQL with a window function and breaks ties on id | `DashboardServiceTests.GetSnapshot_SelectsTheNewestRunPerTaskInSqlAndBreaksTiesOnId` | ✅ |
| A database without a project reads as null instead of an invented board | `DashboardServiceTests.GetSnapshot_WithoutAProject_ReturnsNullInsteadOfAnInventedBoard` | ✅ |
| A database failure throws instead of returning demo data | `DashboardServiceTests.GetSnapshot_WhenTheDatabaseIsUnreachable_ThrowsInsteadOfReturningDemoData` | ✅ |
| A cancelled dashboard read propagates the cancellation | `DashboardServiceTests.GetSnapshot_WhenTheReadIsCancelled_PropagatesTheCancellation` | ✅ |
| Board card renders verified, verify failed, no verify and no-run states with the failure reason | `TaskCardViewRenderingTests.VerifiedRun_RendersTheVerifiedBadgeRunMetaAndBranch` / `FailedVerify_RendersTheFailedBadgeExitCodeAndPersistedFailureReason` / `RunWithoutVerifyEvidence_RendersNoVerifyInsteadOfAPass` / `TaskWithoutARun_RendersNoRunAndNoFabricatedEvidence` | ✅ |
| A task row shows its persisted assigned timestamp with the board's local format | `TaskTimingRenderingTests.RunningRun_ShowsTheAssignedStampAndALiveWorkingTimer` / `TaskTimingRenderingTests.TaskWithoutARun_ShowsNotStartedAndNoTimer` | ✅ |
| A running row shows a live "Working 12m"/"Working 1h 05m" timer derived from the persisted run start | `TaskTimingRenderingTests.RunningRun_ShowsTheAssignedStampAndALiveWorkingTimer` / `TaskTimingRenderingTests.RunningRunPastAnHour_ShowsHoursAndMinutes` / `TaskTimingRenderingTests.WorkLabel_CountsUpFromThePersistedRunStart` | ✅ |
| The live ticker re-renders from the fake clock and stops when the run ends | `TaskTimingRenderingTests.RunningRun_CountsUpOnTheLiveClockAndStopsWhenTheRunEnds` | ✅ |
| A Starting or WaitingForApproval run shows its persisted start instead of Not started | `TaskTimingRenderingTests.StartingRun_ShowsThePersistedStartInsteadOfNotStarted` / `TaskTimingRenderingTests.WaitingForApprovalRun_ShowsThePersistedStartInsteadOfNotStarted` | ✅ |
| Every persisted run status renders a started or ended state, never Not started | `TaskTimingRenderingTests.EveryPersistedRunStatus_RendersAStartedStateAndNeverNotStarted` / `TaskTimingRenderingTests.EndedRunWithoutAnEndTimestamp_ShowsEndedInsteadOfNotStarted` | ✅ |
| A finished run shows its total worked duration; a task without a run shows Not started | `TaskTimingRenderingTests.FinishedRun_ShowsTheTotalWorkedDuration` / `TaskTimingRenderingTests.TaskWithoutARun_ShowsNotStartedAndNoTimer` | ✅ |
| The old unlabeled elapsed value is gone from the row | `TaskTimingRenderingTests.OldUnlabeledElapsedValue_IsGoneFromTheRow` | ✅ |
| Durations use seconds only under one minute, then minutes and hours | `TaskTimingRenderingTests.Duration_UsesSecondsOnlyUnderOneMinute` | ✅ |
| Board task priority renders the numeric value, not the Razor expression text | `TaskCardViewRenderingTests.Priority_RendersTheNumericValueNotTheRazorExpressionText` | ✅ |
| An active task's priority persists through EF Core and accepts every active status | `TaskServiceTests.UpdatePriorityAsync_PersistsTheNewPriorityForAnActiveTask` / `UpdatePriorityAsync_AcceptsEveryActiveStatus` | ✅ |
| Priority edits reject values outside 1–5, unknown ids, a task from another project and terminal tasks | `TaskServiceTests.UpdatePriorityAsync_RejectsPriorityOutsideOneToFive` / `UpdatePriorityAsync_RejectsAnUnknownTaskOrOneFromAnotherProject` / `UpdatePriorityAsync_RejectsATerminalTask` | ✅ |
| Active rows host a P1–P5 picker and ↑/↓ controls as siblings of the selection button; a terminal row shows a read-only badge | `TaskPriorityRenderingTests.ActiveRow_OpensThePickerAndRequestsTheChosenPriority` / `TerminalRow_RendersAReadOnlyBadgeAndNoControls` / `GoalRowViewRenderingTests.ExpandedGoal_WithEditableSteps_KeepsTheTerminalGoalAndDoneStepReadOnly` | ✅ |
| Move up/down requests exactly the adjacent priority and disables at P1/P5 | `TaskPriorityRenderingTests.MovingOneStep_RequestsExactlyTheAdjacentPriority` / `TheMoveButtonsDisableAtThePriorityBounds` | ✅ |
| A persisted priority change re-reads the snapshot, reorders the row, keeps the selection and shows the status message; arrows persist the adjacent value | `TaskPriorityRenderingTests.Home_ChangingPriorityPersistsReordersKeepsTheSelectionAndShowsTheMessage` / `Home_MoveDownFromARowPersistsTheAdjacentPriority` | ✅ |
| The detail sidebar's own control changes and moves the selected task and keeps the selection | `TaskPriorityRenderingTests.Home_SidebarChoosesAPriorityPersistsReordersAndKeepsTheSelection` / `Home_SidebarMoveUpPersistsTheAdjacentPriorityAndKeepsTheSelection` | ✅ |
| Done rows, a selected Done task, and an incomplete goal whose own status is terminal render no editable control | `TaskPriorityRenderingTests.Home_DoneTabAndSidebarRenderTerminalTasksWithoutAControl` / `Home_IncompleteGoalWithATerminalStatusStaysReadOnly` | ✅ |
| The committed Tailwind bundle contains the priority picker's positioning, z-index, width and five-column grid utilities | `UiPolishContractTests.GeneratedCss_ContainsThePriorityPickerUtilities` | ✅ |
| An independent acceptance test changes priority from the queued row and the sidebar, moves a row up/down, and asserts the re-read rendered order plus the persisted `TaskItems.Priority`; the new status tabs keep their order bands and Done/Cancelled rows render a read-only value and no move controls | `BoardPrioritySearchTests.Board_RowPriorityChoice_PersistsAndReordersAfterRefresh` / `Board_SidebarPriorityChoice_PersistsReordersAndKeepsTheSelection` / `Board_MoveDown_PersistsTheAdjacentPriorityAndMovesTheRow` / `Board_SidebarMoveUp_PersistsTheAdjacentPriorityAndMovesTheRow` / `Board_NewStatusTabsKeepTheirOrderBandsWhenPriorityChanges` / `Board_DoneAndCancelledRows_ExposeReadOnlyPriorityAndNoMoves` | ✅ |
| Home renders persisted run evidence and none of the removed role scripts or disabled controls | `HomeLiveRenderingTests.Home_RendersThePersistedRunEvidenceAndNotTheRemovedFakeScript` | ✅ |
| Selecting a task renders its persisted run detail and event timeline in the sidebar | `HomeLiveRenderingTests.Home_SelectedTask_RendersThePersistedRunDetailAndEventTimeline` | ✅ |
| A selected task without a run shows the empty state and reads no run | `HomeLiveRenderingTests.Home_SelectedTaskWithoutARun_ShowsTheEmptyStateAndReadsNoRun` | ✅ |
| Auto-refresh keeps the agent selection and the board view | `HomeLiveRenderingTests.Home_AutoRefresh_KeepsTheAgentSelectionAndTheBoardView` | ✅ |
| Auto-refresh keeps the task selection; Office keeps the shared left panel and Board restores the refreshed run evidence | `HomeLiveRenderingTests.Home_AutoRefresh_KeepsTheSelectedTaskAndTheOfficeView` | ✅ |
| Office mode is full-bleed with the shared left project panel and hides the board detail sidebar | `HomeLiveRenderingTests.Home_OfficeMode_RendersFullBleedOfficeWithTheSharedProjectPanel` | ✅ |
| A canvas click selects the shared agent and Board shows that agent | `HomeLiveRenderingTests.Home_OfficeMode_CanvasClickSelectsTheSharedAgentAndTheBoardKeepsIt` | ✅ |
| A paused refresh reaches the office canvas and never claims live | `HomeLiveRenderingTests.Home_OfficeMode_PausedRefreshReachesTheCanvasAndNeverClaimsLive` | ✅ |
| A failed refresh keeps the last good snapshot and reports paused, never live | `HomeLiveRenderingTests.Home_FailedRefresh_KeepsTheLastGoodSnapshotAndShowsTheHonestHint` | ✅ |
| A first read failure shows the read-failed screen, never a live demo board | `HomeLiveRenderingTests.Home_InitialReadFailure_ShowsTheErrorScreenAndNeverAFakeLiveBoard` | ✅ |
| A reachable database without a project shows the empty state | `HomeLiveRenderingTests.Home_EmptyDatabase_ShowsTheEmptyStateInsteadOfADemoBoard` | ✅ |
| A transient run-detail failure is retried on the next refresh | `HomeLiveRenderingTests.Home_TransientRunDetailFailure_RetriesOnTheNextRefresh` | ✅ |
| A slow refresh never starts a second concurrent read | `HomeLiveRenderingTests.Home_SlowLoad_DoesNotStartASecondRead` | ✅ |
| Pixel office initializes once with the real payload and live state, then updates without a remount | `PixelOfficeViewRenderingTests.FirstRender_InitializesOnceWithTheRealPayloadAndLiveState` / `SnapshotChange_SendsOneUpdateWithTheNewState` / `SameParameters_DoNotInitializeOrUpdateTwice` | ✅ |
| A live-state change updates the canvas even when the snapshot is unchanged | `PixelOfficeViewRenderingTests.LiveStateChange_SendsUpdateEvenWhenTheSnapshotIsUnchanged` | ✅ |
| Selection-only changes use `setSelection`, and a canvas click calls the JSInvokable callback | `PixelOfficeViewRenderingTests.SelectionOnlyChange_SendsSetSelectionInsteadOfARedraw` / `CanvasClick_CallsOnSelectAgentThroughTheJsInvokable` | ✅ |
| Zoom, Fit and Back to board forward correctly; dispose destroys and releases the canvas once | `PixelOfficeViewRenderingTests.ZoomAndFit_ForwardToTheModule_AndDisposeDestroysOnce` / `BackToBoard_InvokesThePageCallback` | ✅ |
| The canvas toolbar takes the effective live state; a disconnected update shows offline; dispose during init releases one canvas | `PixelOfficeViewRenderingTests.StaticRender_PassesTheLiveStateToTheCanvasToolbar` / `DisconnectedUpdate_MarksTheCanvasOfflineAndStopsFurtherInterop` / `DisposeDuringInit_DestroysTheCanvasAfterInitReturns` | ✅ |
| Task `99a40d3e8791427f8a5833b32493b188`: the shared left panel renders the real project, team, OpenCode and supervisor loop from the persisted snapshot, with no right-hand office panel; the status-ring legend is no longer a permanent panel block | `ShellLayoutRenderingTests.BoardAndOffice_RenderTheSameLeftPanel_AndTheOfficeHasNoRightProjectPanel` / `ShellLayoutRenderingTests.HeaderAndPanel_HaveFixedStylesheetGeometry` / `OfficeRingLegendDialogTests.OfficePage_LeftPanel_HasNoStatusRingLegend` / `LoopPanelRenderingTests` | ✅ |
| The board renders two same-role active runs with both task cards and agents | `HomeLiveRenderingTests.Home_TwoSameRoleActiveRuns_RenderBothTasksWithTheirAgents` | ✅ |
| The one header keeps the same DOM and resolved geometry on Board, Office, Runs and run detail; at 1440 x 900 the computed rects are header (0, 0) 1440 x 64, left panel (0, 64) 320 x 836 and board detail sidebar (1040, 64) 400 x 836 | `ShellLayoutRenderingTests.Header_HasTheSameDomAndGeometryOnBoardOfficeRunsAndRunDetail` / `ShellLayoutRenderingTests.HeaderAndPanel_HaveFixedStylesheetGeometry` | ✅ |
| The selected project travels in the shared navigation and the switcher keeps its selection across Board, Office, Runs and run detail | `ShellLayoutRenderingTests.NavigationCarriesTheSelectedProjectAcrossBoardOfficeAndRuns` / `ShellLayoutRenderingTests.RunsAndRunDetail_KeepTheSelectedProjectInTheHeaderAndTheRunLinks` | ✅ |
| Switching Board and Office does not move the header or the project controls | `ShellLayoutRenderingTests.SwitchingBoardAndOffice_DoesNotMoveTheHeaderOrTheProjectControls` | ✅ |
| The shared left team list also opens the desk for a working agent on Office | `ShellLayoutRenderingTests.OfficeTeamPanel_SelectingAWorkingAgentOpensItsDesk` | ✅ |
| Role-grouped shared left agent panel: a single-agent role keeps its pre-change row and has no group chrome; a repeated role renders exactly one role-headed group with only its agents, no duplicate rows and less repeated role text; a grouped click raises `OnSelectAgent` with that id and keeps the row selected; Board and Office stay identical; Czech shows the Czech role heading and label | `RoleGroupedAgentPanelRenderingTests.Board_SingleAgentRole_KeepsThePreChangeRow_andHasNoGroupChrome` / `Board_RepeatedRole_RendersOneRoleHeadedGroup_withOnlyItsAgents_andNoDuplicates` / `BoardAndOffice_RenderTheSameRoleGroupedPanel` / `ClickingAnAgentInsideAGroup_RaisesOnSelectAgentWithThatId` / `ClickingAGroupedAgentOnTheBoard_KeepsThatRowSelected` / `CzechMode_RendersTheCzechRoleHeading_andTheCzechSingleRowLabel` | ✅ The shared `ProjectPanel` groups a role with two or more agents under one localized heading containing only that role's rows, leaves a single-agent role as the unchanged row with no group chrome, keeps selection and `OnSelectAgent` mapped to the clicked id, renders the same panel on Board and Office, and shows the Czech heading/labels under `cs`. |
| The desk service reads the newest active persisted run by agent, uses its stored session id, clamps the message window and projects reasoning, tools, messages and images | `DeskTranscriptServiceTests.Get_UsesTheNewestActiveRunOfTheAgentAndItsPersistedSession` / `Get_ClampsTheMessageWindowBeforeReadingTheSession` / `Get_ProjectsThinkingToolImagesAndUnavailableImageHonestly` | ✅ |
| The desk shows honest no-run, no-session, unavailable and protocol-error states without inventing a session or content | `DeskTranscriptServiceTests.Get_WithoutAnActiveRun_ReturnsNoRunAndReadsNoSession` / `Get_WhenTheActiveRunHasNoSessionId_ReturnsNoSessionWithoutInventingOne` / `Get_WhenOpenCodeNoLongerKnowsTheSession_ReturnsNoSession` / `Get_WhenOpenCodeIsUnavailable_ReturnsTheUnavailableState` / `Get_WhenOpenCodeReturnsAProtocolError_ReturnsTheErrorState` | ✅ |
| The OpenCode transcript adapter normalizes thinking, tool status, user/assistant messages and real image URLs/paths, caps the message window and maps 404/5xx/malformed responses | `DeskTranscriptClientTests.Transcript_NormalizesReasoningToolMessagesAndImages` / `Transcript_CapsTheNewestMessagesAndReportsTruncation` / `Transcript_ReadsPartsShapeAndKeepsARealImagePath` / `Transcript_UnknownSessionIsAnExplicitNoSessionFailure` / `Transcript_ServerErrorIsUnavailableAndMalformedJsonIsAProtocolError` | ✅ |
| The desk monitor renders real transcript parts and images, explicit unavailable images and honest live/paused/offline/no-run/no-session/error states | `DeskViewRenderingTests.ReadyTranscript_RendersReasoningToolMessagesAndRealImages` / `OfflineOpenCode_ShowsOfflineAndReadsNoSession` / `PausedBoard_ShowsPausedAndKeepsTheLastTranscript` / `NoSession_ShowsAnExplicitNoSessionState` / `NoRun_ShowsAnExplicitNoRunState` / `SessionError_ShowsTheErrorState` / `ThrownServiceFailure_ShowsTheErrorStateWithoutFakeContent` | ✅ |
| Desk polling is bounded and stops on back and dispose | `DeskViewRenderingTests.Polling_StopsWhenBackIsClicked` / `Polling_StopsWhenTheDeskIsDisposed` | ✅ |
| The office payload has exactly one desk per agent for 0, 1, 8 and 12 agents, with a full name and role and no empty desk | `PixelOfficeViewRenderingTests.Payload_HasExactlyOneDeskPerAgentWithANameAndRoleAndNoEmptyDesk` | ✅ |
| Desks are ordered by `DeskIndex` and wrap into more rows as the roster grows | `PixelOfficeViewRenderingTests.Desks_AreOrderedByDeskIndexAndWrapIntoMoreRows` | ✅ |
| The accessible roster carries the full name and role for every desk | `PixelOfficeViewRenderingTests.Roster_RendersTheFullNameAndRoleForEveryDesk` | ✅ |
| Idle schedules are deterministic for the same seeded agent and reset when the persisted state epoch changes | `PixelOfficeViewRenderingTests.IdlePlans_AreDeterministicForTheSameStableSeed` / `IdlePlans_ResetWhenThePersistedStateEpochChanges_AndDisappearWhenTheAgentWorks` | ✅ |
| A lone idle agent gets solo activities and never table tennis; idle agents pair for table tennis only when a second idle agent exists | `PixelOfficeViewRenderingTests.SingleIdleAgent_GetsSoloActivitiesAndNeverTableTennis` / `IdleAgents_ArePairedForTableTennisOnlyWhenASecondIdleAgentExists` | ✅ |
| Working, thinking, waiting, error and done agents stay at their desks and use the persisted state; idle plans add no task, run or meeting state | `PixelOfficeViewRenderingTests.NonIdleAgents_StayAtTheirDeskAndUseOnlyThePersistedState` / `IdleAgents_DoNotAddTaskRunOrMeetingStateToThePayload` | ✅ |
| The meeting room is visibly and accessibly labelled as decoration | `PixelOfficeViewRenderingTests.MeetingRoom_IsExplicitlyLabelledAsDecoration` | ✅ |
| The approval desk count is exactly `Tasks.Count(Status == Review)`, is outside the agent desk invariant, and is rendered once with no `office-desk` test id | `ApprovalDeskRenderingTests.ApprovalDesk_IsNotAnAgentDesk_ForZeroOneSixAndTwelveAgents` / `ReviewCount_EqualsTasksInReviewOnly` / `SixAgents_RenderSixDesksPlusOneApprovalDeskAndMeetingRecord` | ✅ |
| Empty, one, three, paused, offline and no-read approval copy is exact; `0 in review` never renders; a paused snapshot keeps the last-good count and never claims live | `ApprovalDeskRenderingTests.ApprovalDesk_EmptyAndLiveCopy_AreExact` / `PausedSnapshot_KeepsTheLastGoodCountAndNeverClaimsLive` | ✅ |
| Before the first read the approval payload carries the no-read copy, `hasRead=false` and no live badge | `ApprovalDeskRenderingTests.BeforeTheFirstRead_TheApprovalDeskCarriesTheNoReadCopyAndNoCountClaim` | ✅ |
| The approval desk click selects only the desk and `Open board review` switches to the board without selecting a task or writing a decision | `ApprovalDeskRenderingTests.ApprovalDesk_Click_SelectsAndOpensTheBoardWithoutWriting` | ✅ |
| Task `99a40d3e8791427f8a5833b32493b188`: every AgentState has a matching ring colour/shape/description, chip label and distinct glyph in the office chrome | `OfficeRingContractTests.EveryAgentState_HasTheDocumentedRingAndChip` / `RingLegendDialog_RendersEveryStateAndTheLimeSelection` | ✅ |
| Task `99a40d3e8791427f8a5833b32493b188`: the office chrome has an accessible info button (`aria-label="Status ring legend"`, visible info icon) outside the left panel, and it opens the dialog | `OfficeRingLegendDialogTests.OfficeChrome_InfoButton_IsOutsideThePanelAndOpensTheCompleteLegend` | ✅ |
| Task `99a40d3e8791427f8a5833b32493b188`: the dialog renders the complete OFFLINE / IDLE / THINKING / WORKING / NEEDS YOU / ERROR / DONE legend plus SELECTED, with the chip label, ring description and glyph, and the chrome copy that the chip is the state and lime means selected | `OfficeRingLegendDialogTests.OfficeChrome_InfoButton_IsOutsideThePanelAndOpensTheCompleteLegend` / `OfficeRingContractTests.RingLegendDialog_RendersEveryStateAndTheLimeSelection` | ✅ |
| Task `99a40d3e8791427f8a5833b32493b188`: the dialog closes by the visible close button, Escape and the backdrop, returns focus to the info button, and leaves the office canvas markup unchanged; the narrow office keeps the same fixed-overlay dialog | `OfficeRingLegendDialogTests.LegendDialog_CloseButtonAndEscape_CloseItAndReturnFocusToTheInfoButton` / `LegendDialog_BackdropClickClosesItWithoutMovingTheOfficeCanvas` / `ResponsiveLoopSurfaceRenderingTests.HomePage_NarrowViewport_ExposesTheLoopControlsAndRosterCapacity` | ✅ |
| Independent acceptance: desk count equals the roster for 0/1/6/8/12/24 agents, every desk has the agent name and role, and no empty/gap/duplicate desk is drawn | `OfficeV2DeskAcceptanceTests.DeskCount_EqualsTheRoster_AndEveryDeskHasNameAndRole` / `Floor_RendersNoEmptyDesk_ForEmptySingleFullAndOverflowRosters` / `Floor_NeverDrawsAGapOrDuplicateAsAnExtraDesk` | ✅ |
| Independent acceptance: idle plans are seeded, stable over 100 evaluations, reset on the persisted state/epoch, cover the catalogue rooms and never invent a meeting | `OfficeV2IdleAcceptanceTests.IdlePlan_IsSeededAndStableAcrossOneHundredEvaluations` / `IdlePlan_ResetsOnStateEpochAndDisappearsWhenTheAgentLeavesIdle` / `IdleCatalogue_CoversTheRoomsAndNeverInventsAMeeting` | ✅ |
| Independent acceptance: idle life is presentation-only (no fetch/interop/storage/database writes) and leaves the snapshot unchanged | `OfficeV2IdleAcceptanceTests.IdleLife_IsPresentationOnly_AndTheSnapshotIsNotMutated` | ✅ |
| Independent acceptance: a working-agent click opens the live desk with the transcript; an idle-agent click only selects it | `OfficeV2LiveDeskAcceptanceTests.WorkingAgentClick_OpensTheLiveDesk_AndIdleAgentClickDoesNot` | ✅ |
| Independent acceptance: the transcript reads the persisted `OpenCodeSessionId` and projects thinking, tool, message and image parts | `OfficeV2TranscriptAcceptanceTests.Transcript_UsesThePersistedSession_AndProjectsThinkingToolMessageAndImage` | ✅ |
| Independent acceptance: no-session, offline and protocol-error transcripts keep exact honest states; the desk view renders every section and state without invented content | `OfficeV2TranscriptAcceptanceTests.Transcript_WithoutASession_ReadsNothingAndSaysNoSession` / `Transcript_OfflineAndProtocolFailures_AreDistinctHonestStates` / `DeskView_RendersThinkingToolMessageImageAndHonestyStates` | ✅ |
| Independent acceptance: the MEETING room and legend are decoration, the payload carries no meeting state, and `docs/MEETING.md` makes no invented-meeting claim | `OfficeV2MeetingAcceptanceTests.MeetingRoom_IsLabelledDecoration_AndThePayloadCarriesNoMeetingState` / `MeetingDecision_DocumentHasNoInventedMeetingClaim` | ✅ |
| `/office-preview` keeps the same persisted snapshot, run evidence, empty and read-failure contract | `OfficePreviewPageTests.Page_DeclaresThePreviewRoute` / `Page_RendersThePixelOfficeWithThePersistedSnapshotAndRunEvidence` / `Page_WithoutAProject_ShowsTheEmptyFloorInsteadOfADemo` / `Page_InitialReadFailure_ShowsThePausedErrorScreen` / `Page_LaterReadFailure_KeepsTheLastGoodSnapshotAndSendsPausedToTheCanvas` | ✅ |
| Loop start/pause/resume/stop round-trips through the durable row and wakes the worker | `LoopControlServiceTests.StartPauseResumeStop_RoundTripsThroughTheDurableRowAndSignalsTheWorker` | ✅ |
| An invalid loop action returns a typed error and persists nothing | `LoopControlServiceTests.InvalidAction_ReturnsATypedErrorAndDoesNotPersistOrSignal` | ✅ |
| A loop action after another actor's transition loses cleanly and keeps their state | `LoopControlServiceTests.Action_AfterAnotherActorChangedTheRow_LosesCleanlyAndKeepsTheirState` | ✅ |
| Loop status returns queue depth, active task and live worker state | `LoopControlServiceTests.GetStatus_ReturnsQueueDepthActiveTaskAndLiveWorkerState` | ✅ |
| Loop status for an unknown project returns a typed not-found error | `LoopControlServiceTests.GetStatus_ForAnUnknownProject_ReturnsANotFoundError` | ✅ |
| Loop panel renders Start only for Stopped and shows the persisted stop reason | `LoopPanelRenderingTests.StoppedLoop_RendersStartOnlyAndThePersistedStopReason` | ✅ |
| Loop panel renders the budget, deadline and repeated-failure stop labels and details | `LoopPanelRenderingTests.StoppedLoop_RendersEverySupervisorStopGateReason` | ✅ |
| Loop panel renders Pause/Stop, queue depth, active task and a live worker for Running | `LoopPanelRenderingTests.RunningLoop_RendersPauseAndStopWithQueueActiveTaskAndLiveWorker` | ✅ |
| Loop panel renders the last lease recovery count/time and the latest recovery error | `LoopPanelRenderingTests.RunningLoop_RendersTheLastLeaseRecoveryCountAndTime` / `RunningLoop_RendersAFailedLeaseRecoveryWithoutInventingHealth` | ✅ |
| Loop panel renders Resume/Stop and the pause reason for Paused | `LoopPanelRenderingTests.PausedLoop_RendersResumeAndStopAndThePauseReason` | ✅ |
| Starting from the panel persists and renders the re-read Running state | `LoopPanelRenderingTests.StartAction_PersistsAndRendersTheReReadRunningState` | ✅ |
| An invalid panel action renders the typed message and keeps the current state | `LoopPanelRenderingTests.InvalidAction_RendersTheTypedMessageAndKeepsTheCurrentState` | ✅ |
| A panel action lost to another actor re-reads their state, not an optimistic one | `LoopPanelRenderingTests.ActionLostToAnotherActor_ReReadsTheirStateInsteadOfShowingOptimisticState` | ✅ |
| A missing project renders no loop controls and says why | `LoopPanelRenderingTests.MissingProject_RendersNoLoopControlsAndSaysWhy` | ✅ |
| Below `lg` the Board and Office expose the loop drawer with the same live controls and read-only roster capacity | `ResponsiveLoopSurfaceRenderingTests.HomePage_NarrowViewport_ExposesTheLoopControlsAndRosterCapacity` (board + office) / `RunPageRenderingTests.Home_BoardAndOffice_ExposeTheNarrowLoopDrawerAndKeepTheDesktopPanel` | ✅ |
| The real Home page mounts the drawer beside the CSS-hidden sidebar and its rendered bindings open it | `ResponsiveLoopSurfaceRenderingTests.HomePage_NarrowViewport_ExposesTheLoopControlsAndRosterCapacity` | ✅ |
| The narrow drawer's rendered bindings open it, toggle the review gate and expose no editable limit | `ResponsiveLoopSurfaceRenderingTests.NarrowDrawer_OpensWithTheSameLiveControlsAndReadOnlyRosterCapacity` / `NarrowDrawer_TogglesTheReviewGateAndClosesBackToTheTrigger` | ✅ |
| Escape closes the narrow dialog and returns to the trigger | `ResponsiveLoopSurfaceRenderingTests.HomePage_NarrowViewport_ExposesTheLoopControlsAndRosterCapacity` | ✅ |
| A review-gate change made on the narrow surface is visible to a fresh desktop panel | `ResponsiveLoopSurfaceRenderingTests.NarrowDrawer_TogglesTheReviewGateAndClosesBackToTheTrigger` | ✅ |
| A key that is not Escape leaves the narrow dialog open | `ResponsiveLoopSurfaceRenderingTests.HomePage_NarrowViewport_ExposesTheLoopControlsAndRosterCapacity` | ✅ |
| The worker OpenCode lane runs two commands at once when its concurrency is above one | `WorkerRuntimeLivenessTests.OpenCodeLane_RunsTwoCommandsConcurrently_WhenCapacityAllows` | ✅ |
| The saved worker config carries the OpenCode lane width, and a per-start option overrides the constructor default | `WorkerCoreTests.WorkerConfigStore_RoundTripsTheConfigAndFallsBackOnMalformedJson` / `WorkerRuntimeOptions_FromConfig_CarriesAndClampsTheOpenCodeLaneWidth` / `WorkerRuntimeLivenessTests.StartOptions_ReplaceTheConstructorLaneWidthForTheSavedConfig` | ✅ |
| The narrow drawer starts, pauses and resumes a loop from the rendered buttons | `ResponsiveLoopSurfaceRenderingTests.NarrowDrawer_StartsAStoppedLoopAndExposesPauseAndStopOnceRunning` | ✅ |
| The narrow surface uses prefixed selectors and is `lg:hidden` from 360-1023 px | `UiPolishContractTests.NarrowScreens_ExposeTheLoopDrawerWithoutChangingTheDesktopSidebar` / `NarrowScreens_AreHiddenFromLgUpByTheGeneratedUtility` | ✅ |
| Loop HTTP endpoints return the same state as the persisted row | `LoopApiTests.StartPauseResumeStop_ReturnsTheSameStateAsTheDatabase` | ✅ |
| An invalid loop HTTP transition returns 409 and leaves the row untouched | `LoopApiTests.InvalidTransition_ReturnsConflictAndKeepsThePersistedRow` | ✅ |
| Unknown loop HTTP projects return 404 for reads and actions | `LoopApiTests.UnknownProject_ReturnsNotFoundForReadsAndActions` | ✅ |
| Run executor happy path | `RunExecutorTests.Execute_HappyPath_PersistsEveryCheckpointAndRetainsTheWorktree` | ✅ |
| Run executor verify failure keeps evidence | `RunExecutorTests.Execute_VerifyFailure_KeepsTheWorktreeAndRecordsStderr` | ✅ |
| Run executor timeout interrupts once | `RunExecutorTests.Execute_Timeout_InterruptsOnceAndKeepsPartialEvidence` | ✅ |
| Run executor rejects a wrong session directory | `RunExecutorTests.Execute_WrongSessionDirectory_FailsBeforePromptingAndKeepsTheWorktree` | ✅ |
| Run executor rejects an empty diff before verify | `RunExecutorTests.Execute_EmptyDiff_FailsBeforeVerify` | ✅ |
| Run executor rejects success without a verify command before creating a run | `RunExecutorTests.Execute_WithoutVerifyCommand_FailsBeforeCreatingARun` | ✅ |
| Run executor records the resolved worktree handle on a collision | `RunExecutorTests.Execute_WorktreeCreateFailure_PersistsTheResolvedHandleAndFails` | ✅ |
| Run executor never removes the worktree after a lease loss before the terminal write | `RunExecutorTests.Execute_HeartbeatLossBeforeTerminal_KeepsTheWorktree` | ✅ |
| Run executor success CAS loses to an expired lease | `RunExecutorTests.Execute_SuccessCasLosesToExpiredLease_KeepsTheWorktreeAndNeverSucceeds` | ✅ |
| Run executor retains the worktree after success | `RunExecutorTests.Execute_HappyPath_PersistsEveryCheckpointAndRetainsTheWorktree` | ✅ |
| Run executor does not resurrect a recovery-failed run | `RunExecutorTests.Execute_RecoveryRace_DoesNotResurrectTheRun` | ✅ |
| Run executor does not resurrect a run recovered before `Running` | `RunExecutorTests.Execute_RecoveryBeforeRunning_DoesNotResurrectTheRun` | ✅ |
| Queue recovery never requeues a task whose latest run succeeded | `TaskQueueTests.RecoverExpired_WhenTheLatestRunSucceeded_TransitionsToReviewAndNeverRequeues` | ✅ |
| Run executor interrupts once on caller cancellation | `RunExecutorTests.Execute_CallerCancellation_InterruptsOnceAndKeepsTheWorktree` | ✅ |
| Run executor interrupts once on heartbeat loss during the prompt | `RunExecutorTests.Execute_HeartbeatLeaseLossDuringPrompt_InterruptsOnceAndFails` | ✅ |
| Run executor interrupts once on a wait failure | `RunExecutorTests.Execute_WaitFailure_InterruptsOnceAndFailsAsInfrastructure` | ✅ |
| Run executor records a failed interrupt without hiding the original failure | `RunExecutorTests.Execute_FailedInterrupt_KeepsTheOriginalFailureAndRecordsTheFailure` | ✅ |
| Run executor tolerates a failed event sink | `RunExecutorTests.Execute_WhenTheEventSinkFails_StillPersistsTheTerminalRun` | ✅ |
| Run executor initial lease loss | `RunExecutorTests.Execute_InitialLeaseLoss_FailsWithoutStartingASession` | ✅ |
| Run executor publishes Working + task title while the run is active; the lifecycle completes it to Idle once | `RunExecutorTests.ExecuteAndApply_HappyPath_ShowsTheActiveRunThenReturnsToIdle` | ✅ |
| A retry replaces the older agent Working state and ends Idle | `RunExecutorTests.Execute_RetryOnTheSameAgent_ReplacesTheOlderWorkingStateAndEndsIdle` | ✅ |
| Two same-role tasks that start together run on two distinct idle agents; the board/office snapshot shows each run with its own task | `SupervisorPoolTests.TwoSameRoleIdleAgents_ClaimEachTaskOnceBeforeEitherReturns` / `HomeLiveRenderingTests.Home_TwoSameRoleActiveRuns_RenderBothTasksWithTheirAgents` | ✅ |
| A busy role member is skipped while another agent of the role is idle | `RoleCapacityTests.BusyAgent_IsNotReusedWhileAnIdleSameRoleAgentExists` | ✅ |
| When every role member is busy, a claim waits rather than reusing a busy agent | `RoleCapacityTests.ReadyWorkForARoleWithNoAgent_IsNotClaimableAndNamesTheMissingRole` / `SupervisorLoopTests.ExecuteOnce_WithReadyWorkForAnUnstaffedRole_WaitsAndNamesTheRoleInsteadOfStopping` | ✅ |
| A single-agent role serialises its tasks without clobbering the other active run's Working state | `RoleCapacityTests.SingleAgentRole_SerialisesEveryTask` / `SupervisorPoolTests.SingleAgent_SerialisesTwoReadyTasks` | ✅ |
| Pre-session failures (worktree, session create, wrong directory, initial lease) never publish Working | `RunExecutorTests.Execute_WorktreeCreateFailure_PersistsTheResolvedHandleAndFails` / `Execute_UnexpectedException_MarksFailedUnexpectedAndKeepsTheWorktree` / `Execute_WrongSessionDirectory_FailsBeforePromptingAndKeepsTheWorktree` / `Execute_InitialLeaseLoss_FailsWithoutStartingASession` | ✅ |
| Run executor heartbeat lease loss | `RunExecutorTests.Execute_HeartbeatLeaseLoss_AbortsTheHangingSession` | ✅ |
| Run executor rejects a second active run | `RunExecutorTests.Execute_ActiveRunExists_ReturnsTypedOutcomeWithoutASecondRun` | ✅ |
| Run executor fails an OpenCode idle error | `RunExecutorTests.Execute_FailedIdleOutcome_FailsWithOpenCodeFailed` | ✅ |
| Run executor rejects an over-limit session id | `RunExecutorTests.Execute_OverLimitSessionId_IsRejectedInsteadOfTruncated` | ✅ |
| Run executor maps an unexpected exception to `Unexpected` | `RunExecutorTests.Execute_UnexpectedException_MarksFailedUnexpectedAndKeepsTheWorktree` | ✅ |
| Run executor resolution failures | `RunExecutorTests.Execute_MissingProject_ReturnsTypedOutcomeWithoutARun` / `Execute_MissingAgent_ReturnsTypedOutcomeWithoutARun` / `Execute_BlankPromptField_ReturnsPromptFailedWithoutARun` / `Execute_InvalidModel_ReturnsPromptFailedWithoutARunOrSession` | ✅ |
| Run executor records committed agent work | `RunExecutorTests.Execute_CommittedAgentWork_IsRecordedFromTheBaseToHeadDiff` | ✅ |
| Run executor reuses a kept worktree on retry | `RunExecutorTests.Execute_Retry_ReusesTheKeptWorktreeAndRendersPreviousFeedback` | ✅ |
| Run executor adopts a worktree created before evidence was persisted | `RunExecutorTests.Execute_Retry_AdoptsAWorktreeThatWasCreatedButNotRecorded` | ✅ |
| Run executor recreates a worktree from its kept branch | `RunExecutorTests.Execute_Retry_RecreatesTheWorktreeFromItsKeptBranch` | ✅ |
| Run executor resolves the origin base on retry when the local default is missing | `RunExecutorTests.Execute_Retry_UsesTheOriginBaseWhenTheLocalDefaultBranchIsMissing` | ✅ |
| Model reference parser | `OpenCodeModelRefParserTests.TryParse_*` / `Parse_InvalidReference_ThrowsFormatException` | ✅ |
| Worktree base..HEAD diff and HEAD resolution | `GitWorktreeServiceTests.DiffStatAgainstBase_SeesWorkCommittedByTheAgent` / `DiffStatAgainstBase_WhenTheBranchIsCleanAtBase_ReturnsEmpty` | ✅ |
| Worktree Ensure adopts an existing checkout and recreates a kept branch | `GitWorktreeServiceTests.Ensure_AdoptsAnExistingWorktreeOnTheTaskBranch` / `Ensure_RecreatesTheWorktreeFromAKeptBranch` | ✅ |
| Worktree Ensure adopts an old-root worktree and prunes stale registrations | `GitWorktreeServiceTests.Ensure_AdoptsAWorktreeFromAnOldWorktreeRoot` / `Ensure_PrunesAStaleRegistrationAndRecreatesAtTheNewRoot` | ✅ |
| Worktree Ensure rejects a checkout from another repository | `GitWorktreeServiceTests.Ensure_RejectsAWorktreeFromAnotherRepository` | ✅ |
| Worktree Ensure never adopts the main checkout on the task branch | `GitWorktreeServiceTests.Ensure_NeverAdoptsTheMainCheckoutOnTheTaskBranch` | ✅ |
| Worktree Ensure reports a locked stale registration | `GitWorktreeServiceTests.Ensure_ReportsLockedStaleRegistrationAsActionableFailure` | ✅ |
| Worktree Ensure accepts a linked project path via common-dir comparison | `GitWorktreeServiceTests.Ensure_AcceptsAValidWorktreeWhenTheProjectPathIsItselfLinked` | ✅ |
| Run executor rejects a stale claim after Review without inserting a run | `RunExecutorTests.Execute_StaleClaimAfterReview_CreatesNoRunOrWorktree` | ✅ |
| Worktree resolve uses origin when the local default branch is missing | `GitWorktreeServiceTests.ResolveHandle_UsesOriginDefaultWhenTheLocalDefaultIsMissing` | ✅ |
| Worktree/session path comparison normalizes separators | `WorktreePathComparerTests.AreEquivalent_*` | ✅ |
| Infrastructure registration exposes the project loop store | `DependencyInjectionTests.AddAtriumInfrastructure_RegistersProjectLoopStore` | ✅ |
| Infrastructure registration exposes the run event sink | `DependencyInjectionTests.AddAtriumInfrastructure_RegistersTheRunEventSink` | ✅ |
| Supervisor registration exposes the run executor and lifecycle through their interfaces | `SupervisorDependencyInjectionTests.AddAtriumSupervisor_RegistersOptionsLoopWorkerQueueSourceAndPipelineSeams` | ✅ |
| Reset removes an inserted project | `DatabaseResetTests.ResetAsync_RemovesInsertedProject` | ✅ |
| Reset empties every table in the EF model | `DatabaseResetTests.ResetAsync_EmptiesEveryTableInTheModel` | ✅ |
| Same collection shares one fixture, container and database, sequentially | `SharedCollectionTestsA` / `SharedCollectionTestsB` | ✅ |
| Sibling fixture instances get distinct databases on one container | `SiblingFixtureIsolationTests.SiblingFixtures_GetDistinctDatabasesOnOneContainer` | ✅ |
| Task lifecycle allows valid transitions | `TaskStateMachineTests.CanTransition_AllowsExpectedTransitions` | ✅ |
| Task lifecycle rejects invalid transitions | `TaskStateMachineTests.CanTransition_RejectsInvalidTransitions` | ✅ |
| Invalid task transition throws with context | `TaskStateMachineTests.Transition_ThrowsForInvalidTransition` | ✅ |
| Terminal task states | `TaskStateMachineTests.IsTerminal_MatchesExpectedStates` | ✅ |
| Autonomy schedule math resolves one-off, daily, weekly and interval occurrences in an IANA timezone and rejects invalid windows/caps | `AutonomyScheduleCalculatorTests.*` | ✅ |
| Autonomy daily/weekly occurrences shift a spring-forward gap forward and take the first autumn overlap instant | `AutonomyScheduleCalculatorTests.Resolve_Daily_AcrossTheSpringGap_ShiftsTheMissingLocalTimeForward` / `Resolve_Daily_AcrossTheAutumnOverlap_TakesTheFirstAmbiguousInstant` / `Resolve_Weekly_AcrossTheSpringGap_KeepsTheLocalTimeOfDay` | ✅ |
| Autonomy interval occurrences keep elapsed spacing across a DST jump and a schedule end truncates occurrences | `AutonomyScheduleCalculatorTests.Resolve_Interval_AcrossTheSpringGap_KeepsElapsedSpacing` / `Resolve_StopsAtTheScheduleEndBeforeTheResolutionWindow` | ✅ |
| Autonomy occurrence keys are deterministic, unique per schedule instant and capped | `AutonomyScheduleCalculatorTests.Resolve_IsIdempotent_AndKeysAreStableAndUnique` / `Resolve_UsesAHalfOpenWindowAndCapsTheResult` | ✅ |
| Every allowed and forbidden autonomy session and proposal transition is enforced | `AutonomyStateMachineTests.SessionTransitions_MatchTheFullTable` / `ProposalTransitions_MatchTheFullTable` | ✅ |
| The autonomy-session work scope round-trips and rejects every other scope | `AutonomyWorkScopeTests.*` | ✅ |
| Autonomy migration applies to a fresh database with no pending migrations and keeps the earlier migrations | `AutonomySchemaTests.MigrateAsync_OnAFreshDatabase_AppliesAutonomyWithoutPendingMigrations` | ✅ |
| Autonomy occurrence, proposal and decision unique indexes reject duplicates | `AutonomySchemaTests.OccurrenceIndex_RejectsASecondSessionForTheSameScheduleOccurrence` / `ProposalIndex_RejectsASecondProposalForTheSameSession` / `DecisionIndex_RejectsASecondDecisionForTheSameProposal` | ✅ |
| `TaskItems` store the autonomy session/proposal links and the session work scope | `AutonomySchemaTests.TaskItems_StoreTheAutonomyLinksAndTheSessionWorkScope` | ✅ |
| Autonomy schedules persist the enabled flag exactly and keep names unique per project | `AutonomySchemaTests.Schedule_PersistsTheDisabledFlagExactly` / `ScheduleNames_AreUniquePerProject` | ✅ |
| Deleting an autonomy session clears task links without deleting its tasks | `AutonomySchemaTests.DeletingASession_ClearsTheTaskLinksWithoutDeletingTheTask` | ✅ |
| The autonomy Down migration removes only its tables, columns and indexes | `AutonomySchemaTests.DownMigration_RemovesOnlyTheAutonomyDelta` | ✅ |
| Autonomy report payload columns and the per-session version index exist in PostgreSQL | `AutonomySchemaTests.ReportPayloadColumns_AndTheVersionIndex_ArePresent` / `ReportVersionIndex_RejectsADuplicateVersionForTheSession` | ✅ |
| The report payload migration renumbers pre-existing reports per session before the unique version index is created | `AutonomySchemaTests.ReportPayloadMigration_RenumbersOldReportsBeforeCreatingTheVersionIndex` | ✅ |
| A mixed completed/blocked/evidence-bearing session produces the exact autonomy-report/v1 shape and persists it | `AutonomyReportServiceTests.SeededSession_ProducesTheExactSchemaAndPersistsIt` | ✅ |
| Window-end report generation is idempotent and an explicit regeneration appends a version with a stable content hash | `AutonomyReportServiceTests.WindowEndGeneration_IsIdempotentAndRegenerationCreatesNewVersions` | ✅ |
| The window-end sweep reports an ended session nobody read and a repeated sweep adds no version | `AutonomyReportServiceTests.WindowEndSweep_GeneratesForAnEndedSessionNobodyReadAndIsIdempotent` | ✅ |
| The window-end sweep reports a session whose durable `EndsAt` has passed even before `EndedAt` is written | `AutonomyReportServiceTests.SessionWithOnlyTheDurableWindowEnd_IsReportedAtWindowEnd` | ✅ |
| An on-demand report does not suppress the window-end version, which captures later state changes | `AutonomyReportServiceTests.OnDemandVersion_DoesNotSuppressTheWindowEndVersion` | ✅ |
| A stored payload that does not match its row is rejected instead of returned as an empty report, and regeneration heals it | `AutonomyReportServiceTests.StoredPayloadThatDoesNotMatchItsRow_IsRejectedInsteadOfReturningEmptyData` | ✅ |
| An on-demand report is created before the window end and the read model returns it | `AutonomyReportServiceTests.OnDemandReport_IsCreatedBeforeTheWindowEndAndGetThenReadsIt` | ✅ |
| Missing reviewer, verify and evidence data appears as explicit missing markers | `AutonomyReportServiceTests.MissingEvidenceAndReviewer_UseExplicitMissingMarkers` | ✅ |
| The content hash ignores generated time and changes with report inputs | `AutonomyReportServiceTests.ContentHash_IgnoresGeneratedTimeAndChangesWithInputs` | ✅ |
| The autonomy report HTTP surface returns persisted data with 404, 409 and regenerate status codes | `AutonomyReportApiTests.GetAndRegenerate_ReturnThePersistedReportWithVersions` / `BeforeWindowEnd_GetIsConflictAndRegenerateCreatesTheOnDemandReport` / `InvalidStoredPayload_ReturnsConflictAndRegenerateCreatesAValidVersion` / `UnknownSession_ReturnsNotFoundForReadAndRegenerate` | ✅ |
| The autonomy runner migration adds schedule/session limits, the session stop reason and the proposal ordinal, and replaces the per-session index with a unique `(SessionId, Ordinal)` index | `AutonomySchemaTests.MigrateAsync_OnAFreshDatabase_AppliesAutonomyWithoutPendingMigrations` / `MigratedSchema_HasTheOccurrenceAndProposalUniqueIndexes` / `ProposalIndex_RejectsASecondProposalAtTheSameOrdinalAndAllowsTheNextOrdinal` / `ScheduleAndSession_PersistTheRunnerLimitsAndTypedStop` | ✅ |
| A due occurrence creates exactly one session with the calculator's idempotency key, a late daily tick creates only the current local occurrence, and a restarted runner does not duplicate it | `AutonomySessionRunnerTests.Tick_CreatesOneSessionPerOccurrence_AndARestartDoesNotDuplicate` / `Tick_ForALateDailySchedule_CreatesOnlyTheCurrentLocalOccurrence` | ✅ |
| An autonomy proposal is a normal Ready Orchestrator goal with the session/proposal links and the autonomy work scope | `AutonomySessionRunnerTests.Tick_WithAnEmptyHumanQueue_CreatesANormalOrchestratorGoalWithSessionMetadata` / `AutonomyPromptTests.GoalDescription_AllowsFixingOwnChecks_AndForbidsMergePushMainAndBypassingReview` | ✅ |
| Human `Ready`, `Running` or `Review` work suppresses proposals until it is Done; a mid-session human task delays the next proposal | `AutonomySessionRunnerTests.Tick_WhenHumanWorkIsReadyRunningOrReview_DoesNotProposeUntilItIsDone` | ✅ |
| The human queue ignores autonomy-scoped tasks, so autonomy cannot suppress itself | `AutonomySessionRunnerTests.Tick_IgnoresAutonomyScopedTasks_WhenCheckingTheHumanQueue` | ✅ |
| A session never exceeds `MaxProposals` and never duplicates a proposal on a restart | `AutonomySessionRunnerTests.Tick_CreatesAtMostMaxProposals_AndNeverDuplicatesThemOnARestart` | ✅ |
| End time, human Stop, budget exhaustion, repeated failures, supervisor pause/stop and Autonomous review mode all stop the session before any further proposal; queued autonomy work is cancelled while an in-flight run is left to finish | `AutonomySessionRunnerTests.Tick_AfterTheEndTime_CompletesTheSessionAndCreatesNoProposal` / `Tick_AfterTheEndTime_NeverCreatesTheNextProposal` / `StopAsync_PersistsTheHumanStop_AndNoProposalIsCreatedAfterwards` / `StopAsync_LetsAnInFlightRunFinishWithoutCancellingIt` / `Tick_WhenTheSessionBudgetIsExhausted_StopsAndCreatesNoProposal` / `Tick_AfterRepeatedFailures_StopsAndCreatesNoProposal` / `Tick_WhenTheSupervisorIsPausedOrStopped_StopsAndCreatesNoProposal` / `Tick_InAutonomousReviewMode_RefusesWithATypedPersistedMessageAndNeverChangesTheMode` | ✅ |
| A manual start refuses Autonomous review mode with `autonomy_requires_human_review` and persists the typed refusal without changing the project mode | `AutonomySessionRunnerTests.StartAsync_InAutonomousReviewMode_ReturnsTheTypedRefusalAndPersistsIt` / `AutonomyApiTests.AutonomousReviewMode_ReturnsConflictAndPersistsTheRefusalWithoutChangingTheMode` | ✅ |
| A manual start on a paused or stopped supervisor returns `supervisor_paused` / `supervisor_stopped`, persists a skipped session with the typed stop and creates no proposal or task | `AutonomyApiTests.Start_WhenTheSupervisorIsPausedOrStopped_ReturnsTheTypedConflictAndPersistsTheRefusal` / `AutonomySessionRunnerTests.StartAsync_WhenTheLoopIsStopped_RefusesAndPersistsTheTypedRefusal` | ✅ |
| The one-task autonomy reassignment keeps the session/proposal/scope metadata, and a multi-task autonomy plan is rejected with no child task | `RunLifecycleTests.Apply_AutonomyOneTaskPlan_KeepsTheSessionProposalAndScopeMetadata` / `Apply_AutonomyMultiTaskPlan_RejectsTheProposalAndCreatesNoChildTask` | ✅ |
| The autonomy HTTP API starts, reads and stops a session through the durable rows and returns the typed not-found/conflict errors | `AutonomyApiTests.StartStatusStop_RoundTripsThroughTheApiAndPersistsTheSession` / `UnknownProject_ReturnsNotFoundForReadsAndActions` | ✅ |
| The autonomy guardrails appear only on an autonomy-linked task prompt and permit fixing the run's own tests/verification/CI while forbidding merge, push to main and bypassing review | `AutonomyPromptTests.TaskPrompt_WithAutonomyRules_RendersTheGuardrails_AndANormalPromptDoesNot` | ✅ |
| Supervisor DI registers the autonomy runner and its hosted worker with the documented options | `SupervisorDependencyInjectionTests.AddAtriumSupervisor_RegistersOptionsLoopWorkerQueueSourceAndPipelineSeams` | ✅ |
| A due schedule proposal runs through the real orchestrator delegation, worktree, run, verify and reviewer pipeline; a human approve merges the reviewed commit into `dev`, never `main`, prunes the worktree/branch and records both the review and autonomy decisions | `AutonomyEndToEndTests.ScheduledProposal_RunsTheRealPipeline_ThenApproveMergesDevAndTheReportIsDurable` | ✅ |
| An occurrence starts only inside its window, only in Human review mode; a restarted runner creates no duplicate session or proposal; a future occurrence starts exactly once; an Autonomous-mode session is skipped without changing the project mode | `AutonomyEndToEndTests.Occurrence_StartsOnlyInsideTheWindow_OnlyInHumanMode_AndANewRunnerCreatesNoDuplicate` | ✅ |
| The end tick finalizes the session and the hosted window sweep writes exactly one `window_end` report before any read; a repeated tick and sweep add no version; an explicit on-demand regeneration appends a version with the same content hash | `AutonomySessionRunnerTests.Tick_AtTheEndTime_FinalizesTheSession_AndTheDueSweepWritesOneWindowEndReport` / `AutonomyEndToEndTests.ScheduledProposal_RunsTheRealPipeline_ThenApproveMergesDevAndTheReportIsDurable` / `AutonomyReportServiceTests.WindowEndGeneration_IsIdempotentAndRegenerationCreatesNewVersions` / `AutonomyReportServiceTests.OnDemandReport_IsCreatedBeforeTheWindowEndAndGetThenReadsIt` | ✅ |
| The session banner renders the session, proposal count, goal title, spend and report link the real scheduler wrote, not an in-memory view | `AutonomyBoardRenderingTests.Banner_RendersEveryPersistedStateWithTheWindowTaskAndReportLink` / `Home_LiveRefresh_ShowsASupervisorSessionAndCountsDownTheRemainingTime` | ✅ |
| Every session state is persisted and rendered: Planned (not started), Running, WaitingForDecision, Completed (end time), Failed, Cancelled (human stop) and Skipped (refused or expired), with the typed stop reason and detail | `AutonomySessionRunnerTests.Tick_BeforeTheScheduledStart_DoesNotStartOrPropose` / `Tick_AfterTheEndTime_CompletesTheSessionAndCreatesNoProposal` / `Tick_WhenTheSessionBudgetIsExhausted_StopsAndCreatesNoProposal` / `Tick_AfterRepeatedFailures_StopsAndCreatesNoProposal` / `Tick_WhenTheSupervisorIsPausedOrStopped_StopsAndCreatesNoProposal` / `Tick_InAutonomousReviewMode_RefusesWithATypedPersistedMessageAndNeverChangesTheMode` / `Tick_WithoutAnOrchestrator_StopsWithATypedReason` / `StopAsync_PersistsTheHumanStop_AndNoProposalIsCreatedAfterwards` / `AutonomyBoardRenderingTests.Banner_RendersEveryPersistedStateWithTheWindowTaskAndReportLink` | ✅ |
| Every allowed and forbidden proposal transition in the domain table is enforced and a runner proposal persists as `Submitted`; a rejected multi-task plan transitions it to `Rejected` with `DecidedAt`. A human approve, reject or request changes persists the task transition and its `autonomy.review.decision` approval and hides the review controls, but **no** path transitions `AutonomyProposals.Status`/`DecidedAt`, so the raw report still renders the proposal as `Submitted` after a decision — recorded as reported failure F-1 | `AutonomyStateMachineTests.ProposalTransitions_MatchTheFullTable` / `AutonomySessionReviewServiceTests.Approve_MergesIntoTheProjectDefaultBranchAndRecordsTheHumanDecision` / `Reject_BlocksTheTaskPersistsTheNoteAndKeepsTheBranchAndWorktree` / `RequestChanges_RequeuesTheSameTaskWithTheNoteAndKeepsTheBranch` / `RunLifecycleTests.Apply_AutonomyMultiTaskPlan_RejectsTheProposalAndCreatesNoChildTask` / `AutonomyEndToEndTests.ScheduledProposal_RunsTheRealPipeline_ThenApproveMergesDevAndTheReportIsDurable` | ⚠️ F-1 |
| The Autonomous development button opens a dialog with project, start, end, one-off/every-30/every-60/daily/weekly cadence, IANA timezone, budget cap and max proposals | `AutonomyBoardRenderingTests.OpenButton_ShowsEveryDialogFieldAndThePersistedHumanMode` | ✅ |
| Required fields, end-before-start and out-of-range budget/proposal values render the accessible error summary without persisting a schedule | `AutonomyBoardRenderingTests.Submit_WithMissingAndOutOfRangeFields_RendersTheAccessibleErrorSummary` / `Submit_WithEndBeforeStart_RefusesAsAFieldError` | ✅ |
| Autonomous review mode shows the blocking message, disables the Start control and never changes the project's persisted mode | `AutonomyBoardRenderingTests.AutonomousReviewMode_ShowsTheBlockingMessageAndNeverChangesTheProjectMode` | ✅ |
| One-off, interval, daily and weekly schedules submit through the persisted control path and start their first due session | `AutonomyBoardRenderingTests.OneOffSchedule_SubmitsAndPersistsTheScheduleAndItsFirstSession` / `RecurringSchedules_SubmitAndPersistTheirCadence` | ✅ |
| Typing into the rendered start, end, cadence, timezone, budget, max-proposals and objective controls parses the wall clock and persists exactly the typed values | `AutonomyBoardRenderingTests.Submit_ByTypingIntoTheRenderedFields_PersistsTheTypedSchedule` | ✅ |
| The schedule HTTP endpoint persists a one-off/recurring schedule and refuses an invalid window or range with typed field issues and no rows | `AutonomyApiTests.Schedule_OneOffAndRecurring_PersistAndStartThroughTheApi` / `Schedule_InvalidWindowAndRanges_ReturnTheFieldIssuesWithoutRows` | ✅ |
| The session banner renders active, ending, report-ready, stopped and refused states with the window, time remaining, proposal and budget use, current autonomous task and report link | `AutonomyBoardRenderingTests.Banner_RendersEveryPersistedStateWithTheWindowTaskAndReportLink` | ✅ |
| The session banner formats the window in the persisted IANA schedule timezone and labels that zone, while a session without a schedule honestly falls back to UTC | `AutonomyBoardRenderingTests.Banner_FormatsTheWindowInThePersistedScheduleTimezone` / `Banner_RendersEveryPersistedStateWithTheWindowTaskAndReportLink` | ✅ |
| A direct component `StartAsync` in Autonomous review mode renders the accessible error summary, persists no schedule/session and never changes the project mode | `AutonomyBoardRenderingTests.AutonomousReviewMode_ProgrammaticStart_RendersTheErrorSummaryWithoutChangingTheMode` | ✅ |
| The session banner re-reads the persisted session on every board refresh, counts the remaining time down from the shared clock, and switches to ending/report-ready without a manual reload | `AutonomyBoardRenderingTests.Banner_ReReadsOnEveryRefreshAndCountsDownThePersistedWindow` / `Banner_SwitchesToThePersistedTerminalStateOnRefreshWithoutAManualReload` | ✅ |
| The banner derives remaining time and the ending state from the live `TimeProvider`, not from the timestamp frozen in the last board read | `AutonomyBoardRenderingTests.Banner_UsesTheLiveClockForRemainingTime_NotTheTimestampOfTheLastRead` | ✅ |
| The live board's own periodic refresh drives the banner's re-read even though its project parameter is unchanged: a supervisor-created session appears and the remaining time counts down without a manual reload | `AutonomyBoardRenderingTests.Home_LiveRefresh_ShowsASupervisorSessionAndCountsDownTheRemainingTime` | ✅ |
| The live board's periodic refresh re-reads a session the supervisor completes while the page is open, drops the Stop control and renders report-ready without a manual reload | `AutonomyBoardRenderingTests.Home_LiveRefresh_SwitchesTheBannerToReportReadyWhenTheSessionCompletes` | ✅ |
| A session the supervisor creates after the first render becomes visible on the next board refresh | `AutonomyBoardRenderingTests.Banner_ShowsASessionTheSupervisorCreatesAfterTheInitialRender` | ✅ |
| The autonomy dialog follows an incoming project id, re-reads that project's review mode, and a second start while a session is active is refused with no extra schedule row | `AutonomyBoardRenderingTests.Dialog_FollowsTheIncomingProjectIdAndReReadsThatProjectsMode` / `ActiveSession_BlocksASecondStartAndPersistsNoExtraSchedule` / `StartAfterAnExternalSessionAppears_IsRefusedByTheServerWithoutASecondRow` | ✅ |
| Stop on the banner persists `StoppedByHuman`, leaves an in-flight run and cancels only queued autonomy work, then renders the stopped state | `AutonomyBoardRenderingTests.StopAction_PersistsStoppedByHumanAndRendersTheStoppedState` | ✅ |
| The banner's Report action opens the session review page (the only decision surface), and the raw persisted report links back to it | `AutonomyBoardRenderingTests.ReportLink_OpensTheSessionReviewAndTheFullReportStaysReachable` | ✅ |
| A project without an autonomy session renders no banner, including when the supervisor loop is paused | `AutonomyBoardRenderingTests.NoSession_RendersNoBannerAndInventsNothing_EvenWhenTheLoopIsPaused` | ✅ |
| An active session with a paused supervisor renders the honest paused hint without changing the persisted session | `AutonomyBoardRenderingTests.ActiveSession_WithPausedSupervisor_RendersThePausedHint` | ✅ |
| The Autonomous development button is present on both the Board and Office views without inventing a session | `AutonomyBoardRenderingTests.Home_RendersTheAutonomyButtonWithoutInventingASessionOnBothViews` | ✅ |
| The shared header keeps its blur on an absolute layer, not on the `<header>` element, so the fixed dialog overlay covers the viewport; the action slot holds the autonomy trigger on Board and Office and stays empty on Runs and the run detail | `ShellLayoutRenderingTests.Header_KeepsTheBackdropBlurOffTheHeaderElementSoFixedOverlaysCoverTheViewport` / `ShellLayoutRenderingTests.Header_HasTheSameDomAndGeometryOnBoardOfficeRunsAndRunDetail` | ✅ |
| Run lifecycle allows valid transitions | `RunStateMachineTests.CanTransition_AllowsExpectedTransitions` | ✅ |
| Run lifecycle rejects invalid transitions | `RunStateMachineTests.CanTransition_RejectsInvalidTransitions` | ✅ |
| Invalid run transition throws | `RunStateMachineTests.Transition_ThrowsForInvalidTransition` | ✅ |
| Toy repo fixture creates a temp repo on `dev` | `ToyRepoFixtureTests.CreatesRepositoryOnDevBranchWithInitialCommit` | ✅ |
| Toy repo commits and tracks changes | `ToyRepoFixtureTests.Commit_StagesAndRecordsChange` | ✅ |
| Toy verify command gates on `verified.marker` | `ToyRepoFixtureTests.VerifyCommand_FailsWithoutMarkerAndSucceedsWithMarker` | ✅ |
| Toy verify command line has no shell prefix | `ToyRepoFixtureTests.VerifyCommandLine_IsShellCommandWithoutAShellPrefix` | ✅ |
| Toy verify command line runs through the runner | `ToyRepoFixtureTests.VerifyCommandLine_RunsThroughProcessCommandRunner` | ✅ |
| Toy repo removes its temp directory | `ToyRepoFixtureTests.Dispose_RemovesTemporaryDirectory` | ✅ |
| Command runner returns stdout and exit 0 | `ProcessCommandRunnerTests.RunAsync_ExitZero_CapturesStdoutWithoutThrowing` | ✅ |
| Invalid timeout values throw `ArgumentOutOfRangeException` | `ProcessCommandRunnerTests.RunAsync_InvalidTimeoutValue_ThrowsArgumentOutOfRangeException` | ✅ |
| Non-zero exit is returned with stderr | `ProcessCommandRunnerTests.RunAsync_NonZeroExit_IsReturnedWithCapturedStderr` | ✅ |
| Timeout waits for the live-shell child to start, kills the session/process group or job and sets `TimedOut` | `ProcessCommandRunnerTests.RunAsync_Timeout_KillsLiveShellChildAndSetsTimedOut` | ✅ |
| A post-exit background child is killed after normal completion | `ProcessCommandRunnerTests.RunAsync_PostExitBackgroundChild_DefaultKillsIt` | ✅ |
| `KillBackgroundChildrenOnExit=false` leaves an intentional background child running | `ProcessCommandRunnerTests.RunAsync_PostExitBackgroundChild_OptOutLeavesItRunning` | ✅ |
| Cancellation kills a background child that outlived the shell | `ProcessCommandRunnerTests.RunAsync_Cancellation_KillsBackgroundChildThatOutlivesTheShell` | ✅ |
| Cancellation during the post-exit drain still kills the opted-out background child | `ProcessCommandRunnerTests.RunAsync_CancellationDuringPostExitDrain_KillsBackgroundChild` | ✅ |
| The Unix shell is a session and process-group leader | `ProcessCommandRunnerTests.RunAsync_UnixShell_IsASessionAndProcessGroupLeader` | ✅ Unix |
| A Unix host without `setsid` falls back to the live tree and cannot contain a post-exit child | `ProcessCommandRunnerTests.RunAsync_UnixWithoutSetsid_FallsBackToLiveTreeKill` | ✅ Unix |
| A child holding the output pipes returns partial output within one drain bound | `ProcessCommandRunnerTests.RunAsync_ChildHoldingPipes_ReturnsPartialOutputWithinBoundedDrainTimeout` | ✅ |
| Cancellation during post-exit drain throws without hanging | `ProcessCommandRunnerTests.RunAsync_CancellationDuringPostExitDrain_ThrowsWithoutHanging` | ✅ |
| Output is capped per stream with a truncation marker | `ProcessCommandRunnerTests.RunAsync_LargeStdoutAndStderr_TruncatesEachStreamWithMarker` | ✅ |
| Working directory is honoured | `ProcessCommandRunnerTests.RunAsync_UsesWorkingDirectory` | ✅ |
| Caller environment variables are merged | `ProcessCommandRunnerTests.RunAsync_MergesCallerEnvironmentVariables` | ✅ |
| Arbitrary host environment variables are not inherited | `ProcessCommandRunnerTests.RunAsync_DoesNotInheritArbitraryHostEnvironment` | ✅ |
| `dotnet --version` and NuGet locals work with the default environment | `ProcessCommandRunnerTests.RunAsync_DotnetCommands_WorkWithDefaultEnvironment` | ✅ |
| A minimal `dotnet build` works with the default environment | `ProcessCommandRunnerTests.RunAsync_MinimalDotnetBuild_WorksWithDefaultEnvironment` | ✅ |
| UTF-8 output is decoded by default | `ProcessCommandRunnerTests.RunAsync_DefaultEncoding_DecodesUtf8Output` | ✅ |
| `OutputEncoding` decodes a custom code page | `ProcessCommandRunnerTests.RunAsync_OutputEncodingOption_DecodesCustomEncoding` | ✅ |
| Quoted arguments reach the shell intact | `ProcessCommandRunnerTests.RunAsync_QuotedArguments_ReachTheShellIntact` | ✅ |
| Windows spaces and trailing backslash survive verbatim | `ProcessCommandRunnerTests.RunAsync_WindowsCommandWithSpacesAndTrailingBackslash_IsPassedVerbatim` | ✅ Windows |
| Repository path with spaces runs the verify command | `ProcessCommandRunnerTests.RunAsync_RepositoryPathWithSpaces_RunsVerifyCommandLine` | ✅ |
| Missing working directory throws a typed exception | `ProcessCommandRunnerTests.RunAsync_MissingWorkingDirectory_ThrowsTypedException` | ✅ |
| Missing shell throws a typed exception | `ProcessCommandRunnerTests.RunAsync_MissingShell_ThrowsTypedException` | ✅ |
| Non-cmd Windows shell throws a typed exception | `ProcessCommandRunnerTests.RunAsync_NonCmdWindowsShell_ThrowsTypedException` | ✅ Windows |
| Caller cancellation kills the live shell | `ProcessCommandRunnerTests.RunAsync_CallerCancellation_KillsLiveShellAndThrows` | ✅ |
| Runner options use the documented defaults | `ProcessCommandRunnerTests.Options_UseContractDefaults` | ✅ |
| Fake OpenCode server creates a session in the requested directory | `FakeOpenCodeServerTests.CreateSession_ReturnsRequestedDirectoryInDataEnvelope` | ✅ |
| Fake OpenCode server rejects a top-level directory-only create | `FakeOpenCodeServerTests.CreateSession_RejectsTopLevelDirectoryOnly` | ✅ |
| Fake OpenCode create rejects an unknown top-level property | `FakeOpenCodeServerTests.CreateSession_RejectsUnknownProperty` | ✅ |
| Fake OpenCode session endpoints use the published envelopes and record requests | `FakeOpenCodeServerTests.SessionEndpoints_UsePublishedShapesAndRecordRequests` | ✅ |
| Fake OpenCode agent endpoint rejects a model in the agent body | `FakeOpenCodeServerTests.Agent_RejectsModelInAgentBody` | ✅ |
| Fake OpenCode prompt endpoint rejects a non-published body | `FakeOpenCodeServerTests.Prompt_RejectsNonPublishedBody` | ✅ |
| Fake OpenCode prompt rejects an unknown top-level property | `FakeOpenCodeServerTests.Prompt_RejectsUnknownProperty` | ✅ |
| Fake OpenCode model rejects an unknown top-level property | `FakeOpenCodeServerTests.Model_RejectsUnknownProperty` | ✅ |
| Fake OpenCode interrupt reports running vs idle semantics | `FakeOpenCodeServerTests.Interrupt_ReturnsTrueWhileRunningAndFalseWhenIdle` | ✅ |
| Worktree creation uses the task branch, root and base commit | `GitWorktreeServiceTests.Create_UsesTaskBranchAndDefaultWorktreeRoot` | ✅ |
| The default worktree root is self-ignoring and keeps the main checkout clean | `GitWorktreeServiceTests.Create_DefaultRoot_IsSelfIgnoringAndKeepsTheMainCheckoutClean` | ✅ |
| An existing `.atrium/.gitignore` is preserved, not overwritten | `GitWorktreeServiceTests.Create_DefaultRoot_DoesNotOverwriteAnExistingIgnoreFile` | ✅ |
| An existing worktree path fails typed and keeps git stderr | `GitWorktreeServiceTests.Create_WhenTheWorktreeAlreadyExists_FailsTypedWithGitStderr` | ✅ |
| An existing branch fails typed and keeps git stderr | `GitWorktreeServiceTests.Create_WhenTheBranchAlreadyExists_FailsTypedWithGitStderr` | ✅ |
| A pre-existing empty directory is rejected instead of reused | `GitWorktreeServiceTests.Create_WhenThePathIsAnEmptyDirectory_RejectsInsteadOfReusingIt` | ✅ |
| A file at the worktree path is rejected typed and left intact | `GitWorktreeServiceTests.Create_WhenAFileOccupiesTheWorktreePath_FailsTyped` | ✅ |
| Dirty detection follows `git status --porcelain` | `GitWorktreeServiceTests.IsDirty_TracksWorkingTreeChanges` | ✅ |
| Commit all returns the sha, leaves a clean tree and reports nothing to commit | `GitWorktreeServiceTests.CommitAll_StagesEverythingReturnsShaAndLeavesCleanStatus` | ✅ |
| Commit all accepts a 64-character SHA-256 object id | `GitWorktreeServiceTests.CommitAll_WithASha256Repository_Returns64CharacterSha` | ✅ |
| Diff stat stages and includes untracked files | `GitWorktreeServiceTests.DiffStat_StagesUntrackedFilesAndReportsThem` | ✅ |
| Diff stat includes already staged files | `GitWorktreeServiceTests.DiffStat_IncludesStagedChanges` | ✅ |
| Diff stat is intentionally empty after a commit | `GitWorktreeServiceTests.DiffStat_IsEmptyAfterCommit` | ✅ |
| A retry reuses the kept worktree and branch instead of creating a duplicate | `GitWorktreeServiceTests.Retry_ReusesTheKeptWorktreeAndBranch` | ✅ |
| Removing a worktree deletes it and keeps the branch tip | `GitWorktreeServiceTests.Remove_DeletesTheWorktreeAndKeepsTheBranchTip` | ✅ |
| Dirty removal is refused without force and succeeds with it | `GitWorktreeServiceTests.Remove_RefusesADirtyWorktreeWithoutForceAndRemovesItWithForce` | ✅ |
| A locked worktree reports CommandFailed with git's lock error, not DirtyWorktree | `GitWorktreeServiceTests.Remove_LockedWorktreeReportsCommandFailedWithGitStderr` | ✅ |
| An invalid repository path fails typed | `GitWorktreeServiceTests.Create_WithAnInvalidRepositoryPath_FailsTyped` | ✅ |
| Git stderr stays English under a non-English ambient locale | `GitWorktreeServiceTests.Create_WithAnInvalidRepositoryPath_UsesEnglishStderrUnderADifferentLocale` | ✅ |
| An invalid worktree root path fails typed | `GitWorktreeServiceTests.Create_WithAnInvalidWorktreeRootPath_FailsTyped` | ✅ |
| A worktree root inside `.git` fails typed | `GitWorktreeServiceTests.Create_WithAWorktreeRootInsideDotGit_FailsTyped` | ✅ |
| A relative worktree root resolves under the repository | `GitWorktreeServiceTests.Create_WithARelativeWorktreeRoot_ResolvesUnderTheRepository` | ✅ |
| A worktree root with spaces works and removes cross-platform | `GitWorktreeServiceTests.Create_WithSpacesInTheWorktreeRoot_WorksAndRemoves` | ✅ |
| The base ref prefers `origin/<DefaultBranch>` when it exists | `GitWorktreeServiceTests.Create_PrefersTheOriginDefaultBranchWhenItExists` | ✅ |
| A missing base ref fails typed | `GitWorktreeServiceTests.Create_WithAMissingBaseRef_FailsTyped` | ✅ |
| Operations on a missing worktree handle fail typed | `GitWorktreeServiceTests.Operations_WithAHandleForAMissingWorktree_FailTyped` | ✅ |
| Infrastructure registration exposes the worktree service | `DependencyInjectionTests.AddAtriumInfrastructure_RegistersWorktreeService` | ✅ |
| Fake OpenCode rejects `order` combined with `cursor` | `FakeOpenCodeServerTests.Messages_RejectOrderCombinedWithCursor` | ✅ |
| Fake OpenCode health uses `/api/info`; `/global/health` is not published | `FakeOpenCodeServerTests.Health_UsesApiInfoAndGlobalHealthIsNotPublished` | ✅ |
| Fake OpenCode active sessions use only running entries | `FakeOpenCodeServerTests.ActiveSessions_UsePublishedMapShape` | ✅ |
| Fake OpenCode server supports a base path prefix | `FakeOpenCodeServerTests.Server_SupportsABasePathPrefix` | ✅ |
| Fake OpenCode server stops on dispose | `FakeOpenCodeServerTests.DisposeAsync_StopsServer` | ✅ |
| Run API create sends `location.directory` and reads the data envelope | `OpenCodeRunApiTests.CreateSession_SendsLocationDirectoryAndReadsDataEnvelope` | ✅ |
| Run API exposes a wrong session directory to the caller | `OpenCodeRunApiTests.CreateSession_WrongDirectory_IsVisibleInTheCreatedSession` | ✅ |
| Run API selects agent and model through separate published endpoints | `OpenCodeRunApiTests.SetAgentAndModel_SendSeparatePublishedBodiesBeforePrompt` | ✅ |
| Run API skips the model endpoint when no model is given | `OpenCodeRunApiTests.SetAgent_WithoutModel_DoesNotCallModelEndpoint` | ✅ |
| Run API prompt sends `text` and accepts the published queued response | `OpenCodeRunApiTests.Prompt_SendsTextAndAcceptsPublishedQueuedResponse` | ✅ |
| Run API prompt tolerates 202/204 queued status codes | `OpenCodeRunApiTests.Prompt_ToleratesQueuedStatusCodes` | ✅ |
| Run API maps prompt 502 SkillLoadError to a protocol error with the body | `OpenCodeRunApiTests.Prompt_502SkillLoadError_ThrowsProtocolWithBody` | ✅ |
| Run API maps a proxy 502 without the tag to unavailable | `OpenCodeRunApiTests.Prompt_502WithoutSkillLoadErrorTag_ThrowsUnavailable` | ✅ |
| Run API maps prompt 500 to unavailable | `OpenCodeRunApiTests.Prompt_500_ThrowsUnavailable` | ✅ |
| Run API wait returns on 204 without interrupting | `OpenCodeRunApiTests.Wait_ReturnsAfterNoContentWithoutInterrupting` | ✅ |
| Run API wait maps 404 to the published SessionNotFound body | `OpenCodeRunApiTests.Wait_SessionNotFound_ThrowsProtocolWithPublishedBody` | ✅ |
| Run API wait maps 503 to unavailable | `OpenCodeRunApiTests.Wait_503_ThrowsUnavailable` | ✅ |
| Run API wait timeout is typed and leaves interrupt ownership to the executor | `OpenCodeRunApiTests.Wait_Timeout_DoesNotInterrupt` | ✅ |
| Run API timeout while reading a 503 body does not interrupt | `OpenCodeRunApiTests.Wait_TimeoutWhileReadingA503Body_LeavesInterruptToTheSupervisor` | ✅ |
| Run API wait does not interrupt when the deadline was already passed | `OpenCodeRunApiTests.Wait_DeadlineAlreadyPassed_DoesNotInterrupt` | ✅ |
| Run API reads assistant content[] and user text from the message envelope | `OpenCodeRunApiTests.Messages_ReadsPublishedEnvelopeAndFiltersAssistantContent` | ✅ |
| Run API follows `cursor.next` without `order` on later pages | `OpenCodeRunApiTests.Messages_FollowsCursor` | ✅ |
| Run API exposes failed idle outcome and error | `OpenCodeRunApiTests.Messages_ExposeFailedIdleOutcomeAndError` | ✅ |
| Run API summary is null when the assistant produced no text | `OpenCodeRunApiTests.Messages_SummaryIsNull_WhenAssistantHasNoText` | ✅ |
| Run API combines aggregate stats with session cost/tokens | `OpenCodeRunApiTests.Stats_MapsAggregateAndSessionInfo` | ✅ |
| Run API keeps aggregate totals distinct from the requested session | `OpenCodeRunApiTests.Stats_DistinguishesAggregateTotalsFromTheRequestedSession` | ✅ |
| Run API maps the published diff envelope and status | `OpenCodeRunApiTests.Diff_MapsPublishedEnvelopeAndStatus` | ✅ |
| Run API maps an unknown session body to a protocol error | `OpenCodeRunApiTests.UnknownSession_ThrowsProtocolWithRawBody` | ✅ |
| Run API maps connection failure to unavailable | `OpenCodeRunApiTests.ConnectionFailure_ThrowsUnavailable` | ✅ |
| Run API maps malformed JSON to a protocol error | `OpenCodeRunApiTests.MalformedJson_ThrowsProtocol` | ✅ |
| Run API preserves a BaseAddress path prefix | `OpenCodeRunApiTests.BaseAddressPath_IsPreserved` | ✅ |
| Run API DI uses a dedicated infinite-timeout client | `OpenCodeRunApiTests.AddAtriumInfrastructure_RegistersRunApiWithInfiniteTimeout` | ✅ |
| Observer health uses `/api/info` as the primary surface | `OpenCodeClientTests.Health_UsesApiInfoAsThePrimarySurface` | ✅ |
| Observer health falls back to legacy `/global/health` when Info is unavailable | `OpenCodeClientTests.Health_FallsBackToLegacyGlobalHealth_WhenInfoIsUnavailable` | ✅ |
| Observer health and active sessions preserve a BaseAddress path | `OpenCodeClientTests.HealthAndActiveSessions_PreserveABaseAddressPath` | ✅ |
| Observer health returns offline when Info cannot be reached | `OpenCodeClientTests.Health_ReturnsOffline_WhenInfoCannotBeReached` | ✅ |
| Observer active sessions parse the published running map | `OpenCodeClientTests.ActiveSessions_ParsesThePublishedRunningMap` | ✅ |
| Observer active sessions return empty when the server is offline | `OpenCodeClientTests.ActiveSessions_ReturnsEmpty_WhenTheServerIsOffline` | ✅ |
| Task prompt renderer emits the exact first-attempt prompt | `TaskPromptRendererTests.Render_AttemptOne_MatchesExactExpectedPrompt` | ✅ |
| Retry prompt includes failure reason and verify output | `TaskPromptRendererTests.Render_AttemptTwo_MatchesExactExpectedPrompt` | ✅ |
| Prompt states when no verify command is configured | `TaskPromptRendererTests.Render_WithoutVerifyCommand_StatesThatNoneIsConfigured` | ✅ |
| Feedback tail is capped at 4 KB with a truncation marker | `TaskPromptRendererTests.Render_AttemptTwo_TruncatesFeedbackToLast4KbWithMarker` | ✅ |
| Feedback one byte over the limit keeps exactly 4 KB | `TaskPromptRendererTests.Render_FeedbackOneByteOverLimit_KeepsTheLast4096Bytes` | ✅ |
| Truncation counts raw feedback bytes including trailing whitespace | `TaskPromptRendererTests.Render_TruncationCountsRawFeedbackBytesIncludingTrailingWhitespace` | ✅ |
| Whitespace-only feedback is treated as none | `TaskPromptRendererTests.Render_AttemptTwoWithWhitespaceOnlyFeedback_SaysNoOutputWasRecorded` | ✅ |
| Feedback truncation does not split multibyte characters | `TaskPromptRendererTests.Render_Truncation_DoesNotSplitMultibyteCharacters` | ✅ |
| A fence longer than any backtick run wraps feedback | `TaskPromptRendererTests.Render_FeedbackContainingBackticks_UsesALongerFence` | ✅ |
| Hard constraints are present in every prompt | `TaskPromptRendererTests.Render_AlwaysIncludesHardConstraints` | ✅ |
| Required project fields are rejected when missing | `TaskPromptRendererTests.Render_MissingRequiredProjectField_Throws` | ✅ |
| Identical input renders byte-identical prompts | `TaskPromptRendererTests.Render_SameInputTwice_IsByteIdentical` | ✅ |
| Prompt is LF-only and independent of the current culture | `TaskPromptRendererTests.Render_IsLfOnlyAndIndependentOfCurrentCulture` | ✅ |
| Dashboard renders seeded board | — | ⏳ M1 |
| SSE client emits an event with the default type | `OpenCodeEventStreamClientTests.ReadAsync_EmitsEventWithMessageTypeWhenEventFieldIsAbsent` | ✅ |
| SSE multi-line data and CRLF line endings | `OpenCodeEventStreamClientTests.ReadAsync_JoinsMultiLineDataAndHandlesCrlf` | ✅ |
| SSE comments and keep-alives are ignored | `OpenCodeEventStreamClientTests.ReadAsync_IgnoresCommentsAndKeepAlives` | ✅ |
| Unknown SSE event types are preserved | `OpenCodeEventStreamClientTests.ReadAsync_PreservesUnknownEventType` | ✅ |
| SSE event field without data emits nothing | `OpenCodeEventStreamClientTests.ReadAsync_DoesNotEmitEventFieldWithoutData` | ✅ |
| SSE reconnects after a clean disconnect | `OpenCodeEventStreamClientTests.ReadAsync_ReconnectsAfterServerClosesStream` | ✅ |
| SSE reconnects after a 5xx response | `OpenCodeEventStreamClientTests.ReadAsync_ReconnectsAfterServerError` | ✅ |
| SSE disposal after a voluntary stop does not throw | `OpenCodeEventStreamClientTests.ReadAsync_DoesNotThrowWhenDisposedAfterVoluntaryStop` | ✅ |
| Flapping endpoint does not busy-loop | `OpenCodeEventStreamClientTests.ReadAsync_DoesNotBusyLoopWhenServerClosesImmediately` | ✅ |
| Flapping endpoint grows the backoff | `OpenCodeEventStreamClientTests.ReadAsync_GrowsBackoffWhileEndpointFlaps` | ✅ |
| Backoff resets after a productive connection | `OpenCodeEventStreamClientTests.ReadAsync_ResetsBackoffAfterProductiveConnection` | ✅ |
| SSE cancellation stops promptly without reconnecting | `OpenCodeEventStreamClientTests.ReadAsync_StopsPromptlyWhenCancelledWithoutReconnecting` | ✅ |
| SSE 401/403/404 fails fast without retrying | `OpenCodeEventStreamClientTests.ReadAsync_ThrowsForNonRetryableStatusWithoutRetrying` | ✅ |
| SSE respects the `BaseUrl` path prefix | `OpenCodeEventStreamClientTests.ReadAsync_UsesBaseUrlPathPrefix` | ✅ |
| Default `EventPath` resolves against the base address | `OpenCodeEventStreamClientTests.ReadAsync_ResolvesDefaultEventPathAgainstBaseAddress` | ✅ |
| SSE option defaults | `OpenCodeEventStreamClientTests.OpenCodeOptions_HaveStreamingDefaults` | ✅ |
| Event stream DI uses an infinite request timeout | `OpenCodeEventStreamClientTests.AddAtriumInfrastructure_RegistersEventStreamWithInfiniteTimeout` | ✅ |
| The SSE adapter reports connection transitions in-band, so "stream live" is true from subscription open (including reconnect) and false for the whole reconnect gap | `OpenCodeEventStreamClientTests.ReadSignalsAsync_ReportsConnectedAndDisconnectedAroundEachSubscription` / `OpenCodeLiveProjectionTests.Projection_ConnectedIdleSseStream_ReportsLiveBeforeAnyEvent` | ✅ |
| Live event normalizer maps session lifecycle, status/error, message text, reasoning, tool start/complete/error, permissions, idle and usage (including standalone usage envelopes), and ignores unknown/malformed payloads without throwing | `OpenCodeLiveEventNormalizerTests.SessionCreated_MapsSessionIdTitleAndDirectory` / `SessionUpdated_MapsTheNestedStatusObject` / `SessionDeleted_MapsTheDeletedSession` / `SessionStatus_MapsTheReportedStatus` / `SessionError_MapsToIdleForTheSession` / `SessionIdle_MapsToIdle` / `MessageTextPart_MapsTheTextAndIds` / `ReasoningPart_MapsToTheReasoningFlag` / `ToolPart_MapsStartCompleteAndError` / `PermissionRequest_MapsTheWaitingTool` / `PermissionReplied_MapsToResolved` / `MessageUsage_MapsCostAndTokens` / `StandaloneUsageEnvelopes_MapCostAndTokens` / `PartDelta_MapsTextAndReasoningDeltas` / `UnknownAndMalformedPayloads_AreIgnoredWithoutThrowing` | ✅ |
| The live state keys by session id, carries title/directory/status/tool/reasoning/waiting/usage, is bounded, idempotent on replay, resets on idle and removes a vanished session on reconcile | `OpenCodeLiveStateTests.Apply_SessionAndTool_BuildsTheLiveSessionWithTitleDirectoryToolAndStatus` / `Apply_SessionUpdatedAndStatus_UpdateTheTitleAndStatus` / `Apply_MessageText_ClearsReasoningAndKeepsTheSessionActive` / `Apply_ToolError_MarksTheCurrentToolAndTimelineAsFailed` / `Apply_SessionDeleted_RemovesTheSession` / `Apply_Reasoning_SetsTheIndicatorAndNeverStoresRawThoughtText` / `Apply_ReplayedToolEvent_DoesNotDuplicateTheTimeline` / `Apply_ReplayedUsage_IsLastValueAndDoesNotDoubleCount` / `Apply_Idle_ResetsToolReasoningAndWaiting` / `Reconcile_RemovesAVanishedSessionAndKeepsTheSurvivingDetail` / `Reconcile_AnIdleStatusHealsAToolAndReasoningMissedDuringADrop` / `Reconcile_AddsNewSessionsAndNeverDuplicatesAKnownOne` / `Apply_OverTheSessionBound_EvictsTheOldestSession` | ✅ |
| The hosted projection consumes the real SSE client: an active session and tool appear, a dropped connection is reported offline and resynced so the vanished session is removed without duplicates, replayed usage is last-value only, and malformed payloads never stop the loop | `OpenCodeLiveProjectionTests.Projection_RealSseConnection_StreamsTheSessionAndToolIntoLiveState` / `Projection_ConnectedIdleSseStream_ReportsLiveBeforeAnyEvent` / `Projection_RealSseDrop_ReportsOfflineResyncsAndDropsTheVanishedSession` / `Projection_ReplayedUsageOverSse_DoesNotDoubleCount` / `Projection_AnActiveSessionAndItsCurrentToolAppearInLiveState` / `Projection_MalformedEventIsLoggedAndDoesNotStopTheLoop` | ✅ |
| Independent end-to-end contract: the real SSE client and the real active-session HTTP client drive one projection through the whole event vocabulary (title, text, reasoning, tool running/completed/error, permission, idle), a mid-session drop resyncs missed sessions from `GetActiveSessionsAsync`, removes vanished ones and never duplicates, malformed/unknown events never clear valid state, and a flapping endpoint stays bounded | `OpenCodeLiveContractTests.Projection_RealSseVocabulary_DrivesTitleTextReasoningToolsPermissionAndIdle` / `Projection_Reconnect_ResyncsMissedSessionRemovesVanishedOneAndNeverDuplicates` / `Projection_MalformedAndUnknownEvents_AreIgnoredWithoutClearingValidState` / `Projection_FlappingEventEndpoint_DoesNotBusyLoop` | ✅ |
| Home renders the live OpenCode session title, current tool and status, reasoning indicator, tool timeline and an honest offline state | `HomeLiveRenderingTests.Home_OpenCodeCard_RendersLiveSessionTitleToolStatusReasoningAndTimeline` / `Home_OpenCodeCard_OfflineStateIsHonestAndInventsNoSession` / `Home_OpenCodeCard_AfterAStreamFailure_SaysStreamOfflineAndNeverLive` | ✅ |
| The shared left panel renders the same live OpenCode sessions, tool status, reasoning/waiting badges and the offline state | `HomeLiveRenderingTests.Home_OpenCodeCard_OfflineStateIsHonestAndInventsNoSession` / `Home_OpenCodeCard_AfterAStreamFailure_SaysStreamOfflineAndNeverLive` / `ProjectPanelOpenCodeRenderingTests.StreamFailure_MarksTheSessionOfflineAndNeverClaimsLive` | ✅ |
| The worker live probe reads health, active sessions, session identity, the newest tool/reasoning parts and pending permissions, and reports a failed active query as offline instead of an empty live server | `OpenCodeLiveProbeTests.ReadAsync_MapsTheActiveSessionItsTitleDirectoryToolTimelineAndWaitingState` / `ReadAsync_PendingPermissionMarksTheSessionAsWaitingAndNamesTheAction` / `ReadAsync_WhenTheActiveQueryFails_ReportsAnOfflineProbeInsteadOfAnEmptyButLiveServer` | ✅ |
| Worker live reads run in their own lane, so a hung `opencode.wait` cannot starve the board until the session becomes idle | `WorkerRuntimeLivenessTests.WorkerRuntime_KeepsLanesIndependentWhenACommandHangs` | ✅ |
| The worker executes `opencode.live` against its own OpenCode and returns the board's live shape; an offline worker OpenCode becomes an honest offline probe | `WorkerOpenCodeLiveExecutorTests.LiveCommand_ReadsTheWorkerOpenCodeSessionAndReturnsTheLiveShape` / `LiveCommand_WhenTheWorkerOpenCodeIsDown_ReturnsAnHonestOfflineProbe` | ✅ |
| The board reads live OpenCode state from the worker that owns the active run; the app container's reachable server never masks a worker and a missing worker session is an honest empty state | `DashboardServiceTests.GetSnapshot_WithAnActiveWorkerRun_UsesTheWorkerLiveSessionsAndNeverTheAppOpenCode` / `GetSnapshot_WithAnActiveWorkerRunAndNoWorkerSession_IsAnHonestEmptyState` / `GetSnapshot_WhenTheWorkerIsUnreachable_DoesNotFallBackToTheAppOpenCodeServer` / `GetSnapshot_WithAnActiveLocalRun_KeepsTheAppOpenCodeAsTheSource` | ✅ |
| With more than one active worker, the stale flag and the last-seen time describe the same read: the card shows the stale worker's own fetch time, never another worker's fresher read | `DashboardServiceTests.GetSnapshot_WithTwoActiveWorkers_ShowsTheStaleWorkersOwnLastSeenTime` | ✅ |
| The worker live read sends the `opencode.live` bridge command, caches the answer, shares one command across concurrent renders, serves a stale answer while refreshing in the background, marks a stale result with its last-seen time, bounds the first read and reports an unreachable worker without inventing sessions | `WorkerOpenCodeLiveServiceTests.GetAsync_QueriesTheWorkerLiveCommandAndCachesTheResult` / `GetAsync_WhenTheCacheIsStale_ServesItImmediatelyAndRefreshesInTheBackground` / `GetAsync_WhenTheFirstReadOutlastsTheRenderBound_ReturnsHonestlyAndKeepsReading` / `GetAsync_ConcurrentFirstReadsShareOneBridgeCommand` / `GetAsync_WhenTheWorkerDoesNotAnswer_ReportsItUnreachableAndDoesNotInventSessions` | ✅ |
| The stale worker read is projected with its fetch time and marked stale, and the board/office card renders `last seen … · refreshing` instead of a fresh live claim | `DashboardServiceTests.GetSnapshot_WhenTheWorkerReadIsStale_MarksTheCardAndKeepsTheLastSeenTime` / `HomeLiveRenderingTests.Home_OpenCodeCard_WhenTheWorkerReadIsStale_ShowsLastSeenInsteadOfReadingAsFreshlyLive` / `ProjectPanelOpenCodeRenderingTests.StaleWorkerRead_ShowsLastSeenWhileTheRefreshRuns` | ✅ |
| Completed and failed `opencode.live` receipts older than five minutes are pruned on the next live enqueue for that worker; recent live receipts and other command kinds are kept | `WorkerCommandServiceTests.EnqueueLiveCommand_PrunesOnlyOldCompletedLiveReceipts` | ✅ |
| The shared board/office card shows the worker identity and the connected/empty/offline worker state instead of STREAM OFFLINE while a worker run is active | `HomeLiveRenderingTests.Home_OpenCodeCard_WithAWorkerSession_ShowsTheWorkerAndAConnectedStream` / `Home_OpenCodeCard_WhenTheWorkerIsUnreachable_ReflectsTheWorkerNotTheApp` / `ProjectPanelOpenCodeRenderingTests.WorkerActiveSession_RendersTheWorkerSessionToolAndConnectedStream` / `WorkerConnectedWithoutASession_RendersTheHonestEmptyState` / `WorkerUnreachable_ReflectsTheWorkerNotTheAppOpenCode` | ✅ |
| Supervisor runs the project verify command in the worktree | `RunExecutorTests.Execute_HappyPath_PersistsEveryCheckpointAndRetainsTheWorktree` / `Execute_VerifyFailure_KeepsTheWorktreeAndRecordsStderr` | ✅ |
| Post-exit child containment (background child outlives the shell) | `ProcessCommandRunnerTests.RunAsync_PostExitBackgroundChild_DefaultKillsIt` / `RunAsync_Cancellation_KillsBackgroundChildThatOutlivesTheShell` / `RunAsync_UnixShell_IsASessionAndProcessGroupLeader` | ✅ |
| Human reject of reviewer-approved work returns to Ready with feedback | `ReviewDecisionServiceTests.Reject_ReturnsToReadyWithFeedbackKeepsTheWorktreeAndTheNextPromptCarriesIt` | ✅ |
| Reviewer reject auto-retries without a human decision | `ReviewDecisionServiceTests.ReviewerReject_IsAutoRetriedWithoutHumanFeedbackAndKeepsReviewerEvidence` / `ReviewGateTests.ExecuteOnce_WithPolicy_ReviewerReject_AutoRetriesTheTask` | ✅ |
| Reviewer error auto-retries with the typed error in the next prompt | `ReviewDecisionServiceTests.ReviewerError_IsAutoRetriedWithTheTypedErrorInTheNextPrompt` / `ReviewGateTests.ExecuteOnce_WithPolicy_ReviewerError_AutoRetriesTheTask` | ✅ |
| Reviewer-approved work is the only human-decidable state | `ReviewDecisionServiceTests.HumanDecision_CannotApproveOrRejectAReviewerRejectedRun` / `ReviewPanelRenderingTests.ReviewerReject_HidesTheHumanControlsAndExplainsTheAutomaticRetry` | ✅ |
| Autonomous mode merges and prunes a reviewer-approved run | `ReviewGateTests.ExecuteOnce_WithAutonomousMode_ReviewerApproves_AutoMergesAndPrunes` / `ReviewDecisionServiceTests.AutonomousApprove_WithAMergeConflict_IntegratesAndLandsInTheDefaultBranch` | ✅ |
| A conflicting reviewed run is integrated automatically | `ReviewDecisionServiceTests.AutonomousApprove_WithAMergeConflict_IntegratesAndLandsInTheDefaultBranch` / `Approve_WithAnUnresolvableConflict_IsTypedAndLeavesTheTaskInReviewAndTheCheckoutClean` | ✅ |
| An unresolved conflict blocks only after the integration budget | `ReviewDecisionServiceTests.AutonomousApprove_WithAnUnresolvableConflict_BlocksOnlyAfterTheIntegrationBudget` | ✅ |
| Review mode is a persisted project setting with an API and panel toggle | `LoopApiTests.ReviewMode_SwitchesBetweenHumanAndAutonomousAndRejectsUnknownModes` / `LoopPanelRenderingTests.ReviewMode_DefaultsToHumanAndTogglesFullAutonomyThroughThePanel` | ✅ |
| Screenshot evidence is ignored, captured, listed and streamed | `ReviewEvidenceStoreTests.PrepareAsync_CreatesASelfIgnoringEvidenceFolderForALocalRun` / `CaptureAsync_CopiesImagesAndNormalizesTheManifestCaptions` / `OpenAsync_RejectsPathTraversalAndUnknownFiles` / `ReviewApiTests.Evidence_ListsAndStreamsTheCapturedScreenshot` / `ReviewPanelRenderingTests.Screenshots_RenderAGalleryWithTitlesCaptionsAndTheEvidenceUrl` | ✅ |
| Worker evidence is prepared and uploaded on the worker, never on the app host | `ReviewEvidenceStoreTests.RemoteRun_PreparesAndCapturesOnTheWorkerWithoutTouchingItsHostPath` / `WorkerEvidenceCommandTests.PrepareAndCapture_RunOnTheWorkerAndUploadTheManifest` / `WorkerGitWorktreeServiceTests.Evidence_IsUploadedFromTheWorkerIntoTheServerStore` | ✅ |
| Worker evidence failure keeps the review and records a visible notice | `ReviewEvidenceStoreTests.RemoteFailure_KeepsThePreviousGalleryAndReturnsAClearWarning` / `ReviewGateTests.WorkerEvidenceFailure_DoesNotFailTheReviewAndRecordsAVisibleNotice` / `ReviewPanelRenderingTests.EvidenceNotice_RendersWhenTheWorkerCouldNotProvideScreenshots` | ✅ |
| Reviewer verdict, human merge and prune | `ReviewGateTests.ExecuteOnce_Success_LeavesTheTaskInReviewAndPersistsTheReviewerVerdict` / `ReviewDecisionServiceTests.Approve_MergesIntoTheDefaultBranchTransitionsToDoneAndPrunes` / `ReviewApiTests.Approve_MergesPrunesAndASecondApproveIsIdempotent` | ✅ |
| Autonomy session review page renders the persisted report, feature evidence, verify, findings, risk and recommendation | `AutonomySessionReviewRenderingTests.Page_RendersThePersistedReportFeaturesEvidenceRiskAndEligibleControls` / `AutonomySessionReviewServiceTests.Get_ReturnsThePersistedReportFeaturesEvidenceVerifyRiskAndRecommendation` | ✅ |
| Autonomy approve merges only into the project default branch and records the human decision | `AutonomySessionReviewServiceTests.Approve_MergesIntoTheProjectDefaultBranchAndRecordsTheHumanDecision` / `AutonomySessionReviewRenderingTests.Card_ApproveMergesAndReReadsThePersistedDecisionWithTheControlsHidden` / `AutonomySessionReviewApiTests.ApproveThenReject_ReturnsOkThenATypedConflict` | ✅ |
| Autonomy approve refuses main/master and no path merges main | `AutonomySessionReviewServiceTests.Approve_WhenTheDefaultBranchIsMain_IsAConflictAndNoPathMergesMain` | ✅ |
| Autonomy reject requires a note, blocks the feature and keeps the branch and worktree | `AutonomySessionReviewServiceTests.Reject_BlocksTheTaskPersistsTheNoteAndKeepsTheBranchAndWorktree` / `AutonomySessionReviewRenderingTests.Card_RejectWithANoteBlocksAndRendersThePersistedNote` / `AutonomySessionReviewApiTests.RejectWithoutANote_ReturnsBadRequestAndKeepsTheTaskInReview` | ✅ |
| Autonomy request changes requeues the same task with the note, backoff and kept branch | `AutonomySessionReviewServiceTests.RequestChanges_RequeuesTheSameTaskWithTheNoteAndKeepsTheBranch` / `AutonomySessionReviewRenderingTests.Card_RequestChangesRequeuesWithTheNoteAndRendersTheRequeue` / `AutonomySessionReviewApiTests.RequestChanges_ReturnsReadyWithTheNoteInTheFeedback` | ✅ |
| Autonomy repeat decisions are idempotent and stale/conflicting actions are typed conflicts | `AutonomySessionReviewServiceTests.Approve_MergesIntoTheProjectDefaultBranchAndRecordsTheHumanDecision` / `Reject_BlocksTheTaskPersistsTheNoteAndKeepsTheBranchAndWorktree` / `RequestChanges_RequeuesTheSameTaskWithTheNoteAndKeepsTheBranch` / `Decide_WhenANewerRunExists_IsAConflictAndNeverMergesTheStaleRun` / `Decide_WhenTheReviewerDidNotApprove_IsNotEligible` / `AutonomySessionReviewRenderingTests.Card_StaleDecisionIsATypedConflictAndThePageReReadKeepsThePersistedState` / `AutonomySessionReviewApiTests.ApproveThenReject_ReturnsOkThenATypedConflict` | ✅ |
| The run review surface refuses autonomy features and links to the session page | `AutonomySessionReviewServiceTests.RunReviewSurface_RefusesAnAutonomyFeatureAndPointsToTheSessionPage` / `AutonomySessionReviewRenderingTests.RunReviewPanel_HidesTheControlsAndLinksToTheAutonomySessionPage` | ✅ |
| Project settings read/write, validation and the real settings page | `ProjectSettingsServiceTests.GetAsync_ReturnsTheProjectRolesAndAgents` / `UpdateProjectAsync_PersistsEveryEditableField` / `AddUpdateAndRemoveAgent_PersistsTheProjectRosterAndModelOverride` / `Validation_RejectsDuplicateDeskInvalidModelAndAnUnknownReviewerRole` / `UpdateRoleAsync_ChangesTheFallbackModelAndValidatesThePermissionsJson` / `RemoveAgentAsync_RefusesAnAgentWithRunHistory` / `SettingsPage_RendersThePersistedProjectAndSavesThroughTheRealFormMethod` | ✅ |
| Project lifecycle dialog | Archive, delete and restore confirmations | Exact title/body/kept/removed copy with each `data-count` on the line it describes, including `unmerged-branches` and the "not merged into {defaultBranch}" copy; an unset `WorktreeRoot` resolves to `<RepoPath>/.atrium/worktrees` exactly like the service; delete confirm stays disabled until the trimmed case-sensitive name and a required radio replacement match; name mismatch renders `role="alert"`, `aria-invalid` and the inline error and Enter sends nothing; the replacement picker is a `role="radiogroup"` of archived projects (`data-archived="true"`) with no leave-empty option the service refuses, and no picker when another active project exists; every typed refusal maps to the documented copy instead of the service message, so the non-UI cleanup clause is never rendered: active-run, live-lease, active-session and OpenCode-unreachable blockers carry their `data-reason`, and a race or pre-commit refusal includes `Nothing was deleted. … The project is unchanged.`; a pre-commit blocker hides the confirm in favour of Close and Enter cannot resend past it, and a post-commit `cleanup_failed` renders the warning with no retry and reports completion when closed; archive/restore call the service and raise the completed outcome; the dialog activates the focus trap with the invoking control as the return target | ✅ |
| Project lifecycle cards | `/projects` active and archived cards | Every active card renders the `project-card-active-badge` "Active" status and archived cards render the `project-card-archived-badge` "Archived" status; the card menu opens with ArrowDown/ArrowUp, moves with Arrow keys/Home/End, closes on Escape/Tab and returns focus to the trigger; archive moves the card out of the active list, removes it from the `IProjectSwitcher` directory and renders it under `?filter=archived` with `project-card-archived-badge`, `data-archived-at`, the `View run history` link and a Restore plus Delete menu; an archived card can be deleted without restoring it first; the last active card's archive item is `aria-disabled` with the `project-archive-last-active` reason and opens nothing; delete drives the same dialog, navigates to `/projects` and leaves no card; a refused action re-reads the directory while the dialog stays open, and closing any dialog re-reads again so a stopped loop or external change leaves no stale card; a cleanup failure reloads the list and navigates only after the terminal warning is closed; the last active project requires the radio replacement, restores it and navigates to its board; no archived replacement keeps Confirm disabled and changes no row | ✅ |
| Project lifecycle settings | `/settings/{projectId}` Danger zone | Danger zone exposes archive/delete for an active project and restore-only for an archived one; the last active project's archive button is disabled with `aria-describedby="project-archive-last-active"` and the documented reason; both actions drive the shared dialog rather than calling the service directly; archive renders the read-only banner, `data-state="archived"`, `inert` settings and `project-lifecycle-status`; restore returns the project to active; a refused action or a cancelled dialog re-reads the settings and directory so the page is never stale; delete navigates to the restored replacement or `/projects`; a post-commit cleanup warning navigates away from the vanished project after Close; persisted `ArchivedAt`, the restored replacement and the removed row are asserted after each action | ✅ |
| Worker registry hashes tokens, tracks presence and validates repositories | `WorkerRegistryServiceTests.CreateAsync_ReturnsTheTokenOnceAndStoresOnlyItsHash` / `HeartbeatAsync_UpdatesPresenceAndRepositoriesAndOnlineWindow` / `HeartbeatAsync_RejectsUnknownAndRevokedTokens` / `CreateAsync_RejectsADuplicateName` | ✅ |
| Worker command queue enqueues, claims, completes, times out and rejects an offline worker | `WorkerCommandServiceTests.EnqueueAndNextAndComplete_RoundTripsThroughPostgres` / `EnqueueAndWait_TimesOutAndMarksTheCommandFailed` / `EnqueueAndWait_RejectsAnOfflineWorker` | ✅ |
| OpenCode calls route to the assigned worker and local fallback remains available | `WorkerOpenCodeRouterTests.CreateSessionAndSetAgent_RouteThroughTheWorkerCommandQueue` / `WorkerCoreTests.WorkerOpenCodeExecutor_MapsTheSharedDirectoryAndRunsASession` | ✅ |
| Worker path mappings use the longest prefix for prompts and session directories | `WorkerCoreTests.WorkerPathMapper_UsesTheLongestPrefixAndLeavesUnmappedPathsAlone` / `RunExecutorTests.Execute_WithAnAssignedWorker_StoresTheWorkerAndRendersTheMappedPromptPaths` | ✅ |
| Project and agent worker assignments persist in settings | `ProjectSettingsServiceTests.WorkerAssignments_PersistOnTheProjectAndAgent` | ✅ |
| Worker-owned git creates, commits, merges and deletes on the worker | `WorkerGitWorktreeServiceTests.EnsureCommitMergeAndDelete_RunOnTheWorker` | ✅ |
| A typed worker worktree failure survives the worker boundary | `WorkerCoreTests.WorkerCommandErrors_PreserveTheTypedWorktreeReason` / `WorkerGitWorktreeServiceTests.EnsureCommitMergeAndDelete_RunOnTheWorker` | ✅ |
| A hung worker command is isolated by lane, posted as timed out and leaves the worker Online | `WorkerRuntimeLivenessTests.WorkerRuntime_KeepsLanesIndependentWhenACommandHangs` | ✅ |
| Shutdown abandons an executor that ignores cancellation instead of hanging | `WorkerRuntimeLivenessTests.WorkerRuntime_StopsEvenWhenAnExecutorIgnoresCancellation` | ✅ |
| Server and worker share git, OpenCode, wait and command-run deadlines | `WorkerRuntimeLivenessTests.WorkerCommandTimeouts_MapKindsToTheSharedServerDeadlines` | ✅ |
| Board project switcher loads a persisted project and lists every project | `DashboardProjectSelectionTests.GetSnapshot_WithAProjectId_ReadsThatProjectAndListsAllProjects` / `GetSnapshot_WithAnUnknownProjectId_ReturnsNull` / `HomeLiveRenderingTests.Home_ProjectSwitcher_ListsEveryProjectAndLoadsTheSelectedBoard` | ✅ |
| Worker HTTP surface creates, heartbeats, lists and revokes | `WorkerApiTests.CreateHeartbeatListAndRevoke_RoundTripThroughTheApi` / `HeartbeatWithoutAValidToken_IsUnauthorized` | ✅ |
| Tray core scans repos, persists config, authenticates and heartbeats | `WorkerCoreTests.RepoScanner_ReportsTheRootAndDirectChildRepositories` / `WorkerConfigStore_RoundTripsTheConfigAndFallsBackOnMalformedJson` / `WorkerApiClient_SendsTheBearerTokenAndParsesTheHeartbeat` / `WorkerApiClient_ThrowsATypedErrorForUnauthorized` / `WorkerRuntime_BeatsImmediatelyAndReportsOnline` / `WorkerRuntime_RejectsIncompleteConfigWithoutStarting` | ✅ |
| `/workers` page renders the registry and creates/revokes a worker | `WorkersPageRenderingTests.Page_RendersRegisteredWorkersAndCreatesAndRevokesAWorker` | ✅ |
| Per-project agent model override is used by the executor | `RunExecutorTests.Execute_UsesTheAgentModelOverrideForThisProject` | ✅ |
| Per-project reviewer role is used by the review gate | `ReviewGateTests.ExecuteOnce_UsesTheProjectReviewerRoleInsteadOfTheSupervisorDefault` | ✅ |
| Per-task budget caps | `LoopBudgetCalculatorTests.TaskBudget_*` / `SupervisorLoopTests.ExecuteOnce_ClaimedTaskAtItsOwnBudget_BlocksWithoutExecutingAndKeepsTheLoopRunning` / `RunExecutorTests.Execute_RunCrossingABudget_InterruptsOnceAndFailsWithThePartialCost` | ✅ |
| Office canvas mounts and destroys | — | ⏳ M1 |
| OpenCode Basic auth sends the configured credentials | `OpenCodeBasicAuthTests.Configure_SendsTheBasicAuthorizationHeaderOnARealRequest` / `HealthAndRunApiClientsAuthenticateAgainstAServerThatRequiresBasicAuth` / `EventStreamClientAuthenticatesAgainstAServerThatRequiresBasicAuth` / `AllThreeHttpClientsUseTheSharedBasicAuthConfiguration` | ✅ |
| OpenCode Basic auth rejects wrong or empty credentials | `OpenCodeBasicAuthTests.Health_IsOffline_WhenBasicAuthIsRejected` / `RunApi_FailsWithUnauthorized_WhenBasicAuthIsRejected` | ✅ |
| Seed options/defaults/demo suppression | `AtriumSeederTests.SeedAsync_WithoutOptions_KeepsTheDocumentedDefaults` / `SeedAsync_AppliesConfiguredOverridesToTheProjectAndEveryRole` / `SeedAsync_WithoutDemoData_CreatesOnlyTheProjectTeamAndStoppedLoop` / `SeedAsync_LeavesExistingProjectsUntouchedOnARerun` / `SeedAsync_RejectsAnInvalidModelOverrideWithoutWritingAnything` / `SeedAsync_RejectsABlankAgentNameOverrideWithoutWritingAnything` / `DatabaseInitializer_RejectsAnInvalidModelBeforeTouchingTheDatabase` | ✅ |
| Forwarded HTTPS uses the production port and trust boundary | `ForwardedHeadersTests.ProductionHttpsConfiguration_DirectHttpRedirectsTo443_AndForwardedHttpsPasses` | ✅ |

### Worker tray manual path

1. Open `/workers` on the server, create a worker such as `erik-pc`, copy the one-time token.
2. Run `dotnet run --project src/AgentAtrium.Worker` on the PC. Set the server URL, token and the folder that contains your repositories; save and start.
3. The tray shows `Online`; `/workers` shows the PC, OS/version, last heartbeat and the repository chips.
4. Wait more than 180 seconds with the tray stopped; the registry shows `Offline`. Revoke the token; the tray reports a 401 on the next heartbeat and no longer appears online.
5. This slice does not start OpenCode sessions. A remote run/review manual path is added with the claim slice.

### Settings manual path

1. Open `/settings` with a seeded project.
2. Change the project name, review mode and reviewer role; save and reload.
3. Add an agent with a model override, edit it, and reload; the persisted row and the effective
   model must match. Try deleting an agent with run history; it must be refused.
4. Edit a role's fallback model; an agent without an override must show the new effective model.
5. Run a task through `/settings`-configured agents and confirm the run detail shows the selected
   model and the project reviewer role produced the verdict.

### Clipboard paste manual path (browser-only)

The paste handler itself (`wwwroot/js/intake-paste.js`) and the native clipboard event are not
reachable from the renderer tests. They call the public `OnPasteAttachmentsAsync` entry point with
base64 payloads, which is what the script sends, and assert the rendered attachments, limits and
the recorder passed to `ITaskIntakeService`. `web/test/intake-paste.test.mjs` covers the script
itself; use this path for the browser half:

The listener lives on `document` while the dialog is open, so a file paste works wherever focus is
in the dialog — the first Ctrl+V does **not** need a click on the composer. A paste crosses the
circuit as one base64 JS-interop call, and the circuit accepts up to 32 MB per message
(`BlazorCircuitTransport.MaximumReceiveMessageSize`), so a normal screenshot or an over-limit file
reaches the component instead of closing the circuit.

1. `dotnet run --project src/AgentAtrium.Web`, open the board and click **New request**.
2. Put a screenshot on the clipboard (a normal window capture is fine) and press Ctrl+V **without
   clicking the composer first**. An image chip (`image.png`, with a thumbnail) and the
   `1/5 · max 10 MB` counter appear; the textarea stays empty.
3. Copy a file in Explorer and press Ctrl+V with the dialog open, focus anywhere (the composer is
   not required). A `FILE` chip with the file name appears and the counter increments.
4. Type a sentence, copy plain text from another app and press Ctrl+V. The text lands at the caret
   in the textarea, the message is otherwise unchanged, no attachment appears and the counter stays
   unchanged. This is the JS text-paste fallthrough that no renderer test can exercise.
5. Paste five files, then a sixth: the sixth is refused with `At most 5 attachments are allowed.`
   and the counter stays `5/5 · max 10 MB`. Paste a file over 5 MB and expect
   `<name> is larger than the 5 MB limit.`; paste files whose total passes 10 MB and expect
   `Attachments exceed the 10 MB total limit.` with only the files under the limit attached. Remove
   a chip with × and watch the counter fall back (`5/5` → `4/5`).
6. Close the dialog, reopen **New request** and paste again: the counter is `0/5` on reopen, the
   listener is re-registered and the new paste attaches at `1/5 · max 10 MB`. The browser console
   stays free of errors through every step.

`docs/INTAKE-PASTE-VERIFICATION.md` records the verified run, the exact chips, counters and error
texts, and how the console was captured.

### Runs view manual path (M2.15)

The run history is read-only and has no Playwright coverage yet. The rendered-page tests use
`HtmlRenderer` against the Postgres fixture; use this path for a visual check:

1. `docker compose up -d --wait db`
2. `dotnet run --project src/AgentAtrium.Web`
3. Open `/runs`: every seeded or recorded run appears newest first with task, agent, attempt,
   status, started/ended, duration, cost and failure reason. An empty database shows the empty state.
4. Open a run: task description and acceptance criteria, run summary, timeline, prompt, diff stat,
   commit/worktree, verify command/exit/stdout/stderr/duration and failure/feedback come from the
   `Runs` and `RunEvents` rows. Missing values render as `—`. Long prompt, stdout and stderr are
   collapsible and scrollable; nothing is truncated or faked.
5. Open `/runs/<unknown-guid>`: the page redirects to `/not-found` and the NotFound page returns
   200. This HTTP path is checked manually because the component rendering test does not start
   Kestrel; that test asserts only the `NavigateTo("/not-found")` decision, not the fallback panel.
6. The page has no replay, review verdict or approval controls; the footer note says they arrive
   with M3.

`RunPageRenderingTests` renders the pages with `HtmlRenderer` and a small service provider: the
Postgres context factory, `RunQueryService`, an offline OpenCode client, `SupervisorState`, a
recording `NavigationManager` and a minimal `IWebHostEnvironment`. It asserts rendered text, the
failed-status class, the route templates, the timeline order, the persisted avatar initials and
colors, every list column, and that parameter identifiers such as `run.AgentInitials` never leak
into the HTML. It does not start Kestrel.

### Supervisor fixtures

`tests/AgentAtrium.Tests/Fixtures/` holds the deterministic fixtures for the M2 supervisor:

- `ToyRepoFixture` creates a disposable SHA-1 git repository on `dev` with local identity and signing config, one initial commit, and `verify.sh`/`verify.cmd` scripts that exit 0 only when `verified.marker` exists. Git runs under `LC_ALL=C`/`LANG=C`. Use `RunGit`, `WriteFile`, `Commit`, `RunVerify` or `VerifyCommandLine`. The optional constructor argument names the temp directory; pass a name with spaces to exercise shell quoting.
- `GitWorktreeServiceTests` exercise the real git binary against `ToyRepoFixture`; no fake git layer. They cover branch/path/base creation, self-ignoring default roots, duplicate refusal, dirty detection, commit shas, the staged diff basis, retry reuse, removal and lock handling, typed root failures, locale stability and paths with spaces.
- `FakeOpenCodeServer` runs Kestrel on a random loopback port and records every request. It serves the published v2 envelopes (`{ data: ... }`) for info, session create/get, agent, model, prompt, wait, messages, stats, diff, interrupt, active sessions and the session permission list. Request bodies are strict with the published `additionalProperties:false` rule: unknown top-level properties are rejected, create requires `location.directory`, agent rejects a `model`, prompt requires `text`, and model requires `Model.Ref`. It also rejects `order` combined with `cursor`. Modes: `Succeed`, `SucceedWithEdit`, `Fail` (502 SkillLoadError on prompt, 503 on wait), `WaitFailed` (successful prompt, 503 wait), `IdleFailed` (successful prompt, 204 with failed idle), `Hang`, `WrongDirectory` and `PermissionAsked`. `InterruptFailureStatusCode` forces a failed interrupt response. `MessagePageSize` exercises cursor following, `PromptStatusCode` selects 202/204, `PromptFailureStatusCode` selects 500/502, `PromptFailureTag` selects SkillLoadError vs a proxy 502, `WaitFailureBodyDelayMs` stalls a 503 body for timeout tests, `ReturnMalformedJson` exercises protocol errors, `InfoEndpointAvailable` and `HealthEndpointAvailable` exercise the health fallback, and `basePath` exercises BaseAddress prefixes. Use `CreateClient()` and `FindSession(id)` for assertions.

Supervisor tests must use these fixtures rather than a real OpenCode server or the main checkout.

`tests/AgentAtrium.Tests/Supervisor/SupervisorTestDoubles.cs` adds the supervisor doubles:
`ManualTimeProvider` (a `TimeProvider` whose `UtcNow` the test sets and whose timers only fire when
the test advances the clock, with `WaitForTimerAsync` for the worker's `Task.Run` startup and
`WaitForTimersAsync(2)` for the poll and recovery timers), `RecordingWorkSource` (records each call
and returns a fixed `WorkItem`, or nothing), `GatedWorkSource` (publishes each call so the test can
prove the worker reached the source, then complete or fail it), the recording executor/lifecycle
pairs, and `CountingTaskQueue` (delegates to the real queue while counting recovery attempts and
failing a scripted number of them). Loop and worker tests drive ticks directly, so no test sleeps or
waits for a real timer.

### OpenCode run API contract

`OpenCodeRunApi` implements `IOpenCodeRunApi` against the published OpenCode v2 HttpApi (`https://opencode.ai/docs/api`, `https://opencode.ai/docs/openapi.json`). It uses a dedicated typed `HttpClient` (`opencode-run-api`) with `Timeout.InfiniteTimeSpan`; the 3-second health client is never reused. Calls are bounded by the caller's token, and `WaitAsync` uses its explicit deadline.

| Operation | OpenCode operation | Published contract |
|---|---|---|
| Create session | `session.create` `POST /api/session` | Body `{ location: { directory }, title }`; response `{ data: Session.Info }`; directory is `data.location.directory` |
| Select agent | `session.switchAgent` `POST /api/session/{id}/agent` | Body `{ agent }` only; 204 |
| Select model | `session.switchModel` `POST /api/session/{id}/model` | Body `{ model: { id, providerID, variant? } }`; 204 |
| Prompt | `session.prompt` `POST /api/session/{id}/prompt` | Body `{ text }`; 200 is the published queued response; 202/204 are tolerated; 502 is SkillLoadError only when the body `_tag` is SkillLoadError |
| Wait | `experimental.session.wait` `POST /api/experimental/session/{id}/wait` | 204 only, meaning the agent stopped/idle; 404 is SessionNotFound; idle is not success |
| Messages | `session.message.list` `GET /api/session/{id}/message` | `{ data: Session.Message.Info[], cursor }`; assistant has `content[]`, user has `text`; first page `order=asc&limit=100`, later pages `limit=100&cursor=...` without `order`; follow `cursor.next` |
| Stats | `experimental.session.stats` `GET /api/experimental/session/stats` | `{ data: SessionStats.Info }`; `sessions` is an integer and `tokens` is `TokenUsage.Info`; per-session cost/tokens and outcome come from `session.get` |
| Diff | `session.diff` `GET /api/session/{id}/diff` | `{ data: FileDiff.Info[] }`; every item requires `file`, `patch`, `additions`, `deletions`, `status`; counts are `long` because the schema allows 2^53 |
| Interrupt | `session.interrupt` `POST /api/session/{id}/interrupt` | 200 `{ interrupted: bool }`; the executor owns the single call on terminal failure paths, not `WaitAsync` |
| Active sessions | `session.active` `GET /api/session/active` | `{ data: { "ses_x": { "type": "running" } } }`; only `running` entries |
| Health | `server.info` `GET /api/info` | Primary health path; `/global/health` is only a legacy fallback |

The active-session map carries only the session id and `type`; the observer reports `Title` and `Directory` as null rather than inventing them. If the office needs metadata, follow up with `GET /api/session/{id}` (`session.get`).

`WaitAsync` returning 204 means only that the agent stopped and the session is idle. The run outcome (succeeded, failed or interrupted) is on the idle message's `outcome`/`error` and in `Session.Info.outcome`.

Failure mapping:

- Prompt HTTP 502 is a protocol failure only when the body `_tag` is `SkillLoadError`; a proxy 502 without that tag raises `OpenCodeUnavailableException` and is retryable.
- Other 5xx, 408, 429 and transport failures raise `OpenCodeUnavailableException`.
- Unexpected 4xx, missing envelopes, missing required fields, malformed JSON and wrong response shapes raise `OpenCodeProtocolException`; the raw body is logged and kept on the exception.
- Deadline expiry raises `OpenCodeTimeoutException` and never sends an interrupt itself. Interrupt ownership is in the executor: it calls `InterruptAsync` exactly once on every terminal failure path after a session exists and records `session.interrupt { attempted, succeeded, error }`. A failed interrupt does not replace the original run failure. A deadline that has already passed never starts a wait.
- Unknown response fields are ignored, but bare arrays, `{ info, parts }` messages, per-session stats arrays and status/outcome liveness shapes are rejected.
- Create and prompt do not send the optional client id, so a blind retry can create a duplicate session or message; the supervisor must record the session id first.
- A `BaseAddress` path such as `http://host/opencode/` is preserved when resolving `/api/session`.

The deadline tests use short (600 ms) deadlines and bounded outer tokens, so a regression cannot hang the suite.

### Run executor (M2.10)

`RunExecutorTests` is the integration proof for the real pipeline. Each test creates a disposable `ToyRepoFixture`, uses the shared PostgreSQL collection, starts the in-process `FakeOpenCodeServer`, and drives the real `OpenCodeRunApi`, `GitWorktreeService`, `ProcessCommandRunner` and `RunEventStore` through `RunExecutor.ExecuteAsync`.

- Happy path: `DapperTaskQueue.TryClaimAsync` takes the real Postgres claim; `SucceedWithEdit` writes `verified.marker`; the run is `Succeeded`, the task moves `Running -> Review` with its lease cleared, the branch keeps the commit, the worktree is retained with that commit, cost/tokens/usage/diff/verify fields are persisted, the executor leaves the agent `Working` with the task title, and the event order is exactly `run.started`, `worktree.created`, `prompt.rendered`, `session.created`, `prompt.sent`, `verify.completed`, `run.succeeded`, `worktree.retained`. The completion test below then applies the lifecycle and asserts `Idle`, `CurrentTask = null` and the cost added once.
- Active-run projection: a gated wait holds the run after the prompt. The persisted agent is `Working` with the task title and `StateChangedAt`, `DashboardService` projects the same values into the board/office `AgentCard`, and the run row is `Running`. Releasing the gate succeeds the run; `RunLifecycle` then sets `Idle`, clears the current task and adds the run cost once, and a second application is a `NoOp` with no second cost.
- Retry on the same agent: a stale `Working` state from the previous attempt is replaced by the new task title while the retried run is active, then the lifecycle returns `Idle`/no current task and adds only the retried run's cost. This locks in that the latest run owns the visible state.
- Pre-session failures never publish Working: a worktree collision, a failed session create, a wrong session directory and the initial lease-loss path all end `Failed` with the agent still `Idle`, `CurrentTask = null` and `StateChangedAt = null`.
- Verify failure: the agent edits a non-marker file; verify exits 1; the run is `Failed`/`VerifyFailed`, the worktree and branch are kept, and `Run.VerifyStderr`/`Feedback` contain the script's stderr.
- Timeout: `Hang` with `RunTimeoutSeconds = 1`; exactly one interrupt request is recorded with `session.interrupt.succeeded = true`, the run is `TimedOut`/`Timeout`, partial messages/stats/usage survive, and the worktree is kept.
- Wrong directory: `WrongDirectory`; the run is `Failed`/`SessionDirectory`, the session id is persisted, no prompt request is sent, the session is interrupted once and the worktree is kept.
- Empty diff: `Succeed` without an edit; the run is `Failed`/`EmptyDiff` before the verify command can run.
- Missing verify command: a project without `VerifyCommand` returns `VerifyFailed` **before a run or worktree exists**; M2 never reports success without verification.
- Worktree collision: a file at the deterministic path produces `Failed`/`WorktreeFailed` after the path and branch are persisted for recovery.
- Lease loss: a scripted queue returns `false` on the initial renewal, on the heartbeat during wait, and during commit; all are `Failed`/`LeaseLost`, no task transition is written, and the worktree is retained.
- Lease-guarded success: the task `Running -> Review` update and run `Running -> Succeeded` update commit in one transaction only while the exact claim lease is live. An expired lease makes the CAS fail, leaves no Succeeded row, records `Failed`/`LeaseLost`, keeps the worktree and leaves the task Running for recovery.
- Retention: success emits `worktree.retained` and leaves the worktree/branch in place with the commit; failure paths leave them for inspection. The executor has no removal or cleanup event; the human approve path prunes after a successful merge.
- Recovery race: a wrapper marks the active run `Failed`/`LeaseExpired` just before the executor's success update or before `Starting -> Running`; the conditional update matches zero rows, the executor returns the stored `LeaseExpired` outcome, interrupts the session once, emits no `run.succeeded`, and retains the worktree.
- Queue recovery guard: when the latest run is Succeeded, `RecoverExpiredAsync` moves the expired task to Review, clears its lease and never requeues it; the latest agent becomes Idle. The unique active-run index makes a Succeeded latest run with an older active run unrepresentable; if manual data ever violates that, the success branch still never requeues and leaves reconciliation to an operator. Both the failed-run path and the success/Review path reset the task's latest-run agent even when that run was already terminal before recovery; the reset set is guarded by "no other active run for this agent". Recovery does not add the recovered run's cost to `AgentInstance.CostToday`; the run row and project budget keep it, but the display cache stays stale on this crash path.
- M2.11 contract: the executor owns the successful `Running -> Review` transition inside the lease-guarded transaction and publishes the live `Working`/task-title state once the run is Running. `RunLifecycle` consumes the outcome and owns review completion, failure/retry/blocking transitions and the terminal agent state (`Idle`, `CurrentTask = null`, cost once; a blocked task carries the stop reason). The supervisor loop runs the pair in order for every claim, then the reviewer gate returns `ReviewGateResult` in `LoopOutcome`; the worktree remains for the human review/merge.
- Worktree retention: the executor never invokes `RemoveAsync`; `worktree.retained` is the success event. The human approve path removes the checkout and deletes the branch only after a successful merge.
- Caller cancellation, heartbeat loss during the prompt and wait failure: all interrupt exactly once, keep the worktree, and record `session.interrupt`; a forced interrupt failure keeps the original `EmptyDiff` failure and records `succeeded = false`.
- Event sink failure: every event write throws, yet the run still becomes `Succeeded`; the event timeline is empty and the run row is the primary evidence.
- Active run: a pre-inserted active run makes the executor return `ActiveRunExists` with no second active row; M2.11 must treat it as backoff/requeue, not a terminal task failure.
- OpenCode failure: `IdleFailed` returns 204 with a failed idle message; the run is `Failed`/`OpenCodeFailed`.
- Resolution failures: a missing project, a missing agent, blank title/description/criteria, a blank role agent and an invalid model return typed outcomes without a run row.
- Committed work: a test `IOpenCodeRunApi` wrapper commits inside the worktree before idle, so the working-tree stat is empty and `DiffStatAgainstBaseAsync` supplies `Run.DiffStat`.
- Retry: a previous failed run's worktree is reused (`worktree.reused`, no `worktree.created`), a crash before path evidence is adopted, and a branch whose worktree was removed is recreated (`worktree.recreated`). An origin-only base is resolved for the committed-work diff. A registered worktree under an old `WorktreeRoot` is adopted; a stale registration is pruned and recreated at the new root; a worktree from another repository is rejected with `InvalidRepository`.
- Wait failure: a 503 while the agent may still run interrupts once and persists the partial transcript/stats/diff before `OpenCodeFailed`.
- Session id contract: an id over the 200-character column is rejected as `OpenCodeFailed` rather than truncated, so a later interrupt has the exact id.
- Every event row uses UUIDv7 and strictly increasing microsecond timestamps, so exact order assertions cannot flake on a same-millisecond clock.

All tests use bounded cancellation tokens and short deadlines; none sleeps for a configured lease or run timeout.

### Run lifecycle (M2.11)

`RunLifecycleTests` uses the shared PostgreSQL collection, the real `DapperTaskQueue` and the real `RunEventStore`. Each test seeds the exact post-executor state (a terminal run, plus `Review` with the lease cleared on success), claims the task through the queue and applies a `RunOutcome`.

- Success with `AutoCompleteReview` true (explicit emergency policy): the task moves `Review -> Done` with `CompletedAt`, the agent becomes `Idle` with `CurrentTask = null`, `StateChangedAt` and `CostToday += Run.CostUsd`, and one `task.transitioned` event records from/to/actor/attempt/run id. The M3 default is false; the tests that use true are explicitly gated legacy auto-complete coverage.
- Success with the option false (M3 default): the task stays `Review`, the agent is updated, and `review.pending` is inserted in the same transaction as the agent cost; a second application finds the committed marker and is a no-op that does not add the cost again. The reviewer gate is a separate service and never changes the task status.
- Marker atomicity: a command interceptor fails the `RunEvents` INSERT; the agent cost and the marker roll back together, the task stays `Review` and no event exists.
- Failure below the attempt budget: the task returns to `Ready` at `now + RetryBackoffSeconds` with the lease cleared, the agent becomes `Idle`, cost is added and the event says `Running -> Ready`.
- Failure at the budget: the task is `Blocked` with the mapped `TaskStopReason` and `StopDetail`, the agent becomes `Idle` and cost is added; the event carries the stop reason.
- A second active run for the same agent (the schema allows one active run per task, not per agent): applying the older run's success or failure adds its cost, but the agent keeps the newer run's `Working` state, `CurrentTask` and `StateChangedAt`. The lifecycle statement checks for another active run before publishing `Idle`. Covered by `RunLifecycleTests.Apply_SuccessWhileAnotherRunForTheAgentIsActive_AddsCostButKeepsTheLiveState` and `Apply_FailureWhileAnotherRunForTheAgentIsActive_AddsCostButKeepsTheLiveState`.
- `ActiveRunExists`: `Ready` with backoff, no agent change and no cost.
- `AgentMissing`/`ProjectMissing`/`PromptFailed`: `Blocked` with `HumanBlocked`, no agent change and no cost. These tests start from `Idle`, because a configuration failure never reaches the executor's start transition; the message and cost stay unchanged.
- A stale claim whose task recovery already returned to `Ready` (`LeaseExpired`): no-op, no cost and no event. A `LeaseLost` run whose claim still owns the Running task follows the normal retry path.
- Applying the same success twice: one transition event and one cost addition.
- Outcomes with no task decision (`None`, `Unexpected`, a non-terminal run status): typed `NoOp`.
- A missing run row: the task still completes, the agent update is skipped.
- `PlanTransition`/`MapStopReason`: an illegal pair throws through `TaskStateMachine`, and every blocked failure reason maps to a documented `TaskStopReason`.
- Production retry policy: the success and review-pending paths are run again against the fixture's `EnableRetryOnFailure` factory. Before the fix both threw `InvalidOperationException` from `NpgsqlRetryingExecutionStrategy` at the first EF query inside the user transaction; the retrying context now completes, adds the cost once and commits the `review.pending` marker atomically with it. A failed `Review` CAS under the same context returns a typed `NoOp` without cost.
- The executor happy path is also run against the retrying factory. This is coverage, not an old-code regression: the old executor transaction contained only raw SQL, so it passed on the old code too. The new test locks in the execution-strategy transaction shape and the post-commit run read outside the retried unit; the lifecycle success tests above are the red-on-old regression fences.
- Committed-but-unacknowledged success: a worktree decorator marks the task `Review` and the run `Succeeded` before the executor's CAS; the stored Succeeded run is returned directly with no session interrupt and no `run.failed`. On the old code this path interrupted the session once through `FailAsync`/`LeaseLost`.

### Review gate (M3)

`ReviewGateTests` uses the same real pipeline as the supervisor exit test: PostgreSQL, the real
queue, `RunExecutor`, `RunLifecycle`, the real `ReviewGate`, `GitWorktreeService`,
`ProcessCommandRunner` and a scripted `FakeOpenCodeServer` with a per-prompt `ReplySelector` so the
builder and reviewer sessions return different answers.

- Success -> Review: after a verified builder run the task is `Review`, the run is `Succeeded` with
  its commit/diff/worktree, the lifecycle reports `ReviewPending`, the reviewer gate reports
  `Approved`, and one `Approval Kind="review"` row carries the typed verdict, findings, reviewer
  role/agent/session, commit/branch/worktree, diff and verify evidence. In Human mode the task is
  never `Done` and no `task.transitioned` event exists. Two sessions are recorded: the builder and
  the reviewer. The reviewer ran in the run worktree, selected the `reviewer` agent and its prompt
  contains the read-only constraint, the commit and the verify evidence. A second gate pass is
  idempotent: one approval and no second session.
- A `Review` task keeps the loop Running: the next tick returns `NoWork` with a review wait detail
  and the project loop row stays `Running` instead of stopping `QueueEmpty`.
- A missing review approval (a crash during the reviewer session) is recovered by the next tick:
  the gate runs again, writes the verdict and the policy advances the task; no second builder run
  is created. A human decision on that task before the verdict exists is `ReviewPending`.
- A reviewer reject or reviewer error with policy enabled returns the task to `Ready` with a
  `review.decision` row whose actor is `supervisor`, no human feedback, and a `review.auto_retry`
  event. The worktree is kept and the next prompt labels the evidence as reviewer evidence.
- Autonomous mode merges a reviewer-approved run, moves it to `Done`, prunes and records
  `review.merged`. A content conflict is integrated first: the default branch is merged into the
  run branch, the reviewed side wins the first attempt, the verify command runs and the merge is
  retried; the task lands in `Done` with `review.integration_succeeded` and the run attempt counter
  unchanged. A modify/delete conflict the automatic resolver refuses blocks only after
  `Supervisor:IntegrationAttempts` (`review.integration_attempt` x budget,
  `review.integration_exhausted`) with `ReviewMergeFailed` and `AutoMergeFailed`, keeping the
  worktree and branch. Human mode returns the same typed `MergeFailed` and stays in `Review`.
- A human cannot approve or reject a reviewer-rejected/errored run; the API returns `InvalidState`
  and the panel hides the controls.
- A human decision while the reviewer session is still running is `ReviewPending` and writes
  neither a review nor a decision row; the gate is cancelled and interrupted after the assertion.
- A hanging reviewer wait times out after `ReviewTimeoutSeconds`, interrupts the session and writes
  a `ReviewTimeout` error; the policy auto-retries it.
- Malformed reviewer output: the gate records `ReviewGateOutcome.Error` / `MalformedVerdict`, an
  `ApprovalStatus.Pending` approval with `Verdict=Error` and the raw output, and a
  `review.completed` event with the error; the run stays `Succeeded` and the policy retries it.
- Reviewer writes the worktree: a decorator writes a file when the reviewer prompt is sent; the
  post-session HEAD/dirty check fails with `ReviewerModifiedWorktree`, the verdict is discarded,
  no approval exists and the worktree is kept.
- Missing reviewer role: typed `ReviewerRoleMissing`, a pending approval, one builder session and
  the policy retries it automatically.
- The evidence store test runs against a real git repository: a local `.agentatrium/evidence` is
  ignored, the manifest captions survive the server-managed copy, and path traversal is rejected.
- A worker-owned run delegates preparation and capture to the worker command bridge; the app never
  creates or reads the worker's host worktree path. A worker upload stores the images and manifest
  under the configured server evidence root and the gallery reads that root. A failed worker capture
  keeps the previous gallery, adds a visible notice to the review payload and never fails the review.
- Default options: `AutoCompleteReview=false`, `ReviewTimeoutSeconds=900`,
  `ReviewerRoleName="Reviewer"`.

`ReviewVerdictParserTests` covers a valid approve with findings, a fenced JSON block, feedback
falling back to the summary, empty/malformed/missing-verdict/missing-summary/invalid-findings/
invalid-severity/invalid-line/too-many-findings/oversized inputs, and determinism. Every failure is
a typed result with no `ReviewVerdictResult`.

`ReviewPromptRendererTests` asserts the read-only constraint, schema, task/commit/diff/verify
evidence, byte-identical output, bounded task/diff/verify text and required-field validation.

`GitWorktreeServiceTests` adds the merge contract against real git: a `--no-ff` merge commit whose
second parent is the verified commit SHA, an idempotent `AlreadyMerged` pass, refusal of
`main`/`master`, stale commit, dirty checkout and wrong branch, a conflict aborted with a clean
checkout and `MERGE_HEAD` absent, and `DeleteBranchAsync` using `-d` so an unmerged branch is
refused. A slow `pre-merge-commit` hook with a 1-second command timeout proves a killed merge is
aborted/reset and leaves no `MERGE_HEAD`, no staged tree and the original HEAD.

`ProjectCheckoutSyncTests` adds the review preflight and sync contract against a real toy
repository with a real bare `origin`: a behind checkout is `BehindRemote` (0 ahead, 1 behind), a
diverged checkout is `DivergedFromRemote` (1 ahead, 1 behind), both refuse
`MergeIntoDefaultBranchAsync` without writing the reviewed file, a dirty/wrong-branch checkout is
refused, `SyncCheckoutAsync` fetches the remote before deciding (a remote advanced while the local
remote-tracking ref stayed stale is still discovered and merged), fast-forwards a strictly-behind
checkout without creating a merge commit, merges a diverged local default, backs up a stale
`chore/auto-sync-*` branch as `atrium-backup/*`, deletes it, creates one fresh branch at the
current local head, and leaves the repaired checkout a valid merge target; a dirty checkout
blocks sync and touches no branch. A stale local auto-sync branch with a remote counterpart is
backed up and deleted, but the result is a typed `AutoSyncPullRequestOpen` naming
`origin/chore/auto-sync-*`; no second branch is created until that remote branch is gone. A slow
`pre-merge-commit` hook with a 1-second command timeout proves a timed-out sync merge is aborted
and leaves the checkout clean with its original `HEAD`. `PushBranchAsync` refuses a branch whose
tip moved after inspection, and `DeleteRemoteBranchAsync` refuses to delete until the backup exists
both locally and on `origin`.

`ProjectSyncServiceTests` covers the hosted platform sync without a local script: a project with no
worker is never inspected; the behind path runs the real `SyncCheckoutAsync` against a toy
repository whose remote advanced while its tracking ref was stale, reports `Synchronized` with
`Ahead=0`/`Behind=0`, and the next tick is `UpToDate`; a diverged or ahead checkout publishes one
fresh auto-sync branch; no remote reports `NoRemote` and publishes nothing; a stale auto-sync PR is
backed up and superseded before the replacement branch is published (supersede is called before
publish, and the backup/closed-PR evidence is on the report); a push/PR failure is a typed
`Failed` report that can be retried on the next tick; a second tick for the same published head
reuses the branch and PR without a second push; and a project with an active run is `Busy` with no
checkout inspection or mutation (`ProjectSyncServiceTests`).

`WorkerGitWorktreeServiceTests.CheckoutInspectionAndSync_RunOnTheWorker` drives the new
`git.inspectCheckout`/`git.syncCheckout` commands through the real worker command pump, so the
server never opens the worker's repository path.

`WorkerForgeAutoSyncTests` drives the real worker forge path via `forge.publishAutoSync` and
`forge.supersedeAutoSync` against a real bare remote, replacing only the `gh` process with an
injected command runner. It asserts the branch is pushed and the PR is created, an existing open
PR is reused without a second create, supersede pushes the `atrium-backup/*` ref before closing and
deleting the stale branch, and a failed `gh pr close` keeps both the backup and the stale branch.
`ProjectPanelOpenCodeRenderingTests` renders the board panel's typed `Repository sync` card
(published/superseded and failed) with its message and PR link.

`ReviewDecisionServiceTests` uses a real toy repository, a real linked worktree with a committed
change, a Succeeded run and a persisted reviewer verdict:

- Approve: a merge commit lands on `dev`, the task is `Done` with `CompletedAt`, one
  `review.decision` approval has the human actor/time/merge commit, the worktree is removed and the
  merged branch is deleted. A second approve is idempotent (same HEAD, one decision approval); a
  reject after the approve is a typed conflict.
- Reject: the task is `Ready` at `now + RetryBackoffSeconds`, the lease is cleared, the worktree and
  branch are kept, the decision payload snapshots the reviewer verdict/findings and human feedback,
  and `task.transitioned` / `review.rejected` carry the feedback. A second reject is idempotent.
  The next claim goes through the real queue and executor; its `Run.PromptText` contains the human
  feedback, `Reviewer verdict: Reject`, the reviewer summary and the reviewer feedback.
- Reject feedback rules: a human reject with blank feedback after a reviewer approve or reviewer
  error is `Validation` (API 400) and changes nothing. After a reviewer reject, blank human
  feedback is allowed, but the decision payload leaves `Feedback` null and stores the reviewer
  feedback separately; the next prompt says `Reviewer feedback:` and never relabels it as
  `Human feedback`.
- A pending reviewer verdict blocks the decision with `ReviewDecisionError.ReviewPending` (API 409
  `review_pending`); a stale run and a non-Review task are also typed conflicts.
- Reject at the attempt budget: `Blocked` with `TaskStopReason.MaxAttempts`, the stop detail and
  the worktree retained.
- Merge conflict recovery: the default branch moves with a conflicting file; approve merges the
  default branch into the run branch, the reviewed side wins the content conflict, verify runs, the
  retry lands in `Done` with a merge commit, the worktree/branch are pruned and
  `review.integration_succeeded` is emitted. The task attempt counter is unchanged.
- Unresolvable conflict: the reviewed commit deletes a file the default branch modifies
  (modify/delete, which `-X ours|theirs` cannot resolve); approve returns `MergeFailed`, the task
  stays `Review`, no decision row exists, the worktree/branch stay, the default branch HEAD is
  unchanged, the checkout is clean, `MERGE_HEAD` is absent and exactly
  `Supervisor:IntegrationAttempts` `review.integration_attempt` events plus
  `review.integration_exhausted` are recorded.
- Autonomous unresolved conflict: after the same budget the task is `Blocked` with
  `ReviewMergeFailed`, `AutoMergeFailed`, the integration attempt count and the worktree/branch
  intact; `TaskItem.Attempts` is unchanged.
- Prune failure: a decorator dirties the worktree after the merge; the task is `Done` and merged,
  the decision payload has `worktreePruned=false` and `DirtyWorktree`, the branch is kept and
  `review.prune_failed` is emitted. A repeated approve deletes the blocker and completes the prune
  with one decision row.
- Stale and invalid: a non-Review task is a typed `InvalidState` with no decision; a run that is no
  longer the newest attempt for its task is a `Conflict` and never merges; a reject with no human or
  reviewer feedback/summary is `Validation`.

`ReviewApiTests` runs the real HTTP mapping on loopback Kestrel: GET returns the persisted reviewer
verdict/findings, `CanDecide` and `ReviewPending`; POST reject returns the persisted `Ready` state
and a second different decision is 409 `conflict`; POST approve returns the merged/pruned `Done`
state and a second approve is 200 idempotent; an invalid decision is 400 `validation`; a blank
human reject after a reviewer approve is 400 `validation`; a pending reviewer is 409
`review_pending`; an unknown run is 404 `run_not_found`; a non-Review task is 409 `invalid_state`;
an unresolvable modify/delete conflict is 409 `merge_failed` with no HEAD movement.

`RunPageRenderingTests` renders the run detail with a reviewer reject and findings: the verdict
chip, summary, `file:line`, severities, feedback, reviewer verify/diff evidence, `data-can-decide="true"`,
the merge target and the Approve/Reject/feedback controls. A second test seeds a human approval with
a merge commit and pruned worktree: it renders `approved by human`, the merge/prune evidence and no
controls. Another test seeds a reviewer verdict on the history page and asserts the Review column
badge (`data-testid="history-review-verdict"`, `data-review="Reject"`, `reviewer rejected`).
`TaskCardViewRenderingTests` renders the board card review and decision badges.
`DashboardServiceTests` proves the board snapshot projects the latest review and decision approvals
from EF in SQL.

`ReviewPanelRenderingTests` drives the real panel with `ComponentTestRenderer` and the real review
service/PostgreSQL/git: Approve persists `Done` + merge/prune and a fresh render shows the decision
with no controls; Reject persists `Ready` with feedback and renders the decision; an unresolvable
merge conflict shows the typed error and keeps the controls/Review state; a pending reviewer hides the controls
and shows the pending message; a prune failure renders the Retry prune action. The RunHistory badge
test covers the history column.

### Verify command contract

- `Project.VerifyCommand` is a full shell command line **without a shell prefix**. The runner adds `cmd.exe /d /c` on Windows or `/bin/sh -c` on Unix. It is host-specific: use `call "verify.cmd"` on Windows and `'./verify.sh'` on Unix.
- The M2.10 run executor requires `Project.VerifyCommand` before it creates a run or worktree: a blank value returns `VerifyFailed` with no persisted run. It then passes the command line and the task worktree as the working directory; `RunExecutorTests` exercises this through the real `ProcessCommandRunner`. `Project.VerifyCommand` is a project setting, not a per-run override.
- Windows: `ProcessCommandRunner` runs `cmd.exe /d /c <commandLine>` and passes the command line through raw `ProcessStartInfo.Arguments`, so `.NET` cannot requote spaces or double a trailing backslash. `WindowsShell` must be `cmd.exe` or a full path to `cmd.exe`; anything else throws `CommandExecutionException` with `UnsupportedShell`.
- Unix: the runner runs `/bin/sh -c <commandLine>` through `ArgumentList`, wrapped in `setsid --wait` when session containment is available. `UnixShell` must be a POSIX `sh`-compatible shell that accepts `-c`; it is resolved to an executable absolute path before start, so a missing or non-executable shell is still a typed `StartFailed`.
- `ToyRepoFixture.VerifyCommandLine` emits the same host-specific command line: `call "<path>"` on Windows and `'<path>'` on Unix. Stored commands must not include `cmd.exe /c` or `/bin/sh -c`; the runner adds the shell.
- On Unix, a bare quoted path such as `'./verify.sh'` relies on the script's executable bit and shebang. If the script is not executable, store `sh './verify.sh'` as the command line instead; the runner still supplies `/bin/sh -c`.
- `ToyRepoFixture.VerifyCommandLine` targets the main checkout. A test that runs verification inside a run worktree uses `ToyRepoFixture.WorktreeVerifyCommandLine` (`call verify.cmd` or `sh './verify.sh'`), which resolves the script relative to the worktree working directory.
- Exit 0 means verified. A non-zero exit is a normal `CommandResult`, not an exception. `CommandExecutionException` is reserved for `InvalidWorkingDirectory`, `UnsupportedShell` and `StartFailed`; caller cancellation throws `OperationCanceledException`, and invalid arguments or invalid timeout values throw `ArgumentException` / `ArgumentOutOfRangeException`.
- A command that exceeds its runtime timeout is a result, not an exception: `TimedOut = true`. The timeout kills the contained session/process group or job, so a background child that outlived the shell dies with it. `ExitCode` may be `-1` when the shell had not exited after the kill. See **Process containment** below for the platform guarantee and the fallback.
- Pipes are drained within one total `OutputDrainTimeout` budget (default five seconds), not a fresh timeout per await. When the budget expires the runner cancels and closes the readers and returns the already captured partial output. Caller cancellation during the drain kills the contained group/job (the Windows job is kept open for exactly this reason even in opt-out mode) and throws `OperationCanceledException`.
- The child environment starts empty. Only `CommandRunnerOptions.InheritedEnvironmentVariables` is copied from the host, then caller-provided variables are merged. Windows: `SystemRoot`, `windir`, `PATH`, `PATHEXT`, `COMSPEC`, `TEMP`, `TMP`, `USERPROFILE`, `HOMEDRIVE`, `HOMEPATH`, `APPDATA`, `LOCALAPPDATA`, `ProgramData`, `ProgramFiles`, `CommonProgramFiles`, `SystemDrive`, `PSModulePath`, `DOTNET_ROOT`, `DOTNET_CLI_HOME`, `NUGET_PACKAGES`. Unix: `PATH`, `HOME`, `TMPDIR`, `LANG`, `LC_ALL`, `TZ`, `DOTNET_ROOT`, `DOTNET_CLI_HOME`, `NUGET_PACKAGES`. Everything else in the environment is dropped. This filters environment variables only, not filesystem or network access: the child still runs as the app user with the same filesystem and network reach.
- Captured output is capped at 64 KB per stream by default. A capped stream ends with `CommandResult.TruncationMarker` and sets `Truncated`. `OutputEncoding` defaults to UTF-8; legacy Windows tools that emit OEM output need an explicit code page (register `CodePagesEncodingProvider` first on .NET Core/.NET 5+).

### Process containment (M2.7b)

The runner attaches an OS container to every shell it starts and kills that container, not only the
shell, on timeout, caller cancellation and (by default) normal completion.

- **Unix:** the shell starts through `setsid --wait`, so its pid, session id and process-group id
  are the same value. `RunAsync_UnixShell_IsASessionAndProcessGroupLeader` asserts that from inside
  the shell. Killing sends `SIGKILL` to `-pgid`; every descendant that stayed in the group dies,
  including a child that outlived the shell. `RunAsync_PostExitBackgroundChild_DefaultKillsIt`
  proves the late marker never appears; `RunAsync_UnixWithoutSetsid_FallsBackToLiveTreeKill` proves
  the default test is not vacuous.
- **Windows:** the shell is assigned to a private Job Object immediately after `Process.Start`
  returns. `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` is set, so a runner crash also takes the tree down.
  Timeout, cancellation and normal completion call `TerminateJobObject`; `start /b` grandchildren
  inherit the job and die with it. The late-marker tests run on Windows too.
- **Normal completion and the opt-out:** `KillBackgroundChildrenOnExit` defaults to `true`, which
  kills leftovers before the output drain, so their inherited pipes close instead of burning the
  five-second drain budget. Setting it to `false` leaves the group/job alive after a normal shell
  exit for a command that intentionally starts a server; timeout and cancellation still kill it.
  The opt-out is covered by `RunAsync_PostExitBackgroundChild_OptOutLeavesItRunning` and
  `RunAsync_CancellationDuringPostExitDrain_KillsBackgroundChild`.
- **Residual Windows race:** `ProcessStartInfo` has no suspended-start option, so the job is
  assigned after `CreateProcess` returns. The guarantee covers every descendant created after the
  assignment. A descendant created in the microseconds between `CreateProcess` and
  `AssignProcessToJobObject` is not covered; cmd.exe has not run the command line when the
  assignment completes in practice, but this is best-effort, not a proof. A race-free
  implementation needs `CREATE_SUSPENDED` plus manual pipe and environment setup.
- **Residual Unix escape:** a descendant that calls `setsid()`/`setpgid()` itself (a deliberate
  daemon) leaves the group. The runner does not use Linux cgroups; a fully hostile command needs a
  container or cgroup per run.
- **Fallback:** when `setsid` is absent or not executable (including an empty
  `UnixSetSidPath`), or when Windows refuses the job (for example a parent job that disallows
  nesting), the runner falls back to `Process.Kill(entireProcessTree: true)` while the shell is
  alive and cannot reach a child that outlived the shell. This is documented behaviour, asserted
  by the Unix fallback test, and not replaced by a silent claim of containment. The Unix wrapper
  uses `setsid --wait` (util-linux 2.24+, modern BusyBox); a host whose `setsid` rejects the flag
  fails the command visibly instead of running it without the session.

## 4. Commands

```bash
# All .NET tests (Docker must be running for the Postgres integration tests)
dotnet test AgentAtrium.slnx

# One test class
dotnet test AgentAtrium.slnx --filter FullyQualifiedName~TaskStateMachineTests

# Database tests only
dotnet test AgentAtrium.slnx --filter FullyQualifiedName~AgentAtrium.Tests.Database

# Build web assets and run the canvas geometry tests
npm ci --prefix web
npm run build --prefix web
npm test --prefix web

# Run the app against local Postgres
docker compose up -d --wait db
dotnet run --project src/AgentAtrium.Web
```

The integration tests start their own `postgres:17` container through Testcontainers; the local Compose database is not used and its data is not touched.

## 5. CI

`.github/workflows/ci.yml` runs on `dev` and `main` with a 20-minute job timeout:

1. `dotnet restore`
2. `dotnet build -c Release`
3. `docker pull postgres:17` (warm the Testcontainers image)
4. `dotnet test -c Release` (includes the Postgres integration tests; Docker is available on `ubuntu-latest`)
5. `npm ci` + `npm run build` in `web/`
6. `npm test` in `web/` (Node's test runner on the shared canvas geometry)
7. asset existence check
8. `bash deploy/komodo/trigger-auto-update.sh --self-test` (checks the manual Komodo webhook HMAC
   against a known vector)
9. `bash deploy/komodo/atrium-maintenance.sh --self-test` (checks the drain status parsing the
   deploy gate depends on)
10. `bash deploy/komodo/holly-deploy-gate.sh --self-test` (checks the GHCR/image parser, the
    immutable digest reference the deploy command pulls, state file round-trip, the unwritable
    state-directory refusal, the single-deployer verdict parsing and the single-run lock)
11. `bash deploy/komodo/komodo-schedule.sh --self-test` (checks the Komodo `UpdateProcedure`
    request bodies, the `schedule_enabled` response parser and the procedure-id guard used by the
    single-deployer rule)

A green push to `dev`, `main` or a `v*` tag then runs `publish-image`: build and test, build the
image without pushing, push the image tags, and write a run-summary hand-off. **CI is not the
deployer and does not call the internal maintenance API.** GitHub-hosted runners cannot resolve the
LAN/VPN-only `agent-atrium.ibolya.cz`; failing the publish on that unreachable host is the bug this
design removes. The production restart is owned by `deploy/komodo/holly-deploy-gate.sh` on Holly:
on every pass it first disables and verifies the Komodo Global Auto Update schedule through
`deploy/komodo/komodo-schedule.sh` (exit `64` with `status=single-deployer-unverified`, before any
drain, when that cannot be verified), probes that its state directory is writable (exit `73` before
any drain otherwise), polls GHCR for a new digest, drains with wait, exports `ATRIUM_APP_IMAGE` as
the drained `<repository>@sha256:<digest>` and runs the deploy command only on `Ready`. It then
**polls** `GET /api/maintenance/status` for the whole verify window — a `docker compose up -d app`
returns before ASP.NET listens, so a short unreachable window is a restart in progress, not a
failure — until the new process reports `state=Resumed`, `resumedBy=startup` and
`claimsBlocked=false`, polls the running image digest the same way, and only then records the
digest. `resumedBy=startup` is the restart proof: the drain row's `instanceId` is its creator and
the app never rewrites it on restart, so the gate does not compare it. A `Resumed` status without
the startup marker (for example a previous explicit resume) is rejected as unproven. A verified
deploy whose digest cannot be persisted exits `73` instead of reporting success, so the same image
cannot be drained and restarted on every tick. A denied drain or a failed deploy with the old container still reachable
leaves the old app running and releases the drain. The gate disables the live Komodo schedule
itself and holds an atomic lock, so there is one deployer only; a re-enabled schedule is turned off
again before the next deploy.

`MaintenanceDeployGateTests`, `HollyDeployGateTests`, `KomodoAutoUpdateWorkflowTests` and the CI
self-tests keep the workflow, the gate, the manual trigger and the runbooks aligned.
`MaintenanceCoordinatorTests` and `MaintenanceApiTests` cover the drain wait, in-memory pending
claim, timeout, pause-without-claim, gate rollback on a failed drain write and new-process resume
paths.

The maintenance API is a machine surface with its own deployment key: every request needs
`X-Atrium-Maintenance-Key` matching `Maintenance__ApiKey`, and with no configured key every request
is `401`. `deploy/komodo/atrium-maintenance.sh` sends the key and stops with an explicit error when
`ATRIUM_MAINTENANCE_URL` is set but `ATRIUM_MAINTENANCE_KEY` is missing, so the gate fails closed
before it can drain. `MaintenanceDeployGateTests` keeps the fail-closed missing-key path and the key
header on the real HTTP call from drifting, and the Holly gate runbook documents the key in the
gate environment file.

The generated CSS and JS are committed so a clean checkout runs without Node. CI only verifies that the built files exist and are non-empty; it does not diff them against the committed files.

## 6. Feature → test inventory

Every new control, command or endpoint adds a row here and a test that exercises the real path. A rendered button is not coverage; for a control, click it and assert the persisted result.

| Feature | User path | Assertion |
|---|---|---|
| Task state machine | Supervisor transition | Persisted status + timestamp |
| Autonomy domain and schedule | Resolve a project's autonomy schedule | One-off/daily/weekly/interval math in the IANA timezone; deterministic DST gap/overlap policy; stable occurrence keys; invalid windows and caps rejected; session and proposal transitions enforced; `TaskItems.AutonomySessionId`/`AutonomyProposalId` and the `autonomy-session:{id:N}` work scope persist; schedule-occurrence, per-session proposal and per-proposal decision unique indexes reject duplicates |
| Autonomy report | Read or regenerate one session's report | `autonomy-report/v1` contains the session/window, schedule/cadence, proposal count, completed and blocked tasks with run, branch, commit, verify and reviewer evidence, evidence manifest/screenshot paths, tests, risk and recommended decision; window-end generation is idempotent and the hosted sweep reports ended sessions nobody read even after an on-demand version; explicit regeneration appends a version with a stable hash; missing values are `missing`; a stored payload that does not match its session is rejected as `report_invalid`; the API returns the persisted row or 404/409 |
| Autonomy session review page | Open `/autonomy/sessions/{id}` from the banner's Report action, the raw report page, or the run review link | The page reads the persisted session and renders the summary, per-feature branch/commit/verify evidence, reviewer findings, risk and recommendation; Approve, Request changes and Reject (with a note) are rendered only while the feature is decidable; a terminal decision re-reads and renders the persisted state with the controls hidden; an unknown id says "Session not found" and invents nothing; the banner always links here and the page links to the raw report (`AutonomySessionReviewRenderingTests.Page_RendersThePersistedReportFeaturesEvidenceRiskAndEligibleControls`, `Page_HidesTheControlsForAReviewerRejectedFeatureAndExplainsTheAutomaticRetry`, `Page_UnknownSession_RendersNotFoundAndNoDecisionControls`, `AutonomyBoardRenderingTests.ReportLink_OpensTheSessionReviewAndTheFullReportStaysReachable`) |
| Autonomy review HTTP surface | `GET /api/autonomy/sessions/{sessionId}` and `POST /api/autonomy/sessions/{sessionId}/features/{taskId}/decision` with `decision` (`approve`/`request-changes`/`reject`; `request_changes` is also accepted), `runId` and a `note` that is optional for approve and required for reject/request changes | Returns the persisted review payload; 404 for an unknown session, 400 for a missing note or an unknown decision, 409 for a stale run, a not-reviewer-approved feature, an already-decided feature or a merge failure; a repeated identical decision is idempotent (`AutonomySessionReviewApiTests.Get_ReturnsThePersistedReportFeaturesEvidenceRiskAndRecommendation`, `ApproveThenReject_ReturnsOkThenATypedConflict`, `RejectWithoutANote_ReturnsBadRequestAndKeepsTheTaskInReview`, `RequestChanges_ReturnsReadyWithTheNoteInTheFeedback`, `InvalidDecisionAndUnknownSession_AreTypedNotFoundAndBadRequest`) |
| Autonomy review decision persistence | Approve, request changes or reject one feature | One `autonomy.review.decision` approval with the human actor is persisted: its payload carries the decision, note, merged flag, default branch, merge commit, requeued flag, post-decision task status and decision time; the task transition is persisted beside it. Approve also writes a `review.decision` approve approval, merges the reviewed commit into the project default branch — never `main`/`master` — and marks the task `Done`; request changes also writes a `review.decision` reject with the note, requeues the same task with a backoff and keeps the branch/worktree; reject writes **no** `review.decision` row, blocks the task with the note and keeps the branch/worktree. None of the three paths transitions the proposal row (`AutonomyProposals.Status`/`DecidedAt`), so a decided proposal still reads `Submitted` on the raw report (reported failure F-1). (`AutonomySessionReviewServiceTests.Approve_MergesIntoTheProjectDefaultBranchAndRecordsTheHumanDecision`, `Approve_WhenTheDefaultBranchIsMain_IsAConflictAndNoPathMergesMain`, `RequestChanges_RequeuesTheSameTaskWithTheNoteAndKeepsTheBranch`, `Reject_BlocksTheTaskPersistsTheNoteAndKeepsTheBranchAndWorktree`) |
| Autonomy features are decided only on the session page | Open `/runs/{id}` for an autonomy proposal, or post to the run review endpoint | The run panel hides approve/reject/retry-prune and links to `/autonomy/sessions/{id}`; the review decision endpoint refuses with a typed conflict and changes no row (`AutonomySessionReviewRenderingTests.RunReviewPanel_HidesTheControlsAndLinksToTheAutonomySessionPage`, `AutonomySessionReviewServiceTests.RunReviewSurface_RefusesAnAutonomyFeatureAndPointsToTheSessionPage`) |

| Queue schema | Migrate an existing database | Rows preserved; attempts renumbered and `TaskItems.Attempts` reconciled; superseded approvals expired; one loop per project; indexes in `pg_indexes` |
| Queue indexes | Two active runs for one task | Second active run is rejected; duplicate attempt is rejected; claim/lease indexes exist |
| Task queue | Supervisor claims work | Priority order (1 first, `CreatedAt` tie-break), attempt increment, lease owner/until, stale owner or attempt rejected, release/requeue/block, exhausted attempt blocks, expired lease recovered with orphan run failed (with a `run.failed` event) and pending approvals expired, deterministic `SKIP LOCKED`, demo Running rows without a lease untouched |
| Board order | Open the board | Cards ordered by ascending priority (1 first), then `CreatedAt`; a queued task with no `StartedAt` keeps its queue position |
| Run evidence | Supervisor records a run | Non-null attempt, worktree, branch, commit, prompt, usage JSON, diff, verify output/exit/duration, failure reason and feedback round-trip from Postgres |
| Project loop row | Supervisor starts a project | One row per project; enums stored as names; status and actor survive a reload |
| Board card | Click card | Agent detail panel shows the matching agent |
| Office canvas | Open office view | Canvas mounts, agents match the board |
| OpenCode observer | Live session starts | Active-session running map and `/api/info` health; card refresh is M1 |
| OpenCode event stream | OpenCode streams events over SSE | SSE type + raw payload exposed; reconnect with backoff; 401/403/404 fails fast |
| OpenCode run API | Supervisor starts a run | `location.directory`; `/agent` then `/model`; prompt 200/202/204; 204-only wait; messages cursor; aggregate stats + session cost; diff status; executor-owned interrupt |
| OpenCode Basic auth | A real OpenCode server requires HTTP Basic | All three clients carry the configured header; empty password sends none; health and run API reject wrong/empty credentials with 401; the password never appears in `OpenCodeOptions.ToString` |
| Seed configuration | Preview first start | `AgentAtrium:Seed` overrides project name/path/branch/setup/verify, the model and agent name for every role, and can suppress demo tasks/runs/events; defaults unchanged when absent; invalid model or blank agent name rejected clearly before any database call; a seeded project is untouched on rerun |
| Preview deployment | Build and start `deploy/preview` on Holly | Manual runbook `deploy/preview/komodo.md`; image builds with the SDK and exact-200 healthcheck; dedicated isolated OpenCode badge is live over Basic auth; `/api/health` answers through Traefik; private-range IP allowlist; dedicated git identity; project `AgentAtrium Preview`; worktrees under the preview clone |
| Dev image publish → Holly deploy gate | Merge a green change to `dev` | CI runs the build and tests, builds the image without pushing, pushes `ghcr.io/erikibolya/agentatrium:dev` and writes a run-summary hand-off. It never calls `ATRIUM_MAINTENANCE_URL` and never triggers Komodo, so an unreachable LAN/VPN host cannot fail the publish. The Holly gate (`deploy/komodo/holly-deploy-gate.sh`) refuses to drain when its state directory is unwritable (exit `73`), polls GHCR for a new digest, drains with wait, exports `ATRIUM_APP_IMAGE` as the drained digest so `docker compose pull app` pulls exactly that revision, runs the deploy command only on `Ready`, polls through a restart until the new process reports `Resumed` with `resumedBy=startup` and `claimsBlocked=false` (the drain row's `instanceId` is its creator and is not a restart proof), then polls the running digest, and records the digest in its state file; a verified deploy whose digest cannot be persisted exits `73` instead of reporting success. A denied drain runs no deploy and records `status=denied`; a failed deploy with the old container reachable aborts/resumes the drain and records `status=failed`. `HollyDeployGateTests` also covers a first deploy with no prior drain row, a denied drain followed by a successful retry, a failed deploy followed by a successful retry (each deploys once and does not restart again), and a `Resumed` status without the startup marker. On every pass the gate disables and verifies the Komodo Global Auto Update schedule (`komodo-schedule.sh`), refuses to deploy when that cannot be verified (`status=single-deployer-unverified`, exit `64`), and the lock refuses a second concurrent deployer and no schedule may run outside it. `holly-deploy-gate.md` covers installation, the writable StateDirectory, systemd units, the single-deployer guard, the runbook self-test and the failure table; `HollyDeployGateTests`, `FakeMaintenanceApp`/`FakeKomodo` (including a restart with a temporary unreachable window and a simulated re-enabled schedule) and the CI gate self-tests cover the contract |
| App-deploy drain | Call `POST /api/maintenance/drain` while a run and a reviewer session are live, resolve them one at a time, then deploy | `Draining` reports both counts and the paused project; an in-memory claim registered before its run row exists also holds the drain; the wait does not finish after only the run ends; it returns `Ready` with zero counts only after the reviewer verdict exists; `TimedOut` returns 409 with the remaining run ids and keeps loops `PausedForDeploy`; `abort`/`resume` restore the loop and clear the gate; a supervisor tick during the drain returns Idle without asking the work source; a new app instance resumes only deploy-paused loops and never a human pause; `wait-reopened` requires the startup-recovery marker (`resumedBy=startup`) plus `Resumed` with `claimsBlocked=false`, accepts that success path after the restart, and rejects a `Resumed` row whose `resumedBy` is an explicit actor; `gated-deploy.sh` runs a one-off deploy command only after a `Ready` drain; the Holly gate refuses to deploy when the maintenance URL is unset or the gate is explicitly disabled, and never restarts on a denied/failed drain; `MaintenanceCoordinatorTests`, `MaintenanceApiTests`, `MaintenanceDeployGateTests` and `HollyDeployGateTests` cover it (including the shell gate and wrapper against a loopback HTTP app) and `deploy/komodo/drain-before-deploy.md` documents the API, wiring, bootstrap and timeout/abort rule |
| Forwarded headers | Open the preview through Traefik | Direct HTTP redirects to `https://<host>:443`; `X-Forwarded-Proto: https` is honored and not redirected; only loopback and `ForwardedHeaders__KnownNetworks` (`172.28.0.0/16`) are trusted; the app publishes no host port |
| Supervisor loop | Start a project loop | Paused or stopped loops stay idle without asking for work; the real queue work source claims one ready task and hands over the exact claim; a mismatched project or a claim-less item is ignored; a claim runs the executor and then the lifecycle and carries both results; an empty queue stops the loop with `QueueEmpty`, detail and the supervisor actor; the worker ticks on the poll interval, immediately bursts on `RanTask` until empty/NoWork/Stopped (bounded and yielding), reports worker id and the active task while the pipeline runs, records `error` on a failed tick and marks itself stopped on cancellation; expired leases are recovered on startup before the first claim and on the independent recovery interval even while the loop is Stopped, without claiming or stealing a live lease, and a failed recovery keeps the worker retrying |
| Supervisor pipeline (M2 exit) | Start a loop with five ready tasks on a toy repo | Five tasks reach `Done`; five `Succeeded` runs carry verify evidence, commit, branch and retained worktree; five branches stay; the agent cost is added once per run; the agent ends `Idle` with `CurrentTask = null`; the loop stops `QueueEmpty`; a failed task retries and blocks through the same loop without stopping earlier |
| Task prompt | Supervisor starts a run | Exact attempt 1 and retry prompts; 4 KB feedback tail; constraints present |
| Command process containment | A verify command times out, is cancelled or exits after starting a background child | Unix shell is a session/process-group leader (`setsid`); Windows job holds the tree; timeout, cancellation and (default) normal completion kill the group/job, so the child's late marker never appears; opt-out keeps the child; the no-`setsid` fallback is documented and tested |
| Run executor (happy path) | Supervisor runs a real queue claim end to end | Run `Succeeded`; task moves `Running -> Review` with lease cleared; session id, prompt, summary, cost 0.01, 1234 tokens, usage JSON, diff and commit persisted; verify exit 0; worktree retained with the commit; exact event sequence |
| Run executor (failures) | Supervisor records a failed or timed-out attempt | `VerifyFailed` keeps the worktree and stderr feedback; `Timeout` interrupts once and keeps partial evidence; `SessionDirectory` sends no prompt; `EmptyDiff` skips verify; `WorktreeFailed` records the deterministic handle; `OpenCodeFailed` reads the failed idle message |
| Run executor (lease-guarded success) | A run completes while its lease is stale | No Succeeded row; task stays Running for recovery; run is Failed/LeaseLost; worktree retained; interrupted once. If the stored run is already Succeeded (a committed-but-unacknowledged success), the stored success is returned directly with no interrupt and no `run.failed` |
| Run executor (terminal ordering) | A run completes or races recovery | Succeeded+Review commits atomically under the claim/lease; a recovery Failed/LeaseExpired wins a zero-row conditional update; failed/timeout paths and success all retain the worktree |
| Run executor (interrupt) | A post-session failure occurs | Caller cancellation, heartbeat loss during the prompt, wait failure and timeout make exactly one interrupt attempt; `session.interrupt` records success/error; failed interrupts preserve the original reason |
| Run executor (lease) | Supervisor loses the task lease | Initial renewal failure, heartbeat failure and lease expiry before the success CAS all end `Failed`/`LeaseLost`; the task row keeps its claim state for recovery; the worktree is retained |
| Run executor (active run) | A task already has an active run | `ActiveRunExists` with no run id and exactly one active run row; M2.11 must back off/requeue |
| Run executor (resolution) | Project, agent or prompt fields are missing/invalid | Typed outcome, no run row, no session, no crash; blank verify is rejected before the run; over-limit session ids are rejected |
| Run executor (committed work) | The agent commits its own changes | Empty working diff falls back to `DiffStatAgainstBaseAsync`; `CommitSha` is the branch tip; origin-only base works |
| Run executor (retry) | A failed attempt is retried | Kept worktree is adopted; a branch-only state is recreated; a crash before path evidence is adopted; prompt carries previous feedback; events distinguish reused/recreated/created |
| Run lifecycle (success) | Supervisor applies a successful run outcome | `Review -> Done` with `CompletedAt` under `AutoCompleteReview`; agent `Idle`/no current task/`StateChangedAt`/cost added once; `task.transitioned` from/to/actor; with the option false the task stays `Review`, the agent is updated and `review.pending` is emitted |
| Run lifecycle (failure) | Supervisor applies a failed, timed-out, cancelled or run-less failure | Below the budget: `Ready` at `now + RetryBackoffSeconds`, lease cleared, agent `Idle`, cost added, event `Running -> Ready`; at the budget: `Blocked` with the mapped `TaskStopReason`/`StopDetail`, agent `Idle` (the task, not the agent, is blocked), event carries the stop reason; configuration failures block `HumanBlocked` without cost; `ActiveRunExists` requeues without touching an agent |
| Run lifecycle (infrastructure) | A worker/OpenCode command times out or is unavailable, a worktree command times out, or the run/reviewer deadline expires | The agent attempt is given back (`AgentAttempts` decrements), `InfrastructureAttempts` advances, the task returns to `Ready` at `now + RetryBackoffSeconds` and the agent returns to `Idle`; the last normal attempt is not blocked; the requeued row is claimable through the real queue and the next run succeeds; at `Supervisor:MaxInfrastructureFailures` the task blocks with `InfrastructureFailed` and a detailed reason while the agent returns to `Idle` (the task, not the agent, is blocked); the event carries `infrastructure=true`, the failure count and the limit |
| Worker/OpenCode deadlines | A loaded worker creates a session or waits for a long run | `Supervisor:OpenCodeCommandTimeoutSeconds` (default 600) is sent in the command payload and used by the worker; the server waits one extra minute; the fixed 120-second create-session limit is gone; `Supervisor:RunTimeoutSeconds` and `ReviewTimeoutSeconds` bound the run and reviewer wait |
| Reviewer infrastructure recovery | Reviewer create-session or wait times out | The completed run stays `Succeeded` in `Review` (never returned to the builder queue), the task stays `Review`, infrastructure failures are counted and a backoff is written; the next review pass starts a fresh reviewer session instead of replaying the typed error; repeated failures block with `ReviewTimeout`/`ReviewInfrastructureFailed` and `InfrastructureFailed` |
| Run lifecycle (guards) | Recovery, a human or a new owner moved the task before the outcome was applied | The conditional task update or the queue lease/attempt guard fails first; the result is a typed `NoOp`, the agent is untouched, no cost is added and no event is fabricated |
| Run lifecycle (concurrent agent runs) | An older run completes while a newer run for the same agent is active | The older run still adds its cost, but the agent keeps the newer run's `Working`/`CurrentTask`/`StateChangedAt`; an old terminal state never overwrites a newer run |
| Run lifecycle (idempotency) | The same outcome is applied twice | One transition (or one `review.pending` marker), one cost addition; the second call is a no-op |
| Run lifecycle (mapping) | A failed run blocks | `PlanTransition` throws through `TaskStateMachine` for an illegal pair; every blocked failure reason maps to a documented `TaskStopReason` |
| Production retry policy | Supervisor commits a successful outcome while Npgsql retries are enabled | Lifecycle `Review -> Done`/review-pending and the executor success CAS run through `Database.CreateExecutionStrategy()`; before the fix the lifecycle threw `NpgsqlRetryingExecutionStrategy does not support user-initiated transactions`; after it the task is Done, agent cost is added once, the transactional marker is committed and a failed Review CAS is a typed NoOp |
| Review marker atomicity | Marker insert fails or a committed marker is reapplied | The `RunEvents` INSERT is intercepted and fails: the agent cost and marker roll back together, the task stays `Review` and no event exists; a committed marker plus a second application is a `NoOp` that does not add cost again |
| Review gate (success) | A verified run finishes while the gate is on | Task stays `Review`; run `Succeeded` with commit/diff/worktree; `review.pending` + `review.completed`; one `review` approval with the typed verdict/findings/reviewer session/commit/diff/verify evidence; no `task.transitioned`; the loop stays Running waiting for review |
| Review gate (end to end) | Reviewer approves, then the human approves | The gate verdict and approval are used by the decision service; the run branch merges into `dev`, the task is `Done`, the worktree/branch are pruned and the merged file is present |
| Review gate (failure) | Reviewer output is malformed, the reviewer modifies the worktree, or the role is missing | Typed `error` verdict with `ApprovalStatus.Pending`, no approval fabricated; task stays `Review`; the worktree is kept; one session or none as appropriate |
| Reviewer prompt/parser | Reviewer model output | Deterministic bounded prompt with read-only rule and schema; valid JSON/fenced JSON parsed; malformed/missing/invalid/oversized output is a typed failure, never an approval |
| Worktree merge/prune | Human approves a review | `--no-ff` merge into `dev`; idempotent `AlreadyMerged`; refuses `main`/`master`, stale commit, dirty checkout and wrong branch; conflict aborted with a clean checkout; worktree removed before `branch -d` and only after the merge |
| Review decision (approve) | Approve on the board/run page/API | Task `Review -> Done` with `CompletedAt`; one `review.decision` approval with actor/time/merge commit; worktree pruned and branch deleted; second approve idempotent, different decision 409/no-op |
| Review decision (reject / request changes) | Reject or request changes with feedback | Task `Review -> Ready` at `now + backoff` (or `Blocked` at the attempt budget); lease cleared; worktree/branch kept; decision payload snapshots reviewer findings and human feedback; next prompt contains it; second identical decision idempotent |
| Review decision (infrastructure-inflated attempts) | Reviewer rejects after infrastructure retries advanced the claim counter | The block decision uses `AgentAttempts`, not the monotonic `Attempts`: a task with agent attempts left returns to `Ready`, and that requeued row is claimable and runs |
| Review decision (pending) | A human decides before the reviewer verdict exists | 409 `review_pending`; task stays Review; no decision; GET reports `ReviewPending`; a later supervisor tick recovers the missing verdict |
| Review decision (feedback rule) | Reject with blank feedback after reviewer approve/error vs reviewer reject | Approve/error requires explicit human feedback (400); reviewer reject may use reviewer evidence, stored separately and labelled `Reviewer feedback` in the next prompt, never `Human feedback` |
| Review decision (conflict/stale) | Merge conflict, stale run, non-Review task, invalid decision | Typed `MergeFailed`/`Conflict`/`InvalidState`/`Validation`; 409/400 on HTTP; task and checkout unchanged; no decision row or merge |
| Review checkout preflight (human) | Approve from a dirty checkout and from a wrong branch | Typed `PreflightFailed` (`409`/`preflight_failed`); the message names `DirtyRepository`/`WrongBranch`; task stays `Review`; two `review.preflight_failed` events; no `review.decision` approval; `HEAD` unchanged |
| Review checkout preflight (autonomous, behind) | Autonomous approve when the checkout is behind `origin/dev` | Task `Blocked` with `TaskStopReason.ReviewCheckoutNotReady` and the reason in `StopDetail`; decision payload `ErrorCode="BehindRemote"`, `Merged=false`; `review.preflight_failed` payload has `reason`; the reviewed file is not written |
| Review preflight retry and recovery | Reopen the same reviewed run after a behind-checkout preflight failure, then repair with `SyncCheckoutAsync` and retry | The unrepaired repeat is refused again with `PreflightFailed`/`BehindRemote` (two `review.preflight_failed` events, task `Blocked`, no repeated-merge block); after the sync moves the default head the retry merges, the task is `Done` and the file is present |
| Review preflight recovery (dirty/wrong branch) | Autonomous approve from a dirty checkout and from a wrong branch, clean or check out the default branch, then reopen the same reviewed run | Preflight failures are not part of the repeated-merge guard because the repair does not move the default head; the retry on the same reviewed commit merges, the task is `Done` and the file is present |
| Checkout sync | Inspect and synchronize a stale project checkout through `InspectCheckoutAsync`/`SyncCheckoutAsync` (the `/api/projects/{id}/checkout` and `/sync` surface) | The inspection reports `Ready`/`WrongBranch`/`DirtyCheckout`/`BehindRemote`/`DivergedFromRemote` with ahead/behind; sync fetches the remote, fast-forwards a behind checkout without a merge commit, merges a diverged one, backs up and replaces a stale auto-sync branch, creates a fresh branch when ahead, returns a typed blocker on dirty/conflict/fetch failure, and never deletes a branch without an `atrium-backup/*` copy (`ProjectCheckoutSyncTests`) |
| Checkout sync fetches the remote | The real remote advanced after the local `origin/dev` tracking ref was last refreshed | A read-only inspection still reports `Ready` from the stale ref, but `SyncCheckoutAsync` fetches first, reports `Before = BehindRemote` (1 behind), fast-forwards the local default to the real remote commit and creates no auto-sync PR (`ProjectCheckoutSyncTests.Sync_FetchesTheRemoteBeforeMerging_WhenTheTrackingRefIsStale`) |
| Checkout sync HTTP surface | `GET /api/projects/{id}/checkout` and `POST /api/projects/{id}/sync` on a loopback Kestrel host | The GET returns the typed `DivergedFromRemote` state with ahead/behind; the POST returns `409` with `AutoSyncPullRequestOpen` naming `origin/chore/auto-sync-*` while the local default becomes `Ready`; the follow-up GET shows the repaired checkout and no second auto-sync branch (`ProjectSyncApiTests`) |
| Stale auto-sync branch with an open PR | A stale local `chore/auto-sync-*` branch also exists as `origin/chore/auto-sync-*` | Sync still fetches/merges the remote and backs up/deletes the local branch, but returns `AutoSyncPullRequestOpen` naming `origin/chore/auto-sync-*`; no second branch/PR is created; after the remote branch is removed, the next sync creates one fresh branch (`ProjectCheckoutSyncTests`) |
| Stale remote-only auto-sync branch | Only `origin/chore/auto-sync-*` remains; the local stale branch was already removed by an earlier sync | Sync still repairs local dev, returns `AutoSyncPullRequestOpen` naming the remote branch, creates no fresh branch and no backup for the missing local branch; after the remote ref is removed the next sync creates exactly one fresh branch (`ProjectCheckoutSyncTests`) |
| Checkout sync merge timeout | A slow `pre-merge-commit` hook with a 1-second command timeout during a diverged `SyncCheckoutAsync` | Typed `MergeTimeout`; `git merge --abort`/reset leaves no `MERGE_HEAD`, no staged tree and the original local `HEAD` (`ProjectCheckoutSyncTests`) |
| Ahead checkout | A clean local default with one local commit and `origin/dev` at the old head | Sync creates one `chore/auto-sync-*` branch at the local head and reports it as the active branch; a second sync reuses it and creates no duplicate (`ProjectCheckoutSyncTests`) |
| Behind checkout | A clean local default with no unique commits and `origin/dev` one commit ahead | Sync fast-forwards to the remote commit, `After.Ahead=0`/`After.Behind=0`, and creates no auto-sync branch (`ProjectCheckoutSyncTests.Sync_WhenTheCheckoutIsOnlyBehind_FastForwardsWithoutAnAutoSyncBranch`) |
| No remote checkout | A project checkout with no remote-tracking default | Sync returns `NoRemote`, creates no auto-sync branch and touches no branch (`ProjectCheckoutSyncTests`) |
| Auto-sync branch safety | `PushBranchAsync` with a branch tip that moved; `DeleteRemoteBranchAsync` with a missing/unpushed backup | The push is refused as `StaleCommit`; the delete is refused until the backup exists both locally and on `origin`, then removes only the stale branch (`ProjectCheckoutSyncTests`) |
| Platform project sync | Hosted `ProjectSyncService.RunTickAsync` over workerless, behind, diverged, ahead, no-remote, stale-PR, failed-publish, repeated-tick and busy-project projects | The typed report is `Synchronized`/`UpToDate`/`Published`/`Superseded`/`NoRemote`/`Failed`/`Busy`; a project without a worker or with an active run is never inspected; the behind case runs the real sync against a stale tracking ref and reports `Ahead=0`; a stale PR is superseded before the fresh branch is published; a second tick for the same head does not push or open a duplicate PR (`ProjectSyncServiceTests`) |
| Platform sync worker routing | Inspect and sync a real toy repository through the worker command pump | `WorkerProjectCheckoutService` returns the typed checkout/sync result across `git.inspectCheckout`/`git.syncCheckout`; the ahead checkout creates one branch at the worker-local head (`WorkerGitWorktreeServiceTests.CheckoutInspectionAndSync_RunOnTheWorker`) |
| Platform sync forge | `forge.publishAutoSync` and `forge.supersedeAutoSync` through the real `WorkerGitExecutor` with a real bare remote and a recorded `gh` runner | Publish pushes the branch and creates/reuses exactly one PR; supersede pushes `atrium-backup/*` before closing and deleting the stale branch; a failed close keeps both the backup and the branch (`WorkerForgeAutoSyncTests`) |
| Platform sync state API | `GET /api/projects/{id}/sync-state` on a loopback Kestrel host | The typed `Published` state, checkout snapshot, branch, commit and PR URL are returned from the last platform report; an unrun project reports `Idle` and a project without a worker reports `NoWorker` (`ProjectSyncApiTests`) |
| Platform sync board | The shared board/office `ProjectPanel` and `DashboardService` read the last `ProjectSyncStateStore` report | The panel renders the typed `Repository sync` state, message, branch and PR link, and a failed report keeps its message without inventing a PR link; the dashboard snapshot carries the same report (`ProjectPanelOpenCodeRenderingTests`, `DashboardServiceTests.GetSnapshot_ProjectsTheLastPlatformSyncResultOntoTheBoard`) |
| No-progress guard | A running loop with Ready work, five hours since Start and no `Done` inside the 60-minute window | `ExecuteOnceAsync` stops with `NoProgress`, the persisted detail names the waiting counts and last-Done/StartedAt, the work source is not called and the loop is not auto-restarted; a recent `Done` or a disabled window claims normally; `MaxConsecutiveFailures = 0` disables only the repeated-failure gate, not the no-progress stop (`SupervisorLoopTests`) |
| No-progress rendering | Render the loop panel with a persisted `NoProgress` stop | The panel shows the `No progress` label and the persisted detail instead of the raw enum (`LoopPanelRenderingTests`) |
| Review merge retry guard | A reviewer-approved run whose integration verify (build) always fails, then the same run is reopened without repairing the default branch | First automatic approve blocks with `ReviewMergeFailed`/`AutoMergeFailed` after one integration attempt `verifyExitCode=1`; the reopened retry is refused with `RepeatedMergeFailure` and runs no second integration; the branch and worktree are kept (`ReviewCheckoutPreflightTests`) |
| Review merge safety | A merge timeout/cancellation or a move of the source branch after the tip check | Non-cancellable merge/abort, clean checkout and no `MERGE_HEAD`; the verified commit SHA is merged; typed timeout/merge failure keeps the task in Review |
| Integration verify evidence | A reviewer-approved run whose integration verify exits 1 | The `review.integration_attempt` event stores the exit code and both verify streams; stdout carries the MSBuild/test error even when stderr is empty (`ReviewCheckoutPreflightTests`); the task blocks instead of looping the same base |
| Review prune retry | A prune failed after a successful merge | Decision payload shows `worktreePruned=false`/`pruneError`; Retry prune (panel) or repeated approve retries with `CancellationToken.None`, emits `review.pruned` and keeps one decision row |
| Review UI interaction | Approve / Request changes / Reject / failed merge / pending / prune failure on the panel | Click-equivalent handlers persist the rows, a fresh render shows the decision/no controls, a failed merge shows the typed error and keeps the controls, pending hides them, prune failure shows Retry prune; the history Review column badge renders |
| Review HTTP | GET/POST review endpoints | Persisted review/decision response, 404 unknown run, 409 invalid/stale/conflict/merge, 400 invalid decision, cookie boundary (anonymous request redirects on a page and returns 401 on `/api`) |
| Review UI | Board Review card, run detail and history, shared left project panel | Reviewer verdict, summary, findings (`file:line`, severity), verify/commit, human decision and merge/prune evidence; Approve/Reject/feedback controls only when decidable; no optimistic success and no invented state |
| Verify command runner | Supervisor verify step | Runner returns exit code, streams, timeout and truncation; the executor runs the command line in the run worktree and persists the result |
| Worktree isolation | Supervisor creates and retains a run worktree | `atrium/<task>` at `{WorktreeRoot}/<task>` from the **local default branch** (the review integration target), or `origin/<default>` only when the local branch is missing (`ResolveHandle_PrefersTheLocalIntegrationDefaultOverOrigin` / `ResolveHandle_UsesOriginDefaultWhenTheLocalDefaultIsMissing`); the default `.atrium` root stays self-ignoring, so the main checkout remains clean; `CreateAsync` refuses an unrelated branch/path with git stderr; `EnsureWithResultAsync` finds registered worktrees (including an old root), prunes stale registrations, never adopts the main checkout or a foreign repository, adopts a checkout, recreates a kept branch or creates a new one and reports which happened; a clean task worktree left on another branch is switched back to the task branch instead of failing the retry, while a dirty one is kept for a human (`GitWorktreeServiceTests.Ensure_RepairsACleanWorktreeLeftOnAnotherBranch` / `Ensure_KeepsADirtyWorktreeOnAnotherBranchForAHuman`); a linked project path compares common dirs; the worktree is retained after success for the reviewer and the human decision; the approve path prunes it only after a successful merge |
| Approval | Click approve | Run resumes; approval row is approved |
| Budget guard | Exhaust a task budget | Run stops; task blocked with reason |
| Runs history | Open `/runs` | Newest first; task, agent name/initials/color, attempt, status, started/ended, duration, cost and failure reason from `Runs` only; empty state when there are no runs; each row links to `/runs/{id}` |
| Run detail | Open `/runs/{id}` | Task description/acceptance criteria, project, agent initials/color, session, prompt, summary, diff stat, commit/worktree, verify command/exit/stdout/stderr/duration, failure/feedback and a timeline ordered by `(CreatedAt, Id)`; missing values show `—`; an unknown id redirects to NotFound; no write controls |
| Runs navigation | Board Runs tab and the run detail back link | The board's Runs tab links to `/runs`; the detail page links back to `/runs`; the board team/panel avatars and the run list/detail avatars render persisted initials and colors, never the parameter expression text |
| Unknown run id | Open `/runs/<unknown-guid>` | Prerender responds with a 302 to `/not-found`; the NotFound page renders for the redirected request (manual HTTP check) |
| Project archive | Archive an active project | `ArchivedAt` is set; a Running loop becomes Stopped with `StoppedByHuman` and actor `human`; tasks, runs, agents, approvals, events, evidence and intake stay; `IProjectDirectory`, the board default and `SupervisorProjectSelector` skip the project; archiving the only non-archived project is a typed refusal |
| Project archive stop failure | Make the loop stop fail with a test trigger | Typed `Conflict`, `ArchivedAt` stays null, the loop row is unchanged and every project/task/run row stays |
| Project restore | Restore an archived project | `ArchivedAt` is cleared; the loop stays Stopped; rows and files are unchanged; `IProjectDirectory` lists the project again |
| Project delete | Type the exact name and delete | An active run, live lease or active OpenCode session stops the loop first and is then refused unless cleanup is explicitly selected; cleanup stops the loop, deletes the rows first and only then removes workspace artifacts and interrupts sessions; approvals, events, runs, tasks, agents, loop and project rows are removed child-first; pending worker commands that name the project's runs, sessions, tasks, worktrees or branches are failed; the archive/delete dialogs never set the explicit cleanup option, so a human must stop the work first; recorded worktrees, `atrium/<taskId>` branches, evidence and intake folders are removed; the repository checkout, `.git` and README stay; the last non-archived project requires a replacement, which is restored in the same transaction |
| Project directory counts | Open the delete preview for a project with and without evidence/intake folders | `ProjectDirectory` reports evidence and intake counts only for folders that still exist under `<RepoPath>/.atrium`, matching the service's delete inventory; removing the folders drops the count to zero |
| Delete replacement scope | Supply a replacement when another active project exists | Typed `ReplacementInvalid` refusal before any change; the target, the other project and its active state are unchanged; when the other active project is archived in the preflight window, the delete re-evaluates the last-active rule under the project lock and returns `ReplacementRequired` |
| Archived worker commands | Delete a project with a pending command for its session and one for another project | The matching command becomes `Failed` with the delete reason, `CompletedAt` set and no lease; the unrelated command stays `Pending` |
| Archived queue guard | Claim from an archived project | `TryClaimAsync` returns `null`, `CountReadyAsync` is 0 and `GetNextReadyAtAsync` is `null`; the Ready row keeps no lease |
| Delete race guard | Start a run after the delete preflight | A run that starts between the preflight and the row delete is caught by the re-check under the project/task row locks: typed `ActiveRun` refusal, the loop is Stopped, and every row stays |
| Human-only lifecycle | Call archive, restore or delete with a non-human actor | Typed `HumanOnly` refusal before any read or write; project, loop and rows are unchanged |
| Project archive migration | Migrate a fresh database and the Initial schema with rows | `Projects.ArchivedAt` is a nullable `timestamp with time zone`, existing rows read `null`, the partial `ix_projects_archived_at` index exists, and the Down migration removes both |

| Projects page lifecycle entry points | Render `/projects`, open the archive, delete and restore dialogs from a card menu | The rendered menu offers Archive/Delete on an active card and Restore/Delete on an archived card; the archive dialog confirms and the archived filter shows the archived badge and Restore; the switcher no longer lists the archived project; the persisted `ArchivedAt`, loop stop and every task/run/event/approval/agent row survive; Restore clears `ArchivedAt` and keeps the loop Stopped (`ProjectLifecycleAcceptanceTests.ProjectsPage_ArchiveHidesAndKeepsHistory_RestoreBringsItBack`) |
| Settings Danger zone and typed confirmation | Render `/settings/{projectId}`, open Delete and type a wrong then the exact name | The Danger zone renders Archive/Restore/Delete and the human-only note; the delete dialog renders the name input and required replacement picker; a wrong name renders the mismatch and changes no row; the exact name without a replacement is refused; with a replacement the target rows are gone and the archived replacement is active (`ProjectLifecycleAcceptanceTests.ProjectSettings_DeleteRequiresTheExactNameAndAReplacementForTheLastActiveProject`, `ProjectSettings_DeleteNameMismatchChangesNothing`) |
| Settings delete blocker | Delete a project with an active run from the rendered dialog | The rendered alert names the offending run id and task title; the project, agents, tasks, runs and other project are unchanged (`ProjectLifecycleAcceptanceTests.ProjectSettings_DeleteWithAnActiveRunIsRefusedInTheRenderedDialog`) |
| Lifecycle cleanup and orphan audit | Seed a parent/child pair, two runs, events, approvals, loops, a real worktree/branch and evidence/intake; archive, restore, then delete | Archive keeps every row and file; Restore returns the project; an active run and live lease are refused with the run/task name; the confirmed delete removes every `Projects`, `Agents`, `TaskItems`, `Runs`, `RunEvents`, `Approvals` and `ProjectLoops` row, the worktree, `atrium/<taskId>` branch and evidence/intake folders; the checkout, `.git`, README and the other project stay; the SQL/filesystem orphan audit returns zero (`ProjectLifecycleCleanupTests.Archive_StopsTheLoopHidesTheProjectAndKeepsEveryRowAndFile_ThenRestoreReturnsIt`, `Delete_RefusesAnActiveRunAndALiveLease_ThenCleanupRemovesTheProject`, `Delete_RemovesEveryRowAndArtifactLeavesTheCheckoutAndOtherProject_AndOrphanAuditIsZero`, `Delete_LastActiveProject_IsRefusedWithoutReplacementAndSucceedsWithOne`) |
| EN/CS catalog parity | Add or read any UI string | Every English catalog key has a Czech override, no Czech value is empty and both catalogs expose the same key set (`LocalizationCatalogTests.CzechCatalog_OverridesEveryEnglishKey`, `Catalogs_ExposeTheSameKeys`) |
| Language switcher and persisted choice | Click EN in the shared header, reload, then click CS and reload again | The switcher is a labelled anchor group next to the theme toggle with an active-state tint. A click is handled by the circuit and forces a full page load (`NavigateTo(..., forceLoad: true)`) to the same path and query with `lang=cs`, because interactive routing would skip the middleware. The test dispatches the real `onclick`, asserts the forced navigation, runs the real `UseAtriumLanguageSelection` pipeline, and asserts the 302, the `atrium-lang` cookie, the singleton `LanguageSettings` row, the resolved reload culture, `AtriumCulture.HtmlLanguageCode` and the Czech board HTML; it then switches back to English through the same pipeline and asserts the cookie, the row and the English reload. The provider prefers explicit query, then cookie, then `Accept-Language` quality order, then English (`LocalizationRenderingTests.ClickingTheLanguageLink_ForcesAFullLoad_PersistsTheChoice_AndRendersCzech`, `LanguageSwitchMiddleware_PersistsTheCookieAndTheSingletonRow`, `RequestCultureProvider_PrefersExplicitThenCookieThenBrowserThenEnglish`) |
| Board, settings, runs and header in Czech | Render the real pages with `CultureInfo.CurrentUICulture = cs` | Navigation, tabs, search, intake dialog, project panel, office chrome, project settings, run history table and the header render Czech copy with no leftover English chrome; every automation hook keeps its English `data-testid`; the English catalog renders the same components in English (`LocalizationRenderingTests.Board_RendersCzechAndEnglishChrome`, `Office_RendersCzechRoomChromeAndHireAction`, `RunHistory_RendersCzechTableAndEnglishTable`, `ErrorAndNotFoundPages_RenderCzech`, `ProjectSettingsServiceTests.SettingsPage_RendersCzechChromeAndKeepsTheTestIds`, `ProjectSwitcherTests.ProjectSwitcher_CzechCulture_RendersCzechLabelAndKeepsTheTestId`) |
| Document language | Render with a chosen culture | `AtriumCulture.HtmlLanguageCode` is `cs` only for the exact Czech UI culture and `en` for English, a regional default, an unsupported culture and no culture (`LocalizationRenderingTests.HtmlLanguageCode_FollowsTheChosenCulture`); `App.razor` binds the attribute to that code (`LocalizationEvidenceTests.AppRazor_BindsTheHtmlLanguageToTheCulture`) and the committed prerendered captures declare `<html lang="cs">` on every Czech page and `<html lang="en">` on the English board (`LocalizationEvidenceTests.CapturedDocuments_DeclareTheChosenDocumentLanguage`) |
| Persisted language row | Migrate and read/write | The `LanguageSettings` migration seeds row 1 as `en`; the store reads it without a browser, accepts only `en`/`cs` (`en-GB` normalizes to `en`) and rejects an unsupported code (`LocalizationRenderingTests.LanguageSettingStore_SeedsEnglishAndRejectsUnsupportedCodes`) |
| Prompt output language | Render builder, reviewer and orchestrator prompts and the autonomy goal with `OutputLanguage`, then run the executor | The Czech directive asks for task titles, descriptions, acceptance criteria, review summaries, findings and run summaries in Czech; the English directive is explicit; a null language leaves the prompt and the plan JSON schema byte-identical. The assertions also pin the unchanged plan contract: `disposition`, `role`, `title`, `description`, `acceptanceCriteria`, `priority` and `maxAttempts` stay English JSON keys, the disposition values stay `work`/`already_done`/`duplicate`/`blocked`, and role identifiers stay `Programmer`/`QA`. The executor reads the persisted `ILanguageSettingSource` for both the builder and the orchestrator prompt, so a project set to Czech persists a Czech directive in `Runs.PromptText` even when the test process culture is English (`TaskPromptRendererTests.Render_CzechOutputLanguage_CarriesTheCzechDirective`, `ReviewPromptRendererTests.Render_CzechOutputLanguage_CarriesTheCzechDirective`, `OrchestratorPromptRendererTests.Render_CzechOutputLanguage_CarriesTheCzechDirective`, `AutonomyPromptTests.GoalDescription_CzechOutputLanguage_CarriesTheCzechDirective`, `RunExecutorTests.Execute_Orchestrator_WritesThePlanProseInThePersistedLanguage`, `RunExecutorTests.Execute_HappyPath_WritesTheBuilderPromptInThePersistedLanguage`) |
| Czech intake goal | Submit a Czech New request through `TaskIntakeService` under `cs` | The persisted goal title stays the user's Czech text and its generated acceptance criteria are Czech; the goal still targets the English `Orchestrator` role identifier; an attachment list uses the Czech heading `Přílohy (vzhledem k repozitáři):` (`TaskIntakeServiceTests.CreateAsync_InCzech_PersistsTheCzechGoalAcceptanceCriteria`, `TaskIntakeServiceTests.CreateAsync_InCzech_WritesTheCzechAttachmentHeading`) |
| Service-origin messages in Czech | Render the desk, board health, lifecycle dialog, loop, review, retry, validation and settings surfaces in Czech | Desk transcript states, lifecycle notices/blockers, project validation, loop refusals and decision messages resolve catalog keys instead of hardcoded English, so the Czech UI has no English service copy (`ServiceMessageLocalizationTests.DeskTranscript_MessagesFollowTheSelectedLanguage`, `ServiceMessageLocalizationTests.ProjectValidationMessagesFollowTheSelectedLanguage`, `ProjectLifecycleDialogTests.DeleteDialog_CzechCulture_RendersCzechCopyAndLocalizedMismatch`) |
| Czech settings load and lifecycle failures | Render `/settings/{projectId}` in Czech, then make the lifecycle option read fail | The settings banner (`data-testid="settings-error"`) and the lifecycle dialog option read failure render the catalog sentence (`Možnosti životního cyklu projektu se nepodařilo načíst z databáze.`); the archived replacement option reads `… (archivováno — bude obnoveno)` on the Czech delete dialog; no English service literal is rendered (`ProjectSettingsServiceTests.SettingsPage_CzechCulture_RendersTheLifecycleLoadFailureInCzech`, `ProjectLifecycleDialogTests.DeleteDialog_CzechCulture_RendersCzechCopyAndLocalizedMismatch`) |
| Czech run-detail warnings and review evidence | Render the run detail and review panel in Czech with a budget-exhausted run and an errored review that carries an evidence notice | The budget-stop explanation is catalog copy; the review panel shows Czech copy for the errored verdict, the evidence notice and the reviewer error, while the service diagnostics stay on `data-review-summary`, `data-evidence-notice` and `data-review-error`; `ReviewOpenCodeFailed` and `BudgetExhausted` stay English identifiers (`RunPageRenderingTests.RunDetail_WithABudgetExhaustedFailure_ExplainsTheStop`, `ReviewPanelRenderingTests.CzechReview_EvidenceNotice_RendersCatalogCopyAndKeepsTheDiagnostic`, `ReviewPanelRenderingTests.CzechReview_ErrorVerdict_RendersCatalogCopyAndKeepsTheDiagnostic`, `ReviewPanelRenderingTests.EvidenceNotice_RendersWhenTheWorkerCouldNotProvideScreenshots`) |
| Role display names | Render role labels in Czech | Seeded role names stay the English identifiers (`Orchestrator`, `Programmer`, `Designer`, `Reviewer`, `QA`); only the display helper maps them to `Orchestrátor`/`Programátor`/`Designér`/`Recenzent`/`QA`. The settings role-library card heading and both agent role selects use the same helper, so the Czech `/settings` renders the Czech names and none of the raw identifiers (`LocalizationCatalogTests.RoleIdentifiers_StayEnglishWhileDisplayNamesTranslate`, `ProjectSettingsServiceTests.SettingsPage_RendersCzechChromeAndKeepsTheTestIds`) |
| Committed verification evidence | Re-capture the browser evidence or edit a Czech page's hooks | Every `html/*-testids.txt` list equals the `data-testid` set re-derived from its captured document; the Czech captures keep the English automation hooks (`language-*`, `nav-board`, `board-tab-active`, `task-row`, `task-stop-reason`, `settings-project-name`, `review-summary`); no committed capture carries an antiforgery cookie value or a Blazor component-state payload: the cookie value, every `descriptor` value and the `Blazor-Server-Component-State` trailer are the bare `CfDJ8REDACTED`, and a truncated value with any payload after the token fails the fence (`LocalizationEvidenceTests.CapturedDocuments_MatchTheirTestIdLists`, `CapturedDocuments_KeepTheEnglishAutomationHooks`, `CommittedCaptures_CarryNoAntiforgeryTokenOrCookieValue`, `RedactionFence_AcceptsTheExactToken`, `RedactionFence_RejectsAPartiallyRedactedPayload`) |
| Office canvas labels | Open the office in Czech | Room names, ring labels, idle activity labels and live badges are passed as a label map to `office-pixel.ts`; C# defaults keep the English fallback. The accessible roster renders full Czech idle sentences and the meeting legend reads `SCHŮZKA — místnost: …`, with no `room:` token left in Czech (`PixelOfficeViewRenderingTests.RosterAndMeetingLegend_FollowTheUiCulture`, `OfficeV2AcceptanceTests`) |
| Remediation chat seed | Open the task-scoped chat from the retry dialog | One conversation per task is seeded with the acceptance criteria, the short failure explanation, the latest run/verify and reviewer evidence, the diff stat and the recent events; the seed names the read-only rules, redacts `token=…` to `[redacted]`, excludes a second project's rows and reuses the same conversation on a second open (`RemediationChatServiceTests.GetOrCreate_SeedsTheTaskFailureRunDiffAndReviewerEvidenceOnlyForTheRequestedProject`) |
| Remediation chat conversation | Send a human question and receive an agent answer | Both messages persist with author, timestamp, task id and latest run id; the first prompt carries the seeded context plus the question; the agent reply is the latest message; the conversation returns to Active (`RemediationChatServiceTests.Send_PersistsHumanAndAgentMessagesWithAuthorsTimestampsAndTaskRunIds`) |
| Remediation chat is read-only | Send a message and inspect the task and service surface | The task status, stop reason/detail, description, acceptance criteria and agent attempts are unchanged; the public service has no retry or edit method; the fake read-only agent receives only create, ask and stop calls (`RemediationChatServiceTests.Send_IsReadOnly_AndNeverChangesTheTaskOrAReachesARetrySeam`) |
| Remediation chat read-only enforcement | Let the chat agent change the checkout during an exchange, send again in the same chat, and repeat for a task with no run; hand an over-limit answer to Retry | The worktree guard snapshots HEAD and dirty state before and after the exchange in the exact directory the session runs in, including the project checkout used when no run exists. A changed state closes the chat as `read_only_violation`, clears and stops the session and discards the answer; a second send is refused as closed without another create or prompt, and only an explicit new conversation continues. The task stays Blocked. An agent answer longer than the 1000-character Retry limit is truncated to it, the handoff says so, and Retry accepts the capped guidance (`RemediationChatServiceTests.Send_WhenTheReadOnlyAgentChangesTheWorktree_DiscardsTheAnswerClosesAndNeverReusesTheSession`, `RemediationChatServiceTests.Send_ForATaskWithoutARun_GuardsTheProjectCheckoutTheSessionRunsIn`, `RemediationChatRenderingTests.Dialog_UseGuidance_TruncatesAnOverLongAgentAnswerToTheRetryLimit`) |
| Remediation chat in-flight races | Stop the chat or start a new conversation while the agent is answering | The send claim moves the chat to `Waiting`; the terminal status and the message are written by one conditional statement. A late answer cannot reopen the closed chat, persist under it or create a second open chat, and the session is stopped by Stop/New or by the abandoned send. The claim, completion and close statements also run under the production `EnableRetryOnFailure` policy without a user transaction (`RemediationChatServiceTests.Stop_DuringAnInFlightSend_IsNotUndoneByTheLateAnswer`, `RemediationChatServiceTests.NewConversation_DuringAnInFlightSend_KeepsTheOldChatClosedAndTheNewOneOpen`, `RemediationChatServiceTests.Exchange_WorksWithTheProductionRetryPolicy`) |
| Remediation chat waiting and lane isolation | Send while the chat lane is busy, and run a chat beside a busy builder and reviewer | The conversation persists `Waiting`, a second send is refused with the busy message, and the answer returns it to Active. At the worker, `chat: true` maps to `OpenCodeChat`; a chat create-session completes while the only run slot and the reserved reviewer slot are both occupied, while later chat commands keep the chat flag and never the reviewer flag (`RemediationChatServiceTests.Send_WhileTheAgentIsAnswering_ReportsWaitingAndRejectsASecondMessage`, `WorkerRuntimeLivenessTests.ChatCommand_GetsASlotWhileRunAndReviewerLanesAreBusy`, `WorkerRuntimeLivenessTests.WorkerCommandLanes_ReserveChatCommandsForTheirOwnLane`, `WorkerOpenCodeRouterTests.ChatSession_IsMarkedForTheChatLane_AndNeverTheReviewerLane`) |
| Remediation chat stop, new and honest states | Close a conversation, start a new one, open a task without a run and let the session expire | Stop interrupts the session, records a notice and closes the row; New closes the old conversation and seeds a fresh one on the same task, which stays Blocked; a missing run renders an honest no-run state; a 404 session is reported as `session_expired`, clears the session id and the next send creates a fresh seeded session (`RemediationChatServiceTests.Stop_ClosesTheConversationAndNewStartsAFreshOneWithoutLosingTheTask`, `RemediationChatServiceTests.MissingRun_IsHonestAndAnExpiredSessionIsReportedThenReplaced`) |
| Remediation chat authorization | Ask for a task in another project, for a project the viewer cannot see, and as a member/admin | A task from another project is NotFound with no chat; a viewer without the project is Forbidden with no chat; a granted member and the admin read the conversation (`RemediationChatServiceTests.Authorization_OtherProjectIsNotFoundAndAViewerWithoutTheProjectIsForbidden`) |
| Remediation chat dialog | Open the retry dialog, open the chat, send, use the answer as retry guidance and confirm | The rendered panel shows the seeded context, read-only notice and message author/time; it exposes no edit, shell, task or retry control; the agreed agent answer fills the dialog guidance and the Retry receives it. While a send is in flight the panel renders `Waiting`, disables Send and shows the lane hint, then returns to Ready; Stop closes and New replaces the conversation, and a forbidden lookup renders the error without a conversation (`RemediationChatRenderingTests`) |

## 7. Authentication and session foundation

The real HTTP host is exercised with `Microsoft.AspNetCore.Mvc.Testing` in
`AuthWebTests` and `CircuitAuthTests`. The test factory (`AtriumWebFactory`) keeps the
migration/seed and bootstrap hosted services, points the host at the collection database and removes
the supervisor, OpenCode and autonomy workers. The HTTP tests do not call component methods
directly: they GET the rendered page, extract the real `__RequestVerificationToken` field, POST the
form and use the cookie container. `CircuitAuthTests` also resolves the real scoped
`AuthenticationStateProvider` to prove that a rotated stamp revokes the circuit's cached state, not
only the cookie.

| Feature | Test | Status |
|---|---|---|
| Anonymous pages redirect and anonymous APIs return 401 | `AuthWebTests.AnonymousRequests_ReachOnlyAuthHealthAndStaticAssets` | ✅ |
| Every app route, including `/office/` and trailing-slash variants, redirects an anonymous client | `AuthWebTests.AnonymousRequests_ToEveryAppRouteIncludingTrailingSlash_AreRedirected` | ✅ |
| Every `/api` and `/auth` endpoint is cookie-protected except the auth forms, health and the two machine surfaces that verify their own credential | `AuthWebTests.EveryApiEndpoint_IsCookieProtectedExceptTheAuthFormsAndMachineSurfaces` | ✅ |
| The checkout inspection/repair API (`/api/projects/{id}/checkout`, `/sync`) rejects an anonymous caller with 401 | `AuthWebTests.AnonymousRequests_ReachOnlyAuthHealthAndStaticAssets` | ✅ |
| Office and framework static files still load anonymously without a directory prefix rule | `AuthWebTests.AnonymousRequests_CanStillLoadOfficeAndFrameworkAssets` | ✅ |
| Every page endpoint requires authorization; only `/login` and `/register` are anonymous | `AuthWebTests.EveryPageEndpoint_RequiresAuthorizationExceptTheTwoAuthPages` | ✅ |
| The allowlist denies `/office/` and other page paths and allows only asset files | `AtriumAuthPathsTests.Allowlist_AllowsOnlyAuthHealthMachineRoutesAndStaticFiles` | ✅ |
| A path ending in a static extension is anonymous only for GET/HEAD; POST/PUT/PATCH/DELETE still hit the cookie gate | `AtriumAuthPathsTests.StaticAssetExtension_DoesNotAdmitStateChangingMethods`, `AtriumAuthPathsTests.StaticAssetExtension_AllowsHead`, `AtriumAuthPathsTests.AuthAndMachinePrefixes_KeepTheirVerbs` and `AuthWebTests.AnonymousRequests_WithAStateChangingMethod_AreNotAdmittedByAStaticExtension` | ✅ |
| The allowlist method is required; a missing/null method fails closed instead of acting as GET | `AtriumAuthPathsTests.MissingMethod_FailsClosedForStaticExtensions` | ✅ |
| Registration renders, posts the real form and stores a user with a password hash | `AuthWebTests.Register_ThroughTheRealForm_HashesPasswordCreatesUserAndLogoutClearsTheCookie` | ✅ |
| Registration signs the new account in and stamps `LastLoginAt`, so `/account` shows the recorded sign-in instead of the never-signed-in placeholder | `AuthWebTests.Register_ThroughTheRealForm_HashesPasswordCreatesUserAndLogoutClearsTheCookie` | ✅ |
| A submitted `role=Admin` field is ignored; open registration stays `User` | `AuthWebTests.Registration_IgnoresASubmittedRoleAndCreatesANormalUser` | ✅ |
| The expired-session login page explains why sign-in is required | `AuthWebTests.ExpiredLoginPage_ExplainsTheExpiredSession` | ✅ |
| Duplicate email uses the generic validation path and weak passwords create no account | `AuthWebTests.DuplicateEmailAndWeakPassword_AreRejectedWithoutCreatingAnAccount` | ✅ |
| Remember-me sets a persistent cookie; safe local return URLs only | `AuthWebTests.Login_HonoursRememberMeAndOnlyRedirectsToLocalReturnUrls` | ✅ |
| The session cookie is HttpOnly, SameSite=Lax, Path=/ and session-scoped without remember-me | `AuthWebTests.Login_CookieIsHttpOnlySameSiteLaxAndSessionScopedByDefault` | ✅ |
| Auth forms reject a request without an antiforgery token | `AuthWebTests.AuthForms_RequireAForgeryToken` | ✅ |
| Auth form endpoints enforce the documented 20-per-minute fixed window; the 21st POST returns `429` (not a status-code-page redirect) and sets no cookie | `AuthWebTests.AuthForms_AreRateLimitedAfterTheDocumentedFixedWindow` | ✅ |
| Password change rotates the stamp and signs out every other browser | `AuthWebTests.PasswordChange_SignsOutEveryOtherSessionAndRotatesTheStamp` | ✅ |
| A rotated stamp terminates an already-open circuit's cached authentication state | `CircuitAuthTests.RotatedSecurityStamp_TerminatesAnOpenCircuitState` | ✅ |
| The real sign-out-everywhere form terminates a live circuit and the HTTP cookie together | `CircuitAuthTests.SignOutEverywhereEndpoint_TerminatesTheLiveCircuitAndKeepsHttpRevocation` | ✅ |
| Registration hashes the password and starts as `User` | `AccountManagerTests.Register_HashesPasswordAndCreatesANormalUser` | ✅ |
| Duplicate normalized email and weak passwords are rejected | `AccountManagerTests.Register_RejectsDuplicateNormalizedEmailAndWeakPasswords` | ✅ |
| Five failures persist a lockout and block the correct password | `AccountManagerTests.Authenticate_LocksTheAccountAfterRepeatedFailures` | ✅ |
| Unknown email and wrong password return the same status | `AccountManagerTests.Authenticate_ReturnsTheSameStatusForAnUnknownEmailAndAWrongPassword` | ✅ |
| Password change replaces the old password and rotates the stamp | `AccountManagerTests.ChangePassword_RotatesTheStampAndReplacesTheOldPassword` | ✅ |
| Sign-out-everywhere rotates the stamp | `AccountManagerTests.RotateSecurityStamp_InvalidatesEveryExistingCookieStamp` | ✅ |
| First boot creates one Admin, assigns existing project/task ownership and shares every existing project with the admin | `AdminBootstrapTests.Bootstrap_CreatesExactlyOneAdminAndAssignsExistingProjectAndTask` | ✅ |
| Bootstrap cannot create a second Admin; open registration stays `User` | `AdminBootstrapTests.Bootstrap_CannotCreateASecondAdminAndOpenRegistrationStaysAUser` | ✅ |
| Recovery promotes/resets an existing account without creating another and backfills the admin memberships | `AdminBootstrapTests.Recovery_PromotesAnExistingAccountAndRotatesItsCredentialsWithoutCreatingAnother` | ✅ |
| Admin bypasses membership and reads every project; a User reads only shared projects and cannot change the loop | `ProjectAuthorizationTests.Admin_ReadsEveryProject_WhileAMemberReadsOnlySharedOnes` | ✅ |
| A forged project or run id is 404 for project reads, run reads, review decisions and service-level task writes; no task row is created | `ProjectAuthorizationTests.ForgedProjectAndRunIds_AreRejectedWithoutLeakingTheProject` | ✅ |
| `CanReview` gates review decisions: a reader gets 403 and sees `CanDecide=false`, a reviewer and an admin reach the coordinator; a member can create a task | `ProjectAuthorizationTests.CanReview_GatesReviewDecisions_AndMembershipGatesTheTaskService` | ✅ |
| A member submits a task to its project through the real HTTP surface; the project and creator are persisted and the task is queued `Ready` | `ProjectAuthorizationTests.Member_SubmitsATaskThroughTheHttpSurface_AndTheProjectAndCreatorArePersisted` / `TaskServiceTests.CreateAsync_RecordsTheAuthenticatedCreatorAndTheProject` | ✅ |
| The member task form renders title, description, acceptance criteria, role, priority and budget, has no project field and submits the active project plus the creator through `ITaskService` | `SubmitTaskDialogTests.Form_SubmitsTheActiveProjectAndTheFieldsThroughTheTaskService` | ✅ |
| A non-member cannot create or read a project task over HTTP; a member cannot write to another project, while an admin can submit anywhere | `ProjectAuthorizationTests.Member_SubmitsATaskThroughTheHttpSurface_AndTheProjectAndCreatorArePersisted` / `ForgedProjectAndRunIds_AreRejectedWithoutLeakingTheProject` | ✅ |
| `CanReview` gates approve, reject **and request changes** for a member; an admin can always decide | `ProjectAuthorizationTests.CanReview_GatesReviewDecisions_AndMembershipGatesTheTaskService` | ✅ |
| Request changes over HTTP and in the review panel records feedback, returns the task to `Ready` and keeps the worktree; blank feedback is validation and changes nothing | `ReviewApiTests.RequestChanges_ReturnsReadyAndPersistsFeedbackThroughTheHttpSurface` / `ReviewDecisionServiceTests.RequestChanges_RequeuesWithFeedbackAndRecordsTheDecisionKind` / `RequestChanges_WithoutFeedback_IsValidationAndChangesNothing` / `ReviewPanelRenderingTests.RequestChanges_RequeuesWithFeedbackAndRendersTheDecision` | ✅ |
| The project directory and settings read return only shared projects; a member cannot update another project's settings | `ProjectAuthorizationTests.ProjectDirectoryAndSettings_HideAnotherProjectsData` | ✅ |
| Membership sharing and revocation is administrator-only; the unique user/project row is updated, not duplicated, and revocation removes access | `ProjectAuthorizationTests.MembershipService_SharesAndRevokes_OnlyForAnAdministrator` | ✅ |
| Administrator user list is paginated, includes each account's project memberships, and the JSON never carries a password hash or security stamp | `AdminUserServiceTests.ListAsync_PagesUsersWithTheirProjectMembershipsAndAudit` and `AdminUserApiTests.UserIsForbiddenAndAdminListsPromotesAndDeactivates` | ✅ |
| An administrator can promote and demote accounts, but the last active administrator cannot be demoted; the change and actor are persisted | `AdminUserServiceTests.SetRole_PromotesAndDemotes_ButTheLastActiveAdminCannotBeDemoted` and `AdminUserApiTests.UserIsForbiddenAndAdminListsPromotesAndDeactivates` | ✅ |
| Deactivating an account revokes sign-in and keeps its memberships, tasks and project history; the last active administrator cannot be deactivated | `AdminUserServiceTests.SetActive_DeactivatesWithoutDeletingHistory_AndProtectsTheLastAdmin` | ✅ |
| Project sharing accepts an email, reports a malformed or unknown address safely, keeps one row for a duplicate grant, toggles `CanReview` and records the actor/timestamp | `AdminUserServiceTests.ProjectMembership_GrantsByEmail_TogglesCanReviewAndKeepsOneRow` | ✅ |
| The project list and settings surface a newly granted project for the member immediately and hide it after revocation | `AdminUserServiceTests.ProjectDirectory_ShowsTheProjectAfterAGrant_AndHidesItAfterRevocation` | ✅ |
| A regular user cannot list users, change roles, deactivate accounts or share projects through either the service or the HTTP API | `AdminUserServiceTests.ARegularUser_CannotListRolesOrShareProjects` and `AdminUserApiTests.UserIsForbiddenAndAdminListsPromotesAndDeactivates` | ✅ |
| The project People panel renders the email share form, grants access, toggles `CanReview` through the rendered button and revokes; the audit timestamp and actor are visible | `ProjectMembershipPageTests.SettingsPage_AdminGrantsByEmail_TogglesCanReviewAndRevokes` | ✅ |
| The administrator page and its navigation link render for an Admin, while a User gets the forbidden panel and no user rows or data | `AdminUserApiTests.AdminUsersPage_IsHiddenFromAUser_AndRendersTheRealManagementPathForAnAdmin` and `ProjectMembershipPageTests.SettingsPage_RegularUserSeesTheForbiddenPanelWithoutPeopleControls` | ✅ |
| Disabled bootstrap leaves the account table empty | `AdminBootstrapTests.DisabledBootstrap_LeavesTheAccountTableEmpty` | ✅ |
| Bootstrap fails startup instead of booting without an administrator when the database is unreachable | `AdminBootstrapTests.Bootstrap_StopsStartupWhenTheDatabaseIsUnavailable` | ✅ |
| Account migration preserves old project/task rows and bootstrap assigns ownership | `AccountMigrationTests.AccountMigration_PreservesExistingProjectsAndTasksAndBootstrapAssignsOwnership` | ✅ |
| The EF model still matches the latest merged migration snapshot, including the auth, localization, worker-hardware, remediation-chat and project-membership changes, so the combined migration chain cannot drift | `AccountMigrationTests.Model_MatchesTheLatestMigrationSnapshot` | ✅ |
| The project-membership migration creates the unique user/project key and audit columns | `AccountMigrationTests.Model_MatchesTheLatestMigrationSnapshot` | ✅ |
| The account-administration migration adds the deactivation and role-change audit columns and their self-referencing actor keys | `AccountMigrationTests.Model_MatchesTheLatestMigrationSnapshot` | ✅ |
| Machine maintenance surface returns 401 without its deployment key | `AuthWebTests.AnonymousRequests_ReachOnlyAuthHealthAndStaticAssets` and `MaintenanceApiTests` | ✅ |
| The MCP machine surface returns its own 401 instead of a login redirect and accepts its bearer token without the app cookie | `AuthWebTests.McpMachineSurface_Returns401InsteadOfALoginRedirect_AndAcceptsItsOwnToken` | ✅ |
| An MCP path that overlaps an app or framework route is rejected at startup | `AtriumMcpAuthTests.McpPathOverAnAppRoute_IsRejectedAtStartup` | ✅ |
| Every real page route derived from the `@page` directives, including `/office-preview` and the board root, is reserved and rejected as the MCP path | `AtriumMcpAuthTests.McpPathOverEveryRealPageRoute_IsRejectedAtStartup` | ✅ |
| Platform maintenance restarts a loop stopped on `OpenCodeUnavailable`/`UnexpectedError`/`MaxAttempts` only when its last terminal runs are `LeaseExpired`/`Infrastructure`; a success or a non-infrastructure failure keeps it stopped with the typed reason | `PlatformMaintenanceCoordinatorTests.InfrastructureStopWithInfrastructureRuns_RestartsAndAuditsOnce` / `InfrastructureStopWithoutInfrastructureRuns_StaysStopped` | ✅ |
| Platform maintenance restarts a `QueueEmpty` loop only when claimable work exists; an empty project is an idle wait with no audit | `PlatformMaintenanceCoordinatorTests.QueueEmptyWithClaimableWork_Restarts` / `QueueEmptyWithoutWork_IsAnIdleWaitWithNoAudit` | ✅ |
| A genuine `RepeatedFailure`, `NoProgress`, budget, deadline or review-merge gate stays stopped with its typed reason and a single audit row; repeated ticks do not duplicate it | `PlatformMaintenanceCoordinatorTests.RepeatedFailureGate_StaysStoppedWithTypedReasonAndDoesNotDuplicateTheAudit` / `NoProgressGate_StaysStoppedWithTypedReason` / `OtherSafetyGates_StayStoppedWithTheirTypedReason` / `ReviewMergeFailureWithNoClaimableWork_IsAttentionNotARestart` | ✅ |
| A deliberate human stop stays stopped as a neutral `StoppedByHuman` state with its typed reason: no restart, no attention banner, no API attention reason and no audit row across repeated ticks | `PlatformMaintenanceCoordinatorTests.HumanStop_StaysStoppedAsANormalStateWithoutAttentionOrAudit` | ✅ |
| A paused loop with claimable work stays `Paused` and writes no audit row on either the first or a repeated tick | `PlatformMaintenanceCoordinatorTests.PausedLoopWithClaimableWork_StaysPausedAndWritesNoAuditOnEveryTick` | ✅ |
| Platform maintenance covers every active project with a default worker or an agent override, and leaves a project with no worker untouched | `PlatformMaintenanceCoordinatorTests.TwoActiveWorkerProjects_AreBothCoveredInOnePass` / `AProjectWithoutAWorker_IsNotTouched` | ✅ |
| Stale worker commands fail once with `WorkerOffline` or `CommandLeaseExpired`, write one recovery audit row and leave a live worker's pending command alone | `PlatformMaintenanceCoordinatorTests.StaleCommands_FailWithTypedReasonsOnceAndLeaveALiveWorkerAlone` | ✅ |
| Worker health reports the build commit and heartbeat age, and distinguishes online, stale, offline, never-seen and revoked workers | `WorkerHealthPolicyTests.Classify_UsesTheOnlineAndStaleWindows` / `Classify_DistinguishesNeverSeenAndRevoked` / `WorkerRegistryServiceTests.HeartbeatAsync_PersistsTheBuildCommitAndReportsHeartbeatAgeAndStaleState` | ✅ |
| The worker heartbeat carries the real build commit and version, and the board/API surface them next to heartbeat age and stale/offline state | `WorkerRuntimeLivenessTests.WorkerRuntime_HeartbeatReportsTheBuildCommitAndVersion` / `WorkersPageRenderingTests.Page_RendersRegisteredWorkersAndCreatesAndRevokesAWorker` / `LoopPanelRenderingTests.RunningLoop_RendersWorkerHealthWithBuildCommitAndStaleState` / `LoopWorkerShareResponseTests.From_ProjectsThePlatformHealthAndWorkerBuildEvidence` | ✅ |
| The stale warning window follows the worker's reported heartbeat interval (3× with a 90 s floor), so a 120 s worker is online between beats and the board/API persist the reported interval | `WorkerHealthPolicyTests.Classify_DerivesTheStaleWindowFromTheReportedHeartbeatInterval` / `WorkerRegistryServiceTests.HeartbeatAsync_PersistsTheIntervalAndDoesNotMarkASlowWorkerStale` / `PlatformMaintenanceCoordinatorTests.WorkerHealth_UsesTheReportedHeartbeatIntervalInsteadOfTheDefaultWindow` / `WorkerRuntimeLivenessTests.WorkerRuntime_HeartbeatReportsTheBuildCommitAndVersion` | ✅ |
| Only the `NeedsAttention` disposition raises the attention banner and API reason; an idle `QueueEmpty` wait, a human/deploy pause and a deliberate human stop render as normal states with no attention reason | `PlatformMaintenanceCoordinatorTests.QueueEmptyWithoutWork_ReportsAwaitingWorkWithoutAttentionOrReason` / `PausedLoop_ReportsPausedWithoutAttentionOrReason` / `HumanStop_StaysStoppedAsANormalStateWithoutAttentionOrAudit` / `LoopWorkerShareResponseTests.From_DoesNotProjectAnAttentionReasonForIdlePausedOrHumanStoppedLoops` / `LoopPanelRenderingTests.IdleQueueEmptyLoop_RendersAwaitingWorkWithoutAnAttentionBanner` / `PausedLoop_RendersPausedWithoutAnAttentionBanner` / `HumanStoppedLoop_RendersTheNeutralStateWithoutAnAttentionBanner` / `RepeatedFailureLoop_RendersTheAttentionBannerWithHumanLabels` | ✅ |
| The platform health and board status reads are non-writing: a project without a loop row is treated as `Stopped`, no row is inserted by a board render, and the panel says no row is recorded instead of inventing a timestamp or actor | `PlatformMaintenanceCoordinatorTests.GetProjectHealth_ForAProjectWithoutALoopRow_DoesNotCreateOne` / `LoopControlServiceTests.GetStatus_ForAProjectWithoutALoopRow_ReadsStoppedWithoutInsertingOne` / `LoopPanelRenderingTests.ProjectWithoutALoopRow_RendersExplicitNoRowStateInsteadOfAFakeTimestamp` | ✅ |
| The `/workers` page renders the stale and offline health badges with their amber/red tone and the persisted heartbeat age | `WorkersPageRenderingTests.Page_RendersAStaleWorkerWithTheAmberBadgeAndHeartbeatAge` / `Page_RendersAnOfflineWorkerWithTheRedBadge` | ✅ |
| The hosted maintenance timer runs the coordinator on its interval, recovers each covered project once and survives a tick that throws instead of taking the host down | `PlatformMaintenanceServiceTests.ExecuteAsync_RecoversOnTheFirstTickAndRepeatsIdempotentlyOnTheNextTick` / `ExecuteAsync_WhenATickThrows_KeepsTheHostAliveAndStopsCleanly` | ✅ |
| The loop-recovery audit row is committed in the same transaction as the start: a failed audit insert rolls the transition back, an existing key still starts the loop without duplicating the row, and a repeated tick writes nothing | `ProjectLoopStoreTests.StartWithAudit_CommitsTheRecoveryTransitionAndItsAuditRowTogether` / `StartWithAudit_WhenTheAuditInsertFails_RollsTheStartBack` / `StartWithAudit_WhenTheRecoveryAuditAlreadyExists_StillStartsWithoutDuplicatingIt` | ✅ |
| Worker health labels and heartbeat ages come from the UI catalog, so the stale/offline badges and the loop panel render Czech copy instead of hardcoded English | `WorkersPageRenderingTests.Page_RendersCzechHealthAndHeartbeatAgeFromTheCatalog` / `LoopPanelRenderingTests.RunningLoop_RendersCzechWorkerHealthAndHeartbeatAgeFromTheCatalog` / `QueueEmptyLoopWithClaimableWork_RendersReadyToRecover` | ✅ |
| Only the source-revision tail after `+` is a build commit; a plain informational version is reported as no commit | `WorkerHealthPolicyTests.ParseCommit_ReadsTheSourceRevisionTail` | ✅ |

See `docs/AUTH.md` for the password policy, cookie settings, bootstrap/recovery runbook and the
anonymous allowlist, and `docs/PROJECT_ACCESS.md` for the Admin/User roles, project membership,
`CanReview`, and the share/revoke runbook.

## 8. Localization and generated assets

The test assembly pins `CultureInfo.CurrentUICulture` to English in `TestCulture` (a module initializer), so a host whose OS or `DOTNET_CLI_UI_LANGUAGE` is Czech still gets deterministic English assertions. Localization tests set and restore the culture explicitly.

Supervisor-generated `StopDetail`/`Feedback` records (for example `RunLifecycle.cs`, `RunExecutor.cs`, `ReviewDecisionCoordinator.cs` and `SupervisorLoop.cs`) are persisted diagnostic prose, not catalog copy, and stay English. The board renders the catalog sentence for the blocked row and keeps the raw diagnostic only in `data-stop-detail`; the run detail still shows it under feedback as evidence. The review evidence notice and the reviewer error fallbacks follow the same rule: the visible line is catalog copy and the service text lives on `data-evidence-notice`, `data-review-summary` and `data-review-error`. The localization verification report lists the exact strings and the test that covers the board's visible path.

`wwwroot/js/office-pixel.js` is generated from `web/src/office-pixel.ts`; after changing a canvas label run `npm run build:js --prefix web` and keep the committed bundle in sync.

## 9. Project knowledge

Independently verified acceptance coverage for the knowledge store. These tests use
`DatabaseHarness`, `TemporaryDatabase`, the real service and API host, a fake embedding HTTP
handler and `HtmlRenderer`; they do not reuse the implementation's unit tests.

| Behaviour | Test(s) | Status |
|---|---|---|
| Two agents of the same role in one project receive the same role guideline; another role does not | `KnowledgeServiceTests.RoleGuideline_IsSharedByTwoAgentsOfTheSameRole` | ✅ |
| Project knowledge reaches the builder, reviewer and orchestrator prompts through the real renderers | `KnowledgeServiceTests.ProjectKnowledge_ReachesBuilderReviewerAndOrchestratorPrompts` | ✅ |
| The real executor loads the approved role and project knowledge into the persisted builder prompt and records both citations for the run | `RunExecutorKnowledgeIntegrationTests.Execute_BuilderPromptCarriesApprovedKnowledgeAndPersistsCitations` | ✅ |
| The real review gate loads project knowledge and the reviewer role guideline into the reviewer prompt and persists the reviewer citation | `RunExecutorKnowledgeIntegrationTests.ReviewGate_PromptCarriesProjectKnowledgeAndReviewerRoleGuideline` | ✅ |
| Caps hold at 4 KB per scope and 8 KB total, ordering is stable across builds, and an explicit truncation marker is present | `KnowledgeServiceTests.Caps_AreEnforcedPerScopeAndTotal_WithStableOrderingAndExplicitMarker` | ✅ |
| Citations are persisted once per run, read back with title/excerpt, and therefore visible as evidence on the run detail page | `KnowledgeServiceTests.Citations_ArePersistedOnceAndReadBackInOrder` and `KnowledgeRunDetailRenderingTests.RunDetail_RendersPersistedKnowledgeCitations` | ✅ |
| Cross-project reads and writes are refused, API ids from another project return 404, and an instruction-shaped foreign body never enters a prompt | `KnowledgeServiceTests.CrossProject_ReadsWritesAndPromptInjection_AreRefused` and `KnowledgeApiTests.CrossProjectDocumentIdsAndAnonymousCalls_AreRefused` | ✅ |
| A proposal stays inactive until a human approves it; an agent actor cannot approve, reject or edit active knowledge and the row stays unchanged | `KnowledgeServiceTests.ProposedKnowledge_IsInactiveUntilHumanApproval_AndAgentsCannotActivateIt` | ✅ |
| A past `ReviewAfter` marks a guideline stale; a superseding revision keeps both rows in history and only the active one reaches the prompt | `KnowledgeServiceTests.StaleReviewAfter_SupersedeAndHistory_AreTracked` | ✅ |
| A body that looks like a credential is rejected on propose and on edit; no row is written and the stored body is unchanged | `KnowledgeServiceTests.SecretBearingBodies_AreRejectedOnProposeAndEdit` | ✅ |
| The proposal inbox lists, approves and rejects through the real HTTP API; history, search and document reads reflect the decision | `KnowledgeApiTests.ProposalInbox_ListsApprovesAndRejectsThroughTheRealApi` | ✅ |
| Activation and an active edit both call the embedding provider and update the content hash; a disabled or unreachable provider records `Unavailable` and search falls back to full-text | `KnowledgeServiceTests.ActiveEditAndActivation_Reembed_AndProviderFailureFallsBackToFullText` | ✅ |
| A brand-new database applies the `AddKnowledge` migration and persists knowledge documents and citations with every column | `KnowledgeMigrationTests.FreshDatabase_AppliesTheKnowledgeMigrationAndPersistsBothTables` | ✅ |
| A run without citations renders no knowledge section | `KnowledgeRunDetailRenderingTests.RunDetail_WithoutCitations_DoesNotRenderKnowledgeSection` | ✅ |
| An anonymous knowledge API caller returns 401; a member without `CanReview` cannot approve | `KnowledgeApiTests.CrossProjectDocumentIdsAndAnonymousCalls_AreRefused` | ✅ |

## 10. Knowledge domain and curation

The knowledge slice is exercised by `KnowledgeSchemaTests` (fresh database migration and catalog
assertions) and `KnowledgeCurationServiceTests` (the real EF service against PostgreSQL). The
service never exposes a row from another project: every method takes the project id and filters on
it before returning or mutating anything.

| Feature | Test | Status |
|---|---|---|
| A fresh `MigrateAsync` applies `AddKnowledgeCuration` with no pending migrations and the expected project FK, check constraint, jsonb tags, generated tsvector + GIN index, project-only active title fence and conditional pg_trgm index | `KnowledgeSchemaTests.FreshDatabase_AppliesKnowledgeMigrationWithoutPendingMigrations` | ✅ |
| The EF model matches the merged migration snapshot after the knowledge tables are added | `KnowledgeSchemaTests.Model_MatchesTheLatestKnowledgeMigrationSnapshot` | ✅ |
| A proposal persists `Proposed`, content hash, a created version row and an audit row; active list, search and active-get exclude it | `KnowledgeCurationServiceTests.Propose_PersistsProposedAndActiveLookupsExcludeIt` | ✅ |
| Project A cannot read, get, list, search, edit, approve or write project B's entries | `KnowledgeCurationServiceTests.ProjectA_CannotReadWriteOrListProjectBEntries` | ✅ |
| Role scope requires a role id, project scope rejects one, and a role entry is unique per project + role at the service and database fence | `KnowledgeCurationServiceTests.RoleEntry_RequiresRoleId_AndIsUniquePerProjectAndRole` | ✅ |
| Two roles in one project may each hold an active entry with the same title; dedupe is per role, not per project title | `KnowledgeCurationServiceTests.SameTitleRoleEntries_ForDifferentRoles_BothBecomeActive` | ✅ |
| Search finds active entries by query and honours scope/role filters while excluding proposed, superseded and archived rows | `KnowledgeCurationServiceTests.Search_ReturnsOnlyMatchingActiveEntries_AndAppliesScopeAndRoleFilters` | ✅ |
| Editing an active project entry appends an immutable version row, increments the version and writes the edited audit fields | `KnowledgeCurationServiceTests.EditActiveEntry_AppendsVersionAndUpdatesAuditFields` | ✅ |
| A review-capable project member can approve a role entry; a non-reviewer cannot | `KnowledgeCurationServiceTests.RoleApproval_ReviewerCapableMemberSucceeds_NonReviewerIsRefused` | ✅ |
| Project entries require an administrator or project owner, and the author cannot approve their own entry even as owner or admin | `KnowledgeCurationServiceTests.ProjectApproval_RequiresAdminOrOwner_AndRefusesAuthorSelfApproval` | ✅ |
| Archive and supersede retain rows, history and `SupersededById`, and remove the entry from active lookups | `KnowledgeCurationServiceTests.ArchiveAndSupersede_RetainRowsHistoryAndSupersededById` | ✅ |
| Supersede refuses a replacement that is not active, leaving the current entry unchanged | `KnowledgeCurationServiceTests.Supersede_RequiresAnActiveReplacement` | ✅ |
| A near-duplicate title in the same project/scope becomes a revision proposal; approving it supersedes the original without a second active entry | `KnowledgeCurationServiceTests.NearDuplicateTitle_ReturnsRevisionProposal_AndApprovalSupersedesTheOriginal` | ✅ |
| Repeating an identical proposal is idempotent, while changed content under the same title creates a new revision proposal | `KnowledgeCurationServiceTests.IdenticalProposal_IsIdempotent_ButChangedContentCreatesRevisionProposal` | ✅ |
| A body with a token or a private URL is rejected and nothing is persisted | `KnowledgeCurationServiceTests.BodyWithTokenOrPrivateUrl_IsRejected` | ✅ |
| Markdown is sanitized before it reaches the entry and version rows | `KnowledgeCurationServiceTests.Propose_SanitizesMarkdownBeforeStorage` | ✅ |

## 11. Independent temporary-boost runtime verification (2026-12-10)

This pass exercised duration, task-set, expiry, stop, worker caps, fair share, restart recovery and
authorization through a running ASP.NET Core host, the real HTTP surface and a fresh PostgreSQL 17
database. It deliberately used an **authenticated scripted OpenCode v2 HTTP worker**, not only the
in-process fake used by the unit tests, so a temporary externalist really claimed and completed a
queue task through the app's OpenCode adapter. The worker is protocol-faithful, requires HTTP Basic
auth and records every request and response; it is not a model-backed OpenCode server.

### Environment

- Application: `src/AgentAtrium.Web` in Development, `http://127.0.0.1:5188`, fresh database
  `agentatrium_verify4` in a PostgreSQL 17 container.
- Worker: registered with `POST /api/workers`, heartbeated with a hardware profile (16 logical / 8
  physical cores, 64 GiB RAM, `EffectiveSessionCapacity = 12`). The boost lane was reported as 8
  lanes first and then 12, so both a tight and a wide worker were exercised.
- OpenCode worker: `127.0.0.1:4199`, HTTP Basic auth enforced on every request, 12 s builder delay
  so a run could be in flight at a boost boundary. It implements create session, set agent/model,
  prompt, wait, messages, stats, diff, permissions, interrupt and the SSE endpoint. Requests were
  recorded to a JSONL log; the log shows `authorization: present` and only HTTP 200/204 for the
  verified runs.
- Seeded project: six permanent agents (Orchestrator, two Programmers, Designer, Reviewer, QA),
  `VerifyCommand = echo verified`, `RequireNonEmptyDiff` left at its default. Runs used the real
  `GitWorktreeService` worktree, commit and verify path.

### Running-app results

| Check | Result |
|---|---|
| Duration start and visible cap | With an 8-lane worker and six permanent agents, the preview and `POST /api/boost/{projectId}` both requested 4 and granted **1**, with the warning: `Capped at 1 of 4 externalist(s): the worker has 8 OpenCode lane(s), 1 reserved for review/live and 6 already used by the permanent roster and active boosts, leaving 1.` The start created `Externist 7` at desk 6 with `TemporaryBoostId` and the deadline. |
| Temporary claim and real run | Three Ready Programmer tasks were created at once. Milo, Sol and `Externist 7` each claimed one (`ClaimedAgentId` distinct); all three runs reached `Succeeded` with `VerifyExitCode = 0`, a real `verify-boost-output.txt` diff and distinct `OpenCodeSessionId`s (`ses_0001`–`ses_0003`). The temporary run is persisted with the temporary agent id. The three review sessions also authenticated and completed. |
| No createSession storm | The scripted worker recorded exactly one `POST /api/session` per claimed run (three at the same instant for the burst), all HTTP 200 and all authenticated. No 401, no 429, no 5xx and no create-session timeout appeared in the app or worker logs. The peak concurrent session count was 3 (two permanent programmers plus the one granted temporary externalist); the planner had granted only the one free temporary lane. |
| Worker cap under pressure | At 8 lanes, the preview for a further externalist granted **0**. With the 12-lane worker and all 11 work lanes used, `POST /api/boost/{projectId}` returned 400 with `Capped at 0 of 1 ...`. In the UI the dialog showed `0 of 0 free`, `0 extra slot(s)` and the **Start boost** button visible but disabled. No worker cap or per-boost limit was raised to hide a timeout. |
| Reviewer lane | Every preview reported `reviewerReservedLanes = 1`; the granted work lanes never included the reserve. Review sessions for the three runs were created after the builders and completed with HTTP 200/204 under the same authenticated worker. |
| Task-set snapshot | A task-set boost started with a three-task snapshot (`TaskSetSize = 3`, roles Programmer × 1). The three snapshot tasks were claimed (Milo, Sol, `Externist 7`). A priority-1 task created after the start stayed **outside** the jsonb snapshot and was later claimed only by a permanent agent. In a second wave, two non-snapshot fillers kept both permanent programmers busy while the temporary externalist was idle; a low-priority task outside the snapshot stayed `Ready` and was never claimed by the temporary agent. Marking the three snapshot tasks `Done` made the boost `Completed` at the next reaper pass, wrote `boost.completed` + `boost.cleaned`, and removed the externalist. |
| Deadline boundary and in-flight run | A duration boost's boundary was moved to `now + 3 s` after four tasks were claimed by Milo, Sol and the temporary externalist. The temporary run started at `23:15:31`, the reaper wrote `Expired` at `23:15:46` (`ExpiresAt = 23:15:37`), and the same temporary run finished `Succeeded` at `23:15:50`, after the boundary. Tasks created around the boundary stayed `Ready` until a permanent programmer freed; both were then claimed by permanent agents, never by the temporary one. The externalist was retained at high desk 100002 with `TemporaryUntil` at the expiry. |
| Stop now through the UI and API | The dialog's Stop now confirmation was rendered and confirmed; the API also served `POST /api/boost/{projectId}/stop?boostId=...`. Both wrote `Stopped` before cleanup, audited `boost.stopped` + `boost.cleaned`, released the desks and removed the externalists; a temporary externalist with run history was retained at desk 100000 with `TemporaryUntil`, off the permanent desks. |
| Restart recovery | The app process was killed while a project held an active duration boost with two externalists (desks 1 and 2). After restart against the same database the boost was still `Active`, the same two agent ids kept the same desks, and the project still held exactly three agents (one permanent + two temporary). No duplicate agent or desk was created. The restarted supervisor accepted a loop start and claimed the Ready task with the permanent agent; the persisted deadline then expired the boost and the two externalists were deleted. |
| Two projects with simultaneous boosts | Three projects shared the 12-lane worker: the six-agent project, a one-agent project B and a zero-agent project C, with Ready work in B and C. B's and C's previews reported fair-share limits 2 and 5; each requested 2 and both were granted 2. With both boosts active, the worker had 6 + 1 permanent agents and 4 temporary externalists, exactly all 11 work lanes, with the reviewer/live lane still reserved. A further request in either project then returned `Capped at 0 of 1 ...` with `workerAvailableSlots = 0`. Stopping both boosts removed their externalists and left B with one permanent agent and C with none. |
| Authorization | A normal project member with `Read` received 200 from `GET /api/boost/{projectId}` and 403 from preview, start and stop. The member's board HTML contained no `Temporary boost` action. Anonymous GET and POST calls all returned 401. The admin cookie started and stopped the boosts; the write routes were never available to the member. |
| Permanent surfaces | The six permanent rows were compared before and after: same ids, names, roles, desks and null `TemporaryBoostId`. The five role rows and their models were unchanged, `Projects.BudgetUsd` stayed `25.00`, and the settings page listed only Milo and Sol under Programmer with no externalist row. No permanent `AgentInstance` was inserted, renamed, re-roled, re-desk-ed or linked to a boost. Runtime cost on permanent agents is the normal cost of the runs they executed, not a boost mutation. |

### Automated fences (not claimed as running-app evidence)

The running-app pass is backed by these PostgreSQL/service tests; they are listed here so the two
kinds of evidence are not confused:

| Fence | Test |
|---|---|
| A temporary externalist claims beside a permanent agent through the real queue | `TemporaryBoostServiceTests.DurationBoost_ClaimsWithATemporaryExternalistWhileThePermanentAgentStaysUntouched` |
| Two projects with boosts keep their fair shares and the reviewer lane | `TemporaryBoostServiceTests.TwoProjectsWithDurationBoosts_KeepTheirFairSharesAndTheReviewerLane` |
| An active boost survives a process restart without duplicate agents or desks | `TemporaryBoostServiceTests.RestartRecovery_KeepsAnActiveBoostAndDoesNotDuplicateAgentsOrDesks` |
| Stop-now is audited and an in-flight run keeps its agent row | `TemporaryBoostServiceTests.StopNow_IsAudited_AndAnInFlightRunKeepsItsAgentRow` |

### Test-suite evidence on the final commit

`dotnet build AgentAtrium.slnx` — 0 errors. `dotnet test AgentAtrium.slnx --no-build` — **2228
passed, 0 failed, 0 skipped** (8 m 5 s), exit 0. The run used the final code of this verification;
the only edits after it are documentation. It includes the restored sibling-baseline drain test,
the temporary-boost service/API/planner/auto/flow/rendering suites and the member/anonymous
authorization assertions. The working tree was clean of code changes during the run.

### Evidence screenshots

Eight 1440 x 900 screenshots are in `.agentatrium/evidence/` with captions in `manifest.json`:

- `board-duration-boost-1440.png` — capped duration boost, TEMP chip and cap warning.
- `office-duration-boost-1440.png` — the same externalist on a real office desk.
- `board-taskset-active-1440.png` — task-set card with snapshot progress.
- `boost-dialog-zero-grant-1440.png` — zero free work lanes, Start button visible and disabled.
- `boost-dialog-taskset-ready-1440.png` — Task set mode with a two-task snapshot and enabled Start.
- `boost-stop-confirm-1440.png` — Stop now confirmation.
- `board-after-expiry-1440.png` — honest end state: six permanent agents, no temporary card.
- `office-after-expiry-1440.png` — honest end state: no TEMP desk.

Supporting raw artifacts in the same folder:

- `worker-requests-runtime.jsonl` — the authenticated worker's request/response log, including
  `POST /api/session` for `Externist 7 · Real expiry task 3`,
  `Externist 7 · Boundary run task 3` and `Externist 7 · Task-set snapshot task 3`, with
  `authorization: present` and HTTP 200.
- `claim-rows.txt` — persisted task/run/agent rows with the temporary flag and session ids.
- `boost-events.txt` — the persisted boost rows and the `boost.*` audit ledger.
- `permanent-roster-diff.txt` — the before/after permanent roster comparison (empty diff).
- `duration-start.json`, `fair-share-preview-b.json`, `fair-share-preview-c.json`,
  `fair-share-start-b.json`, `fair-share-start-c.json` and `fair-share-zero-after-b.json` — the
  raw preview/start responses behind the cap-and-fair-share rows.

### Residual finding

No blocking gap was found in the duration, task-set, expiry, stop, worker-cap, fair-share, restart
or authorization paths above. One cosmetic empty-state defect remains: a task-set preview with no
claimable task returns a failed preview whose `Mode` falls back to `Duration` and whose worker
source falls back to the default 8 lanes, so the dialog briefly reads "Duration mode" and
`8 lanes (default)` beside the correct "No claimable task exists to snapshot." message. The Start
button is correctly disabled and no session is opened; this does not affect a boost with a real
snapshot and is recorded here as a follow-up rather than hidden.

The scripted worker is not a model-backed OpenCode server: provider latency, model errors and
token/cost variance were not exercised in this pass. The app's own protocol path (create session,
agent/model selection, prompt, wait, message, stats, diff and review session) was exercised
end-to-end and every request was authenticated. This limitation is stated so the evidence is not
overread as a model-quality test.
