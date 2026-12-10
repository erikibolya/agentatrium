# AgentAtrium — agent notes

Read this first. It is the contract for every agent working in this repository.

## Product

AgentAtrium is a self-hosted operations floor for autonomous AI agents. OpenCode is the runtime. AgentAtrium owns roles, projects, tasks, runs, verification, budgets and the board/office views. The outer loop is a deterministic supervisor, not a prompt.

## Stack

- .NET 10, ASP.NET Core, Blazor Server
- Tailwind CSS 4, PixiJS 8
- PostgreSQL 17, EF Core 10, Dapper for queue claims
- OpenCode HTTP API + server-sent events
- xUnit

## Commands

```bash
# Build and test
dotnet build AgentAtrium.slnx
dotnet test AgentAtrium.slnx

# Local database
docker compose up -d --wait db

# Run the app
dotnet run --project src/AgentAtrium.Web

# Web assets (only after changing styles or the canvas)
npm ci --prefix web
npm run build --prefix web
```

## Architecture rules

- `AgentAtrium.Core` has no infrastructure or ASP.NET references.
- `AgentAtrium.Infrastructure` owns EF Core, migrations, seed and the OpenCode adapter.
- `AgentAtrium.Supervisor` owns the loop; it must not contain UI.
- `AgentAtrium.Web` composes the app and owns Razor components.
- The board and the office read the same snapshot. Never let the office invent state.
- The outer loop must be deterministic. Do not implement "keep going" as a prompt.
- One git worktree per task run. Never let two coding agents share a checkout.
- Knowledge is shared, project- and role-scoped state, not agent-private memory. Agents and MCP
  clients may only propose; a human activates, with one deliberate exception: the trusted
  **Orchestrator auto-curator** may maintain the four stable guideline documents
  (`project-guidelines`, `role-guidelines-programmer`, `role-guidelines-reviewer`,
  `role-guidelines-orchestrator`). It writes active documents only through its dedicated trusted
  path, with caps, secret scanning, stable-key supersede history and audit. Never let any other
  agent approve, reject, edit active knowledge or auto-activate a general proposal. See
  `docs/KNOWLEDGE.md` §6.4.

## Testing rules

- No feature without a test of its user-visible path and persisted state.
- No bug fix without a test that reproduces the bug on the old code.
- UI tests assert rendered text, classes or geometry, not just "the handler ran".
- Keep `docs/TESTING.md` up to date.
- Knowledge changes must prove project isolation and that a Proposed row never reaches an active
  read or an agent prompt.
- Run `dotnet build` and `dotnet test` before reporting done.

## Workflow

- The integration branch is `dev`; `main` is the release branch.
- Feature branches: `feat/<slug>`, fixes: `fix/<slug>`, docs: `docs/<slug>`, tests: `test/<slug>`, chores: `chore/<slug>`.
- Work in the assigned worktree under `D:/dev/AgentAtrium-worktrees/<slug>`.
- Do not edit the main checkout unless the orchestrator explicitly asks.
- Conventional commits: `feat:`, `fix:`, `docs:`, `test:`, `chore:`.
- Do not push, merge, rebase shared branches or change repository settings unless explicitly instructed.
- Merge into `dev` only after review and green CI. Merge into `main`, tag and release only with a human's explicit yes.

## Guardrails

- Never commit secrets, `.env` files, tokens or credentials.
- Do not run destructive commands outside the assigned worktree.
- Do not add a dependency without a short justification.
- If a task needs a schema, CI, auth or security change, flag it before doing it.
- If blocked or uncertain, stop and report; do not guess.
- The office is a skin. It must never show a state the board does not have.

## Read next

- `docs/DEVELOPMENT_LOOP.md` — roles, task cards, review verdicts.
- `docs/SPEC.md` — product behaviour and milestones.
- `docs/ARCHITECTURE.md` — components and decisions.
- `docs/KNOWLEDGE.md` — project/role knowledge, approval, caps, citations, extraction and config.
- `docs/MCP.md` — the MCP surface, including the knowledge proposal tool contract.
- `docs/TESTING.md` — test inventory and policy.
