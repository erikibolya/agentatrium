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
- one database per xUnit collection on that container, so a parallel collection cannot truncate another collection's rows; the heaviest database classes are distributed across the `postgres-a` to `postgres-d` collections (each with its own collection fixture and database on the same container), so a full suite's serial `postgres` critical path stays short enough for two concurrent full suites to finish inside the verify budget;
- `PostgresFixture.InitializeAsync` applies migrations with `db.Database.MigrateAsync()` before the first test;
- `CreateRetryingDbContext()` / `CreateRetryingFactory()` produce contexts with the production `EnableRetryOnFailure(3, 2s, null)` policy, so a test can prove that a user-initiated transaction runs through `Database.CreateExecutionStrategy()`;
- `ResetAsync()` builds `TRUNCATE ... RESTART IDENTITY CASCADE` from every table mapped by `AtriumDbContext` (no hard-coded list) and runs it before every test.

Database tests require Docker. There is no skip path: when Docker is not running the tests fail and the run is blocked rather than silently green.

`DS-07` and `DS-10` also require Docker. They start a real container with `--network none`, a read-only root, a read-only sanitized source snapshot, a non-root user and CPU/memory/pid limits. `DS-07` builds and renders the two-variant fixture inside that container, so the normal render path is proven under the real boundary. `DS-10` runs the containment probe inside the container and actively attempts an outbound socket, a source-tree write, a host-file read and a secret environment lookup; every attempt must be denied. The source mount is a host-side snapshot that already excludes `.git`, `.env`, `appsettings*.json`, `secrets.json` and signing material, and the adapter refuses plain process isolation unless `DesignStudio:AllowUnsandboxedRenderer` is explicitly true. Without Docker the tests fail instead of claiming containment from configuration alone.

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

### Parallel isolated suites and the two concurrency limits

One worker can serve several coding runs and several full test suites at the same time. The two
limits are separate and visible on `/workers`:

- **Agent runs / OpenCode sessions** — `WorkerHardwareCapacity.EffectiveSessions`, the operator
  cap. It may use the full hardware recommendation (up to 12) and answers "how many runs may start".
- **Full test/verify suites** — `WorkerTestSuiteCapacity.EffectiveOrDefault`, the separate suite
  lane width. The conservative default is 2 and the recommended range is 2-4; the hardware maximum
  is never the default. Lowering it never reduces coding parallelism. `WorkerCommandLanes` routes a
  `command.run` carrying `fullTestSuite` to the `TestSuite` lane. The server claim SQL mirrors that
  flag (`command.run` with `PayloadJson -> 'fullTestSuite' = true` maps to `TestSuite`) so the lane
  pre-filter does not drop a suite command before the post-lock `WorkerCommandLanes.Resolve` check,
  which remains authoritative. The worker may still claim the
  command (the server marks it Running), but the lane queues it until one of its consumers is free,
  so only the configured number of suites executes at once.
  `WorkerCommandServiceTests.FullTestSuiteCommandRun_ClaimsOnlyOnTheTestSuiteLane` proves the claim:
  the row stays Pending when only `CommandRun` is advertised (a regular `command.run` still claims
  there), and is claimed once only the `TestSuite` lane is advertised.

`ParallelTestSuiteIsolationTests.TwoFullSuites_RunConcurrentlyInSeparateWorktrees_AndBothPass` proves
isolation end to end. It locates the current worktree source root, copies the source tree (without
`.git`, `.env`, `.agentatrium`, `bin`, `obj`, `node_modules` or `TestResults`) into two independent
temporary worktree roots under one temporary root, asserts the copies have distinct roots and no
prebuilt test `bin` or `obj`, and starts two real `dotnet build AgentAtrium.slnx` processes (with
shared compilation disabled and the outer build's source revision stamped when available) before
awaiting either. Each copy restores and builds the whole solution in its own worktree, so every
project's `bin` and `obj` are created under that copy; both builds must exit with code 0. Then the
test starts two real `dotnet test AgentAtrium.slnx --no-build` processes before awaiting either,
each with its own temp directory and probe output path. The filter excludes only the recursive
isolation test method itself
(`FullyQualifiedName!~AgentAtrium.Tests.Worker.ParallelTestSuiteIsolationTests.TwoFullSuites_RunConcurrentlyInSeparateWorktrees_AndBothPass`).
Each child writes
a TRX result; the test asserts both child processes exit with code 0, both suites ran the same
number of tests (more than a probe-only count), passed every test with zero failures or
not-executed tests, did not run the isolation test recursively and did run the probe.
`ParallelSuiteIsolationProbeTests` queries its migrated database and reports the worktree root, bin
and obj output paths, testhost process id, PostgreSQL container id, database name, temp directory,
assembly path and project count it actually used. The test asserts both runs used worktree roots
equal to their own copy, distinct from each other and from the source checkout, and under the
two-suite temporary root; distinct non-empty bin and obj output paths rooted in their own copy with
`project.assets.json` in each obj and `testhost.dll` in each bin; distinct assemblies in their own
copy; distinct testhost process ids that are neither the outer test process nor either `dotnet
test` process id; distinct non-empty PostgreSQL container ids and distinct `atrium_test_` database
names with a zero project count; and temp directories equal to the two dedicated directories,
distinct from each other and from the shared global temp directory, and under the two-suite
temporary root. Each test process starts its own container and database; two suites therefore
never share source, `bin`, `obj`, a testhost, a database or a temp directory. Both builds and both
test processes start as pairs before awaiting either; each phase and its output streams are bounded
by a generous timeout that kills only those two process trees and reports the captured output if
either build or suite stalls. The child test environment disables shared compilation, MSBuild node
reuse and the MSBuild server, and those build-isolation variables pass through the command runner
allow-list so nested builds started by tests (for example the real design renderer) stay isolated
too. Cleanup sweeps testhosts only inside the two temporary worktree roots and deletes only the
two-suite temporary root. No global process kill is used; the isolation test stays in its
non-parallel xUnit collection and uses no lock file or cross-process mutex.

`WorkerRuntimeLivenessTests.FullSuiteLane_QueuesUnderItsOwnCap_WhileFourCodingRunsStayActive` proves
the scheduler side: four OpenCode runs stay active while only `TestSuiteConcurrency` suites execute;
the extra suites wait in the lane. `WorkersPageRenderingTests` proves both numbers render, that the
suite cap defaults to 2, and that raising it to 4 leaves the two-session coding cap unchanged.
`HeartbeatAsync_StoresTheReportedFullSuiteCapSeparatelyFromSessions` and
`SetTestSuiteCapacityOverride_ChangesOnlyTheSuiteCapAndNeverTheSessionCap` cover the persistence and
override race. `Heartbeat_AppliesTheServerSuiteCapButReportsTheWorkerDefault` proves the worker
reports its configured suite default even while an operator override widens the live lane, so
clearing the override falls back to the worker default instead of feeding the widened value back.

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
| A claim blocked on the project worker advisory lock computes `StartedAt`/`LeaseUntil` after the wait, so the lease is live at commit | `WorkerSessionCapacityTests.TryClaim_ComputesTheLeaseAfterWaitingForTheWorkerAdvisoryLock` | ✅ |
| Claims are scoped to the project | `TaskQueueTests.TryClaim_IsScopedToTheRequestedProject` | ✅ |
| A dependent task waits while its dependency is Ready, Running, Review, Blocked or Cancelled and is claimed only after it is Done | `TaskQueueTests.TryClaim_DoesNotTakeATaskWhileItsDependencyIsNotDone` / `TryClaim_DoesNotTakeADependentTaskUntilItsReadyDependencyIsDone` | ✅ |
| Every dependency must be Done and a missing dependency never satisfies a task | `TaskQueueTests.TryClaim_RequiresEveryDependencyToBeDone` / `TryClaim_DoesNotTakeATaskWhoseDependencyIsMissing` | ✅ |
| Same-scope tasks claim oldest-first even when a newer task has higher priority, and never overlap while the earlier one is Running or Review | `TaskQueueTests.TryClaim_SameScopeClaimsOldestFirstEvenWhenTheNewerTaskHasHigherPriority` / `TryClaim_DoesNotTakeASameScopeTaskWhileAnEarlierOneIsRunningOrInReview` / `TryClaim_TwoConcurrentClaimersInOneScopeReceiveAtMostOneTask` | ✅ |
| Done, Blocked and Cancelled release the next same-scope task | `TaskQueueTests.TryClaim_AfterAnEarlierSameScopeTaskIsReleased_ClaimsTheNextTask` / `TryClaim_AfterAnEarlierSameScopeTaskIsBlockedByTheQueue_ClaimsTheNextTask` | ✅ |
| Tasks in different scopes remain claimable by two concurrent claimers | `TaskQueueTests.TryClaim_TasksInDifferentScopesAreClaimableByTwoConcurrentClaimers` | ✅ |
| A task that exhausted its attempts is not claimed | `TaskQueueTests.TryClaim_DoesNotTakeATaskThatExhaustedItsAttempts` | ✅ |
| A revoked or offline worker is not claimable; the same task is claimed once the worker is online again | `TaskQueueTests.TryClaim_RevokedOrOfflineWorker_IsNotClaimed` | ✅ |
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
| An expired task whose latest run is already Succeeded with a recorded commit moves to Review and resets the agent to Idle | `TaskQueueTests.RecoverExpired_WhenTheLatestRunSucceededWithACommit_TransitionsToReviewAndNeverRequeues` | ✅ |
| A recovered committed success writes the same `review.pending` marker and agent cost as a normal builder success, exactly once; a second recovery adds nothing | `TaskQueueTests.RecoverExpired_WhenTheLatestRunSucceededWithACommit_RecordsTheReviewPendingMarkerAndAgentCostOnce` | ✅ |
| A late lifecycle application after lease recovery finds the committed marker and is a no-op without a second cost | `RunLifecycleTests.Apply_SuccessAfterLeaseRecovery_FindsTheMarkerAndDoesNotAddTheCostAgain` | ✅ |
| An expired orchestrator goal whose latest run is Succeeded without a commit is requeued on the infrastructure budget instead of Review, and the next tick claims the new attempt | `TaskQueueTests.RecoverExpired_WhenTheLatestSucceededRunHasNoCommit_RequeuesTheOrchestratorGoalInsteadOfReview` | ✅ |
| Recovery expires pending approvals on the failed run | `TaskQueueTests.RecoverExpired_ExpiresPendingApprovalsOnTheFailedRun` | ✅ |
| Repeated lease expiry blocks with `InfrastructureFailed` and leaves the agent Idle | `TaskQueueTests.RecoverExpired_RepeatedLeaseExpiry_BlocksWithInfrastructureFailed` | ✅ |
| Lease recovery uses the configured infrastructure budget | `TaskQueueTests.RecoverExpired_UsesTheConfiguredInfrastructureBudget` | ✅ |
| Recovery leaves an agent that still has another active run untouched | `TaskQueueTests.RecoverExpired_DoesNotResetAnAgentWithAnotherActiveRun` | ✅ |
| Demo Running rows without a lease are untouched by recovery | `TaskQueueTests.RecoverExpired_LeavesDemoRunningTasksWithoutALeaseUntouched` | ✅ |
| Lease recovery is scoped to the project | `TaskQueueTests.RecoverExpired_IsScopedToTheRequestedProject` | ✅ |
| Recovery interrupts the recorded live session on the run's own worker and leaves the checkout reusable | `TaskQueueTests.RecoverExpired_InterruptsTheRecordedLiveSessionOnItsWorker` | ✅ |
| An unreachable session is recorded and marks the checkout `worktree.unsafe` for the next attempt | `TaskQueueTests.RecoverExpired_WhenTheInterruptFails_MarksTheWorktreeUnsafeForTheNextAttempt` | ✅ |
| Recovery never interrupts a run that was already terminal | `TaskQueueTests.RecoverExpired_DoesNotInterruptAnAlreadyTerminalRun` | ✅ |
| An orphan run with no recorded session is not interrupted and still marks its checkout unsafe | `TaskQueueTests.RecoverExpired_DoesNotInterruptWhenNoSessionWasRecorded_AndMarksTheRecordedWorktreeUnsafe` | ✅ |
| The worker router sends a recovered-run interrupt to the run's recorded worker | `WorkerOpenCodeRouterTests.InterruptRecoveredRun_SendsTheInterruptToTheRunsWorker` | ✅ |
| A retry after lease recovery removes the unsafe checkout and recreates it from the kept branch | `RunExecutorTests.Execute_Retry_AfterRecoveryMarkedTheWorktreeUnsafe_RemovesAndRecreatesIt` | ✅ |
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
| Pausing by working hours writes `PausedBySchedule` and keeps the deadline | `ProjectLoopStoreTests.PauseBySchedule_PausesARunningLoopWithTheScheduleReason` | ✅ |
| Resuming by working hours only resumes its own pause and shifts the deadline | `ProjectLoopStoreTests.ResumeBySchedule_OnlyResumesASchedulePauseAndShiftsTheDeadline` | ✅ |
| Keep-alive never restarts a schedule pause with work waiting | `SupervisorKeepAliveTests.RestartAsync_SchedulePauseWithWork_IsRespected` | ✅ |
| Working-hours calculator handles multiple windows, day masks, time zones and end-exclusive boundaries | `SupervisorScheduleCalculatorTests.*` | ✅ |
| Working-hours calculator merges overlapping windows and handles spring-forward/fall-back deterministically | `SupervisorScheduleCalculatorTests.OverlappingWindows_AreMergedAndDoNotProduceAFalseStop` / `SpringForward_*` / `FallBack_*` | ✅ |
| Working-hours validation rejects empty enabled schedules, bad times, overnight windows, an unknown zone and a hard stop | `SupervisorScheduleCalculatorTests.Validation_*` | ✅ |
| Scheduler starts a `QueueEmpty` loop inside a window and resumes its own pause | `SupervisorScheduleServiceTests.InsideWindow_*` | ✅ |
| Scheduler pauses a Running loop outside a window and leaves in-flight runs untouched | `SupervisorScheduleServiceTests.OutsideWindow_PausesRunningLoopAndLeavesTheInFlightRunAlone` | ✅ |
| Scheduler never overrides human/safety stops, maintenance or the disabled-schedule rules | `SupervisorScheduleServiceTests.*` | ✅ |
| Manual override holds a pause until it expires and Run now opens/resumes it | `SupervisorScheduleServiceTests.ManualOverride_*` / `TaskRunNowServiceTests.RunNowOutsideWorkingHours_*` | ✅ |
| Keep-alive and platform maintenance do not restart a queue-empty loop outside the working-hours window; the same loop starts inside the window | `SupervisorKeepAliveTests.RestartAsync_QueueEmptyWithWorkOutsideWorkingHours_StaysStopped` / `RestartAsync_QueueEmptyWithWorkInsideWorkingHours_Starts` / `PlatformMaintenanceServiceTests.RunTickAsync_OutsideWorkingHours_DoesNotRestartAQueueEmptyLoop` | ✅ |
| An enabled working-hours schedule with no readable window fails closed and keeps a queue-empty loop stopped | `SupervisorKeepAliveTests.RestartAsync_QueueEmptyWithAnEnabledScheduleAndNoWindows_StaysStopped` | ✅ |
| A member with `SubmitTask` but not `ManageLoop` can promote the task but cannot open a manual override or resume a schedule-paused loop | `TaskRunNowServiceTests.MemberRunNowOutsideWorkingHours_DoesNotCreateAnOverrideOrResumeTheLoop` | ✅ |
| Starting/resuming outside working hours writes the override; starting inside does not; Pause clears it | `LoopControlServiceTests.StartOutsideWorkingHours_*` / `StartInsideWorkingHours_*` | ✅ |
| Working-hours settings render, validate and persist through the real settings page | `ProjectSettingsServiceTests.UpdateScheduleAsync_*` / `SettingsPage_RendersThePersistedProjectAndSavesThroughTheRealFormMethod` | ✅ |
| Working-hours rows are one per project, jsonb and cascade with the project | `SupervisorScheduleSchemaTests.*` | ✅ |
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
| The reviewer claim is durable and single: concurrent passes over one database create one attempt/session/approval, a crash after the prompt resumes the recorded session, a stale lease is reclaimed in place, and an unresumable orphan is interrupted on the infrastructure budget | `ReviewGateTests.ReviewGate_ConcurrentPasses_CreateOneDurableAttemptSessionAndApproval` / `ReviewGateTests.ReviewGate_CrashAfterPrompt_ResumesTheDurableSessionWithoutDuplicatingIt` / `ReviewGateTests.ReviewGate_StalePendingAttempt_IsReclaimedInPlace` / `ReviewGateTests.ReviewGate_UnresumableOrphan_IsInterruptedAndChargedToTheInfrastructureBudget` | ✅ |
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
| A builder claim takes a durable budget reservation, and a second concurrent claim with no headroom waits instead of starting | `SupervisorLoopTests.ExecuteBuilderOnce_WithBudgetForOneRun_StartsTheSingleRunAndReservesIt` / `ExecuteBuilderOnce_WithTwoConcurrentClaimsAndBudgetForOne_StartsOnlyOneRun` / `ExecuteBuilderOnce_WithTwoConcurrentClaimsAndDailyBudgetForOne_WaitsOnTheDailyReservation` | ✅ |
| The reservation is released on failure and cancellation and when a task cap blocks the claim; lease recovery also drops a crashed run's reservation | `SupervisorLoopTests.ExecuteOnce_WhenTheRunEndsTerminal_ReleasesItsBudgetReservation` / `ExecuteOnce_WhenATaskCapBlocksTheClaim_ReleasesTheBuilderReservation` / `TaskQueueTests.RecoverExpired_ReclaimsTheTaskAndFailsTheOrphanRun` | ✅ |
| The live poll counts other in-flight builder reservations and raises its own reservation to the accrued cost | `RunExecutorTests.Execute_LiveBudget_CountsOtherInFlightBuilderReservations` | ✅ |
| The calculator adds reservations to the project and daily gates, stops at equality and leaves the task cap to the task's one run | `LoopBudgetCalculatorTests.ProjectReservation_IsAddedToTerminalSpendAndStopsAtEquality` / `ProjectReservation_BelowTheLimitLeavesTheGateOpen` / `DailyReservation_StopsAtEqualityAndNamesTheReservedAmount` / `Combined_TaskCapIgnoresABuilderReservationForTheSameRun` / `Combined_TaskCapStillWinsOverAnOpenProjectWithReservations` | ✅ |
| The budget reservation table and its claim/attempt index exist after migration | `QueueSchemaMigrationTests.MigrateAsync_OnAnEmptyDatabase_AppliesAllMigrationsWithoutPending` | ✅ |
| Reviewer cost is persisted per run and per reviewer session, counted by the project/daily/task gates and not charged when the builder already exhausted a budget | `ReviewGateTests.ExecuteOnce_ReviewerCost_CountsTowardTheProjectBudgetAndStopsTheNextTick` / `ExecuteOnce_WhenTheBuilderExhaustsTheProjectBudget_DoesNotStartTheReviewer` / `ExecuteOnce_WhenTheBuilderExhaustsTheTaskBudget_DoesNotStartTheReviewerAndBlocksOnlyTheTask` / `ReviewerCost_AccumulatesAcrossDistinctAttempts_AndARepeatedPassDoesNotDoubleCount` / `SupervisorLoopTests.ExecuteOnce_ProjectBudgetGate_IncludesReviewerCostOnTerminalRuns` / `ExecuteOnce_DailyBudgetGate_IncludesReviewerCostOnTodaysRuns` / `ExecuteOnce_ClaimedTaskAtItsOwnBudget_CountsReviewerCostFromTerminalRuns` / `RunExecutorTests.Execute_LiveBudget_CountsReviewCostFromAPriorTerminalRun` | ✅ |
| The review-cost migration backfills historical payload costs once per reviewer session | `QueueSchemaMigrationTests.ReviewCostMigration_BackfillsDistinctReviewerSessionCostsFromApprovalPayloads` | ✅ |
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
| The last `MaxConsecutiveFailures` task-attributable terminal failures stop with `RepeatedFailure` | `SupervisorLoopTests.ExecuteOnce_WithThreeLatestFailures_StopsWithRepeatedFailure` / `ExecuteOnce_EveryFailureStatusCountsTowardTheStreak` / `ExecuteOnce_WithThreeGenuineAgentFailures_StopsWithRepeatedFailure` | ✅ |
| Lease expiry and lease loss are infrastructure: three of them do not stop a running loop, and an already-stopped `RepeatedFailure` loop with only lease infrastructure history is restarted by platform maintenance | `SupervisorLoopTests.ExecuteOnce_WithThreeLeaseInfrastructureFailures_KeepsTheLoopRunning` / `PlatformMaintenanceCoordinatorTests.RepeatedFailureStopWithOnlyLeaseInfrastructureRuns_RestartsInsteadOfNeedingAttention` / `PlatformMaintenanceCoordinatorTests.RepeatedFailureStopWithOnlyLegacyLockedDllVerifyRuns_RestartsInsteadOfNeedingAttention` / `LoopMaintenancePolicyTests.RepeatedFailureWithInfrastructureHistory_RestartsOnTheInfrastructureBudget` | ✅ |
| An infrastructure-only failure streak (worker offline, worktree repair, locked DLL, timeout, lease loss) keeps the project loop Running; a legacy locked-DLL `VerifyFailed` streak with lower-case `msb3027` markers does too; a real `VerifyFailed` failure streak still stops it | `SupervisorLoopTests.ExecuteOnce_WithInfrastructureOnlyFailureStreak_KeepsTheLoopRunning` / `ExecuteOnce_WithLegacyLockedDllVerifyFailureStreak_KeepsTheLoopRunning` / `ExecuteOnce_WithThreeGenuineAgentFailures_StopsWithRepeatedFailure` | ✅ |
| An autonomy session's failure streak ignores infrastructure-shaped runs and keeps the session Running; real repeated failures still stop it | `AutonomySessionRunnerTests.Tick_WithInfrastructureOnlyFailureStreak_KeepsTheSessionRunning` / `Tick_AfterRepeatedFailures_StopsAndCreatesNoProposal` | ✅ |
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
| Run now raises one Ready task to priority 1 and due time, clears a stale lease, signals the supervisor and returns a typed result: Queued for an idle role, NeedsBoost with the role, BriefApprovalRequired for a Draft design, ResolveRequired for Blocked, AlreadyInProgress for Running/Review, and Boosted through the existing TaskSet boost without duplicating the task; the board side panel renders the choices and persists the result | `TaskRunNowServiceTests.ReadyTaskWithIdleRole_QueuesAtTopAndSignals` / `TaskRunNowServiceTests.ReadyTaskWithoutAnIdleRoleAgent_ReturnsNeedsBoostWithTheRole` / `TaskRunNowServiceTests.BacklogImplementationTask_ReturnsNotEligibleWithoutQueuingIt` / `TaskRunNowServiceTests.DraftDesignStudy_ReturnsBriefApprovalRequiredAndKeepsTheGate` / `TaskRunNowServiceTests.BlockedTask_ReturnsResolveRequiredAndDoesNotMove` / `TaskRunNowServiceTests.RunningTask_ReturnsAlreadyInProgressWithoutASecondRun` / `TaskRunNowServiceTests.BoostExternal_StartsOneTaskSetBoostForExactlyThisTask` / `RunNowBoardTests.ReadyTask_RunNowOffersFreeCapacityAndPersistsTheQueuedResult` / `RunNowBoardTests.DraftDesignTask_RunNowOffersTheBriefApprovalThenQueuesIt` / `RunNowBoardTests.BlockedTask_RunNowOffersResolveInsteadOfARun` | ✅ |
| A blocked task can be retried into the ready queue with a fresh agent budget and a `task.retried` event, without rewinding the monotonic claim sequence | `TaskRetryServiceTests.RetryBlocked_MovesTheTaskToReadyResetsTheBudgetAndEmitsTheEvent` / `RetryBlocked_LeavesTheIdleAgentUntouched` / `RetryBlocked_RefusesATaskThatIsNotBlockedAndLeavesItUntouched` / `RetryBlocked_Twice_IsAConflictInsteadOfADoubleRetry` / `RetryBlocked_ForAMissingTask_ReturnsARealError` | ✅ |
| A retried exhausted task is claimable at the next attempt and the next run insert does not collide with `ux_runs_task_attempt`; an infrastructure block also clears the infrastructure budget | `TaskRetryServiceTests.RetryBlocked_MakesAnExhaustedTaskClaimableAtTheNextAttempt` / `RetryBlocked_ClearsTheInfrastructureBudgetOnlyForAnInfrastructureBlock` | ✅ |
| Retry audits the old and new attempt counters and repairs a non-positive maximum so the retried row is claimable | `TaskRetryServiceTests.RetryBlocked_MovesTheTaskToReadyResetsTheBudgetAndEmitsTheEvent` / `RetryBlocked_RepairsANonPositiveMaximumSoTheRowIsClaimable` | ✅ |
| A retry starts a loop stopped by the repeated-failure gate, but never lifts a human stop, a budget gate or a deadline gate | `TaskRetryServiceTests.RetryBlocked_StartsALoopStoppedByTheRepeatedFailureGate` / `RetryBlocked_RespectsAHumanStopOnTheLoop` / `RetryBlocked_DoesNotLiftABudgetGate` / `RetryBlocked_DoesNotLiftADeadlineGate` | ✅ |
| A retry with guidance persists a sanitized note, the human actor and a pending flag, and audits both values in `task.retried` | `TaskRetryServiceTests.RetryBlocked_WithGuidance_PersistsSanitizedNoteActorAndPendingState` | ✅ |
| A retry with guidance on a task that has no run still persists the note, writes a durable audit row and does not invent a run row | `TaskRetryServiceTests.RetryBlocked_WithGuidanceAndNoRun_PersistsTheNoteWithoutInventingARun` | ✅ |
| A runless second retry with a note keeps both note generations and both human actors in the durable audit table | `TaskRetryServiceTests.RetryBlocked_SecondRetryWithANoteAndNoRun_KeepsBothGenerationsInTheDurableAudit` | ✅ |
| A retry without guidance keeps the old behavior and leaves the guidance columns empty | `TaskRetryServiceTests.RetryBlocked_WithoutGuidance_KeepsTheCurrentBehaviorAndLeavesGuidanceEmpty` | ✅ |
| Over-long guidance, guidance without readable text after control-character removal, and guidance from a non-human actor are rejected without touching the blocked task | `TaskRetryServiceTests.RetryBlocked_WithTooLongGuidance_IsRejectedWithoutTouchingTheTask` / `RetryBlocked_WithGuidanceThatHasNoReadableText_IsRejectedWithoutTouchingTheTask` / `RetryBlocked_WithGuidanceFromANonHumanActor_IsRejected` | ✅ |
| The guidance validator itself rejects blank and control-only notes, keeps ordinary text, caps length including the truncation ellipsis, caps again after redaction can expand the text, and redacts credential shapes including an authorization scheme value | `HumanGuidanceTests.Normalize_BlankInput_ReturnsNullSoARetryWithoutANoteIsUnchanged` / `Unusable_NoteWithoutReadableText_IsRejectedInsteadOfSilentlyDropped` / `IsUnusable_ReadableNoteWithControlCharacters_IsUsable` / `IsTooLong_IsMeasuredAfterTrimming` / `Normalize_CapsInputThatReachesItWithoutTheServiceLengthCheck` / `Normalize_RedactionCannotPushTheNoteOverTheLimitWhenTheInputWasAccepted` / `Normalize_RedactsCommonCredentialShapes` / `Normalize_KeepsOrdinaryDiagnosisTextIntact` | ✅ |
| A second retry with a note replaces the previous note and audits the old/new text, actor and timestamp; a retry without a note retains it | `TaskRetryServiceTests.RetryBlocked_SecondRetryWithANote_ReplacesThePreviousNoteAndAuditsBoth` / `RetryBlocked_SecondRetryWithoutANote_RetainsThePreviousNoteAndSaysSo` | ✅ |
| Guidance never lifts a budget gate | `TaskRetryServiceTests.RetryBlocked_WithGuidance_DoesNotLiftABudgetGate` | ✅ |
| A real `DapperTaskQueue` claim maps the persisted note, actor, timestamp and pending flag onto the claimed task, and that claim renders the advisory prompt section | `TaskQueueTests.TryClaim_MapsThePersistedRetryGuidanceOntoTheClaimedTaskAndPrompt` | ✅ |
| The prompt renders human guidance as a separate advisory section that cannot change acceptance, verify, review or budget rules, and redacts secrets | `TaskPromptRendererTests.Render_WithRetryGuidance_AddsAnIsolatedHumanAdviceSectionThatCannotBypassGates` / `Render_WithRetryGuidance_RedactsSecretsAndControlCharacters` / `Render_WithoutRetryGuidance_IsByteIdenticalToThePreGuidancePrompt` | ✅ |
| The executor renders pending guidance into the next prompt, applies it once, and still sends a successful run to Review; an already-applied note is not repeated | `RunExecutorTests.Execute_RetryWithGuidance_RendersItOnceAndStillPassesThroughReview` / `Execute_RetryAfterGuidanceWasApplied_DoesNotRepeatTheNote` | ✅ |
| Guidance telling the agent to skip verify still fails on the real verify command, so the verify gate is fenced behaviorally like review, plan validation and budget | `RunExecutorTests.Execute_RetryGuidanceCannotBypassVerify` | ✅ |
| The orchestrator prompt renders retry guidance as a separate advisory section that cannot change the goal, the plan schema or the output contract, and redacts secrets | `OrchestratorPromptRendererTests.Render_WithRetryGuidance_AddsAnIsolatedHumanAdviceSectionThatCannotBypassTheOutputContract` / `Render_WithoutRetryGuidance_IsByteIdenticalToThePreGuidancePrompt` / `Render_WithRetryGuidance_RedactsSecrets` | ✅ |
| A retried orchestrator goal with a pending note renders the note once, applies it on delivery, and an invalid plan is still rejected, so guidance cannot bypass plan validation | `RunExecutorTests.Execute_OrchestratorRetryWithGuidance_RendersItIntoTheNextPlanAndAppliesItOnce` / `Execute_OrchestratorRetryWithGuidance_CannotBypassPlanValidation` | ✅ |
| Retry guidance is consumed only after the prompt is delivered; a failed session start leaves it pending for the next claim instead of showing it as applied | `RunExecutorTests.Execute_CreateSessionFailureWithPendingGuidance_LeavesTheNotePendingForTheNextClaim` | ✅ |
| The dashboard projects the persisted retry guidance and its pending state onto the task card | `DashboardServiceTests.GetSnapshot_ProjectsTheBlockedStopReasonAndDetailOnTheTaskCard` | ✅ |
| The needs-attention panel shows the pending or applied note and a typed note reaches the retry service; a no-note retry still sends null | `HomeLiveRenderingTests.Home_BlockedTask_ShowsThePendingGuidanceAndSendsTypedGuidanceOnRetry` / `Home_BlockedTask_ShowsAnAppliedGuidanceNoteAsApplied` / `Home_BlockedTask_RendersNeedsAttentionWithTheStopReasonAndRetriesIt` | ✅ |
| The real board retry path shows the note after the task leaves Blocked: blocked → retry with guidance → Ready pending banner → real queue claim applies it → applied note on the row; a no-note retry renders no guidance | `RetryGuidanceBoardTests.RetryWithGuidance_ShowsPendingOnTheReadyTaskThenAppliedAfterAClaim` / `RetryWithoutGuidance_KeepsTheCurrentBehaviorAndShowsNoPendingBanner` | ✅ |
| An already-applied note retained through a later note-less retry keeps its applied state and the board labels it "applied to an earlier run", never claiming the most recent run received it | `RetryGuidanceBoardTests.RetryWithoutGuidance_AfterAnAppliedNote_RetainsItAndLabelsItAsAnEarlierRun` | ✅ |
| A retry note that has no readable text is rejected with a visible reason and writes no note or audit row; the plain Retry resolution still retries without a note even when text is typed | `RetryGuidanceBoardTests.RetryWithAnUnreadableNote_IsRejectedAndSaysWhyInsteadOfDroppingIt` / `RetryGuidanceBoardTests.TypedNoteWithThePlainRetryOption_StillRetriesWithoutANote` | ✅ |
| A Ready or Running task with pending guidance renders the pending banner outside the blocked panel; an applied note renders on the row and drops the banner | `HomeLiveRenderingTests.Home_ReadyTaskWithPendingGuidance_ShowsThePendingBannerOutsideTheBlockedPanel` / `Home_ReadyTaskWithAppliedGuidance_ShowsItOnTheRowAndDropsThePendingBanner` | ✅ |
| R-01: a budget, deadline, human-stop or human-paused block is protected and never calls Retry; a block with no run evidence escalates without spending a retry | `TaskRecoveryCoordinatorTests.ProtectedStop_IsSkippedAndNeverCallsRetry` / `BlockWithoutARun_EscalatesWithoutSpendingARetry` | ✅ |
| R-03: the same failure signature is refused by the service pre-check and by the unique `(TaskId, FailureSignature)` index, and never calls Retry a second time | `TaskRecoveryCoordinatorTests.SecondBlockWithTheSameSignature_IsRefusedAndNeverCallsRetryAgain` / `UniqueIndex_RejectsASecondRecoveryWithTheSameTaskAndSignature` | ✅ |
| R-06 (state): a malformed or oversized plan escalates, leaves the task blocked and spends no retry | `TaskRecoveryCoordinatorTests.MalformedPlan_EscalatesAndDoesNotCallRetry` / `OversizedPlan_EscalatesAndDoesNotCallRetry` | ✅ |
| R-08: the project auto-recovery kill switch and the per-task daily cap skip recovery without touching the task | `TaskRecoveryCoordinatorTests.ProjectKillSwitch_SkipsRecoveryAndLeavesTheTaskBlocked` / `DailyCap_SkipsRecoveryAfterTheConfiguredNumberOfRecoveries` | ✅ |
| R-10: a human Retry still works while a recovery is pending | `TaskRecoveryCoordinatorTests.HumanRetry_StillWorksWhileARecoveryIsPending` | ✅ |
| R-12: a normal unblocked task is skipped and unchanged by recovery | `TaskRecoveryCoordinatorTests.NormalTask_IsSkippedAndUnchanged` | ✅ |
| A valid retry plan resets the task with guidance, emits `recovery.created`, `recovery.plan_accepted` and `recovery.retry_requested`, and wakes the loop through `TaskRetryService` | `TaskRecoveryCoordinatorTests.ValidRetryPlan_ResetsTheTaskWakesTheLoopAndEmitsTheEvents` | ✅ |
| A remediate plan creates Programmer sibling tasks under the blocked task's parent, keeps the original blocked, and retries it only after every remediation is Done; a failed remediation escalates | `TaskRecoveryCoordinatorTests.RemediatePlan_CreatesSiblingTasksAndRetriesOnlyAfterTheyAreDone` / `FailedRemediation_EscalatesWithoutRetryingTheOriginal` | ✅ |
| Cancelling an active recovery stops it, keeps the task blocked and emits `recovery.cancelled` | `TaskRecoveryCoordinatorTests.Cancel_StopsTheRecoveryAndLeavesTheTaskBlocked` | ✅ |
| The board shows a needs-attention panel with the blocked stop reason, a plain summary and history, and a Resolve action; failures are reported | `HomeLiveRenderingTests.Home_BlockedTask_RendersTheSummaryAndResolveActionWithoutRawDiagnostics` / `Home_BlockedTask_ShowsThePlainSummaryAndWhatTheOrchestratorTried` / `Home_BlockedTask_RetryFailureIsReportedAndThePanelStays` / `Home_RetryThatRestartsTheGatedLoop_SaysSo` / `Home_WithoutBlockedTasks_DoesNotRenderTheNeedsAttentionPanel` / `TaskCardViewRenderingTests.BlockedRow_ShowsThePersistedStopReasonAndDetail` | ✅ |
| The dashboard projects the blocked stop reason and detail onto the task card | `DashboardServiceTests.GetSnapshot_ProjectsTheBlockedStopReasonAndDetailOnTheTaskCard` | ✅ |
| A verify failure produces a code cause, exit code, bounded stderr and fix/retry actions | `TaskFailureAnalyzerTests.VerifyFailure_IsACodeFailureWithTheExitCodeAndStderr` / `TaskFailureAnalyzerTests.VerifyFailureWithoutOutput_SaysSoInsteadOfInventingLogs` / `TaskFailureExplanationServiceTests.VerifyFailure_ReturnsTheCodeCauseWithExitCodeAndBoundedRedactedStderr` | ✅ |
| A reviewer rejection produces a review cause with the feedback and findings | `TaskFailureAnalyzerTests.ReviewerRejection_IsAReviewFailureAndCarriesTheFeedback` / `TaskFailureExplanationServiceTests.ReviewerRejection_ReturnsTheReviewFeedbackAndFindings` | ✅ |
| Wrong-branch, dirty, behind and diverged checkouts produce the matching branch diagnostic and repair actions | `TaskFailureAnalyzerTests.CheckoutNotReady_DistinguishesTheBranchDiagnostic` / `TaskFailureExplanationServiceTests.WrongBranchCheckout_ReturnsTheBranchDiagnosticAndRepairActions` / `TaskFailureExplanationServiceTests.DirtyCheckout_ReturnsTheDirtyDiagnostic` | ✅ |
| Timeout, budget, infrastructure, reviewer-error and missing-run stops produce distinct causes and actions | `TaskFailureAnalyzerTests.Timeout_IsItsOwnCauseAndSuggestsSplittingTheWork` / `TaskFailureAnalyzerTests.BudgetStop_IsABudgetFailureAndNeverSuggestsAPlainRetry` / `TaskFailureAnalyzerTests.RepeatedInfrastructureFailure_IsAnInfrastructureFailure` / `TaskFailureAnalyzerTests.ReviewerError_IsInfrastructureRatherThanACodeFailure` / `TaskFailureAnalyzerTests.MissingRun_IsReportedAsMissingEvidenceNotAsACause` / `TaskFailureAnalyzerTests.UnexpectedRunFailure_DoesNotClaimASpecificCause` / `TaskFailureExplanationServiceTests.Timeout_ReturnsTheTimeoutCause` / `TaskFailureExplanationServiceTests.BudgetStop_ReturnsTheBudgetCauseAndNeverAPlainRetry` / `TaskFailureExplanationServiceTests.RepeatedInfrastructureFailure_ReturnsTheInfrastructureCause` / `TaskFailureExplanationServiceTests.MissingRunAndVerifyOutput_AreReportedHonestly` | ✅ |
| The failure explanation is scoped to the requested project and viewer, and stale events are bounded and filtered | `TaskFailureExplanationServiceTests.AnotherProjectsTask_IsNotFoundAndCarriesNoRun` / `TaskFailureExplanationServiceTests.ViewerWithoutTheProject_IsForbiddenAndCarriesNoRun` / `TaskFailureExplanationServiceTests.AdminAndGrantedProjectViewers_CanReadTheExplanation` / `TaskFailureExplanationServiceTests.StaleEvents_AreBoundedToTheLatestMeaningfulRunEvents` | ✅ |
| The Needs Attention card and the resolve dialog show the context, the supervisor's attempt history and only the remaining human actions; the raw diagnostics stay collapsed and confirmation persists guidance | `HomeLiveRenderingTests.Home_BlockedTask_ShowsThePlainSummaryAndWhatTheOrchestratorTried` / `HomeLiveRenderingTests.Home_ResolveAction_OpensTheDialogWithContextAndSendsCustomGuidance` / `ResolveBlockedTaskDialogRenderingTests.Dialog_MergeFailure_ShowsContextTheAutomaticHistoryAndRemainingHumanActions` / `ResolveBlockedTaskDialogRenderingTests.Dialog_OptionsMatchTheFailureClassification` / `ResolveBlockedTaskDialogRenderingTests.Dialog_WithoutExplanation_UsesTheHonestFallbackAndGenericHumanOptions` / `ResolveBlockedTaskDialogRenderingTests.Dialog_SelectingAnOption_OnlyTheSelectedResolutionIsSent` / `ResolveBlockedTaskDialogRenderingTests.Dialog_CustomGuidance_IsSentWithTheRetry` / `TaskRetryServiceTests.RetryBlocked_StoresHumanGuidanceForTheNextAttemptAndTheRetryEvent` / `TaskRetryServiceTests.RetryBlocked_WithoutGuidance_LeavesTheDescriptionUnchanged` | ✅ |
| A blocked task can be cancelled from the resolve dialog without deleting its branch/worktree; the decision is a conflict when the task is no longer blocked and never double-transitions | `TaskRetryServiceTests.CancelBlocked_MovesTheTaskToCancelledKeepsTheAuditAndEmitsTheActor` / `TaskRetryServiceTests.CancelBlocked_RefusesATaskThatIsNotBlockedAndLeavesItUntouched` / `TaskRetryServiceTests.CancelBlocked_Twice_IsAConflictInsteadOfADoubleTransition` / `TaskRetryServiceTests.CancelBlocked_ForAMissingTask_ReturnsARealError` / `HomeLiveRenderingTests.Home_ResolveCancel_CancelsTheTaskAndDoesNotRetryIt` / `HomeLiveRenderingTests.Home_ResolveCancelFailure_ReportsTheRealErrorAndKeepsTheTask` | ✅ |
| Only a manager sees the resolve action and dialog; the card still explains the stop honestly | `HomeLiveRenderingTests.Home_ResolveForANonManager_DoesNotRenderTheDialogOrAction` | ✅ |
| The Resolve narrative states the task goal, attempts and the actual cause in plain language; a worktree branch mismatch names both branches without paths, and the full technical instructions stay collapsed | `ResolveBlockedTaskDialogRenderingTests.Dialog_MergeFailure_ShowsContextTheAutomaticHistoryAndRemainingHumanActions` / `Dialog_WorktreeFailure_ExplainsTheBranchMismatchWithoutPaths` / `HomeLiveRenderingTests.Home_BlockedTask_ShowsThePlainSummaryAndWhatTheOrchestratorTried` | ✅ |
| Retry guidance is persisted, sanitized, marked pending, injected into the next prompt and audited; the board explains the pending/applied state | `TaskRetryServiceTests.RetryBlocked_WithGuidance_PersistsSanitizedNoteActorAndPendingState` / `HumanGuidanceTests` / `RetryGuidanceBoardTests` / `TaskPromptRendererTests` / `OrchestratorPromptRendererTests` | ✅ |
| The worker ticks on the poll interval and marks itself stopped on cancellation | `SupervisorWorkerTests.ExecuteAsync_TicksOnThePollIntervalAndMarksStoppedOnCancellation` | ✅ |
| The supervisor schedules every Running project and skips a stopped one | `SupervisorWorkerTests.TickAsync_SchedulesEveryRunningProjectAndSkipsStoppedOnes` | ✅ |
| A queue-empty loop restarts when work appears, but a human stop is respected | `SupervisorKeepAliveTests.RestartAsync_QueueEmptyWithReadyWork_StartsTheLoop` / `RestartAsync_HumanStopWithWork_IsRespected` / `RestartAsync_QueueEmptyWithoutWork_StaysStopped` / `RestartAsync_QueueEmptyWithAReviewTask_StartsSoTheGateCanAdvance` | ✅ |
| A queue-empty loop restarts for a Ready task whose claim count is inflated by infrastructure retries but whose agent budget is not spent | `SupervisorKeepAliveTests.RestartAsync_QueueEmptyWithInfrastructureInflatedClaimCount_StartsTheLoop` | ✅ |
| Recovery reclaims an expired lease in a stopped project too | `SupervisorRecoveryTests.RecoverAsync_RecoversAnExpiredLeaseInAStoppedProject` | ✅ |
| After a `RanTask` tick the worker ticks again immediately until the queue is empty, without a clock advance | `SupervisorWorkerTests.ExecuteAsync_AfterARanTask_TicksAgainImmediatelyUntilTheQueueIsEmpty` | ✅ |
| NoWork waits for the next poll instead of spinning | `SupervisorWorkerTests.ExecuteAsync_WhenNoWorkAndAnActiveRunRemains_DoesNotSpin` | ✅ |
| A backoff NoWork tick keeps the loop Running and the poll timer and control signal still wake the worker | `SupervisorWorkerTests.ExecuteAsync_WhenATaskWaitsForRetryBackoff_KeepsRunningAndStillWakesOnPollAndSignal` | ✅ |
| A review-only wait is projected as `waiting for review`, not `waiting for retry`; the retry, role, capacity and dependency projections stay as they were | `SupervisorWorkerTests.RunPoolOnceAsync_WhenOnlyAReviewWaitRemains_ReportsWaitingForReview` / `StatusFor_ReviewWait_ReportsWaitingForReviewInsteadOfRetry` / `StatusFor_KeepsTheRetryRoleCapacityAndDependencyLabels` / `LoopPanelRenderingTests.RunningLoop_RendersTheWaitingForReviewStatus` | ✅ |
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
| A busy pool pass probes the exact claim predicate on a bounded interval: work that becomes claimable while a long pipeline runs (a brief approval) starts in the same pass, and no probe runs while every builder slot is busy | `SupervisorPoolTests.NewClaimableWorkDuringALongPipeline_RefillsTheSamePassWithoutWaitingForTheRun` / `SupervisorPoolTests.NewClaimableWork_IsNotProbedWhileEveryBuilderSlotIsBusy` | ✅ |
| A human Pause then Resume while a long run is in flight clears the stale pause/Idle exclusion, re-publishes the project's usable share and claims the Ready task into free worker capacity without waiting for the long run, with no duplicate or over-capacity claim | `SupervisorFairSharePoolTests.PauseThenResume_WhileALongRunIsInFlight_RefillsFreeCapacityWithoutWaitingForTheRun` | ✅ |
| A design brief approval, revision request and variant approval wake the supervisor and notify the board after the task becomes claimable | `DesignWakeSignalTests.ApproveBrief_MakesTheDesignTaskReadyAndSignalsTheSupervisor` / `DesignDecisionServiceTests.DS04_ApprovalWakesTheSupervisorForTheNewImplementationTask` | ✅ |
| Capacity is per project: each project's slots are bounded by its own usable agents, a stopped project contributes none, resuming it adds its agents on the next refresh, and a temporary boost adds only to its own project until it ends | `SupervisorCapacityTests.ProjectCapacities_ReportOwnAgentsPerProjectAndExcludeExpiredTemporaryAgents` / `SupervisorFairSharePoolTests.StoppedProject_ContributesNoSlots_AndEachEligibleShareStaysInsideItsOwnAgents` / `SupervisorFairSharePoolTests.ResumingAProject_AddsItsOwnAgentsOnTheNextRefresh` / `SupervisorFairSharePoolTests.TemporaryBoost_AddsSlotsOnlyToItsOwnProject_AndEndingTheBoostRemovesThem` | ✅ |
| Capacity counts only agents the queue can claim: a stopped or expired boost with a future temporary-agent boundary adds no slot, live duration/auto boosts count, a task-set boost counts only while its snapshot has an open same-role task, and both capacity reads agree | `WorkerSessionCapacityTests.Capacity_StoppedAndExpiredBoostsOpenNoSlotTheQueueRefuses` / `SupervisorCapacityTests.HardwareAwareProjectCapacities_CountActiveDurationAndAutoBoosts` / `SupervisorCapacityTests.HardwareAwareProjectCapacities_TaskSetBoostCountsOnlyWhileItsSnapshotHasAnOpenTask` / `SupervisorCapacityTests.AgentEligibility_TaskSetBoostCoversOnlyItsSnapshotTasks` | ✅ |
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
| The durable supervisor lease is a singleton row: two racing instances acquire exactly one, an expired row is taken over by the second, and the old owner cannot renew after expiry | `SupervisorLeaseTests.TwoInstances_Racing_ForTheLease_ExactlyOneWins` / `ExpiredLease_IsTakenOver_AndTheOldOwnerCannotRenew` | ✅ |
| Only the lease owner claims, schedules a due review, runs recovery and reaches the loop; a passive worker makes no work-source call, starts no reviewer and leaves a Running queue-empty loop untouched | `SupervisorWorkerTests.RunPoolOnceAsync_WithTheLease_ClaimsLikeASingleInstance` / `RunPoolOnceAsync_WithTheLease_SchedulesTheDueReview` / `RunPoolOnceAsync_PassiveInstance_DoesNotClaimOrStopTheLoop` / `ExpiredLease_NewOwnerClaims_AndTheOldOwnerStopsScheduling` / `SupervisorRecoveryTests.RecoveryTimer_PassiveLease_DoesNotRecover_AndTheOwnerDoes` | ✅ |
| A graceful lease release lets the next instance acquire immediately, and a passive instance cannot take the shared checkout mutation gate (it returns a typed conflict instead of merging) | `SupervisorLeaseTests.GracefulRelease_ReleasesImmediately_AndLetsTheSecondInstanceAcquire` / `HostedLease_SecondStartIsPassive_AndFirstStopReleases` / `PassiveInstance_CannotTakeTheCheckoutMutationGate` | ✅ |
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
| A heartbeat that changes the hardware recommendation cannot overwrite an operator cap committed while it is in flight: the lower effective cap survives, the new recommendation is preserved, and the claim still stops at the operator value; a heartbeat without an override still refreshes the recommendation | `WorkerRegistryServiceTests.HeartbeatAsync_LoweredOverrideSurvivesAConcurrentRecommendationChange` / `WorkerRegistryServiceTests.HeartbeatAsync_UpdatesAChangedRecommendationWithoutAnOverride` / `WorkerSessionCapacityTests.LoweredOverride_SurvivesAConcurrentHeartbeatAndTheClaimStopsAtIt` | ✅ |
| The queue stops at a worker's effective session capacity, leaves the remaining task `Ready`, skips a full worker in favour of a free same-role agent, enforces the no-profile default, and concurrent claimants never exceed the cap | `WorkerSessionCapacityTests.TryClaim_StopsAtTheWorkersEffectiveCapacityAndLeavesTheRestReady` / `TryClaim_AnAgentOnAFreeWorkerCanStillRunWhenAnotherWorkerIsFull` / `TryClaim_UsesTheConservativeDefaultForAWorkerWithoutAHardwareProfile` / `TryClaim_ConcurrentClaimsNeverExceedTheWorkerCap` | ✅ |
| A full worker makes the supervisor report `waiting for worker lane` and leave the task Ready across ticks without a createSession storm; the loop panel renders that status | `SupervisorLoopTests.ExecuteOnce_WithAReadyTaskOnAFullWorker_WaitsForTheWorkerLaneInsteadOfStartingASession` / `LoopPanelRenderingTests.RunningLoop_RendersTheWaitingForWorkerLaneStatus` | ✅ |
| Two workers add capacity independently, a mixed fleet keeps an unprobed worker at the conservative default, the pool width is the roster capped by the sum, and a revoked worker stops contributing | `WorkerSessionCapacityTests.TryClaim_TwoWorkersAddCapacityIndependently` / `HardwareAwareCapacity_SumsIndependentWorkersAndCapsAtTheRoster` / `HardwareAwareCapacity_MixedFleetKeepsAnUnprobedWorkerAtTheConservativeDefault` / `HardwareAwareCapacity_FallsBackToTheRosterWhenNoWorkerIsOnline` | ✅ |
| The hardware-aware pool also reports the roster per project, trimmed proportionally so the projects it schedules add up to the cluster's session room; with room to spare every project keeps its whole roster | `WorkerSessionCapacityTests.ProjectCapacities_CapTheRosterWithTheClusterRoomAcrossProjects` / `ProjectCapacities_KeepTheWholeRosterWhenTheClusterHasRoom` | ✅ |
| A capacity-capped roster does not shrink the reserved reviewer lane; the reviewer keeps its configured consumers | `WorkerRuntimeLivenessTests.A_HardwareCapacityCappedRoster_DoesNotShrinkTheReservedReviewerLane` | ✅ |
| The OpenCode run lane follows the server roster/cap down as well as up: a cap drop retires the idle consumer, leaves the active commands running to successful results, new commands respect the lower width, and a later raise re-widens the lane so three commands run concurrently | `WorkerRuntimeLivenessTests.OpenCodeLane_ShrinksAfterACapDropWithoutKillingActiveCommandsAndRewidens` | ✅ |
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
| A hire with stale expired or stopped temporary externalists on low desks parks those hidden rows above the reserved offset, persists the new permanent agent on the unique desk the dialog previewed, raises the role capacity, and renders no hire error | `ProjectSettingsServiceTests.HireAgent_ParksStaleTemporaryExternalistsOffLowDesksAndKeepsThePersistedDeskUnique` / `TemporaryBoostFlowTests.HiringWithStaleTemporaryExternalist_ParksTheRowAndPreviewMatchesThePersistedDesk` | ✅ |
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
| A boost start ignores the body's `actor` field and records the authenticated account id on the boost and on every lifecycle event; a body cannot impersonate another person or the internal `supervisor` label | `TemporaryBoostApiTests.AdminStart_IgnoresTheBodyActorAndRecordsTheAuthenticatedAccountOnTheLifecycleEvents` | ✅ |
| A non-admin project member is still refused with 403 when the boost body names another actor, and no boost or temporary agent is written | `TemporaryBoostApiTests.NonAdminStart_IsForbiddenAndWritesNothingEvenWithABodyActor` | ✅ |
| The service records the supplied actor on the start/stop views, the boost row and the created/started/stopped/cleaned events | `TemporaryBoostServiceTests.StartAndStop_RecordTheSuppliedActorOnTheBoostAndEveryLifecycleEvent` | ✅ |
| An internal auto-capacity expansion keeps the supervisor label while the boost creation and start events keep the starting account | `TemporaryBoostAutoTests.AutoStart_RecordsTheAccountOnCreationAndTheSupervisorLabelOnInternalExpansion` | ✅ |
| The left panel's Boost button opens the dialog with the project's roles; a settings failure shows a visible error instead of a dead click | `TemporaryBoostFlowTests.ClickingTheHeaderBoost_OpensTheDialogWithTheProjectRoles` | ✅ |
| The board renders the active temporary-capacity badge above the task tabs with the aggregate count, duration countdown and task-set progress; an expired duration reads `Expired` at zero minutes, an empty boost list renders no card, and a non-manager sees neither the badge nor the Boost action | `TemporaryBoostFlowTests.Board_RendersTheActiveBoostBadgeWithCountdownAndTaskSetProgress` / `TemporaryBoostBadgeRenderingTests.Badge_ExpiredDurationShowsExpiredInsteadOfANegativeCountdown` / `TemporaryBoostBadgeRenderingTests.Badge_EmptyBoostListRendersNoCapacityCard` / `TemporaryBoostFlowTests.NonManager_SeesNoTemporaryCapacityActionOrBadge` / `TemporaryBoostBadgeRenderingTests.Badge_TaskSetShowsCompletedProgressAndRemainingCount` / `TemporaryBoostBadgeRenderingTests.Badge_NonManager_SeesNoManageOrStopControls` | ✅ |
| The compact badge asks for confirmation before stopping and Keep running cancels it without ending the boost | `TemporaryBoostBadgeRenderingTests.Badge_RendersDurationCountdownAndRoleAndRequiresStopConfirmation` / `TemporaryBoostBadgeRenderingTests.Badge_KeepRunningCancelsTheConfirmationWithoutStopping` | ✅ |
| The dialog renders both modes, the live extra-slot/worker-cap/estimate preview, accessible dialog names and a focusable surface; Escape and a backdrop click close it, Escape cancels the stop confirmation before closing, and closing releases the Tab trap and returns focus to the opening Boost control | `TemporaryBoostDialogAccessibilityTests.Dialog_RendersBothModesThePreviewAndAccessibleNames` / `TemporaryBoostDialogAccessibilityTests.Dialog_EscapeClosesAndBackdropClickCloses` / `TemporaryBoostDialogAccessibilityTests.Dialog_StopNeedsConfirmationAndEscapeCancelsTheConfirmationFirst` / `TemporaryBoostDialogAccessibilityTests.Dialog_TrapsTabAndRestoresFocusToTheOpenerWhenItCloses` / `web/test/boost-dialog.test.mjs` | ✅ |
| The office overlay keeps a compiled fixed 360 px width capped by the canvas, so the badge can never shrink-to-fit across the floor or hide the floor label; the ship artifact contains every utility the badge, dialog and overlay use | `PixelOfficeViewRenderingTests.OfficeActiveBoostOverlay_ShowsTheSameActiveStateAndRequiresStopConfirmation` / `UiPolishContractTests.TemporaryBoostOverlay_HasACompiledFixedWidthAndShrinkCap` / `UiPolishContractTests.GeneratedCss_ContainsTheTemporaryBoostBadgeUtilities` | ✅ |
| The office floats the same active badge over the canvas, exposes the Temporary boost toolbar action, marks temporary externists with their name, role, avatar and TEMP plaque, and removes them when the persisted snapshot no longer contains them; a non-manager sees no boost or hire controls | `PixelOfficeViewRenderingTests.OfficeActiveBoostOverlay_ShowsTheSameActiveStateAndRequiresStopConfirmation` / `PixelOfficeViewRenderingTests.OfficeTemporaryExternalist_DisappearsWhenTheBoostEnds` / `PixelOfficeViewRenderingTests.OfficeNonManager_SeesNoTemporaryCapacityOrHireControls` / `PixelOfficeViewRenderingTests.TemporaryExternalist_CarriesTheTemporaryMarkerInTheCanvasPayloadAndRoster` | ✅ |
| The project panel marks temporary agents with TEMP while the permanent Hire action keeps its own lime control and the temporary boost keeps its amber one | `TemporaryBoostBadgeRenderingTests.ProjectPanel_MarksTemporaryAgentsAndKeepsHireVisuallyDistinct` | ✅ |
| Starting the boost from the dialog creates the temporary externalists and shows the countdown message | `TemporaryBoostFlowTests.StartingTheBoost_FromTheDialog_CreatesTemporaryAgentsAndShowsTheCountdownMessage` | ✅ |
| Starting the boost from the dialog records the signed-in account id on the boost and every lifecycle event | `TemporaryBoostFlowTests.StartingTheBoostFromTheDialog_RecordsTheSignedInAccountAsTheBoostActor` | ✅ |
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
| Board header has the compact primary navigation, the shared panel's boost/autonomy triggers and persisted team/panel avatars; Runs is reached from the account menu | `RunPageRenderingTests.BoardHeader_LinksToTheRunsHistoryAndRendersPersistedAvatars` | ✅ |
| Home renders the fixed Supervisor/OpenCode trigger for the persisted project and its persisted avatars | `RunPageRenderingTests.BoardHeader_LinksToTheRunsHistoryAndRendersPersistedAvatars` | ✅ |
| Home without a project shows the empty board, never demo data | `RunPageRenderingTests.Home_WithoutAProject_ShowsAnEmptyBoardAndNoDemoData` | ✅ |
| Home renders the fixed Supervisor/OpenCode trigger for the persisted project without rendering a closed modal | `RunPageRenderingTests.Home_RendersTheSupervisorModalTriggerForThePersistedProject` | ✅ |
| Run pages declare the documented routes, including `/office` | `RunPageRenderingTests.RunPages_DeclareTheDocumentedRoutes` / `UiPolishContractTests.OfficeRoute_ExistsForTheSharedNavigation` | ✅ |
| The one fixed header keeps the same brand, five-destination navigation, project switcher and desktop 64 px geometry on Board, Office, Runs and run detail; below md the navigation wraps onto its own full-width row with compact link padding so all five destinations are visible without clipping at 360 px; GitHub, Temporary boost, Run audit, Autonomous development, theme, language and the old action slot are absent from the header | `ShellLayoutRenderingTests.Header_HasTheSameDomAndGeometryOnBoardOfficeRunsAndRunDetail` / `SimplifiedUiRegressionTests.PrimaryNavigation_ContainsOnlyBoardOfficeDesignsAuditsMetrics_AndNoRemovedHeaderControls` / `SimplifiedUiRegressionTests.NarrowHeader_GivesThePrimaryNavigationItsOwnFullWidthRow_WithoutClippingTheFiveDestinations` | ✅ |
| The board main area stays shrinkable inside the flex shell (`min-w-0`), clips stray horizontal overflow (`overflow-x-hidden`) and the three board tabs wrap inside the narrow content width so a 360 px viewport has no board-main horizontal scrollbar | `SimplifiedUiRegressionTests.BoardMain_ClipsHorizontalOverflow_AndTabsWrapInsideNarrowViewports` | ✅ |
| Board and Office render the identical 320 px left project/team panel with Temporary boost and Autonomous development adjacent in the panel actions; Supervisor/OpenCode live in one fixed bottom-left modal; the office has no right project panel; switching views does not move the header or project controls | `ShellLayoutRenderingTests.BoardAndOffice_RenderTheSameLeftPanel_AndTheOfficeHasNoRightProjectPanel` / `SwitchingBoardAndOffice_DoesNotMoveTheHeaderOrTheProjectControls` | ✅ |
| The left panel's fixed top is one Compact rail (project mark, name, live state, agents, tasks, branch); the path and repository sync strip live in the scroll flow, the mark is derived from the real project name and the tooltip keeps the live read plus the refresh hint | `ProjectPanelCompactRailRenderingTests.Rail_CarriesTheRealSnapshot_andLeavesPathAndSyncInTheScrollFlow` / `ProjectMark_IsDerivedFromTheRealProjectName` / `Rail_Tooltip_KeepsTheLiveReadAndTheRefreshHint` | ✅ |
| `/runs` and `/runs/{id}` keep the five primary destinations (Board, Office, Designs, Audits, Metrics); Runs and Knowledge are account-menu entries | `RunPageRenderingTests.RunsHeader_KeepsBoardOfficeAndRunsVisibleOnBothRunPages` / `AccountMenuTests.AccountMenu_DestinationsKeepTheSelectedProject_AndUseTheAccountMenuTestIds` | ✅ |
| The standalone `/office-preview` route uses the shared header with the Preview badge and the shared left project panel, with no right-hand project panel | `ShellLayoutRenderingTests.OfficePreview_UsesTheSharedHeaderWithThePreviewBadgeAndTheLeftPanel` | ✅ |
| Runs and run detail keep the selected project in the header switcher and carry it through the run links | `ShellLayoutRenderingTests.RunsAndRunDetail_KeepTheSelectedProjectInTheHeaderAndTheRunLinks` | ✅ |
| Board header uses the same compact Board/Office/Designs/Audits/Metrics navigation | `RunPageRenderingTests.BoardHeader_LinksToTheRunsHistoryAndRendersPersistedAvatars` | ✅ |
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
| The Projects tab is absent and the header switcher is the only project entry point | `ProjectSwitcherTests.PrimaryNavigation_HasNoProjectsTab` / `ProjectSwitcherTests.ProjectSwitcher_ListsOnlyPermittedProjectsAndHighlightsTheCurrentOne` | ✅ |
| The global project switcher lists only permitted projects, highlights the current one and preserves the page, route and query | `ProjectSwitcherTests.ProjectSwitcher_ListsOnlyPermittedProjectsAndHighlightsTheCurrentOne` / `ProjectSwitcher_SelectingAProjectKeepsTheCurrentRouteParametersAndQuery` / `ProjectSwitcher_SettingsRouteKeepsTheRouteAndOtherQueryKeys` / `ProjectSwitcher_HostOwnedSwitchStaysInPlaceWithoutNavigation` / `ProjectSwitcher_CreatedProjectIsSelectedOnTheCurrentPage` / `HomeLiveRenderingTests.Home_ProjectSwitcher_ListsEveryProjectAndLoadsTheSelectedBoard` | ✅ |
| The switcher supports search, keyboard focus, Escape/backdrop close, accessible names, keyboard reach to the footer actions and a responsive viewport-bounded popover with a stable trigger width | `ProjectSwitcherTests.ProjectSwitcher_LongListSupportsSearchAndKeyboardFocus` / `ProjectSwitcherTests.ProjectSwitcher_BackdropClosesAndExposesAccessibleState` / `ProjectSwitcherTests.ProjectSwitcher_ListKeysLeaveEnterAndTabToTheFocusedControl` / `ProjectSwitcherTests.ProjectSwitcher_ListsOnlyPermittedProjectsAndHighlightsTheCurrentOne` | ✅ |
| The top-right account menu carries Profile, Runs, Knowledge, Sign out and (Admin only) Administration; it shows the signed-in identity and keeps the narrow trigger/popover viewport-bounded; the responsive header has no page-action slot | `AccountMenuTests.UserMenu_SeesProfileAndSignOut_ButNotAdministration` / `AccountMenuTests.AdminMenu_SeesIdentityAndAdministrationEntry_WithResponsiveNarrowMarkup` / `AccountMenuTests.AccountMenu_DestinationsKeepTheSelectedProject_AndUseTheAccountMenuTestIds` | ✅ |
| Escape and backdrop close the account menu and return focus to its trigger; Arrow Down opens it | `AccountMenuTests.Menu_ClosesOnEscapeAndBackdrop_AndReturnsFocusToTrigger` | ✅ |
| The account Preferences section owns language and theme; theme persists through localStorage and language through the forced-load middleware, and no language/theme control is in the header | `SimplifiedUiRegressionTests.AccountPreferences_ChangesLanguageWithForcedLoad_AndThemeThroughPersistentJs` / `LocalizationRenderingTests.Preferences_SwitchesToCzechAndEnglish_AndMarksTheActiveLanguage` | ✅ |
| Supervisor/OpenCode opens from the fixed bottom-left trigger on Board and Office in a modal with live loop and OpenCode values, closes by Escape/close button/backdrop and returns focus to the trigger | `SimplifiedUiRegressionTests.SupervisorModal_OpensFromFixedBottomLeftTrigger_ShowsLiveOpenCode_AndClosesFromEscapeBackdropAndButton` / `ResponsiveLoopSurfaceRenderingTests.HomePage_NarrowViewport_ExposesTheLoopControlsAndRosterCapacity` | ✅ |
| Administration / Atrium settings is the admin home for the moved Workers panel and the hiring mechanism, and both rendered forms load and save persisted state | `AdminSettingsPageTests.AdminSettings_RendersMovedWorkersAndHiringControls_AndSavesBoth` / `WorkersPageRenderingTests.Page_RendersRegisteredWorkersAndCreatesAndRevokesAWorker` | ✅ |
| A non-admin sees no instance data on Administration and direct Settings, Workers and Administration URLs are denied server-side (redirect/403) while admin APIs and pages require the Admin role | `AdminSettingsPageTests.AdminSettings_AsNonAdmin_RendersForbiddenStateWithoutInstanceData` / `AdminSettingsAuthorizationTests.User_DirectSettingsWorkersAndAdminUrls_AreDeniedServerSide_WithoutInstanceData` / `AdminSettingsAuthorizationTests.Admin_OpensMovedWorkersAndHiringSettings_FromTheAdminSection` | ✅ |
| Workers, Settings and Users are absent from the main navigation | `ProjectSwitcherTests.PrimaryNavigation_HasNoProjectsTab` / `LocalizationRenderingTests.Board_RendersCzechAndEnglishChrome` | ✅ |
| Normal users get no project-settings or hiring-threshold links outside the account menu; admins keep the project settings link and the metrics hiring-threshold links | `ProjectSwitcherTests.ProjectSwitcher_ListsOnlyPermittedProjectsAndHighlightsTheCurrentOne` / `ProjectSwitcherTests.ProjectSwitcher_AdminCanOpenTheNewProjectDialog` / `MetricsPageRenderingTests.MetricsPage_AdminSeesHiringThresholdLinks_UserDoesNot` | ✅ |
| New project is an Admin-only dialog with a focus trap and Escape/backdrop close, and a User is refused server-side | `ProjectSwitcherTests.ProjectSwitcher_AdminCanOpenTheNewProjectDialog` / `ProjectSwitcherTests.NewProjectDialog_ExposesModalFocusTrapAndClosesFromEscapeAndBackdrop` / `NewProjectDialogTests.NewProjectDialog_CreatesAProjectAndReportsItToTheSwitcher` / `NewProjectDialogTests.ProjectService_RefusesCreateForANonAdminUser` | ✅ |
| Run history filters by the project chosen in the shared header switcher | `RunPageRenderingTests.RunHistory_WithAProjectQuery_ListsOnlyThatProjectsRuns` | ✅ |
| The chat intake persists one Orchestrator goal and stores its attachment | `TaskIntakeServiceTests.CreateAsync_PersistsAnOrchestratorGoalAndStoresTheAttachment` / `HomeLiveRenderingTests.Home_NewTask_ModalSendsTheMessageToAriaAndReloadsTheBoard` | ✅ |
| Intake attachments route to every checkout an orchestrator can claim the goal from | `TaskIntakeServiceTests.CreateAsync_WithAProjectDefaultAndADifferentOrchestratorWorker_WritesToTheOrchestratorWorker` / `CreateAsync_WithoutAProjectDefault_UsesTheOrchestratorWorker` / `CreateAsync_WithOrchestratorsOnTwoWorkers_WritesTheFileToEveryPossibleCheckout` | ✅ |
| An intake attachment refuses to fall back to the project default when the orchestrator's own worker is offline, and returns a typed `IntakeFailure.WorkerUnavailable` | `TaskIntakeServiceTests.CreateAsync_WithAnOfflineOrchestratorWorker_FailsTypedInsteadOfWritingToTheDefault` | ✅ |
| The orchestrator plan parser accepts a valid plan and rejects unknown roles, blank fields and duplicates | `TaskDelegationParserTests.Parse_AcceptsAFencedPlanAndResolvesRolesCaseInsensitively` / `Parse_RejectsMalformedPlans` / `Parse_RejectsDuplicateTitles` | ✅ |
| The parser accepts already-done, duplicate and blocked dispositions with evidence and rejects a non-work plan that creates tasks | `TaskDelegationParserTests.Parse_AcceptsAlreadyDoneWithoutCreatingTasks` / `Parse_AcceptsNonWorkDispositionsWithoutTasks` / `Parse_RejectsNonWorkDispositionThatCreatesTasks` / `Parse_RequiresEvidenceForNonWorkDisposition` | ✅ |
| The orchestrator prompt lists existing project work and documents the no-work dispositions | `OrchestratorPromptRendererTests.Render_IncludesExistingWorkAndTheNoWorkDispositionContract` / `Render_WithoutExistingTasks_StillExplainsTheDuplicateCheck` | ✅ |
| An orchestrator run produces a plan without a diff, verify or review and leaves the goal for the lifecycle | `RunExecutorTests.Execute_Orchestrator_ReturnsADelegationPlanWithoutAWorktreeOrVerify` | ✅ |
| An orchestrator crash between the Succeeded run and the delegation lifecycle is recovered as a requeue, and the replayed plan completes the goal with its children instead of failing code review with `CommitMissing` | `RunExecutorTests.Execute_OrchestratorCrashBeforeDelegation_RecoveryRequeuesAndTheReplayedPlanCompletesTheGoal` | ✅ |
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
| Search only ranks the open-work pool (Queued ∪ In progress ∪ Failed), including Blocked/Failed rows and unfinished goal steps, and never Done/Cancelled work | `TaskSearchTests.Search_OnlyReturnsTheOpenWorkSetIncludingGoalChildrenAndBlockedAndNeverDoneOrCancelled` / `ActiveTasks_MatchesTheOpenWorkSetAndKeepsGoalChildrenVisible` | ✅ |
| Search highlights every matched term and keeps the original diacritics | `TaskSearchTests.Highlight_MarksEveryTermAndKeepsTheOriginalText` / `Highlight_MatchesDiacriticsAndReturnsOnePlainSegmentWithoutAQuery` | ✅ |
| The Search button and Ctrl/Cmd+K open the modal with the empty-query hint and register the shortcut | `HomeLiveRenderingTests.Home_Search_OpensFromTheButtonWithTheEmptyQueryHintAndRegistersTheShortcut` | ✅ |
| Typing filters live, shows the result count and highlights the matched title | `HomeLiveRenderingTests.Home_Search_FiltersLiveAndHighlightsMatches` | ✅ |
| The search result list stays in the open-work scope (including Blocked/Failed) and searches acceptance criteria and goal steps | `HomeLiveRenderingTests.Home_Search_StaysInTheOpenWorkScopeAndSearchesAcceptanceCriteriaAndGoalSteps` | ✅ |
| ↑/↓ and Enter select a task, close the dialog, scroll the row into view and return focus to the trigger; a click does the same | `HomeLiveRenderingTests.Home_Search_ArrowKeysAndEnterSelectTheTaskCloseAndScrollItIntoView` / `Home_Search_ClickingASuggestionSelectsItAndClosesTheDialog` | ✅ |
| An empty query renders the hint; no matches render the no-results state and Esc closes the dialog | `HomeLiveRenderingTests.Home_Search_ShowsNoResultsAndEscapeClosesTheDialog` | ✅ |
| Selecting a goal step from search expands the owning goal and selects the step | `HomeLiveRenderingTests.Home_Search_SelectingAGoalStepExpandsTheGoalAndSelectsTheStep` | ✅ |
| An independent acceptance test opens search from the button and the Ctrl/Cmd+K bridge, matches multi-term and diacritics-free queries across title/description/acceptance/role, includes Blocked/Failed open work, excludes Done and Cancelled work, and asserts live suggestions, ↑/↓/Enter/Esc, the empty query, no results and that selecting a suggestion selects the task and closes the dialog | `BoardPrioritySearchTests.Search_OpensFromTheButtonAndTheShortcutBridge_AndEscapeClosesIt` / `Search_MatchesOnlyTheOpenWorkSetAcrossTitleDescriptionCriteriaAndRole` / `Search_ArrowKeysMoveTheActiveSuggestion_AndEnterSelectsAndCloses` / `Search_EmptyQueryAndNoResults_ShowTheirStatesAndIgnoreEnter` / `Search_ClickingASuggestion_SelectsTheTaskAndClosesTheDialog` | ✅ |
| The search surface uses the Queued/In progress/Failed copy in the trigger title, dialog heading, placeholder, aria-label, suggestions label and both hints, never says active, and mentions failed tasks in EN and CS | `BoardPrioritySearchTests.Search_CopyMentionsQueuedInProgressAndFailedAndNeverSaysActive` / `LocalizationCatalogTests.CzechCatalog_TranslatesTheVisibleChrome` / `LocalizationRenderingTests.Board_RendersCzechAndEnglishChrome` | ✅ |
| Selecting a Failed/Blocked search result opens the Failed tab and selects and scrolls the row | `BoardPrioritySearchTests.Search_SelectingFailedResultOpensFailedTabAndSelectsRow` / `HomeLiveRenderingTests.Home_BoardTabs_SearchSelectionOpensTheOwningTab` | ✅ |
| The board card shows the Goal and From goal badges | `TaskCardViewRenderingTests.GoalAndChildCards_RenderTheFeatureLink` | ✅ |
| A goal row hides its steps until expanded and shows its persisted progress badges | `GoalRowViewRenderingTests.CollapsedGoal_HidesTheStepsAndShowsDelegatedProgress` / `ExpandedGoal_ShowsEveryStepWithItsOwnStatus` | ✅ |
| The board counts only Running children of a goal, so the collapsed badge stays honest | `DashboardServiceTests.GetSnapshot_CountsOnlyRunningChildrenForTheCollapsedGoalBadge` | ✅ |
| A collapsed goal with a Running child shows the pulsing `Working · N step` badge next to Goal x/y, and hides it otherwise | `GoalRowViewRenderingTests.CollapsedGoal_WithARunningChild_ShowsTheWorkingBadgeNextToTheGoalPill` / `CollapsedGoal_WithoutARunningChild_HidesTheWorkingBadge` | ✅ |
| The board has Queued, In progress, Failed and Done tabs in order with top-level counts that sum to all top-level tasks; only the selected tab's tasks render; all four tabs wrap visibly at 375px | `HomeLiveRenderingTests.Home_BoardTabs_RenderQueuedByDefaultWithFourTabsAndCounts` / `Home_BoardTabs_ProgressShowsOnlyInProgressTasksAndKeepsTheCounts` / `Home_BoardTabs_FailedShowsOnlyBlockedTasksAndKeepsTheCounts` / `Home_BoardTabs_DoneShowsOnlyDoneTasksAndKeepsTheCounts` | ✅ |
| Each of the four board tabs has its documented EN/CS empty state and keeps all four counts visible, including `0` | `HomeLiveRenderingTests.Home_BoardTabs_RenderTheEmptyStateOfTheSelectedList` / `Home_BoardTabs_FailedCopyIsLocalizedInEnglishAndCzech` | ✅ |
| Goal rows expand and collapse their nested steps in the In progress and Done tabs, and expanded steps survive tab switches | `HomeLiveRenderingTests.Home_BoardTabs_GoalRowsExpandAndCollapseInBothTabs` | ✅ |
| Switching board tabs keeps the selected run evidence, the row highlight and expanded goals across a four-way round trip | `HomeLiveRenderingTests.Home_BoardTabs_SwitchingKeepsTheSelectedRunEvidenceAndExpandedGoal` | ✅ |
| New task and the live refresh keep working after a board tab switch | `HomeLiveRenderingTests.Home_BoardTabs_KeepTheNewTaskButtonAndTheLiveRefreshAfterASwitch` | ✅ |
| Every top-level task appears on exactly one board tab; an open goal projects from its snapshot child rows (Running/Review child -> In progress, Backlog/Ready-only children -> Queued, all closed -> Done), blocked goals stay Failed and independent root tasks keep their placement. Rendered component assertions verify tab counts, rendered card titles/ids, the rendered persisted Backlog status pill text on projected goals before and after expansion, and collapsed/expanded child steps without changing counts; the projection cases fail when the active-child rule is removed | `HomeLiveRenderingTests.Home_BoardTabs_EveryTopLevelTaskAppearsOnExactlyOneTab` / `Home_BoardTabs_EachStatusLandsOnItsOnlyTab` (all seven statuses: Blocked -> failed, Review -> progress) / `Home_BoardTabs_GoalWithRunningChildStepLandsInProgressAndKeepsChildExpandable` / `Home_BoardTabs_GoalWithReviewChildStepLandsInProgressInTheReviewBand` / `Home_BoardTabs_GoalWithOnlyBacklogOrReadyChildrenStaysInQueued` / `Home_BoardTabs_GoalWithAllDoneOrCancelledChildrenStaysInDone` / `Home_BoardTabs_BlockedGoalLandsOnFailedWhileBacklogChildGoalStaysQueued` / `Home_BoardTabs_IndependentRootTasksKeepCurrentPlacement` | ✅ |
| The Queued tab orders priority first (P1 Backlog above P3 Ready), In progress keeps Review before Running, Failed lists only Blocked rows ordered by priority then creation, and SelectBoardTab accepts queued/progress/failed/done case-insensitively and ignores active/blocked/garbage | `HomeLiveRenderingTests.Home_BoardTabs_QueuedOrdersByPriorityThenAge` / `Home_BoardTabs_ProgressOrdersReviewBeforeRunning` / `Home_BoardTabs_FailedOrdersByPriorityThenCreatedAt` / `Home_BoardTabs_SelectBoardTabAcceptsOnlyCanonicalValues` | ✅ |
| A fresh load, project switch and ClearBoard all reset the board to Queued | `HomeLiveRenderingTests.Home_BoardTabs_ClearBoardResetsToQueued` / `HomeLiveRenderingTests.Home_ProjectSwitcher_ListsEveryProjectAndLoadsTheSelectedBoard` | ✅ |
| The Done tab orders by the newest run end, falls back to `CreatedAt` for a task with no ended run, and keeps complete Cancelled rows | `HomeLiveRenderingTests.Home_BoardTabs_DoneOrdersNewestRunEndFirstAndKeepsCancelled` | ✅ |
| The office Open board review entry still lands on In progress; search selection lands on the owning tab (including Failed) and intake lands on the created goal's tab | `HomeLiveRenderingTests.Home_BoardTabs_OfficeReviewEntryOpensProgressWithoutSelection` / `Home_BoardTabs_SearchSelectionOpensTheOwningTab` / `Home_BoardTabs_NewTaskLandsOnTheCreatedGoalsTab` | ✅ |
| The Needs attention panel stays visible and independent of the selected board tab while only Failed lists the Blocked row | `HomeLiveRenderingTests.Home_BoardTabs_NeedsAttentionStaysIndependent` | ✅ |
| EN/CS Failed labels, hints, empty states and search pool copy are complete in both catalogs | `LocalizationCatalogTests.CzechCatalog_TranslatesTheVisibleChrome` / `LocalizationRenderingTests.Board_RendersCzechAndEnglishChrome` / `HomeLiveRenderingTests.Home_BoardTabs_FailedCopyIsLocalizedInEnglishAndCzech` | ✅ |
| Selecting a goal lists its feature children and a child links back to the goal | `HomeLiveRenderingTests.Home_SelectedGoal_ListsItsFeatureChildrenAndTheChildLinksBack` | ✅ |
| The admin New project dialog creates a project with its default roster and reports the new id | `ProjectServiceTests.CreateAsync_PersistsTheProjectAndTheMappedRoster` / `NewProjectDialogTests.NewProjectDialog_CreatesAProjectAndReportsItToTheSwitcher` / `ProjectService_RefusesCreateForANonAdminUser` | ✅ |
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
| A high-infrastructure-retry task renders agent attempts, infrastructure retries and total runs as separate labelled facts (`Agent attempt 2/5`, `3 infra retries`, `15 total runs`) with stable test ids, data attributes and classes on the board row, card, needs-attention item and task-detail sidebar; the run evidence says `run #15` instead of a bare `#15` attempt badge | `TaskCardViewRenderingTests.RowView_HighInfrastructureRetries_SeparatesAgentAttemptsInfrastructureRetriesAndTotalRuns` / `CardView_HighInfrastructureRetries_SeparatesAgentAttemptsInfrastructureRetriesAndTotalRuns` / `HomeLiveRenderingTests.Home_SelectedTask_SeparatesAgentAttemptsInfrastructureRetriesAndTotalRuns` / `Home_NeedsAttention_HighInfrastructureRetries_SeparatesAgentInfrastructureAndTotalRuns` | ✅ |
| The dashboard card and task-detail read model project `Attempts`, `AgentAttempts`/`MaxAttempts` and `InfrastructureAttempts` separately, and reading/rendering them never mutates the persisted `TaskItems` row | `DashboardServiceTests.GetSnapshot_ProjectAgentInfraAndTotalRunCountersSeparatelyWithoutMutatingTheRow` | ✅ |
| The new attempt/retry/run labels have English and Czech catalog copy | `LocalizationCatalogTests.TaskAttemptLabels_HaveEnglishAndCzechCopy` | ✅ |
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
| The shared left panel renders the real project and team with boost/autonomy triggers; Supervisor/OpenCode open from the fixed bottom-left modal and render the real persisted loop and live OpenCode state; the office has no right-hand panel; the status-ring legend is no longer a permanent panel block | `ShellLayoutRenderingTests.BoardAndOffice_RenderTheSameLeftPanel_AndTheOfficeHasNoRightProjectPanel` / `ShellLayoutRenderingTests.HeaderAndPanel_HaveFixedStylesheetGeometry` / `OfficeRingLegendDialogTests.OfficePage_LeftPanel_HasNoStatusRingLegend` / `ResponsiveLoopSurfaceRenderingTests.HomePage_NarrowViewport_ExposesTheLoopControlsAndRosterCapacity` / `SimplifiedUiRegressionTests.SupervisorModal_OpensFromFixedBottomLeftTrigger_ShowsLiveOpenCode_AndClosesFromEscapeBackdropAndButton` | ✅ |
| The board renders two same-role active runs with both task cards and agents | `HomeLiveRenderingTests.Home_TwoSameRoleActiveRuns_RenderBothTasksWithTheirAgents` | ✅ |
| The one header keeps the same DOM and resolved geometry on Board, Office, Runs and run detail; at 1440 x 900 the computed rects are header (0, 0) 1440 x 64, left panel (0, 64) 320 x 836 and board detail sidebar (1040, 64) 400 x 836; below md the wrapped navigation row is fully visible at 390 and 360 px with no horizontal page overflow | `ShellLayoutRenderingTests.Header_HasTheSameDomAndGeometryOnBoardOfficeRunsAndRunDetail` / `ShellLayoutRenderingTests.HeaderAndPanel_HaveFixedStylesheetGeometry` / `SimplifiedUiRegressionTests.NarrowHeader_GivesThePrimaryNavigationItsOwnFullWidthRow_WithoutClippingTheFiveDestinations` / `SimplifiedUiRegressionTests.BoardMain_ClipsHorizontalOverflow_AndTabsWrapInsideNarrowViewports` | ✅ |
| The selected project travels in the shared navigation (Board, Office, Designs, Audits) and in the account menu Runs/Knowledge links, and the switcher keeps its selection across views | `ShellLayoutRenderingTests.NavigationCarriesTheSelectedProjectAcrossBoardOfficeAndRuns` / `ShellLayoutRenderingTests.RunsAndRunDetail_KeepTheSelectedProjectInTheHeaderAndTheRunLinks` / `AccountMenuTests.AccountMenu_DestinationsKeepTheSelectedProject_AndUseTheAccountMenuTestIds` | ✅ |
| Switching Board and Office does not move the header or the project controls | `ShellLayoutRenderingTests.SwitchingBoardAndOffice_DoesNotMoveTheHeaderOrTheProjectControls` | ✅ |
| The shared left team list also opens the desk for a working agent on Office | `ShellLayoutRenderingTests.OfficeTeamPanel_SelectingAWorkingAgentOpensItsDesk` | ✅ |
| Role-grouped shared left agent panel: a single-agent role keeps its pre-change row and has no group chrome; a repeated role renders exactly one `project-panel-agent-group` (with `data-role` set to the localized role display name) headed by a role heading above only its own agents, no duplicate rows and less repeated role text; selection marks exactly one row and a grouped click raises `OnSelectAgent` with that id; Board and Office stay identical; Czech shows the Czech role heading, group `data-role` and label | `RoleGroupedAgentPanelRenderingTests.Board_SingleAgentRole_KeepsThePreChangeRow_andHasNoGroupChrome` / `Board_RepeatedRole_RendersOneRoleHeadedGroup_withOnlyItsAgents_andNoDuplicates` / `MixedRoster_GroupsOnlyTheRepeatedRole_andKeepsTheSelectedAgentMarked` / `BoardAndOffice_RenderTheSameRoleGroupedPanel` / `ClickingAnAgentInsideAGroup_RaisesOnSelectAgentWithThatId` / `ClickingAGroupedAgentOnTheBoard_KeepsThatRowSelected` / `CzechMode_RendersTheCzechRoleHeading_andTheCzechSingleRowLabel` | ✅ The shared `ProjectPanel` groups a role with two or more agents under one localized heading containing only that role's rows, leaves a single-agent role as the unchanged row with no group chrome, keeps selection and `OnSelectAgent` mapped to the clicked id, renders the same panel on Board and Office, and shows the Czech heading/labels under `cs`. |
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
| A loop panel action records the signed-in account id, not the constant `human` | `LoopPanelRenderingTests.StartAction_RecordsTheSignedInAccountAsTheLoopActor` | ✅ |
| An invalid panel action renders the typed message and keeps the current state | `LoopPanelRenderingTests.InvalidAction_RendersTheTypedMessageAndKeepsTheCurrentState` | ✅ |
| A panel action lost to another actor re-reads their state, not an optimistic one | `LoopPanelRenderingTests.ActionLostToAnotherActor_ReReadsTheirStateInsteadOfShowingOptimisticState` | ✅ |
| A missing project renders no loop controls and says why | `LoopPanelRenderingTests.MissingProject_RendersNoLoopControlsAndSaysWhy` | ✅ |
| Below `lg` Board and Office expose the fixed Project panel drawer and the fixed bottom-left Supervisor/OpenCode modal with the same live controls and read-only roster capacity | `ResponsiveLoopSurfaceRenderingTests.HomePage_NarrowViewport_ExposesTheLoopControlsAndRosterCapacity` (board + office) / `RunPageRenderingTests.Home_BoardAndOffice_ExposeTheNarrowPanelTriggerAndSupervisorModalAndKeepTheDesktopPanel` | ✅ |
| The real Home page mounts the Project panel toggle and Supervisor/OpenCode trigger beside the CSS-hidden sidebar and their rendered bindings open the drawer/modal | `ResponsiveLoopSurfaceRenderingTests.HomePage_NarrowViewport_ExposesTheLoopControlsAndRosterCapacity` | ✅ |
| The Supervisor/OpenCode modal renders live loop controls and OpenCode state, toggles the review gate through LoopPanel and exposes no editable limit | `ResponsiveLoopSurfaceRenderingTests.NarrowDrawer_OpensWithTheSameLiveControlsAndReadOnlyRosterCapacity` / `NarrowDrawer_TogglesTheReviewGateAndClosesBackToTheTrigger` / `SimplifiedUiRegressionTests.SupervisorModal_OpensFromFixedBottomLeftTrigger_ShowsLiveOpenCode_AndClosesFromEscapeBackdropAndButton` | ✅ |
| Escape, the close button and the backdrop close the Supervisor/OpenCode modal and return focus to the fixed bottom-left trigger; Escape also closes the narrow project panel drawer | `ResponsiveLoopSurfaceRenderingTests.HomePage_NarrowViewport_ExposesTheLoopControlsAndRosterCapacity` / `SimplifiedUiRegressionTests.SupervisorModal_OpensFromFixedBottomLeftTrigger_ShowsLiveOpenCode_AndClosesFromEscapeBackdropAndButton` | ✅ |
| A review-gate change made through the modal/loop surface is visible to a fresh desktop loop panel | `ResponsiveLoopSurfaceRenderingTests.NarrowDrawer_TogglesTheReviewGateAndClosesBackToTheTrigger` | ✅ |
| A key that is not Escape leaves the Supervisor/OpenCode modal open | `SimplifiedUiRegressionTests.SupervisorModal_OpensFromFixedBottomLeftTrigger_ShowsLiveOpenCode_AndClosesFromEscapeBackdropAndButton` | ✅ |
| The worker OpenCode lane runs two commands at once when its concurrency is above one | `WorkerRuntimeLivenessTests.OpenCodeLane_RunsTwoCommandsConcurrently_WhenCapacityAllows` | ✅ |
| Four coding runs stay active while only the configured 2 full suites execute; the rest queue in the separate suite lane | `WorkerRuntimeLivenessTests.FullSuiteLane_QueuesUnderItsOwnCap_WhileFourCodingRunsStayActive` | ✅ |
| A `fullTestSuite` `command.run` is claimed only on the `TestSuite` lane: it stays Pending when only `CommandRun` is advertised, a regular `command.run` still claims on `CommandRun`, and the suite command claims once `TestSuite` is available | `WorkerCommandServiceTests.FullTestSuiteCommandRun_ClaimsOnlyOnTheTestSuiteLane` | ✅ |
| Two full suites run concurrently in separate worktree copies and use distinct assemblies, testhosts, containers, databases and temp directories | `ParallelTestSuiteIsolationTests.TwoFullSuites_RunConcurrentlyInSeparateWorktrees_AndBothPass` / `ParallelSuiteIsolationProbeTests.Probe_ReportsTheContainerDatabaseTempAndAssemblyUsedByThisProcess` | ✅ |
| The worker page shows the run cap and the separate 2-4 default suite cap; raising the suite cap leaves the session cap unchanged | `WorkersPageRenderingTests.Page_RendersRegisteredWorkersAndCreatesAndRevokesAWorker` / `WorkerRegistryServiceTests.SetTestSuiteCapacityOverride_ChangesOnlyTheSuiteCapAndNeverTheSessionCap` | ✅ |
| The suite lane releases an MSB3026/MSB3027 lock and the next verify build can copy the DLL | `StaleTestHostSweeperTests.Sweep_ReleasesADllHeldByATestHostSoTheNextVerifyBuildCanCopyIt` | ✅ |
| The saved worker config carries the OpenCode lane width, and a per-start option overrides the constructor default | `WorkerCoreTests.WorkerConfigStore_RoundTripsTheConfigAndFallsBackOnMalformedJson` / `WorkerRuntimeOptions_FromConfig_CarriesAndClampsTheOpenCodeLaneWidth` / `WorkerRuntimeLivenessTests.StartOptions_ReplaceTheConstructorLaneWidthForTheSavedConfig` | ✅ |
| The loop surface starts, pauses and resumes a loop from the rendered buttons | `ResponsiveLoopSurfaceRenderingTests.NarrowDrawer_StartsAStoppedLoopAndExposesPauseAndStopOnceRunning` | ✅ |
| The narrow Project panel toggle is `lg:hidden`; the Supervisor/OpenCode trigger is fixed bottom-left at every width and the project panel drawer stays within the viewport | `UiPolishContractTests.NarrowScreens_ExposeTheProjectPanelDrawerAndSupervisorModalWithoutChangingTheDesktopSidebar` / `NarrowScreens_AreHiddenFromLgUpByTheGeneratedUtility` | ✅ |
| Loop HTTP endpoints return the same state as the persisted row | `LoopApiTests.StartPauseResumeStop_ReturnsTheSameStateAsTheDatabase` | ✅ |
| An invalid loop HTTP transition returns 409 and leaves the row untouched | `LoopApiTests.InvalidTransition_ReturnsConflictAndKeepsThePersistedRow` | ✅ |
| Unknown loop HTTP projects return 404 for reads and actions | `LoopApiTests.UnknownProject_ReturnsNotFoundForReadsAndActions` | ✅ |
| Two administrators start and stop one loop and `ProjectLoop.UpdatedBy` carries each account id; a non-admin is still 403 | `LoopApiTests.TwoAdmins_StartAndStop_RecordTheirAccountIdsAsTheLoopActor` / `LoopApiTests.NonAdmin_Start_ReturnsForbiddenAndKeepsTheLoopRow` | ✅ |
| Run executor happy path | `RunExecutorTests.Execute_HappyPath_PersistsEveryCheckpointAndRetainsTheWorktree` | ✅ |
| Run executor verify failure keeps evidence | `RunExecutorTests.Execute_VerifyFailure_KeepsTheWorktreeAndRecordsStderr` | ✅ |
| A stale testhost DLL lock (MSB3026/MSB3027) is infrastructure and requeues without an agent attempt | `RunExecutorTests.Execute_StaleTestHostDllLock_IsInfrastructureAndTheLifecycleRequeuesWithoutAnAgentAttempt` / `VerifyFailureClassifierTests` | ✅ |
| A real failing test stays VerifyFailed and returns the warning-filtered tail to the builder | `RunExecutorTests.Execute_RealVerifyFailure_StaysVerifyFailedAndReturnsTheFeedbackToTheBuilder` / `VerifyDiagnosticsTests` | ✅ |
| A failing verify records exit code, duration, timeout flag and bounded, redacted, prioritized assertion/stack evidence in `Run.Feedback` and `verify.failed`; long output, stdout-only, stderr-only, timeout and the next-attempt prompt all keep the real failure | `RunExecutorTests.Execute_VerifyFailure_RecordsDetailedActionableFeedbackInRunEventsAndRequeue` / `Execute_VerifyFailure_StderrOnlyKeepsTheFailureDetails` / `Execute_VerifyFailure_StdoutOnlyKeepsTheFailureDetails` / `Execute_VerifyFailure_CouldNotStartRedactsAndNormalizesFeedbackAndEvents` / `Execute_VerifyTimeout_RecordsTimeoutFlagDurationFeedbackAndEvents` / `Execute_Retry_PromptIncludesTheDetailedVerifyFailureFromThePreviousAttempt` / `VerifyDiagnosticsTests` | ✅ |
| A failing test that mentions MSB3026/MSB3027 (or follows a lock warning) stays VerifyFailed and returns feedback, while a real English or Czech MSBuild copy-lock shape remains Infrastructure | `RunExecutorTests.Execute_RealFailingTestMentioningMsb3026_StaysVerifyFailedAndReturnsTheFeedbackToTheBuilder` / `VerifyFailureClassifierTests` | ✅ |
| The builder prompt forbids the full in-session verify and any global process kill | `TaskPromptRendererTests.Render_BuilderPromptForbidsFullVerifyAndGlobalProcessKills` / `Render_WithVerifyCommand_IncludesTheCommandWithoutTellingTheBuilderToRunIt` | ✅ |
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
| Worktree Ensure recovers a task path occupied by another branch, keeping that branch and its uncommitted work for audit | `GitWorktreeServiceTests.Ensure_RecoversADirtyWorktreeOnAnotherBranchAndKeepsTheOldBranchForAudit` / `Ensure_RepairsACleanWorktreeLeftOnAnotherBranch` | ✅ |
| Worktree Ensure recovers an orphan directory at the task path whose git metadata is broken, recreating a valid worktree on the task branch without losing branch commits | `GitWorktreeServiceTests.Ensure_RecoversAnOrphanDirectoryAndKeepsTheTaskBranchCommits` | ✅ |
| Worktree Ensure recreates a task branch whose HEAD no longer contains the reviewed commit, and keeps the old tip on an audit branch; an integration commit that contains the reviewed commit is still adopted | `GitWorktreeServiceTests.Ensure_RecreatesTheTaskBranchWhenHeadNoLongerContainsTheReviewedCommit` / `Ensure_AdoptsAWorktreeWhoseHeadContainsTheReviewedCommit` | ✅ |
| Worktree Ensure adopts an old-root worktree and prunes stale registrations | `GitWorktreeServiceTests.Ensure_AdoptsAWorktreeFromAnOldWorktreeRoot` / `Ensure_PrunesAStaleRegistrationAndRecreatesAtTheNewRoot` | ✅ |
| Worktree Ensure rejects a checkout from another repository | `GitWorktreeServiceTests.Ensure_RejectsAWorktreeFromAnotherRepository` | ✅ |
| Worktree Ensure never adopts the main checkout on the task branch | `GitWorktreeServiceTests.Ensure_NeverAdoptsTheMainCheckoutOnTheTaskBranch` | ✅ |
| Worktree Ensure reports a locked stale registration | `GitWorktreeServiceTests.Ensure_ReportsLockedStaleRegistrationAsActionableFailure` | ✅ |
| Worktree Ensure releases the task's own stale active-task lock on a missing registration or an existing checkout, and recreates/adopts on the kept branch without losing commits | `GitWorktreeServiceTests.Ensure_UnlocksOwnStaleLockOnMissingRegistrationAndRecreatesFromKeptBranch` / `Ensure_UnlocksOwnStaleLockOnExistingWorktreeBeforeAdoptingIt` | ✅ |
| Worktree Ensure never unlocks or adopts a checkout locked by another active task | `GitWorktreeServiceTests.Ensure_NeverUnlocksOrAdoptsAWorktreeLockedByAnotherActiveTask` | ✅ |
| Run executor unsafe-worktree recovery releases the task's own stale active-task lock, removes and recreates the checkout on the task branch and keeps committed work without manual unlock | `RunExecutorTests.Execute_Retry_AfterUnsafeRecoveryWithStaleActiveTaskLock_UnlocksRecreatesAndKeepsCommits` | ✅ |
| Worktree Ensure accepts a linked project path via common-dir comparison | `GitWorktreeServiceTests.Ensure_AcceptsAValidWorktreeWhenTheProjectPathIsItselfLinked` | ✅ |
| Run executor rejects a stale claim after Review without inserting a run | `RunExecutorTests.Execute_StaleClaimAfterReview_CreatesNoRunOrWorktree` | ✅ |
| Worktree resolve uses origin when the local default branch is missing | `GitWorktreeServiceTests.ResolveHandle_UsesOriginDefaultWhenTheLocalDefaultIsMissing` | ✅ |
| Worktree/session path comparison normalizes separators | `WorktreePathComparerTests.AreEquivalent_*` | ✅ |
| Worktree path identity is platform-aware (case-insensitive on Windows, ordinal elsewhere): a mixed-case Windows TEMP/project root matches Git's canonical worktree path while distinct paths stay distinct, and the adoption/retry assertions compare through the shared comparer | `WorktreePathComparerTests.AreEquivalent_MixedCaseTempProjectRoot_MatchesOnlyEquivalentPath` / `GitWorktreeServiceTests.Ensure_AdoptsTheSameWorktreeWhenWindowsTempAndProjectPathCasingDiffersFromGit` | ✅ |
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
| The shared header keeps its blur on an absolute layer, not on the `<header>` element, so fixed dialog overlays cover the viewport; the removed action slot and header controls never render | `ShellLayoutRenderingTests.Header_KeepsTheBackdropBlurOffTheHeaderElementSoFixedOverlaysCoverTheViewport` / `ShellLayoutRenderingTests.Header_HasTheSameDomAndGeometryOnBoardOfficeRunsAndRunDetail` | ✅ |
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
| An orphaned test host inside a run worktree is selected for the sweep, while a host in a sibling path, another executable, a null path or the sweeper itself is not | `StaleTestHostSweeperTests.Selection_KillsOnlyTestHostsInsideTheGivenWorktree` / `StaleTestHostSweeperTests.Selection_MatchesTheX86HostNameAndNeverTheSweeperItself` / `StaleTestHostSweeperTests.NameAndRootChecks_AreBoundaryAware` | ✅ |
| The sweep kills the target worktree's test host and leaves a live test host in a sibling worktree running | `StaleTestHostSweeperTests.Sweep_KillsOnlyTheTargetWorktreeAndLeavesASiblingTestHostAlive` | ✅ Windows |
| The runtime sweep reads a shared-executable test host's command line and still never kills the sibling worktree's host | `StaleTestHostSweeperTests.Sweep_MatchesACommandLineInTheWorktreeEvenWhenTheExecutableIsElsewhere` | ✅ Windows |
| `command.run` sweeps the mapped worktree only when the request sets `SweepStaleTestHosts` | `StaleTestHostSweeperTests.CommandRun_SweepsTheMappedWorktreeOnlyWhenTheRequestAsksForIt` | ✅ |
| The server asks the worker to sweep only for a run worktree; a project checkout command does not set the flag | `WorkerCommandRunnerTests.RunWorktreeCommand_AsksTheWorkerToSweepStaleTestHosts` / `WorkerCommandRunnerTests.ProjectCheckoutCommand_RunsOnTheProjectWorker` | ✅ Postgres |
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
| Removing a worktree releases the task's own stale active-task lock while preserving the branch and commits, and releases it even when dirty removal is refused | `GitWorktreeServiceTests.Remove_UnlocksOwnStaleActiveTaskLockBeforeRemovalAndKeepsBranch` / `Remove_WhenDirtyWithOwnStaleLock_StillReleasesTheLock` | ✅ |
| Removing a worktree never unlocks or removes another active task's checkout | `GitWorktreeServiceTests.Remove_NeverUnlocksOrRemovesAnotherActiveTasksWorktree` | ✅ |
| Only active-task lock reasons identify an owned lock; unqualified or invalid reasons stay manual | `GitWorktreeServiceTests.WorktreeLockReason_ReadsOnlyActiveTaskReasons` | ✅ |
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
| A live probe that misses its deadline while the worker heartbeats is a delayed live view, not an offline worker; a good cached read keeps its sessions under the delayed flag | `WorkerOpenCodeLiveServiceTests.GetAsync_WhenTheProbeTimesOut_ReportsDelayedNotUnreachable` / `GetAsync_WhenAProbeTimesOutAfterAGoodRead_KeepsTheSessionsAndMarksDelayed`; `ProjectPanelOpenCodeRenderingTests.DelayedProbe_ShowsLiveViewDelayedInsteadOfOffline`; `DashboardServiceTests.GetSnapshot_WhenTheWorkerProbeIsDelayed_ShowsDelayedInsteadOfOffline` | ✅ |
| The stale worker read is projected with its fetch time and marked stale, and the board/office card renders `last seen … · refreshing` instead of a fresh live claim | `DashboardServiceTests.GetSnapshot_WhenTheWorkerReadIsStale_MarksTheCardAndKeepsTheLastSeenTime` / `HomeLiveRenderingTests.Home_OpenCodeCard_WhenTheWorkerReadIsStale_ShowsLastSeenInsteadOfReadingAsFreshlyLive` / `ProjectPanelOpenCodeRenderingTests.StaleWorkerRead_ShowsLastSeenWhileTheRefreshRuns` | ✅ |
| Completed and failed `opencode.live` receipts older than five minutes are pruned on the next live enqueue for that worker; recent live receipts and other command kinds are kept | `WorkerCommandServiceTests.EnqueueLiveCommand_PrunesOnlyOldCompletedLiveReceipts` | ✅ |
| The shared board/office card shows the worker identity and the connected/empty/offline worker state instead of STREAM OFFLINE while a worker run is active | `HomeLiveRenderingTests.Home_OpenCodeCard_WithAWorkerSession_ShowsTheWorkerAndAConnectedStream` / `Home_OpenCodeCard_WhenTheWorkerIsUnreachable_ReflectsTheWorkerNotTheApp` / `ProjectPanelOpenCodeRenderingTests.WorkerActiveSession_RendersTheWorkerSessionToolAndConnectedStream` / `WorkerConnectedWithoutASession_RendersTheHonestEmptyState` / `WorkerUnreachable_ReflectsTheWorkerNotTheAppOpenCode` | ✅ |
| Supervisor runs the project verify command in the worktree | `RunExecutorTests.Execute_HappyPath_PersistsEveryCheckpointAndRetainsTheWorktree` / `Execute_VerifyFailure_KeepsTheWorktreeAndRecordsStderr` | ✅ |
| Post-exit child containment (background child outlives the shell) | `ProcessCommandRunnerTests.RunAsync_PostExitBackgroundChild_DefaultKillsIt` / `RunAsync_Cancellation_KillsBackgroundChildThatOutlivesTheShell` / `RunAsync_UnixShell_IsASessionAndProcessGroupLeader` | ✅ |
| Human reject of reviewer-approved work returns to Ready with feedback | `ReviewDecisionServiceTests.Reject_ReturnsToReadyWithFeedbackKeepsTheWorktreeAndTheNextPromptCarriesIt` | ✅ |
| Reviewer reject auto-retries without a human decision | `ReviewDecisionServiceTests.ReviewerReject_IsAutoRetriedWithoutHumanFeedbackAndKeepsReviewerEvidence` / `ReviewGateTests.ExecuteOnce_WithPolicy_ReviewerReject_AutoRetriesTheTask` | ✅ |
| The reviewer feedback signature ignores finding order, timestamps/ids and minor/nit noise, and changes on a blocker message or typed error | `ReviewFeedbackPolicyTests.Signature_IsStableAcrossFindingOrderAndIgnoresMinorAndNitFindings` / `Signature_ChangesWhenABlockerMessageOrTheTypedErrorChanges` | ✅ |
| The pure policy retries a new signature, splits a repeated one beyond the limit, splits multiple independent blockers, caps distinct feedback and blocks changed feedback at the hard budget | `ReviewFeedbackPolicyTests.Decide_NewSignatureUnderTheLimitsRetries` / `Decide_RepeatedSignatureBeyondTheLimitSplits` / `Decide_MultipleIndependentBlockersSplitsBeforeAnyRetry` / `Decide_DistinctSignatureCapSplitsOversizedFeedbackChurn` / `Decide_ChangedFeedbackWithNoAgentBudgetBlocks` / `Decide_ZeroSameSignatureLimitSplitsOnTheFirstOccurrence` | ✅ |
| The same reviewer feedback twice stops the blind retry and creates exactly one Ready Orchestrator goal with the original task, acceptance criteria, branch/worktree, findings and signature; the original is blocked and keeps its worktree | `ReviewFeedbackSplitTests.SameFeedbackTwice_SplitsIntoOneOrchestratorGoalAndStopsTheOriginal` | ✅ |
| Changed reviewer feedback still retries with the existing backoff and stores the new signature/repeat/distinct counters | `ReviewFeedbackSplitTests.ChangedFeedback_RetriesWithTheNewSignatureInsteadOfSplitting` | ✅ |
| Two distinct rejection signatures auto-retry to Ready with structured reviewer findings as persisted guidance even without free-text feedback; the repeated second signature then splits (or blocks) instead of looping | `ReviewFeedbackSplitTests.TwoDistinctRejectionsAutoRetryThenARepeatedSignatureSplitsOrBlocks` | ✅ |
| The next prompt after a reviewer rejection carries the reviewer findings, not only the feedback sentence | `ReviewDecisionServiceTests.ReviewerReject_IsAutoRetriedWithoutHumanFeedbackAndKeepsReviewerEvidence` | ✅ |
| A verify failure from a locked worktree DLL (MSB3026/MSB3027) is classified as infrastructure and does not spend an agent attempt | `RunExecutorTests.Execute_VerifyLockedWorktreeDll_IsInfrastructureInsteadOfATaskFailure` / `VerifyFailureClassifierTests.Classify_LockedWorktreeDll_IsInfrastructure` | ✅ |
| The shared failure classifier agrees in memory and in the task-attributable predicate for every infrastructure reason, worktree repair failures and case-insensitive legacy locked-DLL markers, while a real verify failure stays task-attributable | `RunFailureClassifierTests.InfrastructureReason_IsExcludedFromTheTaskAttributablePredicate` / `TaskAttributableReason_CountsTowardTheFailureStreak` / `LegacyLockedWorktreeDllVerifyFailure_IsInfrastructureInMemoryAndInThePredicate` / `GenuineVerifyFailure_WithoutLockedMarker_IsStillTaskAttributable` | ✅ |
| A stalled reviewer loop without an Orchestrator blocks with `ReviewFeedbackStalled`, creates no goal and does not loop on a second policy tick | `ReviewFeedbackSplitTests.SameFeedbackWithoutAnOrchestrator_BlocksWithTheTypedStalledReasonAndDoesNotLoop` | ✅ |
| An invalid Orchestrator plan on the split goal blocks it with `ReviewFeedbackStalled`, creates no children and leaves the original split evidence | `ReviewFeedbackSplitTests.OrchestratorPlanFailure_OnTheSplitGoal_BlocksWithTheStalledReasonAndCreatesNoChildren` | ✅ |
| A split goal at the configured depth limit blocks instead of creating an infinite chain | `ReviewFeedbackSplitTests.SplitGoalAtTheDepthLimit_BlocksInsteadOfCreatingAnInfiniteChain` | ✅ |
| Two blocker findings on distinct files split on the first feedback without spending a retry | `ReviewFeedbackSplitTests.TwoIndependentBlockers_SplitOnTheFirstFeedbackWithoutARetry` | ✅ |
| The split goal carries the reviewed branch/commit, and its delegated `Ready` children inherit that base, have `ParentTaskId=goal` and emit `task.split` with the child ids | `ReviewFeedbackSplitTests.SplitGoalDelegation_CreatesReadyChildrenAndTheSplitChildrenEvent` | ✅ |
| A one-task reassignment keeps the machine-readable split marker (source, depth, signature) while replacing the goal description with the specialist plan | `RunLifecycleTests.Apply_OneTaskPlan_PreservesTheSplitMarkerOnReassignment` | ✅ |
| The Resolve read model returns the split signature/repeat, goal and child progress and the dialog renders the reviewer requirement, goal, children and retained original branch | `TaskFailureExplanationServiceTests.ReviewFeedbackSplit_ReturnsTheSignatureGoalAndChildProgress` / `ResolveBlockedTaskDialogRenderingTests.Dialog_SplitByReviewerFeedback_ShowsTheSignatureRepeatCountAndChildren` | ✅ |
| Reviewer error auto-retries with the typed error in the next prompt | `ReviewDecisionServiceTests.ReviewerError_IsAutoRetriedWithTheTypedErrorInTheNextPrompt` / `ReviewGateTests.ExecuteOnce_WithPolicy_ReviewerError_AutoRetriesTheTask` | ✅ |
| An unreadable stored review approval blocks with `MalformedApprovalPayload` and leaves `Review` on the first tick; a malformed verdict still retries; the deterministic candidate order keeps a healthy review selectable | `ReviewDecisionServiceTests.UnreadableReviewApproval_BlocksTheTaskWithTheTypedCodeInsteadOfConflictForever` / `MalformedReviewerVerdict_RemainsRetryableAfterTheUnreadablePayloadFix` / `ReviewGateTests.ExecuteReviewOnce_CorruptReviewApproval_BlocksForAHumanAndDoesNotRetryForever` / `SupervisorLoopTests.ExecuteReviewOnce_WithACorruptPayloadAndAHealthyReview_SelectsTheHealthyReviewFirst` | ✅ |
| Reviewer-approved work is the only human-decidable state | `ReviewDecisionServiceTests.HumanDecision_CannotApproveOrRejectAReviewerRejectedRun` / `ReviewPanelRenderingTests.ReviewerReject_HidesTheHumanControlsAndExplainsTheAutomaticRetry` | ✅ |
| Autonomous mode merges and prunes a reviewer-approved run | `ReviewGateTests.ExecuteOnce_WithAutonomousMode_ReviewerApproves_AutoMergesAndPrunes` / `ReviewDecisionServiceTests.AutonomousApprove_WithAMergeConflict_IntegratesAndLandsInTheDefaultBranch` | ✅ |
| A conflicting reviewed run is integrated automatically | `ReviewDecisionServiceTests.AutonomousApprove_WithAMergeConflict_IntegratesAndLandsInTheDefaultBranch` / `Approve_WithAnUnresolvableConflict_IsTypedAndLeavesTheTaskInReviewAndTheCheckoutClean` | ✅ |
| An unresolved conflict blocks only after the integration budget | `ReviewDecisionServiceTests.AutonomousApprove_WithAnUnresolvableConflict_BlocksOnlyAfterTheIntegrationBudget` | ✅ |
| A recovered integration tip is reused after a crash; the reviewed work lands or is already merged once, while an unrelated branch move is still stale | `ReviewDecisionServiceTests.Approve_AfterACrashedIntegration_ReusesTheRecordedTipAndLandsTheReviewedWorkOnce` / `AutonomousApprove_AfterACrashedIntegration_RetriesTheRecordedTipOnce` / `Approve_WhenTheRecordedIntegrationIsAlreadyMerged_RecoversAsAlreadyMergedOnce` / `Approve_WhenTheRunBranchMovedToAnUnrelatedCommit_IsStaleAndNeverMerges` / `ReadVerifiedIntegrationTip_OnlyAcceptsAVerifiedLandedAttemptForTheReviewedCommit` / `ReadVerifiedIntegrationTip_RejectsAnotherReviewedCommitAFailedVerifyAndMalformedPayloads`; `GitWorktreeServiceTests.Merge_WithTheRecordedIntegrationTip_MergesTheVerifiedTipAndTheReviewedWork` / `Merge_WhenTheRecordedIntegrationIsAlreadyMerged_IsAlreadyMerged` / `Merge_WhenTheRecordedIntegrationDoesNotMatchTheBranchTip_IsStillStale` / `Merge_WhenTheRecordedIntegrationDoesNotContainTheReviewedCommit_IsStillStale` | ✅ |
| An unresolved conflict returns one bounded remediation with the reviewer findings and integration evidence, and the next prompt carries the rebase instruction | `ReviewDecisionServiceTests.AutonomousApprove_WhenIntegrationFails_ReturnsToReadyWithRemediationEvidenceAndTheNextPrompt` | ✅ |
| A spent remediation budget, or remediation disabled, blocks the unresolved conflict | `ReviewDecisionServiceTests.AutonomousApprove_WithAnUnresolvableConflict_BlocksOnlyAfterTheIntegrationBudget` / `ReviewDecisionServiceTests.AutonomousApprove_WhenTheRemediationBudgetIsSpent_BlocksForAHuman` | ✅ |
| Review mode is a persisted project setting with an API and panel toggle | `LoopApiTests.ReviewMode_SwitchesBetweenHumanAndAutonomousAndRejectsUnknownModes` / `LoopPanelRenderingTests.ReviewMode_DefaultsToHumanAndTogglesFullAutonomyThroughThePanel` | ✅ |
| A review-mode switch sends the mode the rendered button promised plus the mode it rendered from; a concurrent admin change returns a typed conflict, re-reads the persisted mode and never writes the stale opposite | `LoopPanelRenderingTests.ReviewMode_ConcurrentChange_RejectsTheStaleIntentWithATypedRefreshMessage` / `LoopApiTests.ReviewMode_ConditionalSwitch_AppliesThePromisedModeAndRejectsAStaleExpectedMode` | ✅ |
| Screenshot evidence is ignored, captured, listed and streamed | `ReviewEvidenceStoreTests.PrepareAsync_CreatesASelfIgnoringEvidenceFolderForALocalRun` / `CaptureAsync_CopiesImagesAndNormalizesTheManifestCaptions` / `OpenAsync_RejectsPathTraversalAndUnknownFiles` / `ReviewApiTests.Evidence_ListsAndStreamsTheCapturedScreenshot` / `ReviewPanelRenderingTests.Screenshots_RenderAGalleryWithTitlesCaptionsAndTheEvidenceUrl` | ✅ |
| Worker evidence is prepared and uploaded on the worker, never on the app host | `ReviewEvidenceStoreTests.RemoteRun_PreparesAndCapturesOnTheWorkerWithoutTouchingItsHostPath` / `WorkerEvidenceCommandTests.PrepareAndCapture_RunOnTheWorkerAndUploadTheManifest` / `WorkerGitWorktreeServiceTests.Evidence_IsUploadedFromTheWorkerIntoTheServerStore` | ✅ |
| A maximum 25 MiB evidence snapshot serializes to ~35 MB, above the old 30,000,000-byte Kestrel default and below the 64 MiB completion route; the route accepts a result above the old default and the client maps 413 to a typed `TooLarge` outcome | `WorkerEvidenceCommandTests.MaximumEvidenceSnapshot_FitsTheCompletionTransportWithAMargin` / `WorkerApiTests.CommandCompletion_AcceptsAResultAboveTheKestrelDefaultBodyLimit` / `WorkerCoreTests.WorkerApiClient_MapsAnOversizedCompletionToATypedTerminalOutcome` | ✅ |
| A completed evidence capture is compacted to a summary receipt after the waiter reads it, while the returned snapshot and idempotent duplicate post still work | `WorkerGitWorktreeServiceTests.Evidence_IsUploadedFromTheWorkerIntoTheServerStore` | ✅ |
| Terminal non-live command receipts older than seven days are pruned by maintenance; recent, live, pending and running rows are kept | `WorkerCommandServiceTests.FailStaleCommands_PrunesOnlyOldTerminalNonLiveReceipts` | ✅ |
| Worker evidence failure keeps the review and records a visible notice | `ReviewEvidenceStoreTests.RemoteFailure_KeepsThePreviousGalleryAndReturnsAClearWarning` / `ReviewGateTests.WorkerEvidenceFailure_DoesNotFailTheReviewAndRecordsAVisibleNotice` / `ReviewPanelRenderingTests.EvidenceNotice_RendersWhenTheWorkerCouldNotProvideScreenshots` | ✅ |
| Reviewer verdict, human merge and prune | `ReviewGateTests.ExecuteOnce_Success_LeavesTheTaskInReviewAndPersistsTheReviewerVerdict` / `ReviewDecisionServiceTests.Approve_MergesIntoTheDefaultBranchTransitionsToDoneAndPrunes` / `ReviewApiTests.Approve_MergesPrunesAndASecondApproveIsIdempotent` | ✅ |
| Every successful merge runs the superseded-task reconciliation with the merged run, commit and default branch | `ReviewDecisionServiceTests.Approve_RunsTheSupersededTaskReconciliationAfterTheSuccessfulMerge` | ✅ |
| A blocked task whose branch or latest reviewed commit is already on the default branch is closed as superseded, while unmerged branches and uncommitted worktrees stay blocked | `TaskSupersessionReconcilerTests.ReconcileAfterMerge_ClosesMergedTasksAndKeepsUnmergedWorkBlocked` / `ReconcileAfterMerge_WhenTheBranchWasPruned_UsesTheMergedRunCommit` | ✅ Postgres |
| Two reviewers approve and reject and the decision payload carries the acting account id, while a non-reviewer is still 403; the panel sends and renders the account id | `ReviewApiTests.TwoReviewers_PersistTheirAccountsAndANonReviewerStaysForbidden` / `ReviewPanelRenderingTests.HumanDecision_UsesTheSignedInAccountAndRendersTheAccountId` | ✅ |
| Concurrent reject while an approve merge is in flight is a typed conflict and the merge is still recorded | `ReviewDecisionServiceTests.ConcurrentReject_WhileAnApproveMergeIsInFlight_IsConflictAndTheMergeIsStillRecorded` | ✅ |
| Autonomy session review page renders the persisted report, feature evidence, verify, findings, risk and recommendation | `AutonomySessionReviewRenderingTests.Page_RendersThePersistedReportFeaturesEvidenceRiskAndEligibleControls` / `AutonomySessionReviewServiceTests.Get_ReturnsThePersistedReportFeaturesEvidenceVerifyRiskAndRecommendation` | ✅ |
| Autonomy approve merges only into the project default branch and records the human decision | `AutonomySessionReviewServiceTests.Approve_MergesIntoTheProjectDefaultBranchAndRecordsTheHumanDecision` / `AutonomySessionReviewRenderingTests.Card_ApproveMergesAndReReadsThePersistedDecisionWithTheControlsHidden` / `AutonomySessionReviewApiTests.ApproveThenReject_ReturnsOkThenATypedConflict` | ✅ |
| Autonomy approve refuses main/master and no path merges main | `AutonomySessionReviewServiceTests.Approve_WhenTheDefaultBranchIsMain_IsAConflictAndNoPathMergesMain` | ✅ |
| Autonomy reject requires a note, blocks the feature and keeps the branch and worktree | `AutonomySessionReviewServiceTests.Reject_BlocksTheTaskPersistsTheNoteAndKeepsTheBranchAndWorktree` / `AutonomySessionReviewRenderingTests.Card_RejectWithANoteBlocksAndRendersThePersistedNote` / `AutonomySessionReviewApiTests.RejectWithoutANote_ReturnsBadRequestAndKeepsTheTaskInReview` | ✅ |
| Autonomy request changes requeues the same task with the note, backoff and kept branch | `AutonomySessionReviewServiceTests.RequestChanges_RequeuesTheSameTaskWithTheNoteAndKeepsTheBranch` / `AutonomySessionReviewRenderingTests.Card_RequestChangesRequeuesWithTheNoteAndRendersTheRequeue` / `AutonomySessionReviewApiTests.RequestChanges_ReturnsReadyWithTheNoteInTheFeedback` | ✅ |
| A terminal autonomy session refuses request changes, reassignment and child creation with a typed reason; the task stays Review or becomes Blocked, is not claimable, and the session/proposal audit is unchanged; a running session still requeues | `AutonomySessionReviewServiceTests.RequestChanges_WhenTheSessionEnded_IsATypedConflictAndTheTaskCannotBeClaimed` / `RequestChanges_WhenTheSessionIsRunning_StillRequeuesTheSameTask` / `CoordinatorReject_WhenTheSessionEnded_IsTypedAndNeverRequeuesTheFeature` / `RunLifecycleTests.Apply_AutonomyOneTaskPlan_WhenTheSessionEnded_BlocksWithoutReassigningOrRequeueing` / `Apply_AutonomyMultiTaskPlan_WhenTheSessionEnded_BlocksWithoutCreatingAChild` / `AutonomySessionRunnerTests.StopAsync_WithAFeatureInReview_LeavesItForHumanReviewAndCreatesNoNewRun` / `AutonomySessionReviewRenderingTests.Page_WhenTheSessionEnded_KeepsApproveAndRejectButDisablesRequestChanges` / `AutonomySessionReviewApiTests.RequestChanges_WhenTheSessionEnded_ReturnsTypedConflictAndKeepsTheTaskInReview` | ✅ |
| Autonomy repeat decisions are idempotent and stale/conflicting actions are typed conflicts | `AutonomySessionReviewServiceTests.Approve_MergesIntoTheProjectDefaultBranchAndRecordsTheHumanDecision` / `Reject_BlocksTheTaskPersistsTheNoteAndKeepsTheBranchAndWorktree` / `RequestChanges_RequeuesTheSameTaskWithTheNoteAndKeepsTheBranch` / `Decide_WhenANewerRunExists_IsAConflictAndNeverMergesTheStaleRun` / `Decide_WhenTheReviewerDidNotApprove_IsNotEligible` / `AutonomySessionReviewRenderingTests.Card_StaleDecisionIsATypedConflictAndThePageReReadKeepsThePersistedState` / `AutonomySessionReviewApiTests.ApproveThenReject_ReturnsOkThenATypedConflict` | ✅ |
| The run review surface refuses autonomy features and links to the session page | `AutonomySessionReviewServiceTests.RunReviewSurface_RefusesAnAutonomyFeatureAndPointsToTheSessionPage` / `AutonomySessionReviewRenderingTests.RunReviewPanel_HidesTheControlsAndLinksToTheAutonomySessionPage` | ✅ |
| Project settings read/write, validation and the real settings page | `ProjectSettingsServiceTests.GetAsync_ReturnsTheProjectRolesAndAgents` / `UpdateProjectAsync_PersistsEveryEditableField` / `AddUpdateAndRemoveAgent_PersistsTheProjectRosterAndModelOverride` / `Validation_RejectsDuplicateDeskInvalidModelAndAnUnknownReviewerRole` / `UpdateRoleAsync_ChangesTheFallbackModelAndValidatesThePermissionsJson` / `RemoveAgentAsync_RefusesAnAgentWithRunHistory` / `SettingsPage_RendersThePersistedProjectAndSavesThroughTheRealFormMethod` | ✅ |
| Role scope stays inside the shared library and the project's own teams: a new project is staffed only from shared roles on its default team, the reviewer setting resolves and persists only a shared role, the settings view and pickers exclude another project's team roles, the add/hire/edit/save writes reject a foreign team role, the reviewer picker offers no team role, the new-agent default role is shared, the remediation chat never borrows a team-scoped reviewer agent, and the recovery programmer is the shared role | `ProjectServiceTests.CreateAsync_WithAnotherProjectsTeamRoles_StaffsOnlySharedRoles` / `ProjectSettingsServiceTests.UpdateProjectAsync_WithSharedAndTeamReviewerRoles_PersistsTheSharedReviewer` / `GetAsync_ListsSharedAndOwnTeamRoles_ButNoForeignTeamRole` / `SettingsPage_OffersOwnTeamRolesOnly_AndDefaultsTheNewAgentRoleToShared` / `AddUpdateAgentAndSaveRole_CannotUseAnotherProjectsTeamRole` / `TaskRecoveryCoordinatorTests.Remediation_WithATeamProgrammerPresent_ResolvesTheSharedProgrammer` / `RemediationChatServiceTests.Send_WithAReviewerNameThatOnlyATeamRoleHas_NeverBorrowsTheTeamReviewer` | ✅ |
| AI role assistant draft, typed failures and human confirmation | Open the role library, draft a role from a brief, then create it | A valid answer returns the display name, OpenCode agent name, model, full system prompt and strict permissions JSON; the draft itself writes no role row, and only `CreateRoleAsync` from the human-confirmed form persists it. A timeout, malformed answer, empty answer and oversized brief return their typed code with no role row; an oversized brief never creates a session. A second concurrent draft is `Busy` without queueing. The configured shared `RoleName` must exist, be deny-only, have a parsable model and not collide with any role `AgentName`, and a failure returns `RoleMissing`, `RoleUnsafe` or `ModelInvalid` with no session. The session directory is `<project.RepoPath>/.atrium/role-assistant/<uuid>`, not the app temp directory, and it is removed after the draft. Secrets in the brief, built prompt, draft prompt and logs are redacted (`RolePromptAssistantServiceTests.DraftAsync_SuccessfulDraft_ReturnsEveryFieldAndPersistsNothing` / `DraftAsync_AfterApply_SavesOnlyThroughTheOrdinaryCreateRolePath` / `DraftAsync_MissingOrUnsafeSharedRoleFailsBeforeAnySession` / `DraftAsync_InvalidModelOrCollidingAgentNameFailsBeforeAnySession` / `DraftAsync_Timeout_ReturnsTypedFailureAndWritesNoRole` / `DraftAsync_MalformedOutput_ReturnsTypedInvalidOutputAndWritesNoRole` / `DraftAsync_EmptyOutput_ReturnsTypedEmptyOutputAndWritesNoRole` / `DraftAsync_OversizedBrief_ReturnsTypedFailureBeforeAnySession` / `DraftAsync_SecondConcurrentDraft_IsBusyAndNeverQueues` / `DraftAsync_RedactsSecretsFromBriefPromptAndDraft` / `DraftAsync_ConfirmedDraft_PersistsOnlyRedactedFieldsAndNoSecret` / `RolePromptBuilder_RedactsAndBoundsThePrompt`) | ✅ |
| AI role assistant read-only seam and answer parser | Inspect the seam, the production adapter and parse assistant answers | The seam exposes only create-session, ask and stop, with no edit or shell operation. The production adapter creates only a `RoleAssistant` session, selects the configured neutral agent with the shared role's model, returns the published assistant summary, and maps a timeout, a protocol failure and an unknown agent to the typed `Timeout`, `ProtocolError` and `RoleMissing` codes without a raw transport sentence. An expired session is a protocol error, not an unavailable assistant (`RolePromptAssistantServiceTests.RolePromptAssistantSeam_ExposesOnlyCreatePromptAndStop` / `RolePromptAssistantAgentTests.CreateSessionAsync_UsesTheRoleAssistantLaneAndTheConfiguredNeutralAgent` / `AskAsync_ReturnsThePublishedSummaryAndNeverLeaksThePromptAsAnAnswer` / `AskAsync_TimeoutBecomesATypedTimeoutWithoutARawMessage` / `AskAsync_ProtocolFailureBecomesATypedProtocolError` / `AskAsync_ExpiredSessionIsAProtocolErrorNotAnUnavailableAssistant` / `CreateSessionAsync_UnknownAgentBecomesRoleMissingWithoutASession`). The parser accepts a raw object or exactly one fenced block and rejects unknown/missing keys, non-JSON prose, an invalid agent name, bad permission values, an invalid model reference and an over-long prompt; a prompt between the redaction default and the configured cap is preserved intact and an over-cap prompt is rejected rather than shortened (`RolePromptDraftParser_ToleratesOneFenceAndRejectsInvalidRoles` / `RolePromptDraftParser_PreservesAValidLongPromptAndRejectsOneOverTheCap`) | ✅ |
| AI role assistant dialog in English and Czech | Open the New role form and Draft with AI | The rendered dialog exposes the stable hooks `role-ai-dialog`, `role-ai-brief`, `role-ai-context`, `role-ai-idle`, `role-ai-generate`, `role-ai-preview`, `role-ai-apply` and `role-ai-discard`; reopening clears the previous brief, and the brief maximum comes from the configured options. A draft prefills every preview field, Apply copies all five values into the New role form, and Create role is the only persisted write. A timeout, invalid answer and oversized brief render `role-ai-error` with their `data-reason` and leave no role row. Czech renders the full Czech copy while every data-testid stays English (`RolePromptAssistantRenderingTests.Dialog_English_DraftsPrefillsEveryFieldAndPersistsNothingBeforeConfirm` / `Dialog_Failure_RendersTypedErrorAndWritesNoRole` / `Dialog_Czech_RendersCzechCopyAndStableTestIds` / `Dialog_UsesTheConfiguredBriefCapInsteadOfAHardcodedOne` / `Dialog_ReopeningClearsThePreviousBrief`) | ✅ |
| Project lifecycle dialog | Archive, delete and restore confirmations | Exact title/body/kept/removed copy with each `data-count` on the line it describes, including `unmerged-branches` and the "not merged into {defaultBranch}" copy; an unset `WorktreeRoot` resolves to `<RepoPath>/.atrium/worktrees` exactly like the service; delete confirm stays disabled until the trimmed case-sensitive name and a required radio replacement match; name mismatch renders `role="alert"`, `aria-invalid` and the inline error and Enter sends nothing; the replacement picker is a `role="radiogroup"` of archived projects (`data-archived="true"`) with no leave-empty option the service refuses, and no picker when another active project exists; every typed refusal maps to the documented copy instead of the service message, so the non-UI cleanup clause is never rendered: active-run, live-lease, active-session and OpenCode-unreachable blockers carry their `data-reason`, and a race or pre-commit refusal includes `Nothing was deleted. … The project is unchanged.`; a pre-commit blocker hides the confirm in favour of Close and Enter cannot resend past it, and a post-commit `cleanup_failed` renders the warning with no retry and reports completion when closed; archive/restore call the service and raise the completed outcome; the dialog activates the focus trap with the invoking control as the return target | ✅ |
| Project lifecycle entry points | Header project switcher and `/settings/{projectId}` Danger zone | The switcher lists every permitted active project, highlights the current one and offers a project-settings link; archived projects are absent from the switcher; archive, restore and delete are driven from the settings Danger zone through the shared dialog, so no standalone project list route remains | ✅ |
| Project lifecycle settings | `/settings/{projectId}` Danger zone | Danger zone exposes archive/delete for an active project and restore-only for an archived one; the last active project's archive button is disabled with `aria-describedby="project-archive-last-active"` and the documented reason; both actions drive the shared dialog rather than calling the service directly; archive renders the read-only banner, `data-state="archived"`, `inert` settings and `project-lifecycle-status`; restore returns the project to active; a refused action or a cancelled dialog re-reads the settings and directory so the page is never stale; delete navigates to the restored replacement or the board; a post-commit cleanup warning navigates away from the vanished project after Close; persisted `ArchivedAt`, the restored replacement and the removed row are asserted after each action | ✅ |
| Worker registry hashes tokens, tracks presence and validates repositories | `WorkerRegistryServiceTests.CreateAsync_ReturnsTheTokenOnceAndStoresOnlyItsHash` / `HeartbeatAsync_UpdatesPresenceAndRepositoriesAndOnlineWindow` / `HeartbeatAsync_RejectsUnknownAndRevokedTokens` / `CreateAsync_RejectsADuplicateName` | ✅ |
| Worker command queue enqueues, claims, completes, times out and rejects an offline worker | `WorkerCommandServiceTests.EnqueueAndNextAndComplete_RoundTripsThroughPostgres` / `EnqueueAndWait_TimesOutAndMarksTheCommandFailed` / `EnqueueAndWait_RejectsAnOfflineWorker` | ✅ |
| Revocation is a kill switch: the claim SQL joins the registry and refuses a revoked or non-present worker, Pending commands fail with `WorkerRevoked` and their waiters observe it, Running commands stop being renewed and are settled with an audit, a non-revoked worker is unaffected, and the worker API still returns 401 | `WorkerCommandServiceTests.NextAsync_ForARevokedWorker_ReturnsNothingEvenWithAPendingCommand` / `NextAsync_OutsideThePresenceWindow_ReturnsNothing` / `RevokeAsync_FailsPendingCommandsAndTheWaiterObservesTheTypedReason` / `RevokeAsync_StopsRenewingARunningCommandAndTheSweepSettlesIt` / `RevokeAsync_LeavesANonRevokedWorkersCommandsClaimable` / `WorkerRegistryServiceTests.RevokeAsync_FailsPendingCommandsWithTheRevokedReasonAndAuditsThem` / `WorkerApiTests.RevokedWorker_CannotClaimAPendingCommandAndTheCommandFails` | ✅ |
| A worker instance's heartbeat owns its running commands: listed commands are renewed, an unlisted command older than the claim grace is abandoned with a terminal failure the waiter observes, and a command claimed while the heartbeat request was in flight stays Running for the next beat instead of failing the run | `WorkerCommandServiceTests.HeartbeatWithTheActiveCommand_ExtendsThatLeaseAndLeavesItRunning` / `HeartbeatWithoutAnActiveCommand_FailsTheRunningCommandAndTheWaiterSeesIt` / `ANewWorkerInstance_FailsThePriorInstancesRunningCommand` / `HeartbeatThatRacesAClaim_DoesNotAbandonTheJustStartedCommand` / `Heartbeat_ExtendsTheListedCommandAndFailsTheOtherRunningCommand` / `CompletionAfterTheRowFailed_IsReportedTerminallyWithoutOverwritingTheFailure` / `AnOlderWorkerWithoutAnInstanceId_StillExtendsEveryRunningCommand` | ✅ |
| OpenCode calls route to the assigned worker and local fallback remains available | `WorkerOpenCodeRouterTests.CreateSessionAndSetAgent_RouteThroughTheWorkerCommandQueue` / `WorkerCoreTests.WorkerOpenCodeExecutor_MapsTheSharedDirectoryAndRunsASession` | ✅ |
| The router records the worker's actual session directory: a matching mapped checkout passes the run/review guard, a different actual directory reaches the guard as a different server path and is rejected, and a legacy response without a directory keeps the requested fallback | `WorkerOpenCodeRouterTests.CreateSession_WorkerReportsADifferentDirectory_ReturnsTheMappedActualForTheGuardToReject` / `WorkerOpenCodeRouterTests.CreateSession_WorkerOmitsTheDirectory_LegacyResponseKeepsTheRequestedPath` / `WorkerOpenCodeRouterTests.CreateSession_MatchesAWindowsLocalRootCaseInsensitivelyWithW14MappingRules` / `WorkerCoreTests.WorkerOpenCodeExecutor_ReportsTheActualSessionDirectoryToTheServer` / `WorkerPathMapperTests.IsSameWorkerDirectoryAsync_*` | ✅ |
| Worker session ownership survives an app restart: a worker-backed chat keeps its worker and chat lane, a legacy run session is adopted from its Run row, a review session keeps the reserved reviewer lane, a no-run project-checkout chat uses the project default worker, and a local session stays local | `WorkerOpenCodeRouterTests.WorkerChatSession_KeepsItsWorkerAndChatLane_AfterARouterRestart` / `WorkerOpenCodeRouterTests.RunSessionOwnership_IsAdoptedAndSurvivesARouterRestart` / `WorkerOpenCodeRouterTests.ReviewSession_IsMarkedForTheReservedReviewerLane` / `WorkerOpenCodeRouterTests.CreateSession_ForANoRunProjectCheckoutChat_UsesTheProjectDefaultWorker` / `WorkerOpenCodeRouterTests.LocalSession_StaysLocal_AfterARouterRestart` | ✅ |
| Worker path mappings use the longest prefix for prompts and session directories, keep a Windows root's separator, match Windows local prefixes case-insensitively and reverse-map a reported directory without changing the forward direction | `WorkerCoreTests.WorkerPathMapper_*` / `WorkerPathMapperTests.MapAsync_*` / `WorkerPathMapperTests.UnmapAsync_*` / `WorkerPathMapperTests.IsSameWorkerDirectoryAsync_*` / `RunExecutorTests.Execute_WithAnAssignedWorker_StoresTheWorkerAndRendersTheMappedPromptPaths` | ✅ |
| Project and agent worker assignments persist in settings | `ProjectSettingsServiceTests.WorkerAssignments_PersistOnTheProjectAndAgent` | ✅ |
| Worker-owned git creates, commits, merges and deletes on the worker | `WorkerGitWorktreeServiceTests.EnsureCommitMergeAndDelete_RunOnTheWorker` | ✅ |
| A typed worker worktree failure survives the worker boundary | `WorkerCoreTests.WorkerCommandErrors_PreserveTheTypedWorktreeReason` / `WorkerGitWorktreeServiceTests.EnsureCommitMergeAndDelete_RunOnTheWorker` | ✅ |
| A hung worker command is isolated by lane, posted as timed out and leaves the worker Online | `WorkerRuntimeLivenessTests.WorkerRuntime_KeepsLanesIndependentWhenACommandHangs` | ✅ |
| Shutdown abandons an executor that ignores cancellation instead of hanging | `WorkerRuntimeLivenessTests.WorkerRuntime_StopsEvenWhenAnExecutorIgnoresCancellation` | ✅ |
| Server and worker share git, OpenCode, wait and command-run deadlines | `WorkerRuntimeLivenessTests.WorkerCommandTimeouts_MapKindsToTheSharedServerDeadlines` | ✅ |
| Board project switcher loads a persisted project and lists every project | `DashboardProjectSelectionTests.GetSnapshot_WithAProjectId_ReadsThatProjectAndListsAllProjects` / `GetSnapshot_WithAnUnknownProjectId_ReturnsNull` / `HomeLiveRenderingTests.Home_ProjectSwitcher_ListsEveryProjectAndLoadsTheSelectedBoard` | ✅ |
| Worker HTTP surface creates, heartbeats, lists and revokes | `WorkerApiTests.CreateHeartbeatListAndRevoke_RoundTripThroughTheApi` / `HeartbeatWithoutAValidToken_IsUnauthorized` | ✅ |
| Tray core scans repos, persists config, authenticates and heartbeats | `WorkerCoreTests.RepoScanner_ReportsTheRootAndDirectChildRepositories` / `WorkerConfigStore_RoundTripsTheConfigAndFallsBackOnMalformedJson` / `WorkerApiClient_SendsTheBearerTokenAndParsesTheHeartbeat` / `WorkerApiClient_ThrowsATypedErrorForUnauthorized` / `WorkerRuntime_BeatsImmediatelyAndReportsOnline` / `WorkerRuntime_RejectsIncompleteConfigWithoutStarting` | ✅ |
| The moved Worker registry panel in Administration / Atrium settings renders the registry and creates, saves capacity and revokes a worker | `WorkersPageRenderingTests.Page_RendersRegisteredWorkersAndCreatesAndRevokesAWorker` / `AdminSettingsPageTests.AdminSettings_RendersMovedWorkersAndHiringControls_AndSavesBoth` | ✅ |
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

### Worker self-update manual path

1. Run the worker from its deployed folder with `updateSourcePath` set to the AgentAtrium checkout
   (or place the install inside that checkout so the ancestor walk finds it). Confirm `/workers`
   shows its build commit, `Build current`/`Stale build`, and that the worker advertises
   `worker.update`; a worker that cannot resolve a checkout is refused with `UpdateUnsupported`.
2. Click **Update worker** (or `POST /api/workers/{id}/update`). While a run or reviewer session is
   active the request returns `409` with `RunsActive` or `ReviewerSessionActive` and no command row;
   a task that is already claimed (`TaskItems.Status = Running`) blocks the update even before its
   run row exists. Bridge commands enqueued after the update are refused until the worker heartbeats
   again: the command row completes when the applier starts, so a heartbeat after that completion is
   what proves the restarted process is up.
3. On an idle worker the command is queued. The worker publishes into
   `<install-parent>/.<install-name>.update-<id>/` on the install volume, starts a detached copy of
   the staged build, and the new worker writes `applied.json` after its first successful heartbeat.
   The applier waits up to 30 seconds for the old worker to exit gracefully; if it does not, it
   stops only the old worker pid (never a process-tree kill, because the applier is a child of the
   old worker) and then swaps `staging/` into the install directory. Only after the new worker
   confirms its heartbeat does the applier remove `backup/`; the next heartbeat reports the built
   commit and the card flips to `Build current`. The `plan.log` records the stop, swap and
   confirmation lines, such as `The old worker process was stopped.` and
   `The new worker confirmed commit '…'.`.
4. Break the source checkout (or make the install parent unwritable) and repeat: the command fails
   before the old process stops, the old worker keeps heartbeating and the page still shows the old
   commit. Stop the new build before it heartbeats (for example point it at bad configuration): the
   applier removes the new install and restarts the backup. Make the staged copy fail partway (a
   locked file in `staging/`): the partial install is removed, the backup is restored and started,
   and a restore that cannot complete starts nothing and leaves `backup/` for manual recovery. No
   local scheduled script is involved.
5. Open the tray Settings, press **Save & start** without touching anything, and confirm
   `%APPDATA%\AgentAtrium\worker.json` still contains `updateSourcePath` and
   `updateInstallDirectory`; the workers page must still report `worker.update` instead of
   `UpdateUnsupported`.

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
- `GitWorktreeServiceTests` exercise the real git binary against `ToyRepoFixture`; no fake git layer. They cover branch/path/base creation, self-ignoring default roots, duplicate refusal, dirty detection, commit shas, the staged diff basis, retry reuse, removal and lock handling, typed root failures, locale stability, paths with spaces and Windows mixed-case worktree path identity (`Ensure_AdoptsTheSameWorktreeWhenWindowsTempAndProjectPathCasingDiffersFromGit`).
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
- Verify failure: the agent edits a non-marker file; verify exits 1; the run is `Failed`/`VerifyFailed`, the worktree and branch are kept, and `Run.VerifyStderr`/`Feedback` contain the script's stderr. The feedback and the `verify.failed` event also record exit code, duration, timeout flag and bounded actionable failure details; newline endings are normalized and secrets are redacted. A timeout emits `verify.timed_out` as well and keeps the timeout flag plus partial output; the next attempt's prompt carries the detailed failure.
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
- Recovery crash window: a run that is already `Succeeded` with its commit while the task is still `Running` is moved to `Review` by `RecoverExpiredAsync`, which writes the same `review.pending` marker and agent cost in its transaction. A repeated recovery and a late lifecycle application both see the marker and add no second cost (`RunLifecycleTests.Apply_SuccessAfterLeaseRecovery_FindsTheMarkerAndDoesNotAddTheCostAgain`).
- Marker atomicity: a command interceptor fails the `RunEvents` INSERT; the agent cost and the marker roll back together, the task stays `Review` and no event exists.
- Failure below the attempt budget: the task returns to `Ready` at `now + RetryBackoffSeconds` with the lease cleared, the agent becomes `Idle`, cost is added and the event says `Running -> Ready`.
- Failure at the budget: the task is `Blocked` with the mapped `TaskStopReason` and `StopDetail`, the agent becomes `Idle` and cost is added; the event carries the stop reason.
- A second active run for the same agent (the schema allows one active run per task, not per agent): applying the older run's success or failure adds its cost, but the agent keeps the newer run's `Working` state, `CurrentTask` and `StateChangedAt`. The lifecycle statement checks for another active run before publishing `Idle`. Covered by `RunLifecycleTests.Apply_SuccessWhileAnotherRunForTheAgentIsActive_AddsCostButKeepsTheLiveState` and `Apply_FailureWhileAnotherRunForTheAgentIsActive_AddsCostButKeepsTheLiveState`.
- `ActiveRunExists`: `Ready` with backoff, no agent change and no cost.
- `AgentMissing`/`ProjectMissing`/`PromptFailed`: `Blocked` with `HumanBlocked`, no agent change and no cost. These tests start from `Idle`, because a configuration failure never reaches the executor's start transition; the message and cost stay unchanged.
- A stale claim whose task recovery already returned to `Ready` (`LeaseExpired`): no-op, no cost and no event. A `LeaseLost` run whose claim still owns the Running task is retried on the infrastructure budget: the agent attempt is given back, `InfrastructureAttempts` advances and the task returns to `Ready`.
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
- A reviewer reject or reviewer output error with policy enabled returns the task to `Ready` with a
  `review.decision` row whose actor is `supervisor`, no human feedback, and a `review.auto_retry`
  event. The worktree is kept and the next prompt labels the evidence as reviewer evidence.
- A reviewer configuration or run-evidence failure with policy enabled does not requeue the
  builder: the task is `Blocked` with `TaskStopReason.ReviewerConfigFailed` and the reviewer error
  code in `StopDetail`, `AgentAttempts`/`Attempts` are unchanged, no decision row is invented and
  no second run exists. `ReviewGateTests.ExecuteOnce_WithPolicy_ReviewerConfigurationError_BlocksForAHumanWithoutRerunningTheBuilder`
  exercises the production `ReviewPolicyGate` path; `ReviewDecisionServiceTests.ReviewerConfigurationFailure_BlocksWithTheTypedReasonWithoutSpendingAnAgentAttempt`
  covers the coordinator directly. `LoopMaintenancePolicyTests.QueueEmptyWithABlockedReviewerConfiguration_IsNeedsAttentionWithTheTypedReason`
  keeps the project loop's attention reason typed instead of `MaxAttempts`.
- Autonomous mode merges a reviewer-approved run, moves it to `Done`, prunes and records
  `review.merged`. A content conflict is integrated first: the default branch is merged into the
  run branch, the reviewed side wins the first attempt, the verify command runs and the merge is
  retried; the task lands in `Done` with `review.integration_succeeded` and the run attempt counter
  unchanged. A modify/delete conflict the automatic resolver refuses first returns the task to
  `Ready` with `IntegrationRemediation` after `Supervisor:IntegrationAttempts`
  (`review.integration_attempt` x budget, `review.integration_exhausted`): the decision payload keeps
  the reviewer findings, `RemediationDetail` and the integration output, `review.remediation_requested`
  is emitted, and the next claimed run's prompt carries the rebase instruction and evidence. With
  `MaxIntegrationRemediations=0`, or after the bounded remediation is spent, the task blocks with
  `ReviewMergeFailed` and `AutoMergeFailed`, keeping the worktree and branch. A verify failure after
  a successful integration, or a repeated stale-base merge failure, uses the deterministic
  auto-repair policy: it returns the task to `Ready` with a bounded
  `Supervisor auto-repair guidance:` description section, a `review.auto_repair` event and the same
  branch/worktree while the signature/backstop limits allow. Only after the same signature repeats
  beyond `Supervisor:AutoRepairSameFailureLimit`, or the per-task
  `Supervisor:AutoRepairMaxAttempts` backstop is reached, does the task block with
  `ReviewMergeFailed` and `AutoMergeFailed`; `StopDetail` names the repeat/backstop. A
  preflight/configuration/protected-branch failure still blocks immediately. Human mode returns
  the same typed `MergeFailed` and stays in `Review`.
- The remediation tests pin the `Ready` return, `IntegrationRemediation`/`RemediationDetail`, the
  `review.remediation_requested` event and the next prompt's rebase instruction, plus the block
  when the budget is spent or disabled.
- `AutoRepairPolicy` unit tests pin the signature: identical error/head/conflicts/verify keep one
  key; a new default head, a new conflict file and a new verify error each produce a different
  key; normalized worktree prefixes/timestamps are not part of the key. The decision tests pin
  under-limit repair, at/over-limit block, the global backstop and zero-disabled repair.
- `ReviewAutoRepairTests` drives the real coordinator: the first automatic verify failure produces
  `Ready`, the guidance, `AgentAttempts=0`, a cleared decision claim and one `review.auto_repair`
  event with no decision row/`review.auto_merge_failed`; a second run with the same signature at
  the limit blocks with `ReviewMergeFailed` and the repeated-signature detail; a changed
  default-branch head repairs again with a different `repairKey`; preflight, reviewer
  configuration and protected-branch failures never create `review.auto_repair`; a live foreign
  decision claim prevents the requeue.
- A human cannot approve or reject a reviewer-rejected/errored run; the API returns `InvalidState`
  and the panel hides the controls.
- A human decision while the reviewer session is still running is `ReviewPending` and writes
  neither a review nor a decision row; the gate is cancelled and interrupted after the assertion.
- A hanging reviewer wait times out after `ReviewTimeoutSeconds`, interrupts the session and writes
  a `ReviewTimeout` error; the policy auto-retries it.
- Malformed reviewer output: the gate records `ReviewGateOutcome.Error` / `MalformedVerdict`, an
  `ApprovalStatus.Pending` approval with `Verdict=Error` and the raw output, and a
  `review.completed` event with the error; the run stays `Succeeded` and the policy retries it.
- A stored `review` approval whose payload cannot be deserialized is not retried forever:
  `ReviewGate` returns `MalformedApprovalPayload`, `ApplyGateResultAsync` conditionally moves the
  task `Review -> Blocked` with `TaskStopReason.ReviewerConfigFailed`, the typed code in
  `StopDetail`, no decision row, no builder attempt and a `review.payload_unreadable` event. The
  next review tick sees no due review, and a healthy review ordered after the corrupt row is
  selected instead. `ReviewDecisionServiceTests.UnreadableReviewApproval_BlocksTheTaskWithTheTypedCodeInsteadOfConflictForever`
  and `MalformedReviewerVerdict_RemainsRetryableAfterTheUnreadablePayloadFix` isolate the two
  payload shapes; `ReviewGateTests.ExecuteReviewOnce_CorruptReviewApproval_BlocksForAHumanAndDoesNotRetryForever`
  drives the real loop twice, and
  `SupervisorLoopTests.ExecuteReviewOnce_WithACorruptPayloadAndAHealthyReview_SelectsTheHealthyReviewFirst`
  fences the explicit `Priority`, `CreatedAt`, `Id` candidate order.
- Reviewer writes the worktree: a decorator writes a file when the reviewer prompt is sent; the
  post-session HEAD/dirty check fails with `ReviewerModifiedWorktree`, the verdict is discarded,
  no approval exists and the worktree is kept.
- Missing reviewer role through the production policy gate: typed `ReviewerRoleMissing`, a pending
  approval, one builder session and the task `Blocked` with `ReviewerConfigFailed`; the builder is
  not rerun and the normal agent attempt is not spent. The raw gate without policy still leaves the
  task in `Review` with the typed error.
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

`PublishBatchPolicyTests` and `ProjectSyncServiceTests` cover the project publish policy end to end
in memory and against PostgreSQL/git fakes: Stable publishes any ahead commit; Rapid waits below
the count threshold while queued/active work exists and records a durable `Batching` report with
pending count, oldest commit time, waiting reason and next age-trigger timestamp; the count, age,
deterministic idle flush and manual `PublishNowAsync` triggers publish at a replace/supersede
boundary; an open PR is reused when its head still matches and is not superseded per task while
new commits merge, then superseded/backed up only at the manual batch boundary; a restart with a
fresh store does not republish the same head; a busy project records the manual request without
touching the checkout; and switching back to Stable uses the existing supersede path. Threshold
bounds (1–100 commits, 1–1440 minutes) are validated by `PublishBatchPolicyTests`,
`ProjectSettingsServiceTests`, and the migration check constraints.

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
- Concurrent decisions: while an approve holds the durable `TaskItems.DecisionClaimToken` inside
  the real gated merge, a reject returns typed `Conflict`, leaves the task in `Review` and writes
  no decision row; releasing the merge completes one approve with one merged `review.decision`
  and `review.merged`, so a merge can never be left unrecorded. A claim left by a crashed
  decision becomes reclaimable once it expires, and the new reject clears it.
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
- Autonomous unresolved conflict: after the same budget the deterministic auto-repair policy first
  returns the task to `Ready` with `Supervisor auto-repair guidance:` and a `review.auto_repair`
  event; with `AutoRepairSameFailureLimit=0` (the block-only test configuration) the task is
  `Blocked` with `ReviewMergeFailed`, `AutoMergeFailed`, the integration attempt count and the
  worktree/branch intact; `TaskItem.Attempts` is unchanged. The auto-repair limits and the
  repeated-signature detail are covered by `ReviewAutoRepairTests`.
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
- Captured output is capped at 64 KB per stream by default. The capture is a **tail** window: when a stream exceeds the cap the oldest bytes are dropped, the newest are retained and the stream ends with `CommandResult.TruncationMarker`; `Truncated` is set. This is deliberate. A warning flood (`NU1902`/`NU1903` from a restore or build) can fill the first 64 KB and hide the failing test, so the tail is the actionable evidence. `VerifyDiagnostics.Build` then drops the `NU1902`/`NU1903` audit lines, normalizes line endings, redacts credential-shaped text, keeps the error summary/metadata first and gives the remaining 4 KB builder feedback cap to bounded excerpts from both stdout and stderr: failure sections, assertion messages and stack traces are prioritized and each stream reserves its tail so the final failing test survives even a non-NuGet warning flood. Persisted verify streams are bounded, normalized and redacted by `VerifyDiagnostics.Bound`; event payloads carry the same bounded feedback plus sanitized stream excerpts. `ProcessCommandRunnerTests.RunAsync_OutputPastTheCap_KeepsTheTailSoAWarningFloodCannotHideTheFailingTest` and `VerifyDiagnosticsTests` (`Build_DropsTheNuGetAuditWarningsAndKeepsTheFailingTestSummary`, `Build_KeepsTheErrorSummaryEvenWhenOtherWarningsFillTheCap`, `Build_KeepsTheTailWhenBothStreamsTogetherExceedTheCap`, `Build_LongOutputKeepsFailureSectionsAssertionsAndStackTracesFromBothStreams`, `Build_StdoutOnlyFailureReturnsCompleteActionableEvidence`, `Build_StderrOnlyFailureReturnsCompleteActionableEvidence`, `Build_NormalizesLineEndingsAndRedactsSecrets`, `Bound_NormalizesRedactsAndCapsWithTheTail`) pin that behaviour. `OutputEncoding` defaults to UTF-8; legacy Windows tools that emit OEM output need an explicit code page (register `CodePagesEncodingProvider` first on .NET Core/.NET 5+).

### Verify failure classification

A failed verify command is classified before the supervisor persists it:

- **Infrastructure** — the worker/OpenCode lane disappeared (`CommandResult.InfrastructureFailure`), or the output carries an actual MSBuild copy-lock diagnostic (`error`/`warning MSB3026` or `MSB3027` from `Could not copy "<build file>"` or the Czech `Soubor ... nelze zkopírovat do umístění ...`, optionally with a `path(line,col):` origin) because an orphaned `testhost` still holds a run worktree DLL. A bare mention of either code inside test output, assertion text or theory data is not a lock. `RunFailureClassifier` treats the persisted `Infrastructure` reason as its own budget: `RunLifecycle` returns the task to **Ready**, gives the agent attempt back, advances `InfrastructureAttempts` and retries when the worker is healthy.
- **VerifyFailed** — a real compile, build or test failure. A failing test (English or Czech vstest output, or xUnit `[FAIL]`) or source compiler error wins over an accompanying lock warning/error, so the lock text cannot hide the builder's real failure. The task spends an agent attempt and the bounded verify feedback (exit code, timed-out flag, duration and prioritized, redacted excerpts from stdout and stderr including assertions and stack traces) goes to the builder's next prompt. A failed run also emits `verify.failed` with the same bounded evidence; a timed-out verify emits `verify.timed_out` too.
- `VerifyFailureClassifier` is the single definition shared by the executor and the tests. `Execute_StaleTestHostDllLock_IsInfrastructureAndTheLifecycleRequeuesWithoutAnAgentAttempt` proves the lock path requeues without an agent attempt; `Execute_RealVerifyFailure_StaysVerifyFailedAndReturnsTheFeedbackToTheBuilder` and `Execute_RealFailingTestMentioningMsb3026_StaysVerifyFailedAndReturnsTheFeedbackToTheBuilder` prove a real failing test keeps `VerifyFailed` and its feedback; `VerifyFailureClassifierTests` covers success, the real English and Czech MSBuild lock shapes on either stream, lock-code mentions in English and Czech test output, a lock warning followed by a failing test, a disappeared lane and ordinary compiler errors.

### Worktree-scoped testhost sweep

`StaleTestHostSweeper` runs before each verify in a run worktree (`WorkerCommandRunner` sets `SweepStaleTestHosts` and `FullTestSuite` for a run worktree; `WorkerGitExecutor` calls the sweep before `command.run`). It selects only processes named `testhost`/`testhost.x86` whose executable **or command line** points inside that one worktree and kills only those trees. On Windows the runtime reads each candidate's real command line via `NtQueryInformationProcess` and falls back to the executable path when that read is unavailable. It never enumerates and kills test hosts globally, and `StaleTestHostSweeperTests.Selection_KillsOnlyTestHostsInsideTheGivenWorktree` / `Selection_AlsoMatchesATestHostWhoseCommandLinePointsIntoTheWorktree` pin the path boundary. `Sweep_ReleasesADllHeldByATestHostSoTheNextVerifyBuildCanCopyIt` starts a real process named `testhost` that holds a worktree DLL, proves the copy fails, runs the sweep and proves the copy succeeds. `Sweep_KillsOnlyTheTargetWorktreeAndLeavesASiblingTestHostAlive` starts two live test hosts in two worktrees, sweeps one and asserts the sibling is still running, and `Sweep_MatchesACommandLineInTheWorktreeEvenWhenTheExecutableIsElsewhere` starts two hosts from one shared executable whose command lines point at different worktrees, proving the real command line is matched and the sibling survives. The builder prompt states the same rule: never kill test hosts or processes outside your own worktree, never run a global process kill.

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
  `RunAsync_Cancellation_KillsBackgroundChildThatOutlivesTheShell`,
  `RunAsync_Timeout_KillsLiveShellChildAndSetsTimedOut`,
  `RunAsync_PostExitBackgroundChild_DefaultKillsIt`,
  `RunAsync_CancellationDuringPostExitDrain_KillsBackgroundChild` synchronize with the child
  through files instead of a fixed sleep: the shell waits for the test's spawn file (written after
  `RunAsync` has attached containment) before starting the background child, the child signals
  readiness and waits for a go file, and the test requests the late marker only after the timeout,
  shell exit or cancellation has completed. The tests do not depend on a timer or the job-assignment
  race, and still fail if containment leaves the child alive. The Windows scripts use inherited
  absolute `%ComSpec%` and `%SystemRoot%\System32\ping.exe` paths so they are deterministic
  regardless of how the host spells `PATH`, and cleanup cancels the run so a failed assertion never
  leaks the shell or its child.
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

On Windows the test assembly ensures a discovered Git installation's `cmd` and `bin` directories
(including one on a secondary drive) are on the test process's `PATH` when the host starts with a
reduced `PATH` that omits Git. Git-backed fixtures, worktree tests and the deploy-script tests then
start the real `git` and `bash` executables instead of failing with `Win32Exception` or a missing
shell, regardless of which shell launched the test host.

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

A pull request into `dev` or `main` additionally runs the `dockerfile` job: it builds the same image
without pushing it, so a merge that breaks the publish stage (a duplicated `RUN`, a lost
`SOURCE_COMMIT` build argument) fails the PR instead of the post-merge publish, and the gha cache it
fills is reused by `publish-image`.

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
claim, timeout, pause-without-claim, gate rollback on a failed drain write, new-process resume,
the `wait:false`/cancelled-waiter status reconcile paths, the live review-decision claim and
worker-command counts (including their expiry rules and remaining-work names), and the typed
`Blocked` report when a closed claim gate has no active drain row (`Idle` only when the gate is
open).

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
| Dev image publish → Holly deploy gate | Merge a green change to `dev` | CI runs the build and tests, builds the image without pushing, pushes `ghcr.io/erikibolya/agentatrium:dev` and writes a run-summary hand-off. It never calls `ATRIUM_MAINTENANCE_URL` and never triggers Komodo, so an unreachable LAN/VPN host cannot fail the publish. The Holly gate (`deploy/komodo/holly-deploy-gate.sh`) refuses to drain when its state directory is unwritable (exit `73`), polls GHCR for a new digest, drains with wait, exports `ATRIUM_APP_IMAGE` as the drained digest so `docker compose pull app` pulls exactly that revision, runs the deploy command only on `Ready`, polls through a restart until the new process reports `Resumed` with `resumedBy=startup` and `claimsBlocked=false` (the drain row's `instanceId` is its creator and is not a restart proof), then polls the running digest, and records the digest in its state file; a verified deploy whose digest cannot be persisted exits `73` instead of reporting success. A denied drain runs no deploy and records `status=denied`; a failed deploy with the old container reachable aborts/resumes the drain and records `status=failed`. `HollyDeployGateTests` also covers a first deploy with no prior drain row, a denied drain followed by a successful retry, a failed deploy followed by a successful retry (each deploys once and does not restart again), and a `Resumed` status without the startup marker. On every pass the gate disables and verifies the Komodo Global Auto Update schedule (`komodo-schedule.sh`), refuses to deploy when that cannot be verified (`status=single-deployer-unverified`, exit `64`), and the lock refuses a second concurrent deployer and no schedule may run outside it. `holly-deploy-gate.md` covers installation, the writable StateDirectory, systemd units, the single-deployer guard, the runbook self-test and the failure table; `HollyDeployGateTests`, `FakeMaintenanceApp`/`FakeKomodo` (including a restart with a temporary unreachable window, modelled as a fixed number of aborted status polls so the test stays deterministic under full-suite load, and a simulated re-enabled schedule) and the CI gate self-tests cover the contract |
| App-deploy drain | Call `POST /api/maintenance/drain` while a run, a reviewer session, an in-flight review decision and a live worker command are active, resolve them one at a time, then deploy | `Draining` reports every count and the paused project; an in-memory claim registered before its run row exists also holds the drain; the wait does not finish after only the run ends; it returns `Ready` with zero counts only after the reviewer verdict exists and the reviewer's durable attempt is closed; a `Review` row whose latest run succeeded but whose project loop is stopped or paused (or whose reviewer attempt lease expired) is not a live reviewer session and does not hold the drain; a still-running loop with an actionable review, or a live `Pending`/`Prompted` `ReviewAttempt`, keeps the row `Draining`; a human-decided review and a `Blocked` task are not counted; a live `DecisionClaimToken` from a gated approve merge keeps the row `Draining` through the merge/prune, is named in the remaining work with its task and expiry, and becomes `Ready` only after the claim is released; a `Pending` command with a future `ExpiresAt` and a `Running` command with a future `LeaseUntil` keep the row `Draining` and are named with their command id, kind, worker and deadline; expired claims and commands are ignored; no live work returns `Ready` with all counts zero; a repeated drain joins a still-`Draining` row and renews a stranded deadline to at least the retried budget without shortening a longer existing one, so a cancelled waiter's expired deadline does not make the retry `TimedOut`/409, and abort/resume still work after the renewal; a repeated drain reopens a stale `Ready` row with a fresh budget when new live work appeared after it; a `wait:false` drain or a cancelled waiter leaves a `Draining` row that the documented `GET /api/maintenance/status` poll reaps to `Ready` (or `TimedOut` with the remaining work after the deadline) and the resume still releases the gate; a live run keeps the row `Draining`; `TimedOut` returns 409 with the remaining run ids and keeps loops `PausedForDeploy`; `abort`/`resume` restore the loop and clear the gate; a supervisor tick during the drain returns Idle without asking the work source; a `/status` read with a closed claim gate and no active drain row returns the typed `Blocked` state instead of `Idle`, `Idle` is only reported while the gate is open, and a finished `Resumed`/`Aborted` row whose process gate is still shut also reports `Blocked` while keeping its drain metadata; a new app instance resumes only deploy-paused loops and never a human pause; `wait-reopened` requires the startup-recovery marker (`resumedBy=startup`) plus `Resumed` with `claimsBlocked=false`, accepts that success path after the restart, and rejects a `Resumed` row whose `resumedBy` is an explicit actor; `gated-deploy.sh` runs a one-off deploy command only after a `Ready` drain; the Holly gate refuses to deploy when the maintenance URL is unset or the gate is explicitly disabled, and never restarts on a denied/failed drain; `MaintenanceCoordinatorTests`, `MaintenanceApiTests`, `ReviewDecisionServiceTests.MaintenanceStatus_WhileAnApproveMergeIsInFlight_ReportsTheLiveDecisionAndStaysDraining`, `MaintenanceDeployGateTests` and `HollyDeployGateTests` cover it (including the shell gate and wrapper against a loopback HTTP app) and `deploy/komodo/drain-before-deploy.md` documents the API, live-work rules, wiring, bootstrap and timeout/abort rule |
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
| Run lifecycle (infrastructure) | A worker/OpenCode command times out or is unavailable, a worktree command times out, the task lease is lost, or the run/reviewer deadline expires | The agent attempt is given back (`AgentAttempts` decrements), `InfrastructureAttempts` advances, the task returns to `Ready` at `now + RetryBackoffSeconds` and the agent returns to `Idle`; the last normal attempt is not blocked; the requeued row is claimable through the real queue and the next run succeeds; at `Supervisor:MaxInfrastructureFailures` the task blocks with `InfrastructureFailed` and a detailed reason while the agent returns to `Idle` (the task, not the agent, is blocked); the event carries `infrastructure=true`, the failure count and the limit |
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
| Publish policy triggers | Pure `PublishBatchPolicy.Decide` for Stable, Rapid below/at count, age threshold, idle flush, manual, no pending and bounds | Stable publishes ahead; Rapid waits with a deterministic next-age timestamp while queued/active work exists, publishes on count/age/idle/manual, and never publishes with no pending work; thresholds validate 1–100 commits and 1–1440 minutes (`PublishBatchPolicyTests`) |
| Rapid batching service | Rapid project ticks with queued work, open PR, new commits behind it, manual Publish now, restart and busy project | Below threshold records `Batching` in memory and the durable row with no PR churn; count/age/idle/manual publishes at the replace/supersede boundary only; open PR same-head is reused; new commits while open wait without supersede until manual boundary backs up/closes the old PR; restart reloads durable PR/batch state without republishing; busy manual records request without checkout mutation; switching to Stable uses the existing supersede path (`ProjectSyncServiceTests`) |
| Publish policy settings | `UpdateProjectAsync` and rendered `/settings/{projectId}` | Stable/Rapid policy and thresholds persist; invalid min/max/policy return typed errors and leave rows unchanged; the page renders `settings-publish-policy`, min/max inputs, durable batch state (`data-sync-state`, pending count, waiting reason, PR link), and Publish now persists via the service; project view exposes policy/thresholds/batch state (`ProjectSettingsServiceTests`) |
| Publish policy panel | Shared `ProjectPanel` render and click | The panel renders `project-sync-policy`, pending count/age, waiting/next trigger and `project-sync-publish-now`; clicking invokes the host callback with the project id; without a host callback no action is invented (`PublishPolicyRenderingTests`) |
| Publish now HTTP | `POST /api/projects/{id}/publish-now` and `GET sync-state` on a loopback Kestrel host | The manual request publishes the pending batch, returns typed policy/pending/oldest/trigger/PR state, is idempotent when the head is already open (no new PR/supersede), and a fresh host/store reloads the durable batch state after restart (`ProjectSyncApiTests`) |
| Platform sync worker routing | Inspect and sync a real toy repository through the worker command pump | `WorkerProjectCheckoutService` returns the typed checkout/sync result across `git.inspectCheckout`/`git.syncCheckout`; the ahead checkout creates one branch at the worker-local head (`WorkerGitWorktreeServiceTests.CheckoutInspectionAndSync_RunOnTheWorker`) |
| Platform sync forge | `forge.publishAutoSync` and `forge.supersedeAutoSync` through the real `WorkerGitExecutor` with a real bare remote and a recorded `gh` runner | Publish pushes the branch and creates/reuses exactly one PR; supersede pushes `atrium-backup/*` before closing and deleting the stale branch; a failed close keeps both the backup and the branch (`WorkerForgeAutoSyncTests`) |
| Platform sync state API | `GET /api/projects/{id}/sync-state` on a loopback Kestrel host | The typed `Published` state, checkout snapshot, branch, commit and PR URL are returned from the last platform report; an unrun project reports `Idle` and a project without a worker reports `NoWorker`; the response also carries policy/thresholds and durable batch trigger fields (`ProjectSyncApiTests`) |
| Platform sync board | The shared board/office `ProjectPanel` and `DashboardService` read the last `ProjectSyncStateStore`/durable report | The panel renders the typed `Repository sync` state, message, branch and PR link, plus the publish policy/pending batch/next trigger; a failed report keeps its message without inventing a PR link; the dashboard snapshot carries the same report and reloads the durable row after a restart (`ProjectPanelOpenCodeRenderingTests`, `PublishPolicyRenderingTests`, `DashboardServiceTests.GetSnapshot_ProjectsTheLastPlatformSyncResultOntoTheBoard`) |
| No-progress guard | A running loop with Ready work, five hours since Start and no `Done` inside the 60-minute window | `ExecuteOnceAsync` stops with `NoProgress`, the persisted detail names the waiting counts and last-Done/StartedAt, the work source is not called and the loop is not auto-restarted; a recent `Done` or a disabled window claims normally; `MaxConsecutiveFailures = 0` disables only the repeated-failure gate, not the no-progress stop (`SupervisorLoopTests`) |
| No-progress rendering | Render the loop panel with a persisted `NoProgress` stop | The panel shows the `No progress` label and the persisted detail instead of the raw enum (`LoopPanelRenderingTests`) |
| Review merge retry guard | A reviewer-approved run whose integration verify (build) always fails, then the same run is reopened without repairing the default branch, with `AutoRepairSameFailureLimit=0` to pin the block-only path | First automatic approve blocks with `ReviewMergeFailed`/`AutoMergeFailed` after one integration attempt `verifyExitCode=1`; the reopened retry is refused with `RepeatedMergeFailure` and runs no second integration; the branch and worktree are kept (`ReviewCheckoutPreflightTests`) |
| Auto-repair signature and limits | Pure `AutoRepairPolicy` evidence: same/different head, conflict file, verify error, normalized prefixes/timestamps; decision counts below/at/over the same-key limit, the global backstop and zero limits | Identical evidence keeps one key; each changed component changes the key; under-limit repairs, at/over-limit and backstop block, zero disables (`AutoRepairPolicyTests`) |
| Review auto-repair requeue | First automatic merge+verify failure of an approved run (conflicting file, verify exit 1, real toy git) | Task `Ready` with `AgentAttempts=0`, normalized `MaxAttempts`, `AvailableAt=now`, cleared lease/stop/claim and a bounded `Supervisor auto-repair guidance:` description naming the conflict and verify error; one `review.auto_repair` payload names the repair key, same/global attempt and limits, error code, branch/head, conflict files and verify exit code; no decision row and no `review.auto_merge_failed`; branch/worktree kept (`ReviewAutoRepairTests`) |
| Review auto-repair exhausted signature | The next builder run produces the same conflict/verify failure after `AutoRepairSameFailureLimit=1` | The second failure blocks with `ReviewMergeFailed`, a `StopDetail` naming the repeated signature and the kept branch/worktree; the last `review.auto_repair` count is not exceeded (`ReviewAutoRepairTests`) |
| Review auto-repair new signature | After one repair, another commit lands on the default branch and the next builder run fails again | The new default head produces a different `repairKey`; the task returns to `Ready` and a second `review.auto_repair` is written (`ReviewAutoRepairTests`) |
| Review auto-repair non-repairable failures | Preflight/behind checkout, missing reviewer role and a protected `main` default branch | Each blocks immediately (typed stop) and creates no `review.auto_repair`; a live foreign decision claim leaves the task in `Review` with a `Conflict` (`ReviewAutoRepairTests`) |
| Worker review merge retry guard | A worker-backed project with an earlier `review.auto_merge_failed` event at the same worker default head, then an automatic approve through a real worker command pump | `git.resolveBranchHead` runs on the worker and the guard blocks with `RepeatedMergeFailure`; no `git.merge` command is sent and the worktree/branch are kept; a moved worker head allows exactly one retry and the reviewed work lands (`ReviewDecisionServiceTests`) |
| Worker review merge guard failure | A worker-backed project whose assigned worker is offline when the guard reads the default head | The task blocks with `ReviewCheckoutNotReady`/`DefaultBranchHeadUnavailable` and a `review.preflight_failed` event; no merge runs and no merge-failure event is counted, so a later repair can retry (`ReviewDecisionServiceTests`) |
| Server-local review merge guard | A server-local project with the same prior merge failure | The local checkout head still drives the guard and blocks with `RepeatedMergeFailure`; no worker command rows are created (`ReviewDecisionServiceTests`) |
| Worker project checkout command | A `command.run` whose working directory is a worker-backed project's `RepoPath`; an unowned directory | The project path is routed to the project's worker and the worker executes it; the unowned directory still runs on the server (`WorkerCommandRunnerTests`) |
| Worker branch head command | `git.resolveBranchHead` for an existing and a missing branch in the worker checkout | The worker returns its actual tip for the branch and null for a missing branch, proving the server did not read a local clone (`WorkerGitWorktreeServiceTests`) |
| Review merge safety | A merge timeout/cancellation or a move of the source branch after the tip check | Non-cancellable merge/abort, clean checkout and no `MERGE_HEAD`; the verified commit SHA is merged; typed timeout/merge failure keeps the task in Review |
| Integration verify evidence | A reviewer-approved run whose integration verify exits 1 | The `review.integration_attempt` event stores the exit code and both verify streams; stdout carries the MSBuild/test error even when stderr is empty (`ReviewCheckoutPreflightTests`); the failure is auto-repaired with that evidence (or blocks when the block-only configuration is used) instead of blindly replaying the same base |
| Review prune retry | A prune failed after a successful merge | Decision payload shows `worktreePruned=false`/`pruneError`; Retry prune (panel) or repeated approve retries with `CancellationToken.None`, emits `review.pruned` and keeps one decision row |
| Review UI interaction | Approve / Request changes / Reject / failed merge / pending / prune failure on the panel | Click-equivalent handlers persist the rows, a fresh render shows the decision/no controls, a failed merge shows the typed error and keeps the controls, pending hides them, prune failure shows Retry prune; the history Review column badge renders |
| Review HTTP | GET/POST review endpoints | Persisted review/decision response, 404 unknown run, 409 invalid/stale/conflict/merge, 400 invalid decision, cookie boundary (anonymous request redirects on a page and returns 401 on `/api`) |
| Review UI | Board Review card, run detail and history, shared left project panel | Reviewer verdict, summary, findings (`file:line`, severity), verify/commit, human decision and merge/prune evidence; Approve/Reject/feedback controls only when decidable; no optimistic success and no invented state |
| Verify command runner | Supervisor verify step | Runner returns exit code, streams, timeout and truncation; the executor runs the command line in the run worktree and persists the result |
| Worktree isolation | Supervisor creates and retains a run worktree | `atrium/<task>` at `{WorktreeRoot}/<task>` from the **local default branch** (the review integration target), or `origin/<default>` only when the local branch is missing (`ResolveHandle_PrefersTheLocalIntegrationDefaultOverOrigin` / `ResolveHandle_UsesOriginDefaultWhenTheLocalDefaultIsMissing`); the default `.atrium` root stays self-ignoring, so the main checkout remains clean; `CreateAsync` refuses an unrelated branch/path with git stderr; `EnsureWithResultAsync` finds registered worktrees (including an old root), prunes stale registrations, never adopts the main checkout or a foreign repository, adopts a checkout, recreates a kept branch or creates a new one and reports which happened; a clean task worktree left on another branch is switched back to the task branch instead of failing the retry, while a dirty one is kept for a human (`GitWorktreeServiceTests.Ensure_RepairsACleanWorktreeLeftOnAnotherBranch` / `Ensure_KeepsADirtyWorktreeOnAnotherBranchForAHuman`); a linked project path compares common dirs; equivalent worktree paths compare platform-aware (case-insensitive on Windows, ordinal elsewhere) so a mixed-case TEMP/project root adopts the same Git worktree and distinct paths stay distinct; the worktree is retained after success for the reviewer and the human decision; the approve path prunes it only after a successful merge |
| Approval | Click approve | Run resumes; approval row is approved |
| Budget guard | Exhaust a task budget | Run stops; task blocked with reason |
| Runs history | Open `/runs` | Newest first; task, agent name/initials/color, attempt, status, started/ended, duration, cost and failure reason from `Runs` only; empty state when there are no runs; each row links to `/runs/{id}` |
| Run detail | Open `/runs/{id}` | Task description/acceptance criteria, project, agent initials/color, session, prompt, summary, diff stat, commit/worktree, verify command/exit/stdout/stderr/duration, failure/feedback and a timeline ordered by `(CreatedAt, Id)`; missing values show `—`; an unknown id redirects to NotFound; no write controls |
| Runs navigation | Account menu Runs entry and the run detail back link | Runs and Knowledge are account-menu destinations; the detail page links back to `/runs`; the board team/panel avatars and the run list/detail avatars render persisted initials and colors, never the parameter expression text |
| Unknown run id | Open `/runs/<unknown-guid>` | Prerender responds with a 302 to `/not-found`; the NotFound page renders for the redirected request (manual HTTP check) |
| Project archive | Archive an active project | `ArchivedAt` is set; a Running loop becomes Stopped with `StoppedByHuman` and actor `human`; tasks, runs, agents, approvals, events, evidence and intake stay; `IProjectDirectory`, the board default and `SupervisorProjectSelector` skip the project; archiving the only non-archived project is a typed refusal |
| Project archive stop failure | Make the loop stop fail with a test trigger | Typed `Conflict`, `ArchivedAt` stays null, the loop row is unchanged and every project/task/run row stays |
| Project restore | Restore an archived project | `ArchivedAt` is cleared; the loop stays Stopped; rows and files are unchanged; `IProjectDirectory` lists the project again |
| Project delete | Type the exact name and delete | An active run, live lease or active OpenCode session stops the loop first and is then refused unless cleanup is explicitly selected; cleanup stops the loop, deletes the rows first and only then removes workspace artifacts and interrupts sessions; approvals, events, runs, tasks, agents, loop and project rows are removed child-first; pending worker commands that name the project's runs, sessions, tasks, worktrees or branches are failed and terminal data-bearing evidence/intake receipts for the project's workers are deleted; the archive/delete dialogs never set the explicit cleanup option, so a human must stop the work first; recorded worktrees, `atrium/<taskId>` branches, evidence and intake folders are removed; the repository checkout, `.git` and README stay; the last non-archived project requires a replacement, which is restored in the same transaction |
| Project directory counts | Open the delete preview for a project with and without evidence/intake folders | `ProjectDirectory` reports evidence and intake counts only for folders that still exist under `<RepoPath>/.atrium`, matching the service's delete inventory; removing the folders drops the count to zero |
| Delete replacement scope | Supply a replacement when another active project exists | Typed `ReplacementInvalid` refusal before any change; the target, the other project and its active state are unchanged; when the other active project is archived in the preflight window, the delete re-evaluates the last-active rule under the project lock and returns `ReplacementRequired` |
| Archived worker commands | Delete a project with a pending command for its session and one for another project | The matching command becomes `Failed` with the delete reason, `CompletedAt` set and no lease; the unrelated command stays `Pending` |
| Terminal evidence receipts on delete | Delete a project whose worker-owned run has a completed `files.captureEvidence` receipt, while another project has the same kind for its own worktree | The target receipt is deleted in the same transaction; the other project's receipt and its run stay; the deletion succeeds without removing any worktree (`ProjectLifecycleServiceTests.Delete_RemovesTerminalEvidenceReceiptsForTheProjectAndKeepsAnotherProjects`) |
| Archived queue guard | Claim from an archived project | `TryClaimAsync` returns `null`, `CountReadyAsync` is 0 and `GetNextReadyAtAsync` is `null`; the Ready row keeps no lease |
| Delete race guard | Start a run after the delete preflight | A run that starts between the preflight and the row delete is caught by the re-check under the project/task row locks: typed `ActiveRun` refusal, the loop is Stopped, and every row stays |
| Human-only lifecycle | Call archive, restore or delete with a non-human actor | Typed `HumanOnly` refusal before any read or write; project, loop and rows are unchanged |
| Project archive migration | Migrate a fresh database and the Initial schema with rows | `Projects.ArchivedAt` is a nullable `timestamp with time zone`, existing rows read `null`, the partial `ix_projects_archived_at` index exists, and the Down migration removes both |

| Settings Danger zone and typed confirmation | Render `/settings/{projectId}`, open Delete and type a wrong then the exact name | The Danger zone renders Archive/Restore/Delete and the human-only note; the delete dialog renders the name input and required replacement picker; a wrong name renders the mismatch and changes no row; the exact name without a replacement is refused; with a replacement the target rows are gone and the archived replacement is active (`ProjectLifecycleAcceptanceTests.ProjectSettings_DeleteRequiresTheExactNameAndAReplacementForTheLastActiveProject`, `ProjectSettings_DeleteNameMismatchChangesNothing`) |
| Settings delete blocker | Delete a project with an active run from the rendered dialog | The rendered alert names the offending run id and task title; the project, agents, tasks, runs and other project are unchanged (`ProjectLifecycleAcceptanceTests.ProjectSettings_DeleteWithAnActiveRunIsRefusedInTheRenderedDialog`) |
| Lifecycle cleanup and orphan audit | Seed a parent/child pair, two runs, events, approvals, loops, a real worktree/branch and evidence/intake; archive, restore, then delete | Archive keeps every row and file; Restore returns the project; an active run and live lease are refused with the run/task name; the confirmed delete removes every `Projects`, `Agents`, `TaskItems`, `Runs`, `RunEvents`, `Approvals` and `ProjectLoops` row, the worktree, `atrium/<taskId>` branch and evidence/intake folders; the checkout, `.git`, README and the other project stay; the SQL/filesystem orphan audit returns zero (`ProjectLifecycleCleanupTests.Archive_StopsTheLoopHidesTheProjectAndKeepsEveryRowAndFile_ThenRestoreReturnsIt`, `Delete_RefusesAnActiveRunAndALiveLease_ThenCleanupRemovesTheProject`, `Delete_RemovesEveryRowAndArtifactLeavesTheCheckoutAndOtherProject_AndOrphanAuditIsZero`, `Delete_LastActiveProject_IsRefusedWithoutReplacementAndSucceedsWithOne`) |
| EN/CS catalog parity | Add or read any UI string | Every English catalog key has a Czech override, no Czech value is empty and both catalogs expose the same key set (`LocalizationCatalogTests.CzechCatalog_OverridesEveryEnglishKey`, `Catalogs_ExposeTheSameKeys`) |
| Language switcher and persisted choice | Change language under `/account` Preferences, reload, then switch back and reload again | The labelled `preferences-language-en`/`preferences-language-cs` controls live in the account Preferences section. A click is handled by the circuit and forces a full page load (`NavigateTo(..., forceLoad: true)`) to the same path and query with `lang=cs`, because interactive routing would skip the middleware. The test dispatches the real `onclick`, asserts the forced navigation, runs the real `UseAtriumLanguageSelection` pipeline, and asserts the 302, the `atrium-lang` cookie, the singleton `LanguageSettings` row, the resolved reload culture, `AtriumCulture.HtmlLanguageCode` and the Czech board HTML; it then switches back to English through the same pipeline and asserts the cookie, the row and the English reload. Theme uses `atriumSetTheme`/`atriumGetTheme` and localStorage `atrium-theme` applied before first paint by `App.razor`. The provider prefers explicit query, then cookie, then `Accept-Language` quality order, then English (`LocalizationRenderingTests.ClickingTheLanguageLink_ForcesAFullLoad_PersistsTheChoice_AndRendersCzech`, `Preferences_SwitchesToCzechAndEnglish_AndMarksTheActiveLanguage`, `SimplifiedUiRegressionTests.AccountPreferences_ChangesLanguageWithForcedLoad_AndThemeThroughPersistentJs`, `LanguageSwitchMiddleware_PersistsTheCookieAndTheSingletonRow`, `RequestCultureProvider_PrefersExplicitThenCookieThenBrowserThenEnglish`) |
| Board, settings, runs and header in Czech | Render the real pages with `CultureInfo.CurrentUICulture = cs` | Navigation (Board, Office, Designs, Audits, Metrics), tabs, search, intake dialog, project panel, Supervisor/OpenCode modal, account Preferences, office chrome, project settings, run history table and the header render Czech copy with no leftover English chrome; every automation hook keeps its English `data-testid`; the English catalog renders the same components in English (`LocalizationRenderingTests.Board_RendersCzechAndEnglishChrome`, `Preferences_SwitchesToCzechAndEnglish_AndMarksTheActiveLanguage`, `Office_RendersCzechRoomChromeAndHireAction`, `RunHistory_RendersCzechTableAndEnglishTable`, `ErrorAndNotFoundPages_RenderCzech`, `ProjectSettingsServiceTests.SettingsPage_RendersCzechChromeAndKeepsTheTestIds`, `ProjectSwitcherTests.ProjectSwitcher_CzechCulture_RendersCzechLabelsAndKeepsTheTestIds`) |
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

| Project audit parser | Feed one fenced/raw report with case-insensitive severity/role, bounds, secrets, 51 findings, malformed/ambiguous/oversized output | Normalized fields and app-owned priority; 50-finding cap; typed `MissingReport`/`MultipleReports`/`InvalidJson`/`InvalidSchema`/`TooLarge`/`TooManyFindings`; credential-shaped text is redacted before persistence; no text is executed (`AuditReportParserTests`) |
| Project audit prompt | Render code/docs/all prompts with focus, knowledge and a bounded dossier | Deterministic output; scope checklists, read-only rule, exact one-report schema, focus/knowledge/dossier present; focus secret refused; dossier/focus bounded (`AuditPromptRendererTests`) |
| Project audit run | Execute a `Kind=Audit` claim against the fake OpenCode server | Run Succeeded with no commit/verify/retained-worktree event/reviewer/review.pending; report/findings persisted; task stays Running until `RunLifecycle` moves it Running -> Done; auto-create threshold/max/order; malformed report blocks `AuditFailed`; an infrastructure failure requeues without failing the report (`AuditRunExecutorTests`) |
| Project audit remediation | Auto and manual create tasks, dismiss, role fallback, no role, isolation, retry policy, untrusted finding text | Auto takes severity/order/max, marks report Completed, leaves lower/over-max findings Open; repeated create returns existing; unknown role falls back to Programmer then Orchestrator; no role leaves Open; dismiss only Open and keeps a created task; foreign audit is NotFound with no task; the explicit finding->task transaction works through `Database.CreateRetryingFactory()`; an instruction-like finding is not copied into the task title or acceptance and is fenced as `UNTRUSTED AUDIT EVIDENCE` in the description and builder prompt (`AuditRemediationServiceTests`) |
| Project audit service and API | Start, list, report, create-selected and dismiss over the real service/HTTP surface; manager, member and outsider | Orchestrator is required (typed conflict); start creates the audit task/report and signals the supervisor; a foreign project/audit is 404; writes require `ManageProject` (403 for a member); the report and findings round-trip through `/api/audits/{id}` (`AuditServiceTests`, `AuditApiTests`) |
| Project audit UI | Open the Audits list/dialog, the report and the manager actions | History/status/severity counts and all dialog fields render; the report shows the read-only banner, summary and findings table; select-at/above creates tasks; dismiss sends the reason; a non-manager sees no selection/action controls; a foreign id renders not found (`AuditUiTests`) |
| Project audit schema | Migrate an existing database and round-trip a `Kind=Audit` task/report | `ProjectAudits`/`AuditFindings` exist with the unique audit-task and remediation-task indexes, project/task cascades and `SetNull`; `AddProjectAudits` is applied; the audit task kind and report/scope/threshold enums round-trip (`AuditSchemaTests`) |
| Simplified header, Preferences, Supervisor/OpenCode modal and narrow layout browser verification | Desktop 1440x900 and narrow 390x844 / 360x640 in real Chrome against the live app and PostgreSQL | Primary nav is only Board, Office, Designs, Audits, Metrics; Runs/Knowledge open from the account menu; language and theme change in `/account` Preferences and persist across reload; no removed header controls; audits launch from the Audits page; boost remains in the left panel and autonomy opens from the adjacent panel trigger; Supervisor/OpenCode opens from the fixed bottom-left trigger on Board and Office with live values and Escape/close/backdrop behavior; below md the five-destination nav wraps onto its own full-width row with every link fully visible at 390 and 360 px and no horizontal overflow; project panel drawer and supervisor modal reachable at narrow widths. See `docs/HEADER_PREFERENCES_VERIFICATION.md`. | ✅ |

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
| Readiness reports the migrated schema anonymously while the liveness probe stays static | `HealthReadinessTests.Ready_ReportsCurrentSchemaWithoutAuthentication` / `HealthReadinessTests.Liveness_StaysStaticAndReadyIsASeparateProbe` | ✅ |
| Pending migrations make readiness fail until the schema is migrated | `DatabaseReadinessProbeTests.PendingMigrations_ReportNotReady_UntilTheSchemaIsMigrated` | ✅ |
| A migration failure stops startup instead of being logged and ignored | `DatabaseInitializerTests.StartAsync_MigrationFailure_IsNotSwallowed` | ✅ |
| The anonymous path allowlist admits `/api/health/ready` | `AtriumAuthPathsTests.Allowlist_AllowsOnlyAuthHealthMachineRoutesAndStaticFiles` | ✅ |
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
| A cookie-authenticated unsafe `/api` request from another `Origin` or `Sec-Fetch-Site` is refused with a typed `403 cross_origin` before the handler; same-origin writes and header-less non-browser callers are accepted, safe GETs stay open, anonymous writes still get 401, and the maintenance machine surface still works with its key | `AuthWebTests.CookieApiPost_RequiresSameOriginProvenance_AndAllowsNonBrowserCallers` / `AuthWebTests.CookieApiGet_IgnoresCrossSiteProvenance_AndAnonymousPostsStay401` / `AuthWebTests.MaintenanceMachinePost_WithACookieAndCrossSiteOrigin_StillUsesItsKey` / `LoopApiTests.CrossSiteStateChange_IsRefusedBeforeTheLoopTransition_WhileSameOriginIsAccepted` / `ReviewApiTests.CrossSiteDecision_IsRefusedWithTyped403AndCreatesNoDecision` / `MaintenanceApiTests.MachineMaintenancePost_WithACrossSiteOrigin_StillUsesItsKeyBoundary` | ✅ |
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
| The administrator page renders for an Admin and links back to Administration / Atrium settings, while a User gets the forbidden panel and no user rows or data; neither sees a main-navigation admin link | `AdminUserApiTests.AdminUsersPage_IsHiddenFromAUser_AndRendersTheRealManagementPathForAnAdmin` and `ProjectMembershipPageTests.SettingsPage_RegularUserSeesTheForbiddenPanelWithoutPeopleControls` | ✅ |
| Disabled bootstrap leaves the account table empty | `AdminBootstrapTests.DisabledBootstrap_LeavesTheAccountTableEmpty` | ✅ |
| Bootstrap fails startup instead of booting without an administrator when the database is unreachable | `AdminBootstrapTests.Bootstrap_StopsStartupWhenTheDatabaseIsUnavailable` | ✅ |
| Account migration preserves old project/task rows and bootstrap assigns ownership | `AccountMigrationTests.AccountMigration_PreservesExistingProjectsAndTasksAndBootstrapAssignsOwnership` | ✅ |
| The EF model still matches the latest merged migration snapshot, including the auth, localization, worker-hardware, remediation-chat and project-membership changes, so the combined migration chain cannot drift | `AccountMigrationTests.Model_MatchesTheLatestMigrationSnapshot` | ✅ |
| The project-membership migration creates the unique user/project key and audit columns | `AccountMigrationTests.Model_MatchesTheLatestMigrationSnapshot` | ✅ |
| The account-administration migration adds the deactivation and role-change audit columns and their self-referencing actor keys | `AccountMigrationTests.Model_MatchesTheLatestMigrationSnapshot` | ✅ |
| Machine maintenance surface returns 401 without its deployment key | `AuthWebTests.AnonymousRequests_ReachOnlyAuthHealthAndStaticAssets` and `MaintenanceApiTests` | ✅ |
| The MCP machine surface returns its own 401 instead of a login redirect and accepts its bearer token without the app cookie | `AuthWebTests.McpMachineSurface_Returns401InsteadOfALoginRedirect_AndAcceptsItsOwnToken` | ✅ |
| A machine project read is `Allowed` but never `IsAdmin`/`CanReview`; the dashboard projects `CanManage`/`CanReview` false for it, while a human admin and reviewer keep their projection | `ProjectAccessServiceTests.MachineRead_IsAllowed_WithoutTheAdminOrReviewBits` / `DashboardServiceTests.GetSnapshot_ForAMachineRead_ProjectsNoManageOrReviewCapability` / `GetSnapshot_ForAHumanAdminAndReviewer_KeepsTheManageAndReviewProjection` / `AuthWebTests.McpMachinePrincipal_ResolvesAsMachine_AndItsProjectReadCarriesNoAdminOrReviewGrant` | ✅ |
| A machine principal is denied every project write capability | `ProjectAccessServiceTests.MachineWriteCapability_RemainsDenied` | ✅ |
| `atrium_get_loop` reports the rendered project's own roster capacity separately from the process-wide pool; two one-agent projects with a pool of 2 read `projectCapacity=1`, a second agent raises only its own project, and the legacy `maxConcurrentRuns` keeps the pool value | `McpServerTests.Loop_ReportsTheProjectRosterCapacitySeparatelyFromTheProcessWidePool` | ✅ |
| An MCP path that overlaps an app or framework route is rejected at startup | `AtriumMcpAuthTests.McpPathOverAnAppRoute_IsRejectedAtStartup` | ✅ |
| Every real page route derived from the `@page` directives, including `/office-preview` and the board root, is reserved and rejected as the MCP path | `AtriumMcpAuthTests.McpPathOverEveryRealPageRoute_IsRejectedAtStartup` | ✅ |
| Platform maintenance restarts a loop stopped on `OpenCodeUnavailable`/`UnexpectedError`/`MaxAttempts` only when its last terminal runs are infrastructure-shaped (`LeaseExpired`/`LeaseLost`/`Timeout`/`Infrastructure`); a success or a non-infrastructure failure keeps it stopped with the typed reason | `PlatformMaintenanceCoordinatorTests.InfrastructureStopWithInfrastructureRuns_RestartsAndAuditsOnce` / `InfrastructureStopWithoutInfrastructureRuns_StaysStopped` | ✅ |
| Platform maintenance restarts a `QueueEmpty` loop only when claimable work exists; an empty project is an idle wait with no audit | `PlatformMaintenanceCoordinatorTests.QueueEmptyWithClaimableWork_Restarts` / `QueueEmptyWithoutWork_IsAnIdleWaitWithNoAudit` | ✅ |
| A genuine `RepeatedFailure` (non-infrastructure run history), `NoProgress`, budget, deadline or review-merge gate stays stopped with its typed reason and a single audit row; repeated ticks do not duplicate it | `PlatformMaintenanceCoordinatorTests.RepeatedFailureGate_StaysStoppedWithTypedReasonAndDoesNotDuplicateTheAudit` / `NoProgressGate_StaysStoppedWithTypedReason` / `OtherSafetyGates_StayStoppedWithTheirTypedReason` / `ReviewMergeFailureWithNoClaimableWork_IsAttentionNotARestart` | ✅ |
| A deliberate human stop stays stopped as a neutral `StoppedByHuman` state with its typed reason: no restart, no attention banner, no API attention reason and no audit row across repeated ticks | `PlatformMaintenanceCoordinatorTests.HumanStop_StaysStoppedAsANormalStateWithoutAttentionOrAudit` | ✅ |
| A paused loop with claimable work stays `Paused` and writes no audit row on either the first or a repeated tick | `PlatformMaintenanceCoordinatorTests.PausedLoopWithClaimableWork_StaysPausedAndWritesNoAuditOnEveryTick` | ✅ |
| Platform maintenance covers every active project with a default worker or an agent override, and leaves a project with no worker untouched | `PlatformMaintenanceCoordinatorTests.TwoActiveWorkerProjects_AreBothCoveredInOnePass` / `AProjectWithoutAWorker_IsNotTouched` | ✅ |
| Stale worker commands fail once with `WorkerOffline` or `CommandLeaseExpired`, write one recovery audit row and leave a live worker's pending command alone | `PlatformMaintenanceCoordinatorTests.StaleCommands_FailWithTypedReasonsOnceAndLeaveALiveWorkerAlone` | ✅ |
| Platform maintenance skips recovery entirely while a deployment drain blocks claims: a stopped `QueueEmpty` or infrastructure loop with ready work stays stopped, no recovery audit is written, the health view reports `HeldByDrain` with `ClaimsBlocked`, and the first tick after the gate opens recovers it exactly like the no-drain path | `PlatformMaintenanceCoordinatorTests.DrainActive_QueueEmptyWithReadyWork_DoesNotRestartOrWriteTheRecoveryAudit` / `DrainActive_InfrastructureStopWithInfrastructureRuns_DoesNotRestart` / `DrainActive_HealthReportsHeldByDrainInsteadOfReadyToRecover` / `LoopPanelRenderingTests.DeploymentDrain_ShowsClaimsBlockedAndNeverClaimReadyToRecover` | ✅ |
| The drain status reports the loops paused for a deploy right now, not the initial snapshot: after resume/abort `PausedProjectIds` is empty, `InitialPausedProjectIds` keeps the drain's history, and a human pause is never listed as deploy-paused | `MaintenanceCoordinatorTests.ResumeReportsOnlyLiveDeployPausedProjectsAndKeepsTheInitialSnapshotAsHistory` / `AbortReportsNoLiveDeployPausedProjectsAfterItRestoresEveryLoop` / `MaintenanceApiTests.DrainReturnsReadyOnlyWhenNoRunOrReviewerSessionRemains` | ✅ |
| Worker health reports the build commit and heartbeat age, and distinguishes online, stale, offline, never-seen and revoked workers | `WorkerHealthPolicyTests.Classify_UsesTheOnlineAndStaleWindows` / `Classify_DistinguishesNeverSeenAndRevoked` / `WorkerRegistryServiceTests.HeartbeatAsync_PersistsTheBuildCommitAndReportsHeartbeatAgeAndStaleState` | ✅ |
| The worker heartbeat carries the real build commit and version, and the board/API surface them next to heartbeat age and stale/offline state | `WorkerRuntimeLivenessTests.WorkerRuntime_HeartbeatReportsTheBuildCommitAndVersion` / `WorkersPageRenderingTests.Page_RendersRegisteredWorkersAndCreatesAndRevokesAWorker` / `LoopPanelRenderingTests.RunningLoop_RendersWorkerHealthWithBuildCommitAndStaleState` / `LoopWorkerShareResponseTests.From_ProjectsThePlatformHealthAndWorkerBuildEvidence` | ✅ |
| The stale warning window follows the worker's reported heartbeat interval (3× with a 90 s floor), so a 120 s worker is online between beats and the board/API persist the reported interval | `WorkerHealthPolicyTests.Classify_DerivesTheStaleWindowFromTheReportedHeartbeatInterval` / `WorkerRegistryServiceTests.HeartbeatAsync_PersistsTheIntervalAndDoesNotMarkASlowWorkerStale` / `PlatformMaintenanceCoordinatorTests.WorkerHealth_UsesTheReportedHeartbeatIntervalInsteadOfTheDefaultWindow` / `WorkerRuntimeLivenessTests.WorkerRuntime_HeartbeatReportsTheBuildCommitAndVersion` | ✅ |
| Only the `NeedsAttention` disposition raises the attention banner and API reason; an idle `QueueEmpty` wait, a human/deploy pause and a deliberate human stop render as normal states with no attention reason | `PlatformMaintenanceCoordinatorTests.QueueEmptyWithoutWork_ReportsAwaitingWorkWithoutAttentionOrReason` / `PausedLoop_ReportsPausedWithoutAttentionOrReason` / `HumanStop_StaysStoppedAsANormalStateWithoutAttentionOrAudit` / `LoopWorkerShareResponseTests.From_DoesNotProjectAnAttentionReasonForIdlePausedOrHumanStoppedLoops` / `LoopPanelRenderingTests.IdleQueueEmptyLoop_RendersAwaitingWorkWithoutAnAttentionBanner` / `PausedLoop_RendersPausedWithoutAnAttentionBanner` / `HumanStoppedLoop_RendersTheNeutralStateWithoutAnAttentionBanner` / `RepeatedFailureLoop_RendersTheAttentionBannerWithHumanLabels` | ✅ |
| The platform health and board status reads are non-writing: a project without a loop row is treated as `Stopped`, no row is inserted by a board render, and the panel says no row is recorded instead of inventing a timestamp or actor | `PlatformMaintenanceCoordinatorTests.GetProjectHealth_ForAProjectWithoutALoopRow_DoesNotCreateOne` / `LoopControlServiceTests.GetStatus_ForAProjectWithoutALoopRow_ReadsStoppedWithoutInsertingOne` / `LoopPanelRenderingTests.ProjectWithoutALoopRow_RendersExplicitNoRowStateInsteadOfAFakeTimestamp` | ✅ |
| The `/workers` page renders the stale and offline health badges with their amber/red tone and the persisted heartbeat age | `WorkersPageRenderingTests.Page_RendersAStaleWorkerWithTheAmberBadgeAndHeartbeatAge` / `Page_RendersAnOfflineWorkerWithTheRedBadge` | ✅ |
| The hosted maintenance timer runs the coordinator on its interval, recovers each covered project once and survives a tick that throws instead of taking the host down | `PlatformMaintenanceServiceTests.ExecuteAsync_RecoversOnTheFirstTickAndRepeatsIdempotentlyOnTheNextTick` / `ExecuteAsync_WhenATickThrows_KeepsTheHostAliveAndStopsCleanly` | ✅ |
| The loop-recovery audit row is committed in the same transaction as the start: a failed audit insert rolls the transition back, an existing key still starts the loop without duplicating the row, and a repeated tick writes nothing | `ProjectLoopStoreTests.StartWithAudit_CommitsTheRecoveryTransitionAndItsAuditRowTogether` / `StartWithAudit_WhenTheAuditInsertFails_RollsTheStartBack` / `StartWithAudit_WhenTheRecoveryAuditAlreadyExists_StillStartsWithoutDuplicatingIt` | ✅ |
| Worker health labels and heartbeat ages come from the UI catalog, so the stale/offline badges and the loop panel render Czech copy instead of hardcoded English | `WorkersPageRenderingTests.Page_RendersCzechHealthAndHeartbeatAgeFromTheCatalog` / `LoopPanelRenderingTests.RunningLoop_RendersCzechWorkerHealthAndHeartbeatAgeFromTheCatalog` / `QueueEmptyLoopWithClaimableWork_RendersReadyToRecover` | ✅ |
| Only the source-revision tail after `+` is a build commit; a plain informational version is reported as no commit | `WorkerHealthPolicyTests.ParseCommit_ReadsTheSourceRevisionTail` / `WorkerBuildDriftTests.ParseCommit_ReadsTheSourceRevisionTail` | ✅ |
| A worker is `Current`, `Stale` or `Unknown` against the platform's own build commit; only a known, different commit raises the typed StaleWorker state, and the page/API/loop panel render it | `WorkerBuildDriftTests.Classify_MatchingCommits_IsCurrent` / `Classify_DifferentCommits_IsTheTypedStaleState` / `Classify_WithoutAWorkerCommit_IsUnknownInsteadOfStale` / `Classify_WithoutAnExpectedCommit_IsUnknown` / `WorkerRegistryServiceTests.HeartbeatAsync_DetectsBuildDriftAgainstThePlatformCommit` / `WorkersPageRenderingTests.Page_RendersTheTypedStaleWorkerStateWhenTheBuildCommitDiffers` / `LoopPanelRenderingTests.RunningLoop_RendersWorkerHealthWithBuildCommitAndStaleState` / `LoopWorkerShareResponseTests.From_ProjectsThePlatformHealthAndWorkerBuildEvidence` | ✅ |
| The platform queues one `worker.update` command only when the worker is idle and advertises the update capability; a run, a claimed task without a run row, a reviewer session, another bridge command, a repeat request, a concurrent duplicate request or an unsupported worker is refused with a typed reason and no command row. The idle check and the insert are serialized per worker with every bridge enqueue, so a command racing the update is admitted on only one side, and the offline refusal uses the worker's own heartbeat window. Bridge commands, task claims and further update requests stay refused after the update command completes until the worker heartbeats again, and the new commit flips the build state to `Current`. | `WorkerUpdateServiceTests.Update_WhenIdle_QueuesTheCommandAndTheNewHeartbeatMakesItCurrent` / `Update_WhileARunIsActive_IsRefusedWithTheTypedRunReason` / `Update_WhileATaskIsClaimedButNotYetRunning_IsRefusedWithTheTypedRunReason` / `Update_WhileAReviewerSessionIsActive_IsRefusedWithTheTypedReviewerReason` / `Update_WhenOneIsAlreadyQueued_IsRefusedInsteadOfQueueingASecond` / `Update_WhenTwoRequestsRace_OnlyOneCommandIsQueued` / `Update_RacingACommandWithTheLock_OnlyOneOfThemIsAdmitted` / `Database_RejectsASecondActiveUpdateForTheSameWorker` / `Update_ForAnOfflineWorker_IsRefused` / `Update_ForASlowHeartbeatWorker_UsesItsOwnOnlineWindow` / `Update_WhenTheWorkerCannotResolveItsSource_IsRefusedWithTheTypedUnsupportedReason` / `BridgeCommands_AreRefusedWhileAnUpdateIsPending` / `Update_BlocksNewClaimsUntilTheWorkerFinishes` / `WorkerApiTests.UpdateEndpoint_QueuesWhenIdleAndRefusesWhileARunIsActive` | ✅ |
| A tray Settings save merges the edited connection fields onto the stored config and keeps `updateSourcePath`, `updateInstallDirectory`, `updateDotnetPath` and `updateBuildConfiguration`, so the platform update stays supported after a normal save | `WorkerCoreTests.WorkerSettingsSave_KeepsTheStoredSelfUpdateFields` | ✅ |
| The worker advertises `worker.update` only on Windows and only when it resolves its own AgentAtrium checkout (non-Windows hosts never advertise the Windows-only self-update while source resolution stays covered), and the update payload never carries a project repository | `WorkerRuntimeLivenessTests.WorkerRuntime_AdvertisesTheUpdateCapabilityOnlyWhenItCanResolveItsSource` / `WorkerSelfUpdateTests.Update_ResolvesTheWorkerOwnCheckoutInsteadOfAProjectRepository` / `Update_WhenTheSourceIsNotAnAgentAtriumCheckout_FailsBeforeAnyRestart` | ✅ |
| A successful worker update publishes beside the install, reports the staged commit, keeps the backup until the new heartbeat confirms it, makes the worker Current, and rolls back on a failed or mismatched publish, a new worker that never confirms, or a copy fallback that fails partway without ever starting a partial install | `WorkerSelfUpdateTests.Update_BuildsPublishesAndStartsTheDetachedApplierBesideTheInstall` / `Update_WhenThePublishFails_LeavesTheOldWorkerRunning` / `Update_WhenTheStagedCommitDiffersFromThePlatformCommit_DoesNotRestart` / `Update_WhenTheStagedBuildHasNoCommitButOneIsExpected_FailsClosed` / `Apply_WhenTheNewWorkerConfirmsItsHeartbeat_KeepsTheNewBuildAndRemovesTheBackup` / `Apply_WhenTheNewWorkerNeverConfirms_RestoresAndRestartsTheOldBuild` / `Apply_WhenTheNewWorkerCannotStart_RestoresAndRestartsTheOldBuild` / `Apply_WithoutAStagedBuild_DoesNotStopTheWorker` / `Apply_WhenTheOldInstallCannotBeRestored_DoesNotStartThePartialBuild` / `Confirmation_RequiresTheExpectedCommit` / `MoveOrCopy_WhenThePlatformRefusesTheMove_CopiesAllFilesAndRemovesTheSource` / `Swap_MovesTheStagedBuildIntoPlaceAndKeepsTheOldOneAsBackup` / `Swap_WhenTheStagedMoveFails_RestoresTheOldInstall` / `Swap_WhenTheCopyFallbackFailsPartway_RestoresTheOldInstallWithoutAPartialBuild` / `Swap_WithoutAStagedBuild_LeavesTheInstallUntouched` / `WorkerRuntimeLivenessTests.WorkerRuntime_RequestsARestartAfterAWorkerUpdate` | ✅ |
| End-to-end two-role session with real cookie sessions: bootstrap Admin, register a `User` (plus a `User` without `CanReview` and a non-member), Admin creates a project through `NewProjectDialog` and shares it over HTTP, the member switches to it in place (no `NavigationManager` navigation; only `history.replaceState`), submits a task through the board dialog and sees it queued `Ready` with the member as creator, and a `CanReview` member reads and decides a waiting review through the rendered `ReviewPanel`; a non-member and a no-`CanReview` member are denied through the real HTTP/UI paths and the database stays unchanged | `TwoRoleExperienceTests.BootstrapRegisterShareSwitchSubmitAndReview_TwoRoleFlowWithRealCookies` | ✅ |
| Navigation and admin surface contract for both roles: the primary navigation is only Board, Office, Designs, Audits, Metrics; Runs and Knowledge are account-menu destinations; no Projects/Workers/Settings/Admin entry in the primary navigation; only permitted projects in the switcher; Admin-only New project dialog/settings; account menu profile/sign-out and Administration only for Admin; switcher preserves page/route/query; Workers reachable only from profile -> Administration; direct Settings/Workers/Admin URLs plus admin APIs are denied to a `User` with no instance data | `TwoRoleExperienceTests.NavigationAndAdminSurfaces_MatchTheContractForAdminAndUser` | ✅ |
| Server security model on the real host: anonymous pages redirect and APIs return 401; forged project/run ids return 404 for a member; the last active Admin cannot be demoted or deactivated (`409 last_admin`) and the row is unchanged; cross-origin cookie API writes return `403 cross_origin` with no persisted change while a same-origin write succeeds; a form POST without antiforgery creates no account; password/hash/security-stamp/cookie values are absent from every HTML/JSON surface and captured application logs | `TwoRoleExperienceTests.SecurityModel_BlocksAnonymousForgedLastAdminSecretsAndCsrf_OnTheRealHost` | ✅ |

See `docs/AUTH.md` for the password policy, cookie settings, bootstrap/recovery runbook and the
anonymous allowlist, `docs/PROJECT_ACCESS.md` for the Admin/User roles, project membership,
`CanReview`, and the share/revoke runbook, and `docs/SECURITY.md` for the short operational
security model.

## 8. Localization and generated assets

The test assembly pins `CultureInfo.CurrentUICulture` to English in `TestCulture` (a module initializer), so a host whose OS or `DOTNET_CLI_UI_LANGUAGE` is Czech still gets deterministic English assertions. Localization tests set and restore the culture explicitly.

Supervisor-generated `StopDetail`/`Feedback` records (for example `RunLifecycle.cs`, `RunExecutor.cs`, `ReviewDecisionCoordinator.cs` and `SupervisorLoop.cs`) are persisted diagnostic prose, not catalog copy, and stay English. The board renders the catalog sentence for the blocked row and keeps the raw diagnostic only in `data-stop-detail`; the run detail still shows it under feedback as evidence. The review evidence notice and the reviewer error fallbacks follow the same rule: the visible line is catalog copy and the service text lives on `data-evidence-notice`, `data-review-summary` and `data-review-error`. The localization verification report lists the exact strings and the test that covers the board's visible path.

`wwwroot/js/office-pixel.js` is generated from `web/src/office-pixel.ts`; after changing a canvas label run `npm run build:js --prefix web` and keep the committed bundle in sync.

## 9. Project knowledge

Independently verified acceptance coverage for the knowledge store. These tests use
`DatabaseHarness`, `TemporaryDatabase`, the real service and API host, a fake embedding HTTP
handler and `HtmlRenderer`; they do not reuse the implementation's unit tests.

Test layers used by the knowledge slice:

| Layer | Harness | Tests |
|---|---|---|
| Real EF service + PostgreSQL | `DatabaseTestBase`, `PostgresFixture`, real DI-free service construction | `KnowledgeServiceTests`, `KnowledgeCurationServiceTests`, `KnowledgeProposalExtractorTests`, `KnowledgeAutoCuratorTests` |
| Supervisor integration | Real `RunExecutor`, `ReviewGate`, `ReviewDecisionCoordinator` and prompt renderers against PostgreSQL | `RunExecutorKnowledgeIntegrationTests`, `ReviewDecisionServiceTests.Approve_MovesTaskToDone_AndPublishesOrchestratorAutoGuidelines` |
| Migration and schema | `TemporaryDatabase` + `MigrateAsync`; `SchemaCatalog` and the EF model snapshot | `KnowledgeMigrationTests`, `KnowledgeSchemaTests` |
| Authenticated HTTP host | `AtriumWebFactory`, cookie login and the real endpoints | `KnowledgeApiTests`, `KnowledgeCurationApiTests` |
| MCP transport | Real Streamable HTTP endpoint and `ModelContextProtocol.Client`; reflection over the catalog | `McpServerTests`, `McpCatalogTests` |
| Razor rendering | `HtmlRenderer` with the real read model and PostgreSQL | `KnowledgeRunDetailRenderingTests` |
| Razor interaction | `ComponentTestRenderer` with the real page service and PostgreSQL | `KnowledgePageRenderingTests` |
| Design integration | Real design service/render path; rendered design page | `DesignLivePreviewTests.DS18_*`, `DesignStudioUiTests.DS18_*` |

| Behaviour | Test(s) | Status |
|---|---|---|
| Two agents of the same role in one project receive the same role guideline; another role does not | `KnowledgeServiceTests.RoleGuideline_IsSharedByTwoAgentsOfTheSameRole` | ✅ |
| Project knowledge reaches the builder, reviewer and orchestrator prompts through the real renderers | `KnowledgeServiceTests.ProjectKnowledge_ReachesBuilderReviewerAndOrchestratorPrompts` | ✅ |
| The real executor loads the approved role and project knowledge into the persisted builder prompt and records both citations for the run | `RunExecutorKnowledgeIntegrationTests.Execute_BuilderPromptCarriesApprovedKnowledgeAndPersistsCitations` | ✅ |
| The real executor loads project plus Orchestrator role knowledge into the persisted orchestration prompt and records both citations | `RunExecutorKnowledgeIntegrationTests.Execute_OrchestratorPromptCarriesProjectAndOrchestratorKnowledgeAndPersistsCitations` | ✅ |
| The real review gate loads project knowledge and the reviewer role guideline into the reviewer prompt and persists the reviewer citation | `RunExecutorKnowledgeIntegrationTests.ReviewGate_PromptCarriesProjectKnowledgeAndReviewerRoleGuideline` | ✅ |
| A citation persistence failure does not remove the reviewer knowledge already loaded into the prompt | `RunExecutorKnowledgeIntegrationTests.ReviewGate_CitationPersistenceFailure_KeepsKnowledgeInThePrompt` | ✅ |
| Caps hold at 4 KB per scope and 8 KB total, ordering is stable across builds, and an explicit truncation marker is present | `KnowledgeServiceTests.Caps_AreEnforcedPerScopeAndTotal_WithStableOrderingAndExplicitMarker` | ✅ |
| Citations are persisted once per run, read back with title/excerpt, and therefore visible as evidence on the run detail page | `KnowledgeServiceTests.Citations_ArePersistedOnceAndReadBackInOrder` and `KnowledgeRunDetailRenderingTests.RunDetail_RendersPersistedLegacyCitationsWithoutDeadEntryLinks` | ✅ |
| Cross-project reads and writes are refused, API ids from another project return 404, and an instruction-shaped foreign body never enters a prompt | `KnowledgeServiceTests.CrossProject_ReadsWritesAndPromptInjection_AreRefused` and `KnowledgeApiTests.CrossProjectDocumentIdsAndAnonymousCalls_AreRefused` | ✅ |
| A proposal stays inactive until a human approves it; an agent actor cannot approve, reject or edit active knowledge and the row stays unchanged | `KnowledgeServiceTests.ProposedKnowledge_IsInactiveUntilHumanApproval_AndAgentsCannotActivateIt` | ✅ |
| A past `ReviewAfter` marks a guideline stale; a superseding revision keeps both rows in history and only the active one reaches the prompt | `KnowledgeServiceTests.StaleReviewAfter_SupersedeAndHistory_AreTracked` | ✅ |
| A body that looks like a credential is rejected on propose and on edit; no row is written and the stored body is unchanged | `KnowledgeServiceTests.SecretBearingBodies_AreRejectedOnProposeAndEdit` | ✅ |
| The proposal inbox lists, approves and rejects through the real HTTP API; history, search and document reads reflect the decision | `KnowledgeApiTests.ProposalInbox_ListsApprovesAndRejectsThroughTheRealApi` | ✅ |
| Activation and an active edit both call the embedding provider and update the content hash; a disabled or unreachable provider records `Unavailable` and search falls back to full-text | `KnowledgeServiceTests.ActiveEditAndActivation_Reembed_AndProviderFailureFallsBackToFullText` | ✅ |
| A brand-new database applies the `AddKnowledge` migration and persists knowledge documents and citations with every column | `KnowledgeMigrationTests.FreshDatabase_AppliesTheKnowledgeMigrationAndPersistsBothTables` | ✅ |
| Every run renders the citations block: a recorded run with none shows the recorded-none copy, and a legacy run shows the not-recorded copy | `KnowledgeRunDetailRenderingTests.RunDetail_WithoutCitations_RendersTheRecordedNoneState` and `RunDetail_LegacyRunWithoutCitationRecording_RendersTheNotRecordedState` | ✅ |
| An anonymous knowledge API caller returns 401; a member without `CanReview` cannot approve | `KnowledgeApiTests.CrossProjectDocumentIdsAndAnonymousCalls_AreRefused` | ✅ |
| Project knowledge reaches builder, reviewer and orchestrator prompts as structured per-scope sections, always after the acceptance criteria and before the next hard contract | `KnowledgePromptInjectionTests.ProjectKnowledge_ReachesBuilderReviewerAndOrchestratorPromptsInStructuredSections` | ✅ |
| Two agents of the same role receive a byte-identical role block with two or more active guidelines, disjoint task terms and the over-cap case, because role order is pinned then id only | `KnowledgePromptInjectionTests.TwoAgentsOfTheSameRole_ReceiveTheIdenticalRoleBlock` and `KnowledgePromptInjectionTests.RoleBlock_OverTheCap_IsByteIdenticalForTasksWithDisjointTerms` | ✅ |
| An active role guideline is rendered for an unrelated task and is only removed by the cap, always with the truncation marker | `KnowledgePromptInjectionTests.ActiveRoleGuideline_IsRenderedEvenWhenTheTaskSharesNoTerms` | ✅ |
| A multi-line stored title is collapsed to one line and cannot open its own prompt heading | `KnowledgePromptInjectionTests.MultilineTitle_CannotInjectASectionHeading` | ✅ |
| Common stopwords never make an unrelated document task-relevant | `KnowledgePromptInjectionTests.Stopwords_DoNotMakeAnUnrelatedDocumentTaskRelevant` | ✅ |
| Selection is pinned first, then tag/full-text relevance, then entry id, with stable bytes across builds | `KnowledgePromptInjectionTests.Selection_IsPinnedFirstThenRelevantThenId_WithStableBytes` | ✅ |
| Tag, full-text and vector retrieval each select an entry; vector-only entries work without a word match | `KnowledgePromptInjectionTests.VectorSimilarity_SelectsAnEntryWithoutATextMatch` and `Selection_IsPinnedFirstThenRelevantThenId_WithStableBytes` | ✅ |
| The 4 KB per-scope and 8 KB total caps hold with an explicit truncation marker in each scope | `KnowledgePromptInjectionTests.Caps_HoldPerScopeAndTotal_WithAnExplicitMarkerAndBytes` | ✅ |
| The 8 KB total also covers the framing heading and guard, so the complete rendered block never exceeds it | `KnowledgePromptInjectionTests.Caps_HoldPerScopeAndTotal_WithAnExplicitMarkerAndBytes` and `RendererEnforcesTheCapsOnRawSections` | ✅ |
| Review failure patterns tagged `review-failure` reach the reviewer only and are labelled as review evidence | `KnowledgePromptInjectionTests.ReviewFailurePatterns_AreSelectedOnlyForTheReviewer` | ✅ |
| A malicious knowledge body cannot change the acceptance criteria or hard constraints text | `KnowledgePromptInjectionTests.MaliciousKnowledge_CannotChangeAcceptanceCriteriaOrHardConstraints` | ✅ |
| Empty structured knowledge renders the same bytes as no knowledge for all three prompts | `KnowledgePromptInjectionTests.EmptyStructuredKnowledge_RendersTheSameBytesAsNoKnowledge` and the existing exact prompt tests | ✅ |
| A knowledge read failure leaves the run successful and the prompt without a knowledge section | `RunExecutorKnowledgeIntegrationTests.Execute_KnowledgeReadFailure_StillRunsWithThePromptIntact` | ✅ |
| Injected entry ids, scopes, titles, markers and versions are persisted and exposed by the run read model, and the run detail page renders the scope badge, marker, version, title snapshot, excerpt and a non-interactive title when no curated entry resolves | `KnowledgePromptInjectionTests.RunReadModel_ExposesInjectedEntryIdsScopesAndTitles` and `KnowledgeRunDetailRenderingTests.RunDetail_RendersPersistedLegacyCitationsWithoutDeadEntryLinks` | ✅ |
| A human can disable an active guideline through the real HTTP route; the row becomes `Archived` and an anonymous caller is refused | `KnowledgeApiTests.HumanCanDisableAnActiveGuideline_AndAnonymousCallsAreRefused` | ✅ |
| The trusted auto-curator publishes active project and role guidelines on task completion, merges a later reviewer rejection into the same stable-key documents, and supersedes the previous active row with both links | `KnowledgeAutoCuratorTests.Curate_CompletesAndRejects_WritesScopedGuidelinesAndSupersedesHistory` | ✅ |
| The auto-curator never copies a model-authored title, summary, feedback or finding message into the active injection spine, and a legacy freeform body is reset instead of carried forward | `KnowledgeAutoCuratorTests.Curate_NeverCopiesModelAuthoredTextOrLegacyBodiesIntoActiveKnowledge` / `RunExecutorKnowledgeIntegrationTests.ReviewGate_RejectedVerdict_PublishesActiveOrchestratorGuidelines` | ✅ |
| The production retrying context can publish auto-curated knowledge through the execution strategy (the old direct transaction throws under `EnableRetryOnFailure`) | `KnowledgeAutoCuratorTests.Curate_CompletesAndRejects_WritesScopedGuidelinesAndSupersedesHistory` / `RunExecutorKnowledgeIntegrationTests.ReviewGate_RejectedVerdict_PublishesActiveOrchestratorGuidelines` | ✅ |
| Auto-curated project and programmer documents reach the builder prompt; the project document reaches the reviewer/orchestrator prompts; the role document is absent from another role; the citations identify the exact active rows | Same test | ✅ |
| The auto-curated project brief reaches builder, reviewer and orchestrator prompts even when the task text shares no terms with it, is labelled pinned, and remains on the reviewer's review-failure path | `KnowledgePromptInjectionTests.AutoCuratedProjectGuidelines_ReachBuilderReviewerAndOrchestratorForUnrelatedTasks` | ✅ |
| An existing active `project-guidelines` row stored without the pinned flag or tags still reaches all three prompts for an unrelated task | `KnowledgePromptInjectionTests.ExistingUnpinnedProjectGuidelines_StillReachAllPromptsForUnrelatedTasks` | ✅ |
| The auto-curator writes the project brief pinned and review-failure tagged, repairs an existing unpinned active row even when content is unchanged, and keeps the state across superseding revisions | `KnowledgeAutoCuratorTests.Publish_RepairsExistingUnpinnedProjectBrief_AndKeepsItPinnedAcrossRevisions` and `KnowledgeAutoCuratorTests.Curate_CompletesAndRejects_WritesScopedGuidelinesAndSupersedesHistory` | ✅ |
| Only the four stable keys are accepted; an unknown key, a secret-bearing bullet, an oversized proposal and a role/key mismatch are skipped without a row or an exception | `KnowledgeAutoCuratorTests.Publish_RejectsUnknownKeysSecretsOversizeAndMalformedRoleIds` | ✅ |
| Auto-curation is project- and role-isolated; a general Proposed document never enters the prompt | `KnowledgeAutoCuratorTests.Curate_IsProjectAndRoleIsolated_AndProposedRowsNeverEnterThePrompt` | ✅ |
| The existing document path still refuses an agent edit, disable and approval; a human can edit the active auto guideline and disable it so it leaves the next prompt, and the next auto-curation pass does not recreate the disabled key | `KnowledgeAutoCuratorTests.ExistingHumanDocumentPath_RefusesAgents_AndHumanCanEditAndDisableAutoGuidelines` | ✅ |
| A reviewer rejection triggers the trusted auto-curator through the real review gate, writes only the document lane, and leaves the curation ledger empty | `RunExecutorKnowledgeIntegrationTests.ReviewGate_RejectedVerdict_PublishesActiveOrchestratorGuidelines` | ✅ |
| A task that reaches Done after an approved review triggers the trusted auto-curator through the real review decision coordinator | `ReviewDecisionServiceTests.Approve_MovesTaskToDone_AndPublishesOrchestratorAutoGuidelines` | ✅ |
| The knowledge page renders project/programmer/reviewer/orchestrator tabs, filters role documents, shows author/time/source/citation count/history, and hides a foreign project's guideline | `KnowledgePageRenderingTests.Page_RendersProjectAndRoleGuidelines_WithRoleFilteringAndCitations`, `KnowledgePageRenderingTests.Page_IsProjectIsolated_AndDoesNotRenderTheForeignGuideline` | ✅ |
| A human edit through the page persists and changes the next prompt; disabling through the page persists `Archived` and removes the guideline from the next prompt | `KnowledgePageRenderingTests.Page_HumanEditAndDisable_PersistAndChangeTheNextPrompt` | ✅ |

## 9a. Knowledge curation UI

The curation pages are rendered through `HtmlRenderer` from persisted rows and the server-side
access decision. Every visible mutation is re-checked in `KnowledgeCurationUiService`; the tests
below assert both the rendered controls and the persisted state after the real service path.

| Behaviour | Test(s) | Status |
|---|---|---|
| The project knowledge page renders the header, section nav, stats, filters, cards, default `approved` filter and card test ids | `KnowledgePageRenderingTests.ProjectKnowledge_RendersHeaderStatsFiltersCardsAndDefaultApprovedFilter` | ✅ |
| Stale approved entries carry the `Review due` chip and `data-review-due="true"`; role entries show the role chip and `+N` tags | `KnowledgePageRenderingTests.ProjectKnowledge_RendersStaleAndRoleScopeMarkers` | ✅ |
| An empty project renders the empty state with the first-entry action | `KnowledgePageRenderingTests.ProjectKnowledge_EmptyProjectRendersTheEmptyState` | ✅ |
| An archived project renders the read-only banner and hides the create action | `KnowledgePageRenderingTests.ProjectKnowledge_ArchivedProjectHidesWritesAndShowsTheBanner` | ✅ |
| The role page renders the role selector, role summary and only that role's entries; an unknown role renders the not-found panel | `KnowledgePageRenderingTests.RoleKnowledge_RendersTheSelectorAndOnlyThatRolesEntries` and `RoleKnowledge_UnknownRoleRendersTheNotFoundPanel` | ✅ |
| The inbox renders pending cards with kind, proposer, status and stats; a reviewer sees Approve/Reject and a normal member sees Open only | `KnowledgePageRenderingTests.Inbox_RendersProposalCardAndReviewerActions` and `Inbox_MemberWithoutReviewSeesOpenOnly` | ✅ |
| The entry detail renders sanitized Markdown, source links, metadata, proposal and version history; raw HTML is escaped and images are never rendered | `KnowledgePageRenderingTests.EntryDetail_RendersSanitizedMarkdownSourceVersionsAndReviewState` | ✅ |
| Archive and supersede controls exist only for an administrator; a reviewer never sees the curation card, and the admin card has its own Curation heading rather than the denial copy | `KnowledgePageRenderingTests.EntryDetail_AdminSeesDestructiveCurationControls` and `EntryDetail_RendersSanitizedMarkdownSourceVersionsAndReviewState` | ✅ |
| A stale entry renders Propose edit and Confirm review exactly once (in the review-due banner, not duplicated in the action bar and review rail) | `KnowledgePageRenderingTests.EntryDetail_StaleEntryRendersEachMutationControlOnce` | ✅ |
| A normal member sees Propose edit but no pin, review, curation, archive, restore or supersede control | `KnowledgePageRenderingTests.EntryDetail_MemberWithoutReviewSeesNoDestructiveOrCuratorControls` | ✅ |
| A historical `?version=N` view is read-only with a banner and a back-to-current link | `KnowledgePageRenderingTests.EntryDetail_HistoricalVersionIsReadOnly` | ✅ |
| Archived and superseded entries render their banners; only an archived entry offers Restore | `KnowledgePageRenderingTests.EntryDetail_ArchivedAndSupersededBannersRender` | ✅ |
| The proposal detail renders current/proposed panes, metadata changes, decision rail and the edit-proposal title | `KnowledgePageRenderingTests.ProposalPage_RendersEditPanesAndDecisionRail` | ✅ |
| A normal member keeps the full proposal readable but the approve/reject triggers are absent and the reviewer-only note replaces them | `KnowledgePageRenderingTests.ProposalPage_MemberWithoutReviewCannotDecide` | ✅ |
| Every page renders the spec's slate recipes (page frame, stat/card, chip, primary action, entry body and 340 px rail) and an entry card is a single anchor with no nested button or link | `KnowledgePageRenderingTests.KnowledgePages_RenderTheDesignClassesAndKeepCardsSingleAnchors` | ✅ |
| The ProjectSettings role row links to role knowledge and the rendered href opens the role page | `KnowledgePageRenderingTests.ProjectSettings_RoleRowLinksToRoleKnowledge` | ✅ |
| EN and CS render every new page from the catalog while the data-testids stay stable, including the role page and the stale-entry state | `KnowledgePageRenderingTests.KnowledgePages_RenderEnglishCopyForEveryNewPage`, `KnowledgePages_RenderCzechCopyAndKeepTheTestIds`, `KnowledgeCatalogTests` | ✅ |
| The run detail renders persisted legacy document citations in marker order with the `run-knowledge` section, section/row/marker classes, `data-entry-id`, `data-version`, `data-marker`, `[K1]`/`v1` and a non-interactive title snapshot instead of a dead `/entries/{documentId}` link | `KnowledgeRunDetailRenderingTests.RunDetail_RendersPersistedLegacyCitationsWithoutDeadEntryLinks` | ✅ |
| A citation that resolves a curated `KnowledgeEntry` renders a real entry link, the derived task/run source link and the changed marker; following the rendered href opens that entry page (and a historical `?version=N` shows the read-only banner) | `KnowledgeRunDetailRenderingTests.RunDetail_ResolvedEntryCitationLinksToEntryAndFollowingHrefRendersThatEntry` | ✅ |
| A superseded resolved citation names the successor, links to the readable successor entry and follows a persisted source run snapshot; a superseded legacy citation names its successor without a dead entry link or literal `{0}` | `KnowledgeRunDetailRenderingTests.RunDetail_SupersededResolvedCitationNamesSuccessorAndLinksToReadableEntry`, `KnowledgeRunDetailRenderingTests.RunDetail_SupersededLegacyCitationNamesTheSuccessorWithoutDeadEntryLink` | ✅ |
| The citations section renders loading, error, recorded-none, not-recorded, stale, archived, changed, superseded, task-source, run-source and successor-link states with the documented test ids and classes | `KnowledgeRunDetailRenderingTests.CitationsSection_RendersLoadingAndErrorStatesWithClasses`, `CitationsSection_RendersEmptyAndNotRecordedStatesWithClasses`, `CitationsSection_RendersEveryStateMarkerAndSourceLinkWithClasses` | ✅ |
| Creating a proposal, approving it, pinning, confirming a review, proposing and approving an edit, archiving and restoring all persist and append audit rows | `KnowledgeCurationUiServiceTests.CreateEditApprovePinReviewArchiveAndRestore_PersistAndAreAudited_AndMemberCannotDecideOrArchive` | ✅ |
| A reviewer author is offered Save and approve by the server decision and the intended save-and-approve path persists the active version and the reviewer's audit row; a plain member is not offered the control | `KnowledgePageRenderingTests.ProjectKnowledge_ReviewerAuthorIsOfferedSaveAndApprove_AndMemberIsNot` and `KnowledgeCurationUiServiceTests.ReviewerAuthor_SaveAndApproveProjectEntry_PersistsTheVersionAndAuditsTheReviewer` | ✅ |
| A supersede reason entered in the UI path reaches the persisted audit row with the acting human | `KnowledgeCurationUiServiceTests.SupersedeWithReason_PersistsTheReasonOnTheAuditedSupersedeRow` | ✅ |
| A member without `CanReview` is refused a decision; a reviewer can decide role knowledge but still cannot archive | `KnowledgeCurationUiServiceTests.MemberWithoutReviewCannotSeeProposalsAsDecidable_AndReviewerCanDecideRoleKnowledge` | ✅ |
| Runs and Knowledge live in the account menu and keep the selected project while the primary navigation remains the five destinations | `ShellLayoutRenderingTests.Header_HasTheSameDomAndGeometryOnBoardOfficeRunsAndRunDetail` and `AccountMenu` tests | ✅ |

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
| Project entries require a review-capable member or an administrator, and a human reviewer may approve their own entry (agents and members without `CanReview` are still refused) | `KnowledgeCurationServiceTests.ProjectApproval_RequiresReviewerOrAdmin_AndAllowsHumanSelfApproval` | ✅ |
| Archive and supersede retain rows, history and `SupersededById`, and remove the entry from active lookups | `KnowledgeCurationServiceTests.ArchiveAndSupersede_RetainRowsHistoryAndSupersededById` | ✅ |
| Supersede refuses a replacement that is not active, leaving the current entry unchanged | `KnowledgeCurationServiceTests.Supersede_RequiresAnActiveReplacement` | ✅ |
| A near-duplicate title in the same project/scope becomes a revision proposal; approving it supersedes the original without a second active entry | `KnowledgeCurationServiceTests.NearDuplicateTitle_ReturnsRevisionProposal_AndApprovalSupersedesTheOriginal` | ✅ |
| Repeating an identical proposal is idempotent, while changed content under the same title creates a new revision proposal | `KnowledgeCurationServiceTests.IdenticalProposal_IsIdempotent_ButChangedContentCreatesRevisionProposal` | ✅ |
| A body with a token or a private URL is rejected and nothing is persisted | `KnowledgeCurationServiceTests.BodyWithTokenOrPrivateUrl_IsRejected` | ✅ |
| Markdown is sanitized before it reaches the entry and version rows | `KnowledgeCurationServiceTests.Propose_SanitizesMarkdownBeforeStorage` | ✅ |

### 10.1 Curation API, MCP proposal and post-run extraction

The curation HTTP API is exercised through the real authenticated web host; the MCP proposal is
exercised through the real Streamable HTTP transport; the extractor runs against the real EF
curation service on PostgreSQL. Proposed rows are checked in the database and through every active
curation read. The injection spine is a separate lane (`docs/KNOWLEDGE.md` §3), so these tests do
not claim that a curation approval reaches a prompt.

| Feature | Test | Status |
|---|---|---|
| A member proposes; active list, search and active-get exclude the Proposed row; the inbox returns it | `KnowledgeCurationApiTests.ProposeApproveRejectEditPinArchiveSupersedeAndHistory_AreAuditedAndScoped` | ✅ |
| Approve, reject, edit, pin, archive and supersede are audited with the server-side actor and approval identity, and history returns the version/audit trail | `KnowledgeCurationApiTests.ProposeApproveRejectEditPinArchiveSupersedeAndHistory_AreAuditedAndScoped` | ✅ |
| A member of project A gets 404 on every list/inbox/search/read/history/edit/decide/pin/archive/supersede endpoint for project B and a foreign entry id, and the foreign row is unchanged | `KnowledgeCurationApiTests.MemberOfProjectA_GetsNoRowOrAuthorizationErrorForProjectBOnEveryEndpoint` | ✅ |
| Anonymous callers get 401, a member without review rights gets 403 for approve/reject, and the admin approval identity is the authenticated account, not the request body | `KnowledgeCurationApiTests.MemberOfProjectA_GetsNoRowOrAuthorizationErrorForProjectBOnEveryEndpoint` | ✅ |
| The MCP catalog exposes `knowledge.propose` with the documented schema, and only that tool is non-read-only | `McpCatalogTests.ToolCatalog_IsExactlyTheReadOnlyAllowlist` / `McpServerTests.HandshakeAndToolsList_ExposeTheReadOnlyCatalog` | ✅ |
| A `knowledge.propose` call persists exactly one Proposed row with author `agent:mcp`; `knowledge.list`, `knowledge.search` and `knowledge.get` never return it | `McpServerTests.KnowledgePropose_IsTheOnlyWrite_AndAlwaysPersistsProposed` | ✅ |
| A successful run summary, reviewer findings, an incident fix and a docs change produce one deduped proposal per finding, each linked to the source task/run and classified into the task's role | `KnowledgeProposalExtractorTests.SuccessfulRunAndReviewFindings_ProduceOneDedupedProposalPerFinding_WithSourceLinks_AndNoActivation` | ✅ |
| A re-run over the same task/run proposes nothing new; every extracted row stays Proposed and no active curation read returns it | `KnowledgeProposalExtractorTests.SuccessfulRunAndReviewFindings_ProduceOneDedupedProposalPerFinding_WithSourceLinks_AndNoActivation` | ✅ |
| Extraction never classifies a proposal into another project or another role, even when the source text mentions it | `KnowledgeProposalExtractorTests.Extraction_ClassifiesProposalsOnlyIntoTheRunsOwnProject` | ✅ |
| Extraction is disabled by configuration and writes nothing when off | `KnowledgeProposalExtractorTests.DisabledExtractor_WritesNothing` | ✅ |

### 10.2 Knowledge decision → test map

This map traces the decisions in `docs/KNOWLEDGE.md` to the tests above and names the layer that
would fail if the decision regressed.

| Decision (KNOWLEDGE.md) | Test(s) | Layer |
|---|---|---|
| Project and role scopes; role knowledge is per project + role and shared by agents of that role | `KnowledgeServiceTests.RoleGuideline_IsSharedByTwoAgentsOfTheSameRole`, `KnowledgeCurationServiceTests.SameTitleRoleEntries_ForDifferentRoles_BothBecomeActive` | Real service + PostgreSQL |
| Project knowledge reaches builder, reviewer and orchestrator prompts | `KnowledgeServiceTests.ProjectKnowledge_ReachesBuilderReviewerAndOrchestratorPrompts`, `RunExecutorKnowledgeIntegrationTests.*` | Service; supervisor |
| Agent-private memory is out of scope by design | No test: there is no store, endpoint or option to assert | — |
| Data model, versions and audit rows are written per action and scoped | `KnowledgeCurationServiceTests.Propose_PersistsProposedAndActiveLookupsExcludeIt`, `KnowledgeCurationServiceTests.EditActiveEntry_AppendsVersionAndUpdatesAuditFields`, `KnowledgeSchemaTests.*` | Service; schema |
| Dedupe and revision proposals | `KnowledgeCurationServiceTests.NearDuplicateTitle_ReturnsRevisionProposal_AndApprovalSupersedesTheOriginal`, `KnowledgeCurationServiceTests.IdenticalProposal_IsIdempotent_ButChangedContentCreatesRevisionProposal`, `KnowledgeCurationServiceTests.RoleEntry_RequiresRoleId_AndIsUniquePerProjectAndRole` | Service + database fences |
| Hybrid approval matrix; agents never activate | `KnowledgeCurationServiceTests.RoleApproval_ReviewerCapableMemberSucceeds_NonReviewerIsRefused`, `KnowledgeCurationServiceTests.ProjectApproval_RequiresAdminOrOwner_AndRefusesAuthorSelfApproval`, `KnowledgeServiceTests.ProposedKnowledge_IsInactiveUntilHumanApproval_AndAgentsCannotActivateIt`, `KnowledgeApiTests.CrossProjectDocumentIdsAndAnonymousCalls_AreRefused` | Service; HTTP |
| 4 KiB/8 KiB caps, ordering and explicit truncation marker | `KnowledgeServiceTests.Caps_AreEnforcedPerScopeAndTotal_WithStableOrderingAndExplicitMarker` | Service |
| Citations are copied evidence and render on the run detail | `KnowledgeServiceTests.Citations_ArePersistedOnceAndReadBackInOrder`, `KnowledgeRunDetailRenderingTests.RunDetail_RendersPersistedLegacyCitationsWithoutDeadEntryLinks`, `KnowledgeRunDetailRenderingTests.RunDetail_WithoutCitations_RendersTheRecordedNoneState` | Service + Razor rendering |
| Embeddings are optional; disabled/unreachable degrades to full-text | `KnowledgeServiceTests.ActiveEditAndActivation_Reembed_AndProviderFailureFallsBackToFullText` | Service + fake HTTP provider |
| Extraction is deterministic, bounded, source-linked and never activates | `KnowledgeProposalExtractorTests.SuccessfulRunAndReviewFindings_ProduceOneDedupedProposalPerFinding_WithSourceLinks_AndNoActivation`, `KnowledgeProposalExtractorTests.Extraction_ClassifiesProposalsOnlyIntoTheRunsOwnProject`, `KnowledgeProposalExtractorTests.DisabledExtractor_WritesNothing` | Real extractor + service |
| Project isolation on reads, writes and prompts | `KnowledgeServiceTests.CrossProject_ReadsWritesAndPromptInjection_AreRefused`, `KnowledgeCurationServiceTests.ProjectA_CannotReadWriteOrListProjectBEntries`, `KnowledgeCurationApiTests.MemberOfProjectA_GetsNoRowOrAuthorizationErrorForProjectBOnEveryEndpoint` | Service; HTTP |
| Secret scanning and Markdown sanitization | `KnowledgeServiceTests.SecretBearingBodies_AreRejectedOnProposeAndEdit`, `KnowledgeCurationServiceTests.BodyWithTokenOrPrivateUrl_IsRejected`, `KnowledgeCurationServiceTests.Propose_SanitizesMarkdownBeforeStorage` | Service |
| MCP exposes active-only reads and one Proposed-only write | `McpCatalogTests.ToolCatalog_IsExactlyTheReadOnlyAllowlist`, `McpServerTests.KnowledgePropose_IsTheOnlyWrite_AndAlwaysPersistsProposed` | Reflection; real MCP transport |
| Design approval proposes a document that only a human can activate | `DesignLivePreviewTests.DS18_ApprovalProposesKnowledgeThatOnlyAHumanCanActivate`, `DesignStudioUiTests.DS18_KnowledgeNoticeIsShownOnlyWhenTheProposalExistsAndReflectsItsStatus` | Service; rendered UI |
| Non-goals (private memory, global knowledge, auto-activation, delete, attachments, vector DB) | No tests: no store, endpoint or option exists; the negative approval tests cover auto-activation | — |

Coverage gaps that this documentation pass does **not** hide:

- `HttpEmbeddingProvider` is exercised only through the OpenAI-compatible
  `{ "data": [ { "embedding": [...] } ] }` shape (`FakeEmbeddingHandler`). The Ollama
  `{ "embedding": [...] }` and batched `{ "embeddings": [[...]] }` branches have no dedicated
  test.
- The option defaults (`Knowledge:*`) are not asserted by a test; they are the `KnowledgeOptions`,
  `KnowledgeEmbeddingOptions` and `KnowledgeExtractionOptions` initializers.
- The two-lane boundary is a known gap, not a tested feature: no test asserts that a curation
  approval reaches a prompt, because it does not.
- The document lane scans the body but not the title for secrets; the curation lane scans the
  title, body and tags.

## 11. Independent temporary-boost runtime verification (2026-12-10)

This pass exercised duration, task-set, expiry, stop, worker caps, fair share, restart recovery and
authorization through a running ASP.NET Core host, the real HTTP surface and a fresh PostgreSQL 17
database. It deliberately used an **authenticated scripted OpenCode v2 HTTP worker**, not only the
in-process fake used by the unit tests, so a temporary externalist really claimed and completed a
queue task through the app's OpenCode adapter. The worker is protocol-faithful, requires HTTP Basic
auth and records every request and response; it is not a model-backed OpenCode server.

| Feature | Test | Status |
|---|---|---|
| DS-01 — a design task opens in `Backlog`, a `Ready` design task is still not claimable while the study is `Draft`, and the brief approval moves it to `Ready` and makes it claimable | `DesignStudioServiceTests.DS01_DesignTaskStaysBacklogAndUnclaimableUntilTheBriefIsApproved` | ✅ |
| DS-01 — a normal task still opens `Ready` as `Implementation` while the direct form and Aria Visual change opt-ins open a `DesignStudy` in `Backlog` | `DesignStudioServiceTests.DS01_ANormalTaskStillStartsReadyAndKeepsTheImplementationKind` / `SubmitTaskDialogTests.VisualChangeCheckbox_SubmitsTheOptInThroughTheSameTaskService` / `TaskIntakeServiceTests.CreateAsync_VisualChangeOpensABacklogDesignStudyWithoutAnOrchestrator` | ✅ |
| DS-02 — a revision request without a note or unresolved comment is refused; with a note it stores the comment and decision, increments the round, returns the task to `Ready` and the next round is claimable; the third round is the hard limit | `DesignStudioServiceTests.DS02_RevisionWithoutNoteIsRejectedAndWithANoteIncrementsTheRoundAndReturnsReady` | ✅ |
| DS-04 (state parts) — a variant approval records one decision and one task transition; a repeat is a no-op; a round cannot hold a fourth variant and a repeated slot write is idempotent | `DesignStudioServiceTests.DS04_VariantApprovalIsIdempotentAndThreeVariantsAreEnforced` | ✅ |
| DS-17 — the brief is editable only in draft; after approval the same panel is read-only and the persisted brief rejects a late edit | `DesignBriefPanelTests.Draft_AsAdmin_ShowsAnEditableBriefAndTheApproveAction` / `DesignBriefPanelTests.ApprovedBrief_IsReadOnlyAndHasNoEditControls` / `DesignBriefPanelTests.ApproveBrief_MovesTheSamePanelToReadOnly` / `DesignStudioServiceTests.DS17_BriefIsEditableOnlyInDraftAndReadOnlyAfterApproval` | ✅ |
| Reject and cancel close the study and its task once; a repeat is idempotent and a terminal study never flips to the other close | `DesignStudioServiceTests.RejectAndCancel_CloseOnceAndNeverFlipTheTerminalStudy` | ✅ |
| A design task can never be approved and merged through the review gate; its branch is retained for the implementation handoff | `ReviewGateTests.HumanApprove_ADesignTaskIsRefusedAndTheBranchIsNeverMerged` | ✅ |
| The board read model exposes the design kind, the study id/title/status and the design badge flags on the same snapshot card | `DashboardServiceTests.GetSnapshot_ExposesTheDesignKindAndStudyLinkOnTheBoardCard` | ✅ |
| The `AddDesignStudio` migration applies on a fresh database with no pending model changes and creates the four design tables, their unique fences and the `TaskItems` kind/link/base columns | `DesignSchemaTests.FreshDatabase_AppliesDesignMigrationWithoutPendingMigrations` | ✅ |
| The `AddDesignStudio` migration rolls back to the previous schema and reapplies cleanly | `DesignSchemaTests.DesignMigration_RollsBackToThePreviousSchemaAndReapplies` | ✅ |

## 12. Design Studio renderer, artifact store and static preview (D2)

D2 adds the design adapter boundary (`IProjectDesignAdapter`), the separate renderer process
(`src/AgentAtrium.DesignRenderer`), the durable artifact store and the static preview API. The
renderer is tested with a real throwaway Razor project, so every render exercises the real
`dotnet build` and `HtmlRenderer` path. The suite is `DesignRendererTests`,
`DesignArtifactStoreTests`, `DesignRunServiceTests`, `DesignRunExecutorTests`,
`DesignReviewGateTests` and `DesignPreviewApiTests`.

| Feature | Test | Status |
|---|---|---|
| DS-05 (renderer part) — a successful design run calls the design adapter instead of the project verify command, leaves the task in Review, starts no code reviewer and never merges the design branch | `DesignRunExecutorTests.DS05_DesignRunUsesTheAdapterNotVerifyAndNeverMergesOrReviews` / `DesignReviewGateTests.DS05_CodeReviewerIsSkippedForADesignTask` | ✅ |
| DS-05 — adapter variants are stored with SHA-256 hashes and variant rows, the study moves to Review, and a failed render emits `design.render_failed` with actionable feedback and leaves the study retryable | `DesignRunServiceTests.DS05_AdapterVariantsAreStoredWithHashesAndTheStudyMovesToReview` / `DesignRunServiceTests.DS05_InvalidVariantFailsTheRunWithActionableFeedbackAndTheStudyIsRetryable` | ✅ |
| DS-21 — a worker-owned design run sends one `design.render` command with the mapped server worktree path, stores the worker variants and hash, moves the study to Review, emits `design.variants_ready`, and never runs the server adapter or a server worktree command; a server-local run still uses the renderer and never the worker bridge | `DesignRunServiceTests.DS21_WorkerOwnedDesignRunRendersOnTheWorkerStoresVariantsAndNeverOpensTheServerWorktree` / `DesignRunServiceTests.DS05_AdapterVariantsAreStoredWithHashesAndTheStudyMovesToReview` | ✅ |
| DS-21 — the worker executor maps a server path through its `WorkerPathMapper`, renders a toy study, rejects a missing or invalid manifest with the exact validation issue, and the payload/result round-trip without secrets | `WorkerDesignExecutorTests.DesignRender_MapsTheServerPathAndReturnsTheRenderedVariantWithHash` / `WorkerDesignExecutorTests.DesignRender_AMissingManifestReturnsTheExactValidationIssue` / `WorkerDesignExecutorTests.DesignRender_AnInvalidManifestReturnsTheExactValidationIssue` / `WorkerDesignExecutorTests.DesignRenderPayloadAndResult_RoundTripAsJson` | ✅ |
| DS-21 — a worker validation failure restores `BriefApproved`, keeps the exact worker message on the run and, through the lifecycle, requeues the task; `design.render` resolves to its own lane and a 16-minute server waiter over a 15-minute worker deadline | `DesignRunServiceTests.DS21_WorkerValidationFailureRestoresBriefApprovedAndKeepsTheExactWorkerMessage` / `DesignRunExecutorTests.DS21_WorkerValidationFailureFailsTheRunAndTheLifecycleRequeuesTheTask` / `WorkerDesignExecutorTests.DesignRenderKindUsesItsOwnLaneAndABoundedDeadline` / `WorkerCommandServiceTests.DesignRender_ClaimsOnlyOnTheDesignRenderLane` | ✅ |
| DS-07 — a real two-variant Razor fixture renders valid HTML and CSS through the renderer, including a full build/render inside the Docker sandbox; each document carries the variant marker, the real stylesheet and a hash manifest; the stylesheet is rebuilt from the source tree and a stale committed `wwwroot/app.css` is never copied; process isolation resolves the Tailwind CLI from `TailwindRoot` and from an auto-detected host checkout install even when the design worktree has no `web/node_modules`, with tracked `web/src/app.css` present | `DesignRendererTests.DS07_TwoVariantFixtureRendersValidHtmlAndCssThroughTheRealRenderer` / `DesignRendererTests.DS07_FixtureActuallyRendersInsideTheDockerSandbox` / `DesignRendererTests.DS07_TailwindIsRebuiltFromTheRealSourceInsteadOfCopyingTheCommittedStylesheet` / `DesignRendererTests.DS07_ProcessTailwindResolutionHonorsConfiguredTailwindRootWithRealSourcePresent` / `DesignRendererTests.DS07_ProcessTailwindResolutionDetectsHostCheckoutInstallWithRealSourcePresent` | ✅ |
| DS-08 — a component outside the study's Design Lab folder, and a changed production path, fail validation with an actionable message | `DesignRendererTests.DS08_AComponentOutsideTheStudyFolderFailsValidationWithAnActionableMessage` | ✅ |
| DS-09 — a script, iframe, form, `on*` handler, `javascript:` URL, external resource, production-route link, CSS import (external stylesheet, `<style>` block or `style` attribute) or oversized document is rejected; a complete static document is normalized to the stored asset URL; the store also rejects a traversal asset name | `DesignRendererTests.DS09_ScriptExternalResourceFormAndOversizedOutputAreRejected` / `DesignRendererTests.DS09_StaticCompleteDocumentLinksTheStoredStylesheetAndCarriesTheVariantMarker` / `DesignArtifactStoreTests.DS12_SaveRejectsUnsafeHtmlAndAnOversizedVariant` | ✅ |
| DS-10 — the renderer references no infrastructure, database or Web assembly; the Docker/bubblewrap plan has no network, a read-only root and source, non-root/cap-drop and CPU/memory/pid limits; a real container probe proves network, host-file, source-write and secret denials; the read-only mount is a sanitized snapshot without `.git`, `.env`, appsettings or signing files; an unsandboxed child process is refused unless explicitly enabled; process isolation preserves the host NuGet package cache through `NUGET_PACKAGES`; a renderer that ignores its wall clock is killed by the timeout | `DesignRendererTests.DS10_RendererHasNoProductionReferencesAndItsSandboxDeniesNetworkSecretsAndWrites` / `DesignRendererTests.DS10_SandboxMountsASanitizedSourceSnapshotWithoutSecretsOrGitMetadata` / `DesignRendererTests.DS10_BubblewrapPlanHasNamespacesReadOnlyMountsAndResourceLimits` / `DesignRendererTests.DS10_ProcessPlanPreservesTheHostNuGetPackageCache` | ✅ |
| DS-11 — the preview requires project membership (anonymous 401, non-member 404), returns the documented strict CSP and no-sniff headers, inlines the stored stylesheet and rejects traversal | `DesignPreviewApiTests.DS11_PreviewRequiresMembershipAndReturnsCspHeadersAndStoredAssets` | ✅ |
| DS-12 — artifact paths reject traversal, rooted paths and file/directory symlinks, and an unknown extension is never served | `DesignArtifactStoreTests.DS12_PathTraversalRootedPathsAndSymlinksAreRejected` | ✅ |
| DS-22 — a deleted stored `index.html` makes the studio read model non-previewable (no iframe, missing-preview card), a member gets `403` from rebuild, a manager rebuild re-renders the retained source through the render engine and artifact store, persists `RenderPath`/`CssPath`/`ContentHash`, and the preview endpoint serves valid HTML with the strict CSP; a pruned worktree is recovered from the retained design commit; a renderer that returns reconstructed/placeholder markup fails the rebuild with `variant_rebuild_failed` and stores no preview; a legacy stored placeholder is hidden from the studio read model and refused by the preview endpoint (`preview_placeholder`) until rebuilt | `DesignPreviewRecoveryTests.DS22_DeletedIndexHtmlIsHiddenFromStudioAndManagerRebuildRestoresPreview` / `DesignPreviewRecoveryTests.DS22_RebuildChecksOutTheRetainedDesignCommitWhenTheWorktreeWasPruned` / `DesignPreviewRecoveryTests.DS22_RebuildReturnsATypedErrorWhenTheRetainedSourceIsGone` / `DesignPreviewRecoveryTests.DS22_RebuildRejectsPlaceholderMarkupInsteadOfTreatingItAsAValidPreview` / `DesignPreviewRecoveryTests.DS22_LegacyPlaceholderArtifactIsHiddenAndNeverServedAsAValidPreview` / `DesignStudioUiTests.DS22_MissingPreviewArtifactShowsFallbackBusyRebuildAndMemberNotice` | ✅ |
| Preview generation regression — a worker with explicit `DesignAllowUnsandboxedRenderer=true` and no pre-built sandbox renderer DLL builds and renders real Razor component markup and CSS through process isolation instead of failing with the bubblewrap/pre-built-DLL requirements, with `web/src/app.css` present and Tailwind rebuilt; automatic process selection never silently bypasses the explicit opt-in (a false opt-in fails with an actionable unsandboxed error and no variants); explicit sandbox isolation stays intact; a misconfigured renderer returns an actionable infrastructure failure with no variants, and the artifact store rejects reconstructed/placeholder output | `WorkerDesignExecutorTests.CreateDefaultOptions_SelectsARunnableRendererAndHonorsExplicitIsolation` / `WorkerDesignExecutorTests.DefaultWorkerOptions_RenderRealComponentMarkupAndStyles` / `WorkerDesignExecutorTests.WorkerDefaultOptions_RefuseAutomaticProcessIsolationWithoutExplicitOptIn` / `DesignRendererTests.DS10_MisconfiguredRendererFailsWithActionableInfrastructureErrorAndNoVariants` / `DesignArtifactStoreTests.DS12_ReconstructedPlaceholderOutputIsRejectedInsteadOfStored` | ✅ |
| A design task prompt names the one writable Design Lab folder, the mandatory `manifest.json` path/study/kind/one-entry-per-variant contract, the finish checklist and `test -f` self-check, and the renderer; it forbids running the verify command | `TaskPromptRendererTests.Render_DesignTaskNamesTheDesignLabAndReplacesTheVerifyInstruction` / `DesignRunExecutorTests.DS05_DesignRunUsesTheAdapterNotVerifyAndNeverMergesOrReviews` | ✅ |
| A normal implementation prompt is unchanged (the design block is rendered only when `TaskPromptInput.DesignLab` is set) | `TaskPromptRendererTests` (byte-identical normal prompt cases) | ✅ |

## 13. Design Studio UI, comments and decisions (D3)

D3 adds the project-level Design list, the Design Studio page, sandboxed variant previews, the
viewport and full-screen controls, variant and study comments, the required revision note, the
round limit and the admin-only decision bar. The UI is rendered through `ComponentTestRenderer`
against the real page components; the comment path is also rendered against PostgreSQL through the
real `DesignService`, so a reload reads persisted rows instead of component state.

| Feature | Test | Status |
|---|---|---|
| DS-13 — the studio renders one variant at a time through ARIA tabs with 1-based ordinals, names, status chips and only one panel/iframe; clicking and keyboard Arrow/Home/End switching keeps the active panel and selection separate; open-in-new-window points at the same sandboxed static preview | `DesignStudioUiTests.DS13_StudioRendersOneVariantThroughTabsWithPreviewFirstToolbarAndSandboxedFrame` | ✅ |
| DS-13 — selecting a variant keeps its marker and Decision summary while other tabs are viewed; approve acts on the selected variant; an approved study opens on the persisted selected variant with the badge and no select button | `DesignStudioUiTests.DS13_SelectionStaysOnItsVariantWhileTabsSwitchAndApprovedStudyDefaultsToSelectedVariant` / `DesignStudioUiTests.DS13_ApprovedStudyOpensOnPersistedSelectedVariantWithBadgeAndNoSelect` | ✅ |
| DS-13 — phone 390 px, tablet 820 px and desktop 1280 px presets and the keyboard resizer (Arrow/Shift+Arrow/PageUp/PageDown/Home/End, clamped 320–1920) update the frame inline width, readout, ARIA slider values and preset pressed state; custom widths have no pressed preset | `DesignStudioUiTests.DS13_ViewportPresetsAndResizerKeyboardChangeFrameWidthReadoutAndPresetState` | ✅ |
| DS-13 — fullscreen falls back to an in-page dialog with the same sandboxed iframe, title, close control and preserved width; Escape/close exit; native mode uses the stage dialog and the `OnNativeFullscreenChangedAsync` invokable returns to the studio | `DesignStudioUiTests.DS13_FullscreenFallsBackToOverlayPreservesWidthAndClosesWithEscapeOrButton` / `DesignStudioUiTests.DS13_FullscreenNativeModeUsesStageDialogAndNativeExitInvokableReturnsToStudio` | ✅ |
| DS-13 — the inspector drawer is closed by default and opens with Brief/Comments/Decision/Live-preview tabs, roving tab state, hidden inactive panels, Escape close and an overlay layout; members have no Decision tab or controls | `DesignStudioUiTests.DS13_InspectorDrawerHasBriefCommentsDecisionAndLivePreviewTabsWithRovingState` / `DesignStudioUiTests.DS13_MemberHasNoDecisionPanelAndNoSelectOrDecisionControls` | ✅ |
| DS-13 — responsive preview-first markup uses the viewport-height flex root, no max-width container, horizontally scrollable tab strip, stage scroll and an overlay bottom-sheet/right-drawer inspector | `DesignStudioUiTests.DS13_StudioUsesResponsivePreviewFirstClassesAndOverlayDrawerMarkup` | ✅ |
| DS-23 — responsive height chain: from `md` up the root is a fixed viewport column (`md:h-dvh md:overflow-hidden`), the stage keeps `md:h-auto md:min-h-[320px] md:flex-1 lg:min-h-0`, and below `md` it keeps `h-[clamp(420px,68dvh,640px)] flex-none`; the frame shell carries inline `height:100%;min-height:100%` and available previews keep their exact preset width without the fallback `max-width:100%` clamp, and `design-preview-width`, the three viewport preset buttons, `design-preview-fullscreen` and `design-inspector-toggle` carry the ids the JS module and focus return look up | `DesignStudioUiTests.DS23_TabletAndPhoneLayoutKeepDefiniteStageAndFrameHeight` | ✅ |
| DS-13 — the JS module clamps widths, classifies presets, updates the DOM (`data-preview-width`, readout, slider ARIA, preset pressed state) live during pointer drag, preserves the Blazor readout text node, disables iframe hit-testing while dragging, cancels on Escape, commits once, prevents default only for handled resizer/tablist keys and bridges native fullscreen/overlay fallback | `web/test/design-studio.test.mjs` (`clampWidth clamps to bounds and presetForWidth/widthForPreset map exact presets` / `resizer drag updates width/readout live, clamps and commits once on pointerup` / `Escape cancels an active drag, restores the start width and does not commit` / `keyboard default prevention covers only handled resizer and tablist keys` / `live drag preserves the Blazor text node and disables iframe hit-testing until pointerup` / `enterFullscreen resolves native, listens for fullscreenchange exit once, and falls back to overlay`) | ✅ |
| DS-13 — the project Design list shows status, round, variant count, owner, update time and the next action, and links each row into the studio; the list and studio projections translate against PostgreSQL | `DesignStudioUiTests.DS13_DesignListShowsStatusRoundVariantCountOwnerAndNextAction` / `DesignStudioPagePersistenceTests.DS13_ListAndStudioProjectionsTranslateAgainstPostgres` | ✅ |
| DS-14 — study and variant comments are stored with author, round and scope; the comments inspector panel preserves per-variant drafts, switches scope with one visible body, validates blank input and reappears after a reload | `DesignStudioUiTests.DS14_CommentsPersistPerVariantAndStudyScopeWithDraftsAndValidation` / `DesignStudioPagePersistenceTests.DS14_CommentPersistsAcrossAReloadWithAuthorAndRound` / `DesignStudioPagePersistenceTests.DS14_VariantCommentPersistsWithItsVariantId` | ✅ |
| DS-14 — an empty revision note never reaches the service and shows the required-note error; a note starts the next round; at round 3 the revision action is disabled and the studio explains the limit; reject confirm/cancel works | `DesignStudioUiTests.DS14_RevisionRequiresANoteAndTheNoteStartsTheNextRound` / `DesignStudioUiTests.DS14_RoundLimitDisablesRevisionAndExplainsWhy` / `DesignStudioUiTests.DS14_RejectConfirmAndCancel` | ✅ |
| DS-15 — a non-admin sees the studio and both comment composers but no decision tab/section, approve, reject, revision or variant-selection control | `DesignStudioUiTests.DS15_MemberSeesTheStudioAndCommentsButNoDecisionControls` | ✅ |
| DS-16 — a board design task links to its studio and an implementation task links back to the approved study, with the Design review / From design badges | `DesignStudioUiTests.DS16_BoardRowsLinkDesignTasksToTheStudioAndImplementationTasksBack` | ✅ |
| DS-17 — the brief panel is editable in Draft and read-only after approval inside the inspector | `DesignStudioUiTests.DS17_BriefIsEditableInDraftAndReadOnlyAfterApprovalInTheInspector` / `DesignBriefPanelTests` | ✅ |
| DS-22 — a missing artifact shows the `missing_artifact` fallback with title/body, no iframe/fullscreen/open-window, a manager-only rebuild action with busy state and success/failure messages, and a member notice; a `not_rendered` variant shows the unavailable fallback without rebuild; both fallback shells clamp to `max-width:100%` of the stage content box so the title/body/action are never broader than a narrow stage | `DesignStudioUiTests.DS22_MissingPreviewArtifactShowsFallbackBusyRebuildAndMemberNotice` / `DesignStudioUiTests.DS22_NotRenderedVariantShowsUnavailableFallbackWithoutIframeOrRebuild` | ✅ |
| The studio labels are in the EN/CS catalog, and the Czech catalog overrides every new layout key | `DesignStudioUiTests.DS13_LocalizationCatalogHasEnglishAndCzechStudioLayoutKeys` / `LocalizationCatalogTests` / `LocalizationRenderingTests` | ✅ |

### Preview-first Design Studio and preview-recovery browser verification (2026-12-15)

Independent browser verification of the preview-recovery path and the tabbed preview-first Design
Studio at desktop, tablet and phone widths. The base branch carried the recovery backend and the
layout contract ([`DESIGN_STUDIO_LAYOUT.md`](DESIGN_STUDIO_LAYOUT.md)); this pass checked the
preview-first page, JS module, CSS, EN/CS copy and tests in a real browser, fixed the tablet/phone
height collapse and the missing-artifact fallback clipping on narrow stages, and re-captured the
evidence on the merged head.

Setup used a real ASP.NET Core host, headless Chromium through `playwright-core` 1.56.1 and a fresh
PostgreSQL 17 database in the local `agentatrium-db` container:

- connection string database `atrium_browser_verify` on `localhost:5433`;
- `DesignStudio:ArtifactRoot` = `.agentatrium/browser-artifacts`;
- bootstrap administrator `admin@browser.test` in a development host on `http://127.0.0.1:5099`;
- three seeded `Review` studies with three variants each (`Compact rail`, `Editorial grid`,
  `Soft cards`) and a retained git design source commit (`3bb2e197bbb367806d11ab6229c9bbd3afb7b3a3`):
  - desktop `55555551-5555-4555-8555-555555555551` (1440×900),
  - tablet `55555552-5555-4555-8555-555555555552` (900×1000),
  - phone `55555553-5555-4555-8555-555555555553` (390×844).

Commands run (working directory = this worktree):

```bash
# Web CSS/JS assets are rebuilt from the Razor class changes
npm run build --prefix web

# Build the web host for the changed files
dotnet build src/AgentAtrium.Web/AgentAtrium.Web.csproj --nologo -v:m

# Start the local host on the browser-verify database and artifact root
ASPNETCORE_ENVIRONMENT=Development \
ConnectionStrings__Atrium='Host=localhost;Port=5433;Database=atrium_browser_verify;Username=agentatrium;Password=agentatrium;Timeout=3' \
DesignStudio__ArtifactRoot="$PWD/.agentatrium/browser-artifacts" \
ProjectSync__Enabled=false \
dotnet run --project src/AgentAtrium.Web --no-build --urls http://127.0.0.1:5099

# Targeted design/localization suites
dotnet test tests/AgentAtrium.Tests/AgentAtrium.Tests.csproj --no-build --nologo -v:m \
  --filter "FullyQualifiedName~DesignStudioUiTests|FullyQualifiedName~DesignPreviewRecoveryTests|FullyQualifiedName~DesignPreviewApiTests|FullyQualifiedName~DesignStudioPagePersistenceTests|FullyQualifiedName~LocalizationCatalogTests|FullyQualifiedName~LocalizationRenderingTests"

# Shipped design-studio JS module tests
node --test web/test/design-studio.test.mjs

# Seed three studies (PostgreSQL + retained source worktrees + artifacts) and run the browser pass
node .agentatrium/seed.mjs
LD_LIBRARY_PATH="$PWD/.agentatrium/sysroot/root/usr/lib/x86_64-linux-gnu" \
PLAYWRIGHT_BROWSERS_PATH="$PWD/.agentatrium/ms-playwright" \
node .agentatrium/browser-tools/verify.mjs
```

The browser harness opens `/designs/{studyId}` for each seeded study, asserts the active tab/panel/
iframe state, drives the real preset buttons and pointer resizer, enters and exits fullscreen with
Escape and the close button, clicks the open-in-new-window link into a new tab, exercises the
inspector comments and admin decision controls, deletes `Editorial grid`'s stored `index.html` to
trigger the fallback and rebuilds it through the manager action, then reloads to confirm persisted
state. For the missing-artifact fallback it checks all three presets (`390`, `820`, `1280`) at every
viewport and measures the fallback shell, title, body and Rebuild button against the stage content
box (horizontal and vertical containment, horizontal centering, and no horizontal stage overflow).

Browser result: **1101 checks passed, 0 failed**, no browser console or page errors. Per-viewport
checks: desktop 376, tablet 376, phone 349.

```json
{"totalChecks":1101,"failedChecks":0,"perViewport":{"desktop":376,"tablet":376,"phone":349},"consoleIssues":[]}
```

Full machine-readable output (including every geometry sample and screenshot caption) is committed
at `docs/evidence/design-studio-verification.json`.

Measured stage and preview geometry (CSS px, from `getBoundingClientRect` in the real browser):

| Viewport | Stage | Stage content | Frame shell | Preview iframe |
|---|---|---|---|---|
| Desktop 1440×900 (initial 1280 px) | 570.5 high | 554.5 high | 1280×554.5 | 1278×552.5 |
| Tablet 900×1000 (initial 1280 px) | 684.5 high | 668.5 high | 1280×668.5 | 1278×666.5 |
| Phone 390×844 (initial 390 px) | 573.9 high | 557.9 high | 390×557.9 | 388×555.9 |

The browser assertions measure the actual `design-variant-preview` shell and `design-preview-frame`
iframe against the stage content box, not just the stage container: shell height must equal the
stage content height (within 2 px), iframe height must fill the shell's inner box (within 2 px) and
be at least half the viewport height, and iframe width must equal the preset width minus the 2 px
shell border. The same checks run for `390`/`820`/`1280` presets, the custom 490 px drag, the 320 px
clamp and the missing-artifact fallback at every viewport.

| Area | Verified in the real browser at each viewport |
|---|---|
| Tabs and single preview | 3 tabs (`design-variant-tab-0/1/2`), 1 `design-variant-panel`, 1 iframe; click switches panel/variant src and rendered preview content; `ArrowRight`/`ArrowLeft`/`Home`/`End` switch tabs and move focus to the active tab; rationale follows the active variant. |
| Maximal stage and responsive layout | No document horizontal overflow; stage fills workspace width and ≥ 50% viewport height; frame shell and iframe fill the stage content height at 1440×900, 900×1000 and 390×844 (the tablet/phone 150 px iframe collapse is gone). |
| Presets, readout, resizer | Phone 390 / Tablet 820 / Desktop 1280 update `design-preview-width` readout (`N px`), frame shell inline width, iframe width, `data-preview-width`, `data-viewport`, resizer `data-preview-width`/`data-preset`/`aria-valuenow`/`aria-valuetext` and preset `aria-pressed`. Free-range drag updates width and readout live during pointer movement (`490 px`), clears preset pressed state at custom widths, disables iframe hit-testing while captured and restores it on commit, snaps to Phone 390 and Tablet 820 when crossing those exact widths, and clamps at 320 px. |
| Fullscreen | Toggle enters native or overlay fullscreen, hides tabs/toolbar/resizer, shows the 44 px bar with variant title, preserved 820 px width and focused close button, keeps one sandboxed iframe; Escape and the close button both exit, restore the studio and preserve width; focus returns to `design-preview-fullscreen`. |
| Open in new window | Link has the exact static preview href, `target="_blank"` and `rel="noopener noreferrer"`; clicking opens a new tab rendering the same preview document; the endpoint returns 200 HTML with `default-src 'none'`, `style-src 'unsafe-inline'` and no `allow-scripts`. |
| Comments and decision controls | Inspector overlays without changing stage geometry (380 px right drawer on desktop, bottom sheet on tablet/phone); blank variant comment shows validation error and adds no row; variant and study comment scopes save, render and persist across reload; selection stays on its variant across tab switches; blank revision note shows required error without advancing the round; reject cancel keeps `Review`; approve persists `Approved`, selected-variant badge and notice across reload and hides select controls. |
| Missing artifact and rebuild | Deleting Editorial grid's stored `index.html` and reloading shows `design-variant-preview-missing[data-missing-reason="missing_artifact"]`, friendly title/body, no iframe/fullscreen/open-window/select, retained resizer and manager `design-variant-rebuild`; the fallback fills the stage content height and its shell, title, body and Rebuild button stay contained and horizontally centered inside the stage content box with no horizontal stage overflow at the Phone 390, Tablet 820 and Desktop 1280 presets at desktop, tablet and phone viewports. Clicking rebuild restores `index.html`, renders the iframe with Editorial grid again, shows the rebuilt message and passes the stage/frame geometry checks. |

Evidence screenshots are committed under `docs/evidence/`:

- `design-studio-{desktop,tablet,phone}.png`
- `design-studio-{desktop,tablet,phone}-{comments,fullscreen,missing,rebuilt}.png`
- `design-studio-approved-{desktop,tablet,phone}.png`
- `design-studio-popout.png`
- machine-readable run result `docs/evidence/design-studio-verification.json`

The visible-review evidence copies and captions are also written to the ignored
`.agentatrium/evidence/` folder with `manifest.json` (19 images).

Defects found during this browser pass and fixed with regression coverage:

1. **Responsive height collapse** — at tablet widths (`md`, 768–1023 px) the non-fullscreen stage
   switched to `md:h-auto md:flex-1` while the root only had `min-h-dvh`/`lg:h-dvh`, so the frame
   shell's `height:100%` did not resolve and the iframe collapsed to ~150 px inside a ~650 px stage;
   at phone width the stage also needed `flex-none` alongside the clamp height so it could not be
   flex-shrunk. Fixed in `DesignStudioPage.razor` (root `md:h-dvh md:overflow-hidden`, stage
   `flex-none ... md:h-auto md:min-h-[320px] md:flex-1 lg:min-h-0`, frame shell inline
   `height:100%;min-height:100%`) and regenerated `wwwroot/app.css` with
   `npm run build --prefix web`; `DesignStudioUiTests.DS23_TabletAndPhoneLayoutKeepDefiniteStageAndFrameHeight`
   pins the class chain. Re-measured tablet 900×1000 shell 668.5 px / iframe 666.5 px and phone
   390×844 shell 557.9 px / iframe 555.9 px.
2. **Resizer/readout/preset/focus ids** — the JS resizer looks up `design-preview-width`, the three
   viewport buttons, `design-preview-fullscreen` and `design-inspector-toggle` by id, but the
   markup had only `data-testid` attributes. The live readout stayed at the old width during a drag
   until Blazor committed, preset pressed state did not update live, and focus return targets were
   missing. Fixed by adding those ids; the browser pass now observes `490 px` live during drag and
   focus returning to the toggles.
3. **Live drag DOM and iframe hit-testing** — the live drag assigned `readout.textContent`, which
   replaces the text node Blazor references, and left iframe hit-testing enabled while the pointer
   crossed the sandboxed preview. Fixed in `design-studio.js` (`setLiveText` mutates the existing
   text node; the iframe gets `pointer-events: none` during capture and is restored on commit,
   cancel and detach) with new `web/test/design-studio.test.mjs` coverage.
4. **Evidence assertions** — the browser harness measures the `design-variant-preview` shell and
   `design-preview-frame` iframe geometry against the stage content box instead of reporting only
   the stage container height.
5. **Missing-artifact fallback clipped on narrow stages** — the fallback shell kept the selected
   preset's fixed inline `width`, so at a 390 px phone viewport with the Tablet 820 px preset
   selected the centered title, body and Rebuild button were laid out inside an 820 px shell and
   pushed off-screen (measured after the fix: shell 358 px and stage content 358 px at x=16..374;
   title x=106.9..283.1, body x=41..349 and Rebuild x=126.3..263.7 all centered at x=195; stage
   `scrollWidth === clientWidth === 374`). The fix adds `max-width:100%` to the frame shell inline
   style only when the active variant is unavailable (missing or not rendered), leaving available
   previews on their requested preset width with horizontal stage scrolling. Reproduces with the
   phone study (`55555553-5555-4555-8555-555555555553`), Editorial grid, Tablet preset, deleting
   the stored `index.html` and reloading; covered by
   `DesignStudioUiTests.DS22_MissingPreviewArtifactShowsFallbackBusyRebuildAndMemberNotice`,
   `DS22_NotRenderedVariantShowsUnavailableFallbackWithoutIframeOrRebuild` (fallback shell carries
   `max-width:100%`) and `DS23_TabletAndPhoneLayoutKeepDefiniteStageAndFrameHeight` (available
   preview shell keeps `width:1280px;height:100%;min-height:100%` without the clamp). The browser
   harness now asserts containment and centering of the fallback title, body and Rebuild button
   within the stage content box at all three presets and all three viewports, and
   `design-studio-phone-missing.png` was recaptured with the fully visible fallback.

Targeted test output:

```
dotnet build src/AgentAtrium.Web/AgentAtrium.Web.csproj --nologo -v:m
Build succeeded. 19 Warning(s) 0 Error(s)

dotnet test tests/AgentAtrium.Tests/AgentAtrium.Tests.csproj --no-build --nologo -v:m --filter "FullyQualifiedName~DesignStudioUiTests|FullyQualifiedName~DesignPreviewRecoveryTests|FullyQualifiedName~DesignPreviewApiTests|FullyQualifiedName~DesignStudioPagePersistenceTests|FullyQualifiedName~LocalizationCatalogTests|FullyQualifiedName~LocalizationRenderingTests"
Passed!  - Failed:     0, Passed:    84, Skipped:     0, Total:    84, Duration: 12 s - AgentAtrium.Tests.dll (net10.0)

node --test web/test/design-studio.test.mjs
# tests 6
# pass 6
# fail 0
```

### Full-suite verification evidence (2026-12-15)

The supervisor's official verify command ran on the merged task head:

```text
dotnet build AgentAtrium.slnx
BUILD_EXIT:0

dotnet test AgentAtrium.slnx --no-build
Passed: 3336, Failed: 0, Skipped: 0, Total: 3336
TEST_EXIT:0
```

The fallback-containment follow-up changes existing assertions inside the design suites, so the
full test count is unchanged at 3336. Per the builder contract this session ran the targeted design
and localization suites (84 passed, 0 failed) and `web/test/design-studio.test.mjs` (6 passed, 0
failed) above; the supervisor owns and runs the official full build and test command on the final
head.


### Real variant preview generation, rebuild and failure-state browser verification (2026-12-15)

Independent end-to-end verification of the user-visible Design Studio preview path after the
preview-generation fix, re-run on the merged integration tree `dd1072c` (a merge of `dev`
`d20ef46` after PR #141 / `7268e55`, which also contains the preview-generation fixes `3790fe4`,
`a5ea1d2`, `1ac7854` and `96fff1f`) against a real ASP.NET Core host, PostgreSQL 17, the real
design renderer (Razor build + `HtmlRenderer` + Tailwind CSS rebuild from source via the
process-isolated renderer) and headless Chromium.

Environment and setup:

- fresh PostgreSQL 17 database `atrium_preview_verify_6` in the local `agentatrium-db` container
  on `localhost:5433`;
- ASP.NET Core host in Development on `http://127.0.0.1:5199` with
  `DesignStudio:ArtifactRoot=.agentatrium/browser-artifacts` and process-isolated local renderer
  (`DesignStudio:Isolation=process`, `DesignStudio:AllowUnsandboxedRenderer=true`,
  `DesignStudio:RendererProjectPath=src/AgentAtrium.DesignRenderer/AgentAtrium.DesignRenderer.csproj`,
  `DesignStudio:TailwindCliPath=web/node_modules/.bin/tailwindcss`); no live-preview container is
  required for static preview verification;
- headless Chromium Headless Shell 141.0.7390.37 through `playwright-core` 1.56.1 at viewport
  1440×900;
- seeded bootstrap administrator `admin@preview-verify.test` (local test password held only in the
  ignored seeder/harness; never committed).

The seeder created three git-backed Razor fixture repositories under `.agentatrium/fixtures/`
(`render`, `rebuild`, `failure`), each containing a real `AgentAtrium.Web` Razor project, real
`DesignLab` components, a Tailwind input at `web/src/app.css`, design CSS and a manifest. Each
fixture also carries a stale committed `src/AgentAtrium.Web/wwwroot/app.css` marker
(`STALE-COMMITTED-STYLESHEET`) that must never appear in a rendered preview. The seeder invoked the
real `DesignRenderEngine` (not hand-written HTML) and `DesignArtifactStore` for the render and
rebuild studies, persisted the real `RenderPath`, `CssPath` and SHA-256 `ContentHash`, and seeded
one project `Preview verification 33d2325b`
(`5b65aa4b-2219-4760-89f1-677d92b1d30d`):

| Study | Study id | Fixture commit | Variants (slot / manifest id / name) | Seeded state |
|---|---|---|---|---|
| Real rendered previews | `7ac63eb7-0e12-4e90-a6cf-5de1f6ebee02` | `c58e30dc070beb89507aa6787beb92125d8c9560` | 0 / `a` / Compact rail (`17a3239b-4c67-4c1c-84b7-c4e2869ea7cc`); 1 / `b` / Editorial grid (`8fb8b805-3050-491d-8913-ea8b1b5b0f15`); 2 / `c` / Soft cards (`85460f33-f10c-49ab-b678-b94d622bedc0`) | All three rendered through the real engine; hashes `a7df…44c6`, `9549…409f`, `de24…4237` |
| Rebuild recovery study | `1f54c257-c3cb-401b-8127-f400be8a7637` | `5b41baa89e8e4fcd0c3057fbe0ba30305600db91` | 0 / `a` / Compact rail (`2a57fbe5-d6bc-4f2a-893f-afbbf0a25bbf`); 1 / `b` / Editorial grid (`486aff27-b9c0-4e15-8839-7e118a963b30`) | Both rendered through the real engine; hashes `0e1e…955b`, `a964…1308` |
| Render failure study | `a2343b48-b314-408a-91cb-9181acf17b95` | `8ddf1683f605df76b943ca0369237f95e3f87bd1` | 0 / `a` / Broken variant (`4084660c-dec4-4f79-858f-79e4f89c4e45`); 1 / `b` / Unavailable variant (`920728d9-7abe-4719-b003-888b42166a5a`) | Slot 0 is `Rendered` with no stored artifact and a retained Razor component that throws `InvalidOperationException: Intentional preview generation failure in verification fixture` during render; slot 1 is `Pending` and never rendered |

Commands run (working directory = this worktree; the harness and fixture scripts live in the
git-ignored `.agentatrium/` folder; `web/node_modules` already existed from the earlier
`npm_config_cache="$PWD/.agentatrium/npm-cache" npm ci --prefix web --no-audit --no-fund` setup):

```bash
dotnet build src/AgentAtrium.Web/AgentAtrium.Web.csproj --nologo -v:m
dotnet build src/AgentAtrium.DesignRenderer/AgentAtrium.DesignRenderer.csproj --nologo -v:m
dotnet build .agentatrium/seed/Seed.csproj --nologo -v:m
dotnet build AgentAtrium.slnx --nologo -v:m

# Fresh verification database and artifact root.
docker exec agentatrium-db psql -U agentatrium -d postgres -c "CREATE DATABASE atrium_preview_verify_6"
rm -rf .agentatrium/browser-artifacts && mkdir -p .agentatrium/browser-artifacts

# Seed the fixtures and render the real artifacts through DesignRenderEngine.
dotnet run --project .agentatrium/seed/Seed.csproj --no-build -- \
  "$PWD/.agentatrium/verification-state.json" \
  "Host=localhost;Port=5433;Database=atrium_preview_verify_6;Username=agentatrium;Password=agentatrium;Timeout=5" \
  "$PWD/.agentatrium/browser-artifacts" \
  "$PWD/src/AgentAtrium.DesignRenderer/AgentAtrium.DesignRenderer.csproj" \
  "$PWD/web/node_modules/.bin/tailwindcss" \
  "$PWD/.agentatrium/fixtures" --redo

# Start the real web host against that database and artifact root.
ASPNETCORE_ENVIRONMENT=Development \
ConnectionStrings__Atrium='Host=localhost;Port=5433;Database=atrium_preview_verify_6;Username=agentatrium;Password=agentatrium;Timeout=5' \
DesignStudio__ArtifactRoot="$PWD/.agentatrium/browser-artifacts" \
DesignStudio__Isolation=process \
DesignStudio__AllowUnsandboxedRenderer=true \
DesignStudio__RendererProjectPath="$PWD/src/AgentAtrium.DesignRenderer/AgentAtrium.DesignRenderer.csproj" \
DesignStudio__TailwindCliPath="$PWD/web/node_modules/.bin/tailwindcss" \
ProjectSync__Enabled=false \
dotnet run --project src/AgentAtrium.Web --no-build --urls http://127.0.0.1:5199

# Run the browser verification against the live host.
LD_LIBRARY_PATH="$PWD/.agentatrium/sysroot/root/usr/lib/x86_64-linux-gnu" \
PLAYWRIGHT_BROWSERS_PATH="$PWD/.agentatrium/ms-playwright" \
PREVIEW_VERIFY_BASE_URL="http://127.0.0.1:5199" \
node .agentatrium/browser-tools/verify.mjs "$PWD/.agentatrium/verification-state.json"

# Focused automated regression coverage for the preview guard, recovery and fallback paths.
dotnet test tests/AgentAtrium.Tests/AgentAtrium.Tests.csproj --no-build \
  --filter "FullyQualifiedName~DesignArtifactStoreTests|FullyQualifiedName~DesignPreviewRecoveryTests|FullyQualifiedName~DesignStudioUiTests.DS22" \
  --nologo -v:m

# Fair-share snapshot/plan regression suite covering the merged PR #141 fix.
dotnet test tests/AgentAtrium.Tests/AgentAtrium.Tests.csproj --no-build \
  --filter "FullyQualifiedName~SupervisorFairSharePoolTests" --nologo -v:m
```

Result of the final re-run (2026-12-15T19:45:34Z–19:46:04Z against the fresh seeded database on
tree `dd1072c`):
**180 checks passed, 0 failed**, 3 rendered variants inspected in the browser plus the rebuilt
variant and the placeholder-rejection rebuild, 9 evidence screenshots, no console or page errors on
authenticated Design Studio pages. `dotnet build AgentAtrium.slnx` succeeded with 0 errors. The
focused preview test command passed **10 tests, 0 failed**, and `SupervisorFairSharePoolTests`
passed **21 tests, 0 failed**. The Design list snapshot is taken only after the interactive Blazor
circuit has connected and the settled list has shown 3 visible `design-list-item` rows with zero
`design-list-loading` placeholders, asserted by `list.loaded.notLoading`. The anonymous `/login`
page's pre-auth Blazor circuit negotiation (`401 /_blazor/initializers` and its JSON parse error)
is recorded separately in the evidence JSON and does not occur on the Design Studio pages. The
supervisor owns and runs the official full verify command on the final head.

Assertions exercised through the real browser:

| Area | Verified result |
|---|---|
| Design list and opening | `/designs?project=…` listed the three seeded studies with `Review` status and variant counts 3 / 2 / 2 after the loading placeholder disappeared (`list.loaded.notLoading` = 0; screenshot shows all three rows, not "Loading the design studio…"); clicking Real rendered previews opened `/designs/7ac63eb7-…` with three ARIA tabs and one active variant panel. |
| Every rendered variant tab (a/b/c) | Clicked each tab and asserted the single iframe's `src` targets that variant's preview URL, carries an opaque-origin `sandbox` attribute (no `allow-same-origin`), and shows no fallback card. The iframe `body` contains the real component markup (`section.variant-a/.variant-b/.variant-c` with `data-component-marker="compact-rail-real"` / `"editorial-grid-real"` / `"soft-cards-real"`), the expected heading and fixture copy, no script tags and no placeholder/fallback text. |
| Inlined, rebuilt styles | Each preview document serves one non-empty `<style>` element (7425 CSS bytes, 14 top-level rules) built from the fixture source: Tailwind utilities (`.bg-slate-900`, `.bg-indigo-950`, `.bg-rose-950`) and design CSS (`.variant-a/.variant-b/.variant-c`) are present, while the stale committed `STALE-COMMITTED-STYLESHEET` marker is absent. Preview documents returned `200` at 8057 / 8062 / 8027 bytes. Computed browser styles prove both stylesheets apply: border colors `rgb(16, 185, 129)` / `rgb(99, 102, 241)` / `rgb(244, 114, 182)`, Tailwind `oklch(0.208 0.042 265.755)` / `oklch(0.257 0.09 281.288)` / `oklch(0.271 0.105 12.094)` backgrounds, heading sizes `36px` / `30px` / `24px`, weight `700`, padding `24px` and a non-empty body font family. |
| Preview HTTP contract | Every variant preview returned `200 text/html; charset=utf-8` with the documented strict CSP (`default-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'self'`), `X-Content-Type-Options: nosniff`, `Cache-Control: private, no-store`, `X-Frame-Options: SAMEORIGIN` and `Referrer-Policy: no-referrer`; the stored HTML response inlined the stylesheet, carried the variant marker and contained no scripts, stale stylesheet or placeholder text. |
| Deleted artifact + rebuild | For rebuild study slot 1 (Editorial grid, `486aff27-…`) the stored `index.html` was deleted on disk. The preview endpoint returned `404` with typed error `variant_not_rendered`, and reloading the studio showed `design-variant-preview-missing[data-missing-reason="missing_artifact"]` with title "Preview file is missing", body "The rendered preview is not in the artifact store. The variant data is still available.", no iframe, no open-in-new-window, no fullscreen and one manager Rebuild button. Clicking Rebuild restored the artifact in 8.2 s, showed "Preview rebuilt.", recreated `index.html` (667 bytes), returned the real Editorial grid iframe with 1 style element (6611 CSS bytes, 13 top-level rules), correct computed styles, no fallback card and a `200` preview; the persisted database row kept the expected `RenderPath`, `CssPath` and `ContentHash` (`a964…1308`). |
| Legacy placeholder rejection + rebuild | Overwrote the stored `index.html` for rebuild study slot 1 with a reconstructed placeholder document (`Reconstructed placeholder: renderer unavailable.`). The preview endpoint refused it with `404` and typed error `preview_placeholder` ("The stored preview is a reconstructed placeholder, not rendered variant markup. Rebuild the preview from the retained design source.") instead of serving it. Reloading the studio showed `design-variant-preview-missing[data-missing-reason="missing_artifact"]` with zero iframes, no stored placeholder text shown and a manager Rebuild button; the page never embedded a placeholder as a generated preview. Clicking Rebuild restored the real Editorial grid preview in 7.4 s (real marker, real component markup, non-empty rebuilt styles, no placeholder text, `200` preview). |
| Render failure | Rebuilding render-failure study slot 0 (Broken variant) invoked the real renderer and failed in 4.6 s. The page showed the truthful header error `The design variant failed to render: Variant 'a' was rejected: InvalidOperationException: Intentional preview generation failure in verification fixture One or more variants failed: a: InvalidOperationException: Intentional preview generation failure in verification fixture`, kept the missing-artifact fallback with zero iframes, created no artifact file and returned the Rebuild button to idle. The preview endpoint answered `404 variant_not_rendered`. |
| Not-rendered unavailable state | Selecting render-failure study slot 1 (Unavailable variant, `Pending`) showed `design-variant-preview-missing[data-missing-reason="not_rendered"]` titled "This variant has not been rendered yet.", with zero iframes, zero Rebuild buttons, zero open-in-window links and no placeholder text; its preview endpoint also returned `404 variant_not_rendered`. |

Evidence committed under `docs/evidence/`:

- `design-preview-render-variant-a.png`, `design-preview-render-variant-b.png`,
  `design-preview-render-variant-c.png` — each rendered variant in the real iframe;
- `design-preview-list.png` — Design list settled after the interactive circuit load, showing the three seeded studies (rebuild recovery, render failure and real rendered previews) and their variant counts;
- `design-preview-rebuild-missing.png` and `design-preview-rebuild-restored.png` — deleted-artifact
  fallback and rebuilt real preview;
- `design-preview-placeholder-rejected.png` — the legacy reconstructed placeholder artifact
  rejected into the missing-artifact fallback, with no iframe;
- `design-preview-failure-error.png` and `design-preview-failure-not-rendered.png` — truthful
  render-failure error and never-rendered unavailable state;
- `design-preview-verification.json` — machine-readable seeded data, all 180 assertions, preview
  headers/documents, iframe measurements, rebuild/failure/placeholder observations and
  persisted-state query.

The ignored visible-review copies and captions are in `.agentatrium/evidence/manifest.json`
(9 images). No product code defect was found during this pass; no source file changes were
required. The merged tree preserves the existing `dev` test inventory rows (including DS-07
process Tailwind resolution, DS-10 `NUGET_PACKAGES`, DS-22 placeholder-rejection tests and the
Preview generation regression row) and section 19.



## 14. Design Studio approval and implementation handoff (D4)

D4 adds the approval transaction, the one implementation task an approved study may create, the
approved-variant reference copy in the implementation worktree, the reviewer's design contract and
Design Lab final-tree guard, and the bounded design-branch retention job. The suite is
`DesignDecisionServiceTests`, `DesignImplementationHandoffTests` and the existing D1-D3 design
tests.

| Feature | Test | Status |
|---|---|---|
| DS-04 — one approval writes exactly one decision, moves the design task to Done without a merge, creates exactly one implementation task and emits `design.approved` + `design.implementation_created`; a duplicate approval is a no-op and adds no second task or decision | `DesignDecisionServiceTests.DS04_ApprovalCreatesOneImplementationTaskAndADuplicateIsANoOp` | ✅ |
| Approval and rejection work through the production retrying execution strategy, not a bare transaction | `DesignDecisionServiceTests.DS04_ApprovalCreatesOneImplementationTaskAndADuplicateIsANoOp` / `DesignDecisionServiceTests.Reject_ClosesTheStudyWithoutAnImplementationTask` | ✅ |
| Two concurrent approvals serialize on the study and leave one implementation task and one decision | `DesignDecisionServiceTests.ConcurrentApprovals_CreateOneImplementationTaskAndOneDecision` | ✅ |
| A concurrent approve and reject serialize; exactly one succeeds and the study, task and decision agree | `DesignDecisionServiceTests.ConcurrentApproveAndReject_LeaveOneConsistentDecision` | ✅ |
| DS-04 (state parts) — a variant approval records one decision and one task transition; a repeat is a no-op; a round cannot hold a fourth variant and a repeated slot write is idempotent | `DesignStudioServiceTests.DS04_VariantApprovalIsIdempotentAndThreeVariantsAreEnforced` | ✅ |
| DS-06 — the implementation task is a sibling under the design task's parent, carries `SourceDesignStudyId`, the design branch and the approved design commit, and its worktree starts exactly at that commit | `DesignDecisionServiceTests.DS06_ImplementationStartsFromTheDesignCommitAsASiblingOfTheDesignTask` | ✅ |
| The approved worktree base is `TaskItem.BaseCommit` / `BaseBranch` instead of the project default; the worker request forwards both fields so a worker-owned run starts from the same commit | `DesignDecisionServiceTests.DS06_ImplementationStartsFromTheDesignCommitAsASiblingOfTheDesignTask` / `DesignImplementationHandoffTests.DS19_ApprovedDesignDrivesTheImplementationAndTheDesignBranchIsNeverMerged` | ✅ |
| DS-19 — design task → brief → fake Designer run → approval → fake Programmer run → reviewer → merge: the implementation worktree contains the approved reference copy, the builder and reviewer prompts carry the approved variant, and the merge source is the implementation branch (the design branch is retained and never merged) | `DesignImplementationHandoffTests.DS19_ApprovedDesignDrivesTheImplementationAndTheDesignBranchIsNeverMerged` | ✅ |
| DS-19 — a final tree that still contains `Components/DesignLab/` files is rejected deterministically before a reviewer session starts, with a blocker finding and a persisted rejected approval | `DesignImplementationHandoffTests.DS19_ReviewerRejectsAnImplementationThatKeepsDesignLabFiles` | ✅ |
| DS-20 — a normal implementation task without a design has no design contract in its prompt, no `.atrium/design/approved/` folder, no design study/decision rows, keeps `BaseBranch`/`BaseCommit` null and reaches Review through the unchanged path | `DesignImplementationHandoffTests.DS20_ANormalImplementationTaskHasNoDesignContractAndNoReferenceCopy` | ✅ |
| The approved-design reference copy contains the component source, `index.html`, `app.css`, `manifest.json` and `content-hash.txt`; the raw component read is path/symlink/size checked but is not constrained by the preview extension allowlist | `DesignImplementationHandoffTests.DS19_ApprovedDesignDrivesTheImplementationAndTheDesignBranchIsNeverMerged` / `DesignArtifactStoreTests` | ✅ |
| Branch retention releases the retained design branch only after the implementation task is Done or Cancelled, deletes it with an explicit force (the design branch never merges) and clears `BranchRetained` | `DesignDecisionServiceTests.BranchRetention_IsReleasedOnlyAfterTheImplementationIsTerminal` | ✅ |
| A rejection closes the study and its task, records the reject decision and creates no implementation task | `DesignDecisionServiceTests.Reject_ClosesTheStudyWithoutAnImplementationTask` | ✅ |
| A normal task still opens `Ready` as `Implementation` while the direct form and Aria Visual change opt-ins open a `DesignStudy` in `Backlog` | `DesignStudioServiceTests.DS01_ANormalTaskStillStartsReadyAndKeepsTheImplementationKind` / `SubmitTaskDialogTests.VisualChangeCheckbox_SubmitsTheOptInThroughTheSameTaskService` / `TaskIntakeServiceTests.CreateAsync_VisualChangeOpensABacklogDesignStudyWithoutAnOrchestrator` | ✅ |
| A design task can never be approved and merged through the review gate; its branch is retained for the implementation handoff | `ReviewGateTests.HumanApprove_ADesignTaskIsRefusedAndTheBranchIsNeverMerged` | ✅ |
| DS-18 — live preview starts only for a project manager, runs in the isolated host with a preview-only database, stores only the token hash and rebuilds the signed URL on read (no raw token or URL column), reuses the single active session, expires and stops cleanly, and the TTL reaper stops the instance | `DesignLivePreviewTests.DS18_LivePreviewRequiresManagerIsIsolatedExpiresAndStopsCleanly` | ✅ |
| DS-18 — a stop the host does not confirm returns `preview_stop_failed`, leaves the row `StopFailed`, refuses a new start while it is active, and the reaper retries until the instance is gone | `DesignLivePreviewTests.DS18_AStopFailureKeepsTheRowActiveUntilTheReaperConfirmsTheInstanceIsGone` | ✅ |
| DS-18 — a cancelled or crashed start leaves a `Starting` row whose deterministic container id was recorded before the launch, and the reaper stops it | `DesignLivePreviewTests.DS18_ACancelledStartIsReapedByTheContainerIdRecordedBeforeTheLaunch` | ✅ |
| DS-18 — an unconfigured or unisolated host refuses to start and leaves the static snapshot as the only preview | `DesignLivePreviewTests.DS18_AnUnconfiguredHostKeepsTheStaticSnapshotAndRefusesToStart` | ✅ |
| DS-18 — the preview API requires project membership, opens the valid signed URL, serves an asset through the scoped HttpOnly cookie, returns the opaque-origin sandbox CSP (`sandbox allow-scripts`, no `allow-same-origin`, `connect-src 'none'`, `form-action 'none'`), enforces the token/expiry (401/404/403/410) and stops idempotently | `DesignLivePreviewApiTests.DS18_LivePreviewApiRequiresMembershipAndEnforcesTokenExpiryAndStop` / `DesignLivePreviewApiTests.DS18_StartIsRefusedWhenTheHostIsNotConfigured` | ✅ |
| DS-18 — the Docker plan has an internal network, loopback-only publish, read-only root, dropped capabilities, non-root user and no production secret; a production connection template is refused; a stop failure is reported instead of swallowed, and an already removed container is a success | `DesignPreviewHostTests.DS18_PlanHasNoProductionSecretsNoOutboundNetworkAndALoopbackPort` / `DesignPreviewHostTests.DS18_PreviewDatabaseMustBeSeparateFromProduction` / `DesignPreviewHostTests.DS18_HostCreatesTheInternalNetworkStartsAndStopsTheInstance` / `DesignPreviewHostTests.DS18_AStopFailureIsReportedSoTheReaperCanRetry` | ✅ |
| DS-18 — the live preview panel/tab is visible only when enabled inside the inspector; the start action needs a selected variant, the signed URL/expiry/stop are rendered, and a member sees no start/stop controls | `DesignStudioUiTests.DS18_LivePreviewIsHiddenWhenDisabledAndShownOnlyInItsInspectorPanel` / `DesignStudioUiTests.DS18_MemberSeesTheLivePreviewButCannotStartOrStopIt` | ✅ |
| DS-18 — the knowledge notice renders only for an approved study that actually has a design-direction proposal, and its text follows Proposed vs Active | `DesignStudioUiTests.DS18_KnowledgeNoticeIsShownOnlyWhenTheProposalExistsAndReflectsItsStatus` | ✅ |
| DS-18 — an approval writes one proposed design-direction knowledge entry (approved variant, rejected reasons and revision feedback); an agent cannot activate it and a human approval activates it, while a duplicate approval writes no second entry | `DesignLivePreviewTests.DS18_ApprovalProposesKnowledgeThatOnlyAHumanCanActivate` | ✅ |
| DS-18 — design metrics report studied/approved counts, average cycle hours, average rounds, design run + review cost and active previews from persisted rows | `DesignLivePreviewTests.DS18_DesignMetricsReportCycleTimeRoundsAndCost` | ✅ |
| DS-18 — the preview migration applies on a fresh database without pending model changes, creates the session table (no `Url` column) and its one-active-session unique filter including `StopFailed`, and rolls back to the D4 schema | `DesignPreviewSchemaTests.FreshDatabase_AppliesPreviewMigrationWithoutPendingMigrations` / `DesignPreviewSchemaTests.PreviewMigration_RollsBackToTheD4SchemaAndReapplies` | ✅ |

### D5 focused run evidence (2026-12-10)

Recorded after the focused test run on the revision that fixed review findings (no `Url` column,
opaque-origin CSP, stop retry, server-owned launch token):

```bash
dotnet test tests/AgentAtrium.Tests/AgentAtrium.Tests.csproj \
  --filter "FullyQualifiedName~DesignLivePreviewTests|FullyQualifiedName~DesignLivePreviewApiTests|FullyQualifiedName~DesignPreviewHostTests|FullyQualifiedName~DesignPreviewSchemaTests|FullyQualifiedName~DesignStudioUiTests"
```

Result: `Passed: 25, Failed: 0, Skipped: 0` across the five affected test classes.
`dotnet build AgentAtrium.slnx` also exits 0. A wider regression run of the existing design,
localization and intake classes (`DesignImplementationHandoffTests`, `DesignStudioServiceTests`,
`DesignDecisionServiceTests`, `DesignPreviewApiTests`, `DesignStudioPagePersistenceTests`,
`LocalizationCatalogTests`, `LocalizationRenderingTests`, `TaskIntakeServiceTests`) passed 68/68.

### DS-21 focused run evidence (2026-12-10)

Recorded after adding the worker-owned `design.render` path:

```bash
dotnet test tests/AgentAtrium.Tests/AgentAtrium.Tests.csproj \
  --filter "FullyQualifiedName~DesignRunServiceTests|FullyQualifiedName~DesignRunExecutorTests|FullyQualifiedName~WorkerDesignExecutorTests|FullyQualifiedName~WorkerCommandServiceTests|FullyQualifiedName~WorkerCoreTests|FullyQualifiedName~WorkerRuntimeLivenessTests"
```

Result: `Passed: 98, Failed: 0, Skipped: 0`. `dotnet build AgentAtrium.slnx` also exits 0.
No migration was added; the worker path reuses the existing design tables and artifact store.

## 15. Project teams and team-scoped roles

Teams are a project-scoped grouping of agents, tasks and roles. The schema, service, role-scope,
claim, recovery and reviewer paths are covered by `TeamSchemaMigrationTests`,
`TeamSettingsServiceTests`, `TeamRoleQueueTests`, `ReviewerRoleResolverTests`,
`ProjectServiceTests`, `ProjectSettingsServiceTests`, `TaskRecoveryCoordinatorTests` and
`RemediationChatServiceTests`.

| Feature | Test | Status |
|---|---|---|
| The teams migration creates one default team per existing project, keeps every existing role shared and moves every existing agent into its project's default team | `TeamSchemaMigrationTests.Migration_OnAPreTeamsDatabase_CreatesOneDefaultTeamPerProjectAndMovesAgentsIntoIt` | ✅ |
| The teams migration replaces the global role-name index with scoped partial indexes and adds the team foreign keys | `TeamSchemaMigrationTests.Migration_ReplacesTheGlobalRoleNameIndexWithScopedIndexes` | ✅ |
| A project cannot have a second default team, even through direct SQL/EF writes | `TeamSchemaMigrationTests.DefaultTeamIndex_RejectsASecondDefaultTeamForTheSameProject` | ✅ |
| Project creation staffs only shared roles in the new project's default team when another project has same-named team roles | `ProjectServiceTests.CreateAsync_WithAnotherProjectsTeamRoles_StaffsOnlySharedRoles` | ✅ |
| Saving project settings accepts a reviewer name that exists in both the shared library and a team role | `ProjectSettingsServiceTests.UpdateProjectAsync_WithSharedAndTeamReviewerRoles_PersistsTheSharedReviewer` | ✅ |
| The settings read lists shared roles plus the current project's own team roles and excludes another project's team roles | `ProjectSettingsServiceTests.GetAsync_ListsSharedAndOwnTeamRoles_ButNoForeignTeamRole` | ✅ |
| The settings page offers only the current project's team roles, defaults the new-agent role to a shared role, and offers no team role in the reviewer picker | `ProjectSettingsServiceTests.SettingsPage_OffersOwnTeamRolesOnly_AndDefaultsTheNewAgentRoleToShared` | ✅ |
| Add, hire, edit and role-save writes reject a role id scoped to another project's team | `ProjectSettingsServiceTests.AddUpdateAgentAndSaveRole_CannotUseAnotherProjectsTeamRole` | ✅ |
| Task recovery resolves the shared `Programmer` when a team role reuses the name, and staffs the remediation task with the shared role | `TaskRecoveryCoordinatorTests.Remediation_WithATeamProgrammerPresent_ResolvesTheSharedProgrammer` | ✅ |
| The remediation chat never borrows a team-scoped reviewer agent when no shared role exists and falls back to the configured read-only agent | `RemediationChatServiceTests.Send_WithAReviewerNameThatOnlyATeamRoleHas_NeverBorrowsTheTeamReviewer` | ✅ |
| Team create validates required/length/character rules and refuses a case-insensitive duplicate name | `TeamSettingsServiceTests.CreateTeam_ValidatesTheNameAndRefusesADuplicate` | ✅ |
| A derived team slug is suffixed until free, and an explicit duplicate or reserved slug is rejected | `TeamSettingsServiceTests.CreateTeam_DerivesAFreeSlugAndRefusesAnExplicitDuplicateSlug` | ✅ |
| Creating teams never creates a second default team | `TeamSettingsServiceTests.CreateTeam_NeverCreatesASecondDefaultTeam` | ✅ |
| Renaming a team refuses a duplicate name and keeps the original persisted row on failure | `TeamSettingsServiceTests.RenameTeam_RejectsADuplicateNameAndKeepsTheOriginal` | ✅ |
| Archiving the default team is refused, while a non-default team archives and restores | `TeamSettingsServiceTests.ArchiveTeam_RefusesTheDefaultTeamAndRestoresANonDefaultTeam` | ✅ |
| A team role is stored with that team's scope, appears only in that team's role list and shares the name space with shared roles | `TeamSettingsServiceTests.CreateTeamRole_IsScopedToItsTeamAndTheRoleListIncludesSharedRoles` | ✅ |
| A team role update validates prompt/permissions and changes only that team role; a shared role cannot be edited as a team role | `TeamSettingsServiceTests.UpdateTeamRole_ChangesOnlyThatTeamRoleAndValidatesItsFields` | ✅ |
| Deleting a staffed team role, a role with run history or an unused role follows the documented guards | `TeamSettingsServiceTests.DeleteTeamRole_RefusesAStaffedRole` / `DeleteTeamRole_RefusesARoleWithRunHistory` / `DeleteTeamRole_DeletesAnUnusedRole` | ✅ |
| A permanent agent moves to another active team with its role, desk and run history unchanged | `TeamSettingsServiceTests.MoveAgent_MovesAPermanentAgentToAnotherActiveTeam` | ✅ |
| Moving a team-role agent to another team is refused with a typed mismatch and nothing changes; a busy agent is refused | `TeamSettingsServiceTests.MoveAgent_RejectsATeamRoleAgentMovingToAnotherTeam` / `MoveAgent_RefusesAnAgentWithAnActiveRun` | ✅ |
| Hiring into a team assigns the persisted team, and a team role cannot be hired into another team | `TeamSettingsServiceTests.HireAgent_IntoATeamAssignsItAndRejectsATeamRoleInAnotherTeam` | ✅ |
| The settings editor refuses a cross-team role assignment and leaves the persisted role and team untouched | `TeamSettingsServiceTests.UpdateAgent_RejectsATeamRoleAssignmentInAnotherTeam` | ✅ |
| The default team cannot be deleted while it has agents; team deletion requires the exact typed name and frees the slug when allowed; deleting the default promotes the oldest remaining team | `TeamSettingsServiceTests.DeleteTeam_RefusesTheDefaultTeamWhileItHasAgents` / `DeleteTeam_RequiresTheExactTypedName` / `DeleteTeam_DeletesAnEmptyTeamAndFreesTheSlug` / `DeleteTeam_PromotesTheOldestRemainingTeamWhenTheDefaultIsDeleted` | ✅ |
| The settings view exposes each agent's team id/name and the project's team list with counts | `TeamSettingsServiceTests.GetAsync_ExposesTheTeamOnTheAgentAndTeamList` | ✅ |
| A team-role task is claimed only by an agent of the role's team; another team's agent never receives it | `TeamRoleQueueTests.TryClaim_GivesATeamRoleTaskOnlyToAnAgentInItsTeam` / `TryClaim_DoesNotGiveATeamRoleTaskToAnAgentInAnotherTeam` | ✅ |
| A team role staffed only in another team is reported as unstaffed for its own team, and a shared-role task stays claimable by any team's agent | `TeamRoleQueueTests.UnstaffedReady_ReportsATeamRoleThatOnlyStaffedByAnotherTeam` / `TryClaim_ASharedRoleTaskIsClaimableByAnyTeamAgent` | ✅ |
| Reviewer resolution prefers the task team's role, falls back to the shared role, never borrows another team's role and falls back to the supervisor reviewer name | `ReviewerRoleResolverTests.Resolve_PrefersTheTasksTeamRoleOverTheSharedRole` / `Resolve_FallsBackToTheSharedRoleForATeamWithoutItsOwnReviewer` / `Resolve_NeverUsesARoleScopedToAnotherTeam` / `Resolve_FallsBackToTheSupervisorReviewerNameWhenTheProjectNameDoesNotResolve` | ✅ |

## 16. Teams UI, board and office grouping

The Teams section on `/settings/{projectId}`, the board left panel and the office roster read the
same persisted team projection. The rendered tests drive the real form handlers and re-read the
PostgreSQL rows; the board and office tests render the real components from a snapshot.

| Feature | Test | Status |
|---|---|---|
| The settings Teams section renders every persisted team with its agent, role and task counts, creates a custom team through the real dialog handler, reads the persisted rows through a fresh service and database context, and re-reads the card | `SettingsTeamsUiTests.RenderedSettings_CreateCustomTeamAndRole_MoveAgent_ArchiveTeam_AndPersistEveryRow` | ✅ |
| A team role is created through the rendered team-role form, is persisted with its team scope and rendered as a `team-role` row | `SettingsTeamsUiTests.RenderedSettings_CreateCustomTeamAndRole_MoveAgent_ArchiveTeam_AndPersistEveryRow` | ✅ |
| The rendered per-agent team picker moves an idle agent and the persisted `Agents.TeamId` changes while the role and desk stay | `SettingsTeamsUiTests.RenderedSettings_CreateCustomTeamAndRole_MoveAgent_ArchiveTeam_AndPersistEveryRow` | ✅ |
| Archiving a non-default team persists `ArchivedAt` and the card shows the archived badge and restore action | `SettingsTeamsUiTests.RenderedSettings_CreateCustomTeamAndRole_MoveAgent_ArchiveTeam_AndPersistEveryRow` | ✅ |
| A duplicate team name keeps the create dialog open with `team-dialog-error[data-reason=TeamNameTaken]` and writes no row | `SettingsTeamsUiTests.RenderedSettings_DuplicateTeamNameKeepsTheDialogOpenWithATypedError` | ✅ |
| The team/role read drives `team-roles-loading` and the typed `team-roles-error` / `settings-roles-error` hooks with `role="alert"` and `data-reason`, while the cards keep the last good state | `SettingsTeamsUiTests.RenderedSettings_RoleReadDrivesTypedLoadingAndErrorHooks` | ✅ |
| A team create and an agent move through the rendered handlers leave dirty project, agent and shared-role drafts untouched while the team cards and counts update | `SettingsTeamsUiTests.RenderedSettings_TeamCreateAndAgentMoveKeepEveryDirtyDraft` | ✅ |
| A hire through the rendered add-agent form leaves every dirty draft untouched, persists the agent into the selected team and updates that team card's agent count | `SettingsTeamsUiTests.RenderedSettings_HireKeepsEveryDirtyDraftAndRefreshesTeamCounts` | ✅ |
| Team-role save/delete and team edit/archive/restore/delete leave every dirty project, agent and shared-role draft untouched | `SettingsTeamsUiTests.RenderedSettings_TeamRoleAndLifecycleWritesKeepEveryDirtyDraft` | ✅ |
| The Czech settings render uses the team catalog for the headers, counts and typed errors, with no English team chrome left | `SettingsTeamsUiTests.RenderedSettings_InCzech_RendersEveryTeamLabelFromTheCatalog` | ✅ |
| The English settings render uses the English team catalog for the headers, counts, badges and typed errors, with no Czech team chrome left | `SettingsTeamsUiTests.RenderedSettings_InEnglish_UsesTheEnglishCatalogForTeamChrome` | ✅ |
| The board panel renders the snapshot teams in server order with counts, default/archived badges, the empty team and every agent once | `BoardTeamPanelTests.RendersTeamsInServerOrderWithCountsBadgesAndEmptyTeam` | ✅ |
| The board team toggle collapses one group, keeps unique `aria-controls`/`aria-labelledby` ids, persists to localStorage and never changes the snapshot | `BoardTeamPanelTests.CollapsePersistsInLocalStorageAndDoesNotChangeTheSnapshot` | ✅ |
| A single-agent role keeps the shipped plain row inside a team and a repeated role keeps its heading with a team-suffixed id | `BoardTeamPanelTests.SingleAgentRoleStillRendersTheOriginalPlainRowAndRoleHeadingsStayUnique` | ✅ |
| A snapshot without teams keeps the shipped flat role list; an empty team list renders `project-panel-team-empty` instead of an invented group | `BoardTeamPanelTests.NullTeamsKeepsTheShippedFlatRoleListAndAnEmptyListShowsTheReadFailure` | ✅ |
| The board team headings, counts, badges and empty/archived copy follow the Czech catalog with no English chrome left | `BoardTeamPanelTests.CzechMode_RendersTheTeamHeadingsAndCountsFromTheCatalog` | ✅ |
| The board team headings, counts, badges and empty/archived copy follow the English catalog with no Czech chrome left | `BoardTeamPanelTests.EnglishMode_RendersTheTeamHeadingsAndCountsFromTheCatalog` | ✅ |
| The office roster groups the desks by snapshot team with counts, an empty team and a per-desk `office-desk-team` marker, while the canvas payload keeps every desk in DeskIndex order with team identity | `OfficeTeamGroupingTests.RosterGroupsByTeamWithCountsAndKeepsEveryDesk` | ✅ |
| The office team toggle hides that group's list rows only and the canvas still owns every desk | `OfficeTeamGroupingTests.CollapseHidesTheGroupsDeskRowsOnlyAndKeepsTheCanvasDesks` | ✅ |
| The office team chrome, badges and empty/archived copy follow the Czech catalog with no English chrome left | `OfficeTeamGroupingTests.CzechMode_RendersTheOfficeTeamChromeFromTheCatalog` | ✅ |
| The office team chrome, badges and empty/archived copy follow the English catalog with no Czech chrome left | `OfficeTeamGroupingTests.EnglishMode_RendersTheOfficeTeamChromeFromTheCatalog` | ✅ |
| Persisted teams (default, active, empty and archived) render in both the board panel and office with snapshot headings, counts, grouping, badges and only the persisted agents and teams | `DashboardTeamProjectionTests.PersistedTeams_RenderBoardAndOfficeOnlyFromTheStoredRows` | ✅ |
| The dashboard team projection carries every team (default, active by name, archived by name) with agent, busy, role and non-terminal task counts and per-agent/team task identity | `DashboardTeamProjectionTests.Snapshot_CarriesEveryTeamWithCountsOrderAndZeroAgentTeams` | ✅ |
| An agent without a persisted team keeps a null team and is never given the default team by the read model | `DashboardTeamProjectionTests.AgentWithoutATeam_KeepsANullTeamAndIsNeverGivenTheDefaultTeam` | ✅ |
| A manual boost persists its chosen team and every externalist carries that team id on a fresh read; the preview plans only that team's roster | `TemporaryBoostTeamTests.ManualBoost_PersistsTheTeamOnTheBoostAndEveryExternalist` | ✅ |
| An auto boost's first capacity pass creates every externalist in the persisted boost team | `TemporaryBoostTeamTests.AutoBoost_AssignsTheExternalistsToThePersistedBoostTeam` | ✅ |
| Team settings count active permanent and active temporary agents but exclude an expired retained externalist | `TemporaryBoostTeamTests.ManualBoost_PersistsTheTeamOnTheBoostAndEveryExternalist` | ✅ |
| The dashboard, board panel and office roster render boost externalists under the persisted team heading with the same count, and the pre-existing single-role layout assertions stay green | `TemporaryBoostTeamTests.ManualBoost_PersistsTheTeamOnTheBoostAndEveryExternalist` / `BoardTeamPanelTests.SingleAgentRoleStillRendersTheOriginalPlainRowAndRoleHeadingsStayUnique` | ✅ |
| The AddTemporaryBoostTeam migration backfills an existing boost and its externalist into the project's default team | `TemporaryBoostTeamTests.Migration_BackfillsAnExistingBoostAndItsExternalistsIntoTheDefaultTeam` | ✅ |
| The EN/CS catalog has the team labels, count methods and typed errors in both languages | `LocalizationCatalogTests.TeamCatalog_HasEnglishAndCzechForEveryTeamString` | ✅ |

## 17. Knowledge embeddings and hybrid retrieval

The embedding client is OpenAI-compatible and targets a local Ollama model by default, but it is
disabled by default. Tests inject a fake HTTP handler or a fake `IEmbeddingClient`; no test calls a
network endpoint. A provider failure is a typed `EmbeddingFailureKind` on the result and on the
entry, never an exception out of a write or a search.

| Behaviour | Test(s) | Status |
|---|---|---|
| The infrastructure registers a disabled `nomic-embed-text` client by default, and the curation and retrieval services resolve without a model host | `DependencyInjectionTests.AddAtriumInfrastructure_RegistersKnowledgeWithDisabledEmbeddingsByDefault` | ✅ |
| A disabled client returns a typed `Disabled` condition without touching the host; an unreachable host, timeout, server error, dimension mismatch and model mismatch are typed conditions too | `HttpEmbeddingClientTests.Disabled_ReturnsTypedConditionWithoutCallingTheHost` / `UnreachableHost_ReturnsTypedCondition` / `Timeout_ReturnsTypedCondition` / `ServerError_ReturnsTypedProviderCondition` / `DimensionMismatch_ReturnsTypedCondition` / `ModelMismatch_ReturnsTypedCondition` | ✅ |
| Proposals and approvals still work with embeddings disabled or with no client at all; the active entry stores the `Disabled` condition and full-text search still finds it | `KnowledgeEmbeddingTests.EmbeddingsDisabled_ProposalsStillWork_AndApprovalStoresTheTypedCondition` / `EmbeddingClientAbsent_ApprovalStillWorksAndStoresTheDisabledCondition` | ✅ |
| Approval stores a portable `real[]` vector, its model and `EmbeddedAt`; an unreachable or throwing provider, or a dimension mismatch, leaves the active entry stored with a typed condition, keeps it in the active listing and keeps full-text search working | `KnowledgeEmbeddingTests.Approval_EmbedsTheEntryAndPersistsAPortableVectorModelAndTimestamp` / `UnreachableProvider_LeavesTheEntryActiveWithATypedConditionAndFullTextSearch` / `ThrowingProvider_DoesNotRollBackApprovalAndFullTextStillWorks` / `DimensionMismatch_IsStoredAsATypedCondition_AndTheEntryStaysActive` | ✅ |
| An active edit re-embeds only when the content hash changes; an unchanged edit keeps the existing vector and does not call the provider | `KnowledgeEmbeddingTests.ActiveEdit_ReembedsOnlyWhenTheContentHashChanges` | ✅ |
| A repeated approval of an already-active entry does not call the provider or replace the stored vector with a failure condition | `KnowledgeEmbeddingTests.RepeatedApproval_DoesNotReembedOrStripTheStoredVector` | ✅ |
| A changed active edit clears the old vector in the edit transaction, so a failed follow-up leaves no stale vector and full-text retrieval still finds the entry | `KnowledgeEmbeddingTests.ActiveEdit_WhenReembedFails_ClearsTheStaleVectorAndFallsBackToFullText` | ✅ |
| Hybrid retrieval returns a full-text-only entry and a vector-only entry in a stable order, and a vector-only query reports the `vector` mode while a below-threshold vector is excluded | `KnowledgeRetrievalServiceTests.Hybrid_ReturnsFullTextOnlyAndVectorOnlyEntries_InStableOrder` / `VectorOnlySignal_ReturnsVectorMode_AndExcludesBelowThresholdVectors` | ✅ |
| Tag, scope and role filters apply to the fused result | `KnowledgeRetrievalServiceTests.TagAndScopeFilters_ApplyToBothSignals` | ✅ |
| A query in project A never returns project B's entry, even when B's vector would match | `KnowledgeRetrievalServiceTests.Query_CannotReturnAnotherProjectsEntries` | ✅ |
| A stored dimension mismatch or model mismatch is reported as a typed condition and full-text hits are still returned | `KnowledgeRetrievalServiceTests.DimensionMismatch_IsATypedConditionAndFullTextStillReturns` / `ModelMismatch_IsATypedConditionAndFullTextStillReturns` | ✅ |
| A disabled provider during retrieval reports `Disabled` and still returns full-text hits; an unreachable provider reports `Unreachable` whether it returns a typed failure or throws | `KnowledgeRetrievalServiceTests.DisabledProvider_ReturnsFullTextWithATypedCondition` / `UnreachableProvider_ReturnsFullTextWithATypedCondition` / `ThrowingProvider_ReturnsFullTextWithATypedCondition` | ✅ |
| The migration adds the portable vector, model, status, failure and timestamp columns to `KnowledgeEntries` | `KnowledgeSchemaTests.FreshDatabase_AppliesKnowledgeMigrationWithoutPendingMigrations` | ✅ |
| The HTTP retrieval surface consumes `IKnowledgeRetrievalService`; with embeddings disabled it returns full-text hits plus the typed `Disabled` condition instead of failing the request | `KnowledgeApiTests.EntryRetrievalEndpoint_UsesHybridServiceAndDegradesToFullTextWhenEmbeddingsAreDisabled` | ✅ |

When the deployed database exposes pgvector, the candidate ids are selected by the database but the
reported `VectorScore` is computed from each stored portable vector, so it is the real cosine value
rather than a value derived from the row position.

### Full-suite verification evidence (2026-12-14)

Recorded for the merge of `dev` into this branch after wiring the HTTP retrieval route at
`/api/knowledge/{projectId}/entries/hybrid-search` and resolving the route collision with the
existing curation search endpoint.

```
dotnet build AgentAtrium.slnx
BUILD_EXIT:0

dotnet test AgentAtrium.slnx --no-build
Passed: 3114, Failed: 0, Skipped: 0, Total: 3114, Duration: 16 m 33 s
TEST_EXIT:0
```

The full run includes the PostgreSQL/Testcontainers database collection, the knowledge migration
and schema tests, the prompt and supervisor integration tests, and the web host tests. No test was
skipped and no network embedding provider was contacted.

## 18. Independent four-tab board browser verification (2026-12-15)

Re-ran the full independent browser verification of the landed four-tab board (Queued, In
progress, Failed, Done) against the live app and isolated PostgreSQL 17 fixture at **1440 × 900**
and **375 × 667** in headless Chromium 140.0.7339.16 via Playwright. All 14 checks **PASS** at
both widths. The worktree branch was refreshed with `dev` (implementation commit `75cf00b`) before
the run; this verification commit changes only docs and evidence.

| Browser verification | Result | Evidence |
|---|---|---|
| Exactly four tabs Queued / In progress / Failed / Done in order with counts 5 / 3 / 2 / 4 matching 14 top-level rows; membership Queued=Backlog/Ready, In progress=Review/Running, Failed=Blocked only with persisted `Blocked` pill, Done=Done/Cancelled | PASS at 1440 and 375 | `docs/BOARD_TABS_VERIFICATION.md` rows 1–5; `1440-default-queued.png`, `1440-progress.png`, `1440-failed.png`, `1440-done.png`, `375-failed.png` |
| Default Queued; all four tabs switchable; selection, run evidence and expanded goal survive the Queued→In progress→Failed→Done→Queued round trip | PASS at 1440 and 375 | `1440-roundtrip-queued.png`, `1440-progress-selected.png`, `1440-goal-expanded-selected.png`, `375-roundtrip-queued.png` |
| Failed ordering (P1 then P2) and Failed empty state in EN and CS; all four empty states and counts `0` | PASS at 1440 and 375 | `1440-failed.png`, `1440-empty-en-failed.png`, `1440-empty-cs-failed.png`, `375-empty-en-failed.png`, `375-empty-cs-failed.png`; `empty-results.json` |
| In progress order shows Review before Running | PASS at 1440 and 375 | `1440-progress.png`, `375-progress.png` |
| Search finds a Blocked task (`OCR worker`), selecting the result opens Failed and selects the row with its failed-run evidence | PASS at 1440 and 375 | `1440-search-dialog.png`, `1440-search-landed.png`, `375-search-dialog.png`, `375-search-landed.png` |
| Office “Open board review” opens In progress without selecting a row | PASS at 1440 and 375 | `1440-office-review-landed.png`, `375-office-review-landed.png` |
| EN and Czech labels, hints, empty states and search copy via `/account` Preferences language switcher | PASS at 1440 and 375 | `1440-cs-queued.png`, `1440-cs-progress.png`, `1440-cs-failed.png`, `1440-cs-done.png`, `1440-cs-search-dialog.png`, matching `375-cs-*` files |
| All four tabs visible/reachable with no page horizontal overflow at 1440 and 375 (375 wraps onto two rows) | PASS at 1440 and 375 | `1440-final-queued.png`, `375-final-queued.png`; `browser-results.json` |
| `dotnet build AgentAtrium.slnx` | PASS — 0 errors, 47 warnings, exit 0 | `docs/BOARD_TABS_VERIFICATION.md` § Commands and output |
| Targeted four-tab Web suite (`HomeLiveRenderingTests`, `BoardPrioritySearchTests`, localization and search tests) | PASS — 168 passed, 0 failed, 0 skipped, exit 0 | `docs/BOARD_TABS_VERIFICATION.md` § Commands and output |

The full `dotnet test AgentAtrium.slnx` run is owned by the supervisor's official verify after this
task; the builder ran the full build (exit 0) and the targeted four-tab suite (168 passed). Fresh
screenshots and raw DOM measurements replace the stale three-tab evidence under
`docs/evidence/board-tabs-four/` (`browser-results.json`, `empty-results.json`, `manifest.md`).


## 19. Admin-only permanent task deletion

The board exposes a permanent Delete task control only to administrators (`CanManage`) on task
rows, expanded goal steps and the selected-task sidebar. It opens a dark confirmation dialog that
requires the exact trimmed, case-sensitive task title and warns that history and workspace
artifacts are removed permanently. The service deletes rows in one locked transaction, reconciles a
surviving parent goal, and removes only the task's recorded worktree, `atrium/<taskId>` branch,
`.atrium/evidence/<runId>` and `.atrium/intake/<taskId>` artifacts after commit. Refusals and
post-commit cleanup failures are typed results; the UI keeps the visible task with the real error
and only refreshes from persisted state after a successful delete.

| Feature | Test(s) | Status |
|---|---|---|
| Non-human actors, non-admin members, machine callers and unknown/cross-project tasks are typed refusals with zero row or artifact changes | `TaskDeleteServiceTests.Delete_RefusesNonHumanActorsAndNonAdminOrMachineCallers_WithoutChangingRowsOrArtifacts` / `Delete_RefusesMissingCrossProjectAndTitleMismatch_WithNoRowChanges` | ✅ |
| Active runs, live leases, active decision claims, Running/Review tasks and goals with children are typed refusals with zero row changes; design studies with an active preview are refused too | `TaskDeleteServiceTests.Delete_RefusesActiveRunsLiveLeaseDecisionClaimRunningReviewAndGoalWithChildren` / `Delete_RefusesDesignStudyWithActivePreview_WithNoRowChanges` | ✅ |
| The authoritative active-work check is repeated under the transaction row lock after the preflight read | `TaskDeleteServiceTests.Delete_RechecksActiveWorkUnderTheLockBeforeDeleting` | ✅ |
| A confirmed delete removes task-scoped runs, events, approvals, review attempts/costs, retry audits, recoveries, remediation chats/messages and budget reservations; cleans dependency/boost/recovery JSON ids; reopens/clears audit finding links; reconciles the surviving parent goal; and removes only the task's worktree, branch, evidence and intake folders while keeping siblings, other projects, checkout and `.git` | `TaskDeleteCleanupTests.Delete_RemovesHistoryCleansReferencesReconcilesGoalAndOnlyTaskArtifacts` | ✅ |
| Missing worktree/branch/evidence/intake paths count as clean; recorded worktree paths outside the safe root or at the repository checkout are refused before any change | `TaskDeleteCleanupTests.Delete_TreatsMissingWorktreeBranchEvidenceAndIntakeAsClean` / `Delete_RefusesRecordedWorktreeOutsideTheSafeRoots_WithNoRowsOrFilesChanged` | ✅ |
| A post-commit artifact cleanup failure returns a typed partial failure naming the failed path while the rows remain deleted and the checkout is kept | `TaskDeleteCleanupTests.Delete_ReportsTypedPartialFailureWhenPostCommitCleanupFails` | ✅ |
| Owned design rows and links and owned audit rows and remediation links are cleaned safely | `TaskDeleteCleanupTests.Delete_RemovesOwnedDesignAndAuditRowsAndClearsSurvivingLinks` | ✅ |
| The rendered board shows Delete task only for CanManage admins on rows, goal steps and the sidebar with non-nested buttons; the dialog validates the exact trimmed title, cancel writes nothing, success refreshes from persisted state and clears selection | `TaskDeleteBoardTests.AdminBoard_ShowsDeleteControls_RequiresExactTitle_CancelsWithoutWrite_ThenSuccessRefreshes` / `GoalSteps_ExposeDeleteControlsAsNonNestedSiblings_ForAdminOnly` | ✅ |
| A refusal or partial cleanup failure keeps the visible row and shows the real error in the dialog; Czech rendering shows Czech dialog, warning, name and error copy | `TaskDeleteBoardTests.Refusal_KeepsTheTaskVisibleInTheDialogWithTheRealError` / `PartialCleanupFailure_KeepsTheVisibleRowAndShowsTheFailedPath` / `CzechBoard_RendersTheCzechDialogWarningAndErrorCopy` | ✅ |
| The EN/CS catalog has task delete labels, warning, confirmation and error copy in both languages | `LocalizationCatalogTests.TaskDeleteCatalog_HasEnglishAndCzechCopy` | ✅ |
