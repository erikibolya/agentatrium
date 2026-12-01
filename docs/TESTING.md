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
- `ResetAsync()` builds `TRUNCATE ... RESTART IDENTITY CASCADE` from every table mapped by `AtriumDbContext` (no hard-coded list) and runs it before every test.

Database tests require Docker. There is no skip path: when Docker is not running the tests fail and the run is blocked rather than silently green.

A new database test joins the collection and reuses the base class:

```csharp
[Collection(DatabaseCollection.Name)]
public sealed class QueueClaimTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Claim_UsesSkipLocked()
    {
        await using var db = Database.CreateDbContext();
        // seed, claim, assert persisted state
    }
}
```

`DatabaseTestBase` calls `ResetAsync()` before each test. A test that needs the raw connection string (for Dapper or `SKIP LOCKED` experiments) can read `fixture.ConnectionString`.

Migration tests that need a controlled history use `TemporaryDatabase`: it creates a throwaway database on the shared container, so a test can apply `Initial`, insert old-shaped rows with raw SQL, then apply M2 or run `Down` without disturbing the collection database. `SchemaCatalog` reads `information_schema` and `pg_indexes`, which is the only way to cover indexes that exist in the migration SQL but not in the EF model.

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
| M2 migration preserves Initial rows and backfills one project loop per project | `QueueSchemaMigrationTests.Migration_OnTheInitialSchemaWithRows_PreservesDataAndBackfillsOneLoopPerProject` | ✅ |
| M2 migration renumbers attempts and reconciles `TaskItems.Attempts` | `QueueSchemaMigrationTests.Migration_RenumbersAttemptsWhenATaskAlreadyHasMultipleRuns` | ✅ |
| M2 migration closes older active runs, expires their pending approvals and keeps events | `QueueSchemaMigrationTests.Migration_ClosesOlderActiveRunsBeforeCreatingTheUniqueIndex` | ✅ |
| Equal active-run start times are tie-broken by run id | `QueueSchemaMigrationTests.Migration_UsesIdAsTheTieBreakerWhenActiveRunsStartAtTheSameTime` | ✅ |
| M2 migration upgrades the real demo seed without losing rows | `QueueSchemaMigrationTests.Migration_OnTheRealDemoSeed_PreservesRowsAndCreatesOneLoopPerProject` | ✅ |
| Migrated columns keep their database defaults | `QueueSchemaMigrationTests.MigratedColumns_KeepTheirDatabaseDefaults` | ✅ |
| Down migration removes the M2 table, columns and raw indexes (schema only, not the data repair) | `QueueSchemaMigrationTests.DownMigration_RemovesTheAddedTableColumnsAndIndexes` | ✅ |
| Queue and run indexes exist with their partial predicates | `QueueIndexTests.QueueIndexes_ExistWithTheirPartialPredicates` | ✅ |
| One active run per task is enforced | `QueueIndexTests.ActiveRunIndex_RejectsASecondActiveRunForTheSameTask` | ✅ |
| Attempt numbers are unique per task and advance on retry | `QueueIndexTests.AttemptIndex_RejectsTwoAttemptsWithTheSameNumberAndAllowsTheNextOne` | ✅ |
| Project loop creation is idempotent under concurrent contexts | `ProjectLoopStoreTests.GetOrCreate_FromManyConcurrentContexts_CreatesOneLoop` | ✅ |
| Project loop enums are stored as names | `ProjectLoopStoreTests.StopReasonEnums_ArePersistedAsTheirNames` | ✅ |
| Project loop creation writes Stopped/supervisor strings | `ProjectLoopStoreTests.GetOrCreate_PersistsEnumsAsStringsWithTheSupervisorActor` | ✅ |
| Project loop store leaves an existing loop untouched | `ProjectLoopStoreTests.GetOrCreate_ReturnsAnExistingLoopWithoutOverwritingIt` | ✅ |
| A fresh seed creates one loop per project | `ProjectLoopStoreTests.Seed_CreatesOneLoopPerSeededProject` | ✅ |
| New run events use UUIDv7 ids | `RunEventIdTests.NewRunEvent_UsesAUuidVersion7Id` | ✅ |
| Run evidence fields round-trip non-null through Postgres | `RunEvidenceTests.RunEvidenceFields_RoundTripThroughPostgres` | ✅ |
| Infrastructure registration exposes the project loop store | `DependencyInjectionTests.AddAtriumInfrastructure_RegistersProjectLoopStore` | ✅ |
| Reset removes an inserted project | `DatabaseResetTests.ResetAsync_RemovesInsertedProject` | ✅ |
| Reset empties every table in the EF model | `DatabaseResetTests.ResetAsync_EmptiesEveryTableInTheModel` | ✅ |
| Same collection shares one fixture, container and database, sequentially | `SharedCollectionTestsA` / `SharedCollectionTestsB` | ✅ |
| Sibling fixture instances get distinct databases on one container | `SiblingFixtureIsolationTests.SiblingFixtures_GetDistinctDatabasesOnOneContainer` | ✅ |
| Task lifecycle allows valid transitions | `TaskStateMachineTests.CanTransition_AllowsExpectedTransitions` | ✅ |
| Task lifecycle rejects invalid transitions | `TaskStateMachineTests.CanTransition_RejectsInvalidTransitions` | ✅ |
| Invalid task transition throws with context | `TaskStateMachineTests.Transition_ThrowsForInvalidTransition` | ✅ |
| Terminal task states | `TaskStateMachineTests.IsTerminal_MatchesExpectedStates` | ✅ |
| Run lifecycle allows valid transitions | `RunStateMachineTests.CanTransition_AllowsExpectedTransitions` | ✅ |
| Run lifecycle rejects invalid transitions | `RunStateMachineTests.CanTransition_RejectsInvalidTransitions` | ✅ |
| Invalid run transition throws | `RunStateMachineTests.Transition_ThrowsForInvalidTransition` | ✅ |
| Toy repo fixture creates a temp repo on `dev` | `ToyRepoFixtureTests.CreatesRepositoryOnDevBranchWithInitialCommit` | ✅ |
| Toy repo commits and tracks changes | `ToyRepoFixtureTests.Commit_StagesAndRecordsChange` | ✅ |
| Toy verify command gates on `verified.marker` | `ToyRepoFixtureTests.VerifyCommand_FailsWithoutMarkerAndSucceedsWithMarker` | ✅ |
| Toy repo removes its temp directory | `ToyRepoFixtureTests.Dispose_RemovesTemporaryDirectory` | ✅ |
| Fake OpenCode server creates a session in the requested directory | `FakeOpenCodeServerTests.CreateSession_ReturnsRequestedDirectory` | ✅ |
| Fake OpenCode session endpoints respond and record requests | `FakeOpenCodeServerTests.SessionEndpoints_RespondAndRecordRequests` | ✅ |
| Fake OpenCode edit mode writes into the session directory | `FakeOpenCodeServerTests.SucceedWithEdit_WritesFileIntoSessionDirectory` | ✅ |
| Fake OpenCode wrong-directory mode is detectable | `FakeOpenCodeServerTests.WrongDirectory_IsDetectable` | ✅ |
| Fake OpenCode hang mode honours cancellation | `FakeOpenCodeServerTests.Hang_WaitHonoursCancellation` | ✅ |
| Fake OpenCode failure mode is observable | `FakeOpenCodeServerTests.Fail_IsObservable` | ✅ |
| Fake OpenCode permission mode returns a permission request | `FakeOpenCodeServerTests.PermissionAsked_WaitReturnsPermissionRequest` | ✅ |
| Fake OpenCode server stops on dispose | `FakeOpenCodeServerTests.DisposeAsync_StopsServer` | ✅ |
| Run API creates a session in the requested directory | `OpenCodeRunApiTests.CreateSession_SendsDirectoryAndTitle_AndReturnsCreatedDirectory` | ✅ |
| Run API sets agent/model before prompting and accepts 202/204 | `OpenCodeRunApiTests.SetAgentAndPrompt_SendExpectedBodies_AndAcceptQueuedResponses` | ✅ |
| Run API wait returns completed when the agent stops | `OpenCodeRunApiTests.Wait_ReturnsCompleted_WhenAgentStops` | ✅ |
| Run API wait accepts 204 as idle | `OpenCodeRunApiTests.Wait_AcceptsNoContentAsCompleted` | ✅ |
| Run API wait surfaces a permission state without interrupting | `OpenCodeRunApiTests.Wait_ReturnsPermissionStateWithoutInterrupting` | ✅ |
| Run API wait timeout is typed and interrupts exactly once | `OpenCodeRunApiTests.Wait_ThrowsTimeout_AndInterruptsExactlyOnce` | ✅ |
| Run API wait falls back to session-status polling on 404 | `OpenCodeRunApiTests.Wait_FallsBackToSessionPolling_WhenWaitEndpointIsMissing` | ✅ |
| Run API polling fallback honours the deadline | `OpenCodeRunApiTests.Wait_FallsBackToSessionPolling_AndTimesOut` | ✅ |
| Run API maps messages and the assistant summary | `OpenCodeRunApiTests.Messages_MapAssistantReplyAndSummary` | ✅ |
| Run API maps cost, tokens and per-session usage | `OpenCodeRunApiTests.Stats_MapCostTokensAndSessionUsage` | ✅ |
| Run API maps changed files and patches | `OpenCodeRunApiTests.Diff_MapsChangedFiles` | ✅ |
| Run API maps HTTP 500 to unavailable and keeps the body | `OpenCodeRunApiTests.ServerError_ThrowsUnavailableWithBody` | ✅ |
| Run API maps an unknown session body to a protocol error | `OpenCodeRunApiTests.UnknownSession_ThrowsProtocolWithRawBody` | ✅ |
| Run API maps connection failure to unavailable | `OpenCodeRunApiTests.ConnectionFailure_ThrowsUnavailable` | ✅ |
| Run API maps malformed JSON to a protocol error | `OpenCodeRunApiTests.MalformedJson_ThrowsProtocol` | ✅ |
| Run API exposes a wrong session directory to the caller | `OpenCodeRunApiTests.WrongDirectory_IsVisibleInTheCreatedSession` | ✅ |
| Fake OpenCode health, info and active sessions work with the observer | `OpenCodeRunApiTests.HealthInfoAndActiveSessions_WorkWithOpenCodeClient` | ✅ |
| Fake OpenCode health falls back to `/api/info` | `OpenCodeRunApiTests.Health_FallsBackToInfo_WhenGlobalHealthIsMissing` | ✅ |
| Run API DI uses a dedicated infinite-timeout client | `OpenCodeRunApiTests.AddAtriumInfrastructure_RegistersRunApiWithInfiniteTimeout` | ✅ |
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
| OpenCode health and session list | — | ⏳ M1 |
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
| Event projection into agent state | — | ⏳ M1 |
| Queue claim with `SKIP LOCKED` | — | ⏳ M2 |
| Supervisor drains a toy queue | — | ⏳ M2 |
| Review rejection returns to Ready | — | ⏳ M3 |
| Budget stop is persisted | — | ⏳ M4 |
| Office canvas mounts and destroys | — | ⏳ M1 |

