# AgentAtrium

**A self-hosted operations floor for autonomous AI agents.**

AgentAtrium is a .NET/Blazor control room for a team of AI agents. Each agent has a role, a project and a desk. The board shows what is queued, what is running and what needs a human. The office view is the same state, drawn as a pixel floor. Underneath, OpenCode provides the agent runtime, sessions and tools.

> Status: the supervisor loop is real. It claims ready tasks from PostgreSQL, runs them in retained git worktrees through OpenCode, verifies the result and applies the lifecycle; before each claim it enforces the loop deadline, the project and daily budgets and the consecutive-failure streak, and it waits for a retry backoff instead of treating it as an empty queue. Expired leases are recovered on startup and on a periodic timer, even while a loop is stopped, so a crash cannot leave a task Running forever. The board and the full-bleed pixel office refresh live from the same persisted state; a failed read pauses both views and keeps the last good snapshot. Run evidence links to `/runs/{id}`. The reviewer gate is the next milestone.

## Why

Coding agents are good at one task and bad at the handoff between tasks. AgentAtrium makes the handoff explicit:

- **Roles** are reusable agent definitions (orchestrator, programmer, designer, reviewer, QA).
- **Projects** own a repository, a branch and a budget.
- **Tasks** move through a deterministic state machine.
- **Runs** are OpenCode sessions with a worktree, an event log and a cost.
- **The supervisor** is a plain background process, not a prompt. It claims work, launches agents, verifies the result and stops when the queue is empty or the budget is gone. It also reclaims expired leases on startup and periodically, independent of whether a loop is running.

The office is a view over that state, not a simulation. If an agent is waiting for approval, the office says so.

## Stack

| Layer | Choice |
|---|---|
| Runtime | .NET 10, ASP.NET Core |
| UI | Blazor Server, Tailwind CSS 4 |
| Office canvas | PixiJS 8 (TypeScript, bundled with esbuild) |
| Data | PostgreSQL 17, EF Core 10, Dapper for queue claims |
| Agent runtime | OpenCode HTTP API + server-sent events |
| Supervisor | `BackgroundService` + Postgres-backed queue |
| Tests | xUnit, Testcontainers |
| CI | GitHub Actions |

## Quick start

Requirements: .NET 10 SDK, Node 20+, Docker.

```bash
# 1. Start PostgreSQL (port 5433)
docker compose up -d --wait db

# 2. Restore the local EF tool and run the app
dotnet tool restore
dotnet run --project src/AgentAtrium.Web
```

Open <http://localhost:5080>. The app applies migrations and seeds a starter team (ordinary persisted rows) on the first start. If PostgreSQL is unavailable, the board keeps the last good snapshot and shows it as paused with the read error; it never substitutes demo data. A reachable database without a project shows an empty state.

### Web assets

The generated CSS and JS are committed so a clean checkout runs without Node. Rebuild them after changing styles or the office canvas (`web/src/office-pixel.ts`):

```bash
npm ci --prefix web
npm run build --prefix web
```

For live development, run the app and `npm run dev --prefix web` in two terminals.

The generated CSS is committed for convenience. Tailwind's `oklab()` output can differ by host at the last digit, so CI builds the assets as a smoke test instead of diffing them across platforms. Run `npm run build --prefix web` before committing style changes.

### Connect OpenCode

Start an OpenCode server for the project you want to observe:

```bash
opencode serve --port 4096
```

Then point AgentAtrium at it:

```bash
OpenCode__BaseUrl=http://127.0.0.1:4096 dotnet run --project src/AgentAtrium.Web
```

The header shows `OpenCode live` when the health endpoint answers. The board and office re-read the persisted snapshot every three seconds and show the time of the last successful read; the office hides the board sidebars and gives the floor its own sidebar and toolbar. The run history at `/runs` lists every persisted run with its evidence. If the server requires HTTP Basic auth, set `OpenCode__Username` (default `opencode`) and `OpenCode__Password`. An empty password sends no `Authorization` header, so unauthenticated local servers keep working. Read the password from the environment or a secret file — never commit it to `appsettings.json`.

### Preview deployment

`deploy/preview/` contains a LAN/VPN-only preview compose template for Holly and an exact runbook. It runs a dedicated, isolated OpenCode service (never the shared container), and it has **no application authentication**: do not publish it publicly before the M5 auth boundary. The real deployment is a Komodo stack.

## Project layout

```
src/
  AgentAtrium.Web/             Blazor Server, components, dashboard
  AgentAtrium.Core/            domain entities, state machines, contracts
  AgentAtrium.Infrastructure/  EF Core, migrations, seed, OpenCode client
  AgentAtrium.Supervisor/      deterministic loop, queue claim, run executor/lifecycle and worker
tests/
  AgentAtrium.Tests/           state machine and supervisor tests
web/                           Tailwind input + PixiJS office
docs/
  SPEC.md                      product and behaviour specification
  ARCHITECTURE.md              system design and decisions
  TESTING.md                   test inventory and policy
```

## Roadmap

- **M0 — skeleton** (done): solution, Blazor shell, Postgres, seed, board, office canvas, CI.
- **M1 — live observer**: OpenCode session discovery, event stream, real tool calls, reconnect.
- **M2 — supervisor** (in progress): queue claim, worktree per task, run, verify, retry; budget and repeated-failure stop gates remain.
- **M3 — review gate**: read-only reviewer, structured verdict, human approval for merge.
- **M4 — budgets and safety**: per-task/project/day caps, sandbox, kill switch.
- **M5 — operations**: runs replay, notifications, auth, Docker/Holly deployment.

## Design credit

The interaction idea — an office where agents sit at desks and the room is the status board — is inspired by [My Virtual Office](https://github.com/eliautobot/my-virtual-office). AgentAtrium is an independent implementation; it does not copy My Virtual Office code or assets. My Virtual Office is AGPL-3.0; AgentAtrium is MIT.

## License

MIT. See [LICENSE](LICENSE).
