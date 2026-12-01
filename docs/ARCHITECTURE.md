# AgentAtrium — architecture

## 1. System context

```
┌─────────────────────────────┐         ┌──────────────────────────────┐
│  Browser                    │         │  OpenCode server             │
│  Blazor Server circuit      │         │  sessions, tools, models,    │
│  PixiJS office canvas       │         │  permissions, event stream   │
└──────────────┬──────────────┘         └──────────────┬───────────────┘
               │ SignalR / HTTP                          │ HTTP + SSE
               ▼                                         ▼
┌───────────────────────────────────────────────────────────────────────┐
│  AgentAtrium.Web (ASP.NET Core, Blazor Server)                        │
│  ├─ DashboardService        read model for board + office             │
│  ├─ SupervisorWorker        BackgroundService                         │
│  ├─ OpenCodeClient          typed HTTP + event adapter                │
│  └─ DatabaseInitializer     migrations + seed                         │
└──────────────┬────────────────────────────────────────────────────────┘
               │ EF Core / Dapper
               ▼
┌─────────────────────────────┐
│  PostgreSQL 17              │
│  projects, roles, agents    │
│  tasks, runs, events        │
│  approvals, budgets         │
└─────────────────────────────┘
```

## 2. Components

| Project | Responsibility | Must not |
|---|---|---|
| `AgentAtrium.Core` | Domain entities, enums, state machines, OpenCode contracts | Reference infrastructure or ASP.NET |
| `AgentAtrium.Infrastructure` | EF Core `DbContext`, migrations, seed, OpenCode HTTP client, database initializer | Contain UI or supervisor loop policy |
| `AgentAtrium.Supervisor` | Supervisor state and background worker; later the claim/run/verify loop | Contain Razor components |
| `AgentAtrium.Web` | Blazor Server UI, dashboard read model, DI composition, HTTP endpoints | Bypass the domain state machines |
| `web/` | Tailwind input and PixiJS office | Contain business rules |

The first version is a modular monolith. The supervisor runs in the web process so the dashboard can observe it directly. M2 can split it into a separate worker without changing the domain or the database.

## 3. Runtime flow

### 3.1 Dashboard read

1. The Blazor page calls `DashboardService.GetSnapshotAsync`.
2. The service asks `IOpenCodeClient` for health and active sessions.
3. It queries Postgres for the project, agent instances and tasks.
4. If Postgres is unavailable, it returns a clearly marked demo snapshot.
5. The page renders board and office from the same snapshot.

The read path never mutates agent state.

### 3.2 Supervisor write (M2)

1. `SupervisorWorker` claims a ready task with `FOR UPDATE SKIP LOCKED`.
2. It creates a git worktree and an OpenCode session.
3. It persists a `Run` and streams `RunEvent` rows.
4. It verifies the worktree and asks a reviewer session for a verdict.
5. It advances the task through the state machine.
6. It releases the lease or records the stop reason.

### 3.3 Event projection

OpenCode events are normalized into a small vocabulary:

| OpenCode signal | AgentAtrium state |
|---|---|
| session created | `Starting` |
| execution started / text streaming | `Working` |
| reasoning / thinking part | `Thinking` |
| tool start | `Working` + current tool |
| permission requested | `WaitingForApproval` + `Approval` row |
| execution idle with success | `Done` (run `Succeeded`) |
| execution idle with error | `Error` (run `Failed`) |
| usage update | cost/token counters |
| stream disconnected | `Offline` until resync |

Unknown events are stored raw and ignored by the projection. This keeps a new OpenCode release from breaking the dashboard.

## 4. Key decisions

### ADR-001: Blazor Server, not Blazor WASM

The supervisor and the UI share a process, a DI container and a live in-memory state. Blazor Server gives real-time updates over the existing circuit without building a second API. The cost is a persistent connection and sticky sessions at scale; that is acceptable for a self-hosted tool.

Revisit when the app needs a public multi-tenant deployment or a large number of concurrent viewers. The API surface can stay; a WASM or React client can be added later.

### ADR-002: PostgreSQL from day one

The supervisor needs a durable queue, leases, run history, event logs and budgets. `SELECT ... FOR UPDATE SKIP LOCKED` is the right primitive. SQLite would work for a single user but forces a migration exactly when concurrency appears.

### ADR-003: OpenCode is the runtime, not a dependency to wrap

AgentAtrium does not import the OpenCode SDK into .NET. It speaks HTTP and SSE. This keeps the runtime replaceable and avoids a Node sidecar. The trade-off is that API changes must be handled in one adapter.

### ADR-004: PixiJS island inside Blazor

The board is ordinary Razor components. The office is a TypeScript module that receives a JSON snapshot and draws it with PixiJS. Blazor owns navigation, selection and details; the canvas owns only pixels. This avoids a full SPA and keeps the canvas replaceable.

### ADR-005: One worktree per run

Coding agents write files. Two agents in one checkout corrupt each other. Every run gets `atrium/<task-id>` in a dedicated worktree. The worktree is kept after a failure for inspection and removed after a merge.

### ADR-006: The loop is not a prompt

A prompt like "keep going until the tasks are done" is not a loop. It cannot enforce budgets, recover from a crash, verify output or stop reliably. The outer loop lives in `SupervisorWorker`; the agent only owns the inner task.

## 5. Failure modes

| Failure | Behaviour |
|---|---|
| PostgreSQL down | App starts, dashboard uses demo data, banner explains why |
| OpenCode down | Dashboard shows offline; supervisor refuses to claim work |
| SSE disconnect | Reconnect with backoff; resync sessions from the API; no duplicate runs |
| Session timeout | Run marked `TimedOut`; task returns to `Ready` or `Blocked` |
| Permission denied | Run waits; approval card is surfaced; no silent retry |
| Budget exhausted | Supervisor stops; reason persisted; UI shows the stop reason |
| Agent edits outside the worktree | Permission policy and sandbox deny it; incident logged |
| Reviewer rejects twice | Task `Blocked`; human decides |

## 6. Security boundaries

- The app controls shell-capable agents. Treat it as an admin surface.
- No public exposure without authentication. First deployment is local/LAN behind a reverse proxy with auth.
- Provider credentials live in OpenCode. The app never reads or displays them.
- Run worktrees are isolated from the main checkout. A later milestone adds a container per run.
- Merge, deploy, delete and secret access require an explicit policy and, by default, a human approval.

## 7. Deployment

Local:

```bash
docker compose up -d --wait db
dotnet run --project src/AgentAtrium.Web
```

Holly (later): a Komodo stack with the web image, PostgreSQL and a mounted OpenCode configuration. The app stays behind Traefik and auth. The supervisor runs as the same container or a second worker container sharing the database.

## 8. What is intentionally missing

- Authentication and multi-user roles.
- A separate worker process.
- Testcontainers integration tests.
- OpenCode session creation and the live event pump.
- The supervisor claim/verify loop.
- Budget enforcement.
- 3D, office editor, furniture catalog and pets.
