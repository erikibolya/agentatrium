# AgentAtrium

**A self-hosted operations floor for autonomous AI agents.**

AgentAtrium is a .NET/Blazor control room for a team of AI agents. Each agent has a role, a project and a desk. The board shows what is queued, what is running and what needs a human. The office view is the same state, drawn as a pixel floor. Underneath, OpenCode provides the agent runtime, sessions and tools.
The board now has Active and Done tabs: Active holds queued and running work, and Done holds finished work.

> Status: the supervisor loop and the review gate are real. The supervisor claims ready tasks from PostgreSQL, runs them in retained git worktrees through OpenCode, verifies the result and leaves the task in Review with a read-only reviewer verdict stored on an `Approval` row. A human approves the run on the board or run page: AgentAtrium merges the run branch into the project default branch with `--no-ff`, moves the task to Done and only then prunes the worktree and branch. A reject returns the task to Ready (or Blocked at the attempt budget) with the reviewer findings and human feedback in the next prompt. The merge never targets `main`/`master`; a conflict is aborted and typed. Before each claim the supervisor enforces the loop deadline, the project and daily budgets and the consecutive-failure streak, and it waits for a retry backoff instead of treating it as an empty queue. Expired leases are recovered on startup and on a periodic timer, even while a loop is stopped. The board and the full-bleed pixel office refresh live from the same persisted state; a failed read pauses both views and keeps the last good snapshot. Run evidence and review decisions link to `/runs/{id}`.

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

# 2. Restore the local EF tool
dotnet tool restore

# 3. First start only: create the first administrator from the environment.
#    Never commit this password; unset it and set Enabled=false after the first start.
export AgentAtrium__Security__BootstrapAdmin__Enabled=true
export AgentAtrium__Security__BootstrapAdmin__Email=admin@example.local
export AgentAtrium__Security__BootstrapAdmin__DisplayName="Administrator"
export AgentAtrium__Security__BootstrapAdmin__Password='use-a-strong-unique-password'