### Supervisor fixtures

`tests/AgentAtrium.Tests/Fixtures/` holds the deterministic fixtures for the M2 supervisor:

- `ToyRepoFixture` creates a disposable git repository on `dev` with local identity and signing config, one initial commit, and `verify.sh`/`verify.cmd` scripts that exit 0 only when `verified.marker` exists. Use `RunGit`, `WriteFile`, `Commit` and `RunVerify`.
- `FakeOpenCodeServer` runs Kestrel on a random loopback port and records every request. Modes: `Succeed`, `SucceedWithEdit` (writes a file into the session directory), `Fail`, `Hang` (wait blocks until cancelled), `WrongDirectory` and `PermissionAsked`. Use `CreateClient()` and `FindSession(id)` for assertions. It serves health, info, active sessions, session status and the run endpoints; `WaitEndpointUnavailable` forces the polling fallback, `WaitReturnsNoContent` returns the documented 204 wait response, `PromptStatusCode` selects 202/204, `ReturnMalformedJson` exercises protocol errors, and `HealthEndpointAvailable` exercises the `/api/info` fallback.

Supervisor tests must use these fixtures rather than a real OpenCode server or the main checkout.

### OpenCode run API contract

`OpenCodeRunApi` implements `IOpenCodeRunApi` over a dedicated typed `HttpClient` (`opencode-run-api`) with `Timeout.InfiniteTimeSpan`; the 3-second health client is never reused. Calls are bounded by the caller's token, and `WaitAsync` uses its explicit deadline.

