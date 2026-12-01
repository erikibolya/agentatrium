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

## 3. Current inventory

| Feature | Test | Status |
|---|---|---|
| Task lifecycle allows valid transitions | `TaskStateMachineTests.CanTransition_AllowsExpectedTransitions` | ✅ |
| Task lifecycle rejects invalid transitions | `TaskStateMachineTests.CanTransition_RejectsInvalidTransitions` | ✅ |
| Invalid task transition throws with context | `TaskStateMachineTests.Transition_ThrowsForInvalidTransition` | ✅ |
| Terminal task states | `TaskStateMachineTests.IsTerminal_MatchesExpectedStates` | ✅ |
| Run lifecycle allows valid transitions | `RunStateMachineTests.CanTransition_AllowsExpectedTransitions` | ✅ |
| Run lifecycle rejects invalid transitions | `RunStateMachineTests.CanTransition_RejectsInvalidTransitions` | ✅ |
| Invalid run transition throws | `RunStateMachineTests.Transition_ThrowsForInvalidTransition` | ✅ |
| Dashboard renders seeded board | — | ⏳ M1 |
| OpenCode health and session list | — | ⏳ M1 |
| Event stream projection | — | ⏳ M1 |
| Queue claim with `SKIP LOCKED` | — | ⏳ M2 |
| Supervisor drains a toy queue | — | ⏳ M2 |
| Review rejection returns to Ready | — | ⏳ M3 |
| Budget stop is persisted | — | ⏳ M4 |
| Office canvas mounts and destroys | — | ⏳ M1 |

## 4. Commands

```bash
# All .NET tests
dotnet test AgentAtrium.slnx

# One test class
dotnet test AgentAtrium.slnx --filter FullyQualifiedName~TaskStateMachineTests

# Build web assets
npm ci --prefix web
npm run build --prefix web

# Run the app against local Postgres
docker compose up -d --wait db
dotnet run --project src/AgentAtrium.Web
```

## 5. CI

`.github/workflows/ci.yml` runs on `dev` and `main`:

1. `dotnet restore`
2. `dotnet build -c Release`
3. `dotnet test -c Release`
4. `npm ci` + `npm run build` in `web/`
5. `git diff --exit-code` on generated assets

The generated CSS and JS are committed so a clean checkout runs without Node. The diff check keeps them in sync.

## 6. Feature → test inventory

Every new control, command or endpoint adds a row here and a test that exercises the real path. A rendered button is not coverage; for a control, click it and assert the persisted result.

| Feature | User path | Assertion |
|---|---|---|
| Task state machine | Supervisor transition | Persisted status + timestamp |
| Board card | Click card | Agent detail panel shows the matching agent |
| Office canvas | Open office view | Canvas mounts, agents match the board |
| OpenCode observer | Live session starts | Card updates without refresh |
| Supervisor loop | Start a project loop | Queue drains; stop reason recorded |
| Approval | Click approve | Run resumes; approval row is approved |
| Budget guard | Exhaust a task budget | Run stops; task blocked with reason |