# 4. Run the app
dotnet run --project src/AgentAtrium.Web
```

Open <http://localhost:5051> and sign in with the bootstrap account. The app applies migrations and
seeds a starter team (ordinary persisted rows) on the first start. The bootstrap runs only while the
account table is empty and assigns existing projects/tasks to that admin. If PostgreSQL is
unavailable, the board keeps the last good snapshot and shows it as paused with the read error; it
never substitutes demo data. A reachable database without a project shows an empty state. The full
account, recovery and security runbook is in `docs/AUTH.md`.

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

The header shows `OpenCode live` when the health endpoint answers. The board and office re-read the persisted snapshot every three seconds and show the time of the last successful read; the office hides the board sidebars and gives the floor its own rounded sidebar and toolbar. Board / Office / Runs stay visible on every page: Office is `/office` and remains available from `/runs` and `/runs/{id}`. The run history at `/runs` lists every persisted run with its evidence. If the server requires HTTP Basic auth, set `OpenCode__Username` (default `opencode`) and `OpenCode__Password`. An empty password sends no `Authorization` header, so unauthenticated local servers keep working. Read the password from the environment or a secret file — never commit it to `appsettings.json`.

### Review and merge

A successful run stays in Review. The supervisor starts one read-only reviewer session in the run worktree with the project's `Reviewer` role; the verdict, summary, findings and verify/diff evidence are stored on an `Approval` row and shown on the board, the run page and the office sidebar. The reviewer's approval is evidence, not the decision: a human approves or rejects on the board or `/runs/{id}`.

- **Approve** merges the verified commit into `Project.DefaultBranch` with `--no-ff`, moves the task to Done and then removes the worktree and deletes the merged branch. It refuses `main`/`master`, a dirty or wrong-branch checkout, a stale commit and a conflict (the conflict is aborted and left clean). A merge timeout/cancellation is aborted with a non-cancellable cleanup, so the checkout is never left mid-merge. A prune failure is visible; the panel's Retry prune (or a repeated approve) retries only the prune and emits `review.pruned`.
- **Reject** returns the task to Ready with the reviewer/human feedback, or blocks it at the attempt budget. The worktree is kept and the next prompt contains the reviewer findings and the human feedback. A human reject after a reviewer approve/error needs explicit human feedback; after a reviewer reject, the reviewer evidence may be used but is labelled as reviewer feedback, not human feedback.
- The human controls stay hidden until the reviewer verdict is durable. If the reviewer crashes or the verdict is missing, the supervisor recovers it on a later tick; a decision attempted before then returns 409 `review_pending`.

The review endpoints are `GET /api/runs/{runId}/review` and `POST /api/runs/{runId}/review/decision`. They follow the first-party cookie boundary: an anonymous API call returns `401`, and the run pages redirect to `/login`. See `docs/AUTH.md`.

### Preview deployment

`deploy/preview/` contains a LAN/VPN-only preview compose template for Holly and an exact runbook. It runs a dedicated, isolated OpenCode service (never the shared container). It uses the same first-party account boundary as the main app; bootstrap the administrator from the environment and keep the route LAN/VPN-only. The real deployment is a Komodo stack. See `docs/AUTH.md`.

A green `dev` merge publishes `ghcr.io/erikibolya/agentatrium:dev`. Publishing is not deploying: the Holly-side deploy gate polls GHCR, drains the app and restarts it only on a `Ready` drain, because GitHub-hosted runners cannot reach the LAN/VPN-only maintenance API. Komodo Global Auto Update and stack auto-update must be disabled (the runbook carries the operator handoff and the evidence to record) so there is one deployer only. See [`deploy/komodo/holly-deploy-gate.md`](deploy/komodo/holly-deploy-gate.md) for installation, the single-deployer rule and the failure table.

**Before the first publish of an image with the authenticated maintenance API**, set **both** sides of the deploy key: the GitHub Actions secret `ATRIUM_MAINTENANCE_KEY` and the app environment `Maintenance__ApiKey`. `/api/maintenance/*` returns `401` without it, and the CI drain fails closed with an explicit error instead of publishing an image it cannot drain. See `docs/AUTH.md` section 6.

### MCP server with one knowledge-proposal write

The app hosts an MCP endpoint at `/mcp` (Streamable HTTP, stateless) for external AI clients and humans. It exposes projects, tasks, the board snapshot, queue state, runs and events, agents, loop status, task transitions, metrics and active project knowledge. Every tool is read-only except `knowledge.propose`, which can only create a **Proposed** knowledge entry for human curation; it can never activate or approve anything. There is **no** create-task, update-task, delete, approve, reject, start, pause, resume, stop, retry, merge or loop-control tool; the supervisor remains the only writer of task, run and project state.

Configure `Atrium__Mcp__Token` with at least 24 characters for remote clients, or leave it unset for loopback-only local use. Client examples for OpenCode V2, Claude Code and Codex, the full tool catalog, auth boundary, limits and limitations are in [`docs/MCP.md`](docs/MCP.md).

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
  KNOWLEDGE.md                 project/role knowledge, approval, caps, citations and config
  SUPERVISOR_LOOP.md           authoritative claim→run→verify→review loop, states, budgets and gates
  TEAMS.md                     project teams, team-scoped roles and the read-only AI role assistant
  CHECKOUT_SYNC.md             review preflight, shared-checkout sync/auto-sync repair and no-progress recovery
  TESTING.md                   test inventory and policy
  LOCALIZATION.md              EN/CS language modes, switcher, persistence and agent output
  UI_POLISH.md                 palette, type scale and office canvas contract
```

## Roadmap

- **M0 — skeleton** (done): solution, Blazor shell, Postgres, seed, board, office canvas, CI.
- **M1 — live observer**: OpenCode session discovery, event stream, real tool calls, reconnect.
- **M2 — supervisor** (done): queue claim, worktree per task, run, verify, retry, budgets, stop gates and lease recovery.
- **M3 — review gate** (done): read-only reviewer, structured verdict, human approve/reject, local merge into the default branch, worktree pruning and rejection feedback.
- **M4 — budgets and safety**: per-task budget caps, sandbox, kill-switch hardening.
- **M5 — operations**: account foundation and cookie auth boundary (done), runs replay, notifications, project permissions, remote PR/CI merge policy, Docker/Holly deployment.

## Design credit

The interaction idea — an office where agents sit at desks and the room is the status board — is inspired by [My Virtual Office](https://github.com/eliautobot/my-virtual-office). AgentAtrium is an independent implementation; it does not copy My Virtual Office code or assets. My Virtual Office is AGPL-3.0; AgentAtrium is MIT.

## Third-party art

The office floors, rugs, furniture and windows are composed from the purchased **Cozy Office &
Workplace** pack by **Coppercrumb**. The pack is credited in
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and recorded in
[docs/ASSET_LICENCES.md](docs/ASSET_LICENCES.md); the raw pack is not redistributed.

## License

MIT for the AgentAtrium code and original art. See [LICENSE](LICENSE). Third-party art is covered by
the notices above.