| Operation | OpenCode surface | Contract |
|---|---|---|
| Create session | `POST /api/session` | Body carries the absolute directory and title; the returned directory is exposed so the supervisor can assert it equals the worktree |
| Select agent | `POST /api/session/{id}/agent` | Agent and optional model are sent before the prompt |
| Prompt | `POST /api/session/{id}/prompt` | Queued semantics; any 2xx including 202 and 204 is success |
| Wait | `POST /api/experimental/session/{id}/wait` | 204 means idle; a 404 falls back to polling `GET /api/session/{id}` every 2 s until the deadline |
| Messages | `GET /api/session/{id}/message` | Role, text parts and the last assistant reply as the summary |
| Stats | `GET /api/experimental/session/stats` | Cost, token totals and the matching per-session usage when reported |
| Diff | `GET /api/session/{id}/diff` | File, patch, additions, deletions |
| Interrupt | `POST /api/session/{id}/interrupt` | Best-effort stop; used once when the wait deadline expires |

Failure mapping:

- HTTP 5xx, 408, 429 and transport failures raise `OpenCodeUnavailableException`.
- Unexpected 4xx, missing bodies and malformed JSON raise `OpenCodeProtocolException`; the raw body is logged and kept on the exception.
- Deadline expiry interrupts the session exactly once and raises `OpenCodeTimeoutException` with the deadline.
- Unknown response fields are ignored. Responses wrapped in `{ "data": ... }` and the older unwrapped shapes are both accepted.

The deadline tests use short (600 ms) deadlines and bounded outer tokens, so a regression cannot hang the suite.

## 4. Commands

```bash
# All .NET tests (Docker must be running for the Postgres integration tests)
dotnet test AgentAtrium.slnx

# One test class
dotnet test AgentAtrium.slnx --filter FullyQualifiedName~TaskStateMachineTests

# Database tests only
dotnet test AgentAtrium.slnx --filter FullyQualifiedName~AgentAtrium.Tests.Database

# Build web assets
npm ci --prefix web
npm run build --prefix web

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
6. asset existence check

The generated CSS and JS are committed so a clean checkout runs without Node. CI only verifies that the built files exist and are non-empty; it does not diff them against the committed files.

## 6. Feature → test inventory

Every new control, command or endpoint adds a row here and a test that exercises the real path. A rendered button is not coverage; for a control, click it and assert the persisted result.

| Feature | User path | Assertion |
|---|---|---|
| Task state machine | Supervisor transition | Persisted status + timestamp |
| Queue schema | Migrate an existing database | Rows preserved; attempts renumbered and `TaskItems.Attempts` reconciled; superseded approvals expired; one loop per project; indexes in `pg_indexes` |
| Queue indexes | Two active runs for one task | Second active run is rejected; duplicate attempt is rejected; claim/lease indexes exist |
| Run evidence | Supervisor records a run | Non-null attempt, worktree, branch, commit, prompt, usage JSON, diff, verify output/exit/duration, failure reason and feedback round-trip from Postgres |
| Project loop row | Supervisor starts a project | One row per project; enums stored as names; status and actor survive a reload |
| Board card | Click card | Agent detail panel shows the matching agent |
| Office canvas | Open office view | Canvas mounts, agents match the board |
| OpenCode observer | Live session starts | Card updates without refresh |
| OpenCode event stream | OpenCode streams events over SSE | SSE type + raw payload exposed; reconnect with backoff; 401/403/404 fails fast |
| OpenCode run API | Supervisor starts a run | Session directory echoed; agent/model before prompt; 202/204 queued; wait or poll; messages/stats/diff mapped; timeout interrupts once |
| Supervisor loop | Start a project loop | Queue drains; stop reason recorded |
| Task prompt | Supervisor starts a run | Exact attempt 1 and retry prompts; 4 KB feedback tail; constraints present |
| Approval | Click approve | Run resumes; approval row is approved |
| Budget guard | Exhaust a task budget | Run stops; task blocked with reason |
