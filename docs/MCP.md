# Atrium MCP server — read-only reads plus one deliberate knowledge proposal

AgentAtrium exposes its persisted state to external AI clients and humans through a Model Context
Protocol server. It is not a general control surface: the supervisor is the only writer of task,
run, project and loop state. The one deliberate exception is `knowledge.propose`, which can only
create a **Proposed** knowledge entry for human curation; it can never activate, approve or reject
anything.

The endpoint is app-hosted, so it reuses the running `AgentAtrium.Web` process, the existing
LAN/VPN boundary and the same read services as the board, office, run history and project pages.

## 1. Transport and endpoint

| Item | Value |
|---|---|
| Transport | MCP **Streamable HTTP**, stateless |
| Default path | `/mcp` (`Atrium:Mcp:Path`) |
| Server name | `agentatrium-read-only` (`Atrium:Mcp:ServerName`) |
| Protocol versions | The official C# SDK's supported revisions, including `2025-11-25` and `2026-07-28` |
| Server-to-client messages | Not used; stateless mode has no sessions, subscriptions or unsolicited notifications |
| Legacy SSE | Not enabled |
| stdio | Not provided |

**Why app-hosted Streamable HTTP.** A remote AI client or a human on the LAN/VPN needs one stable
URL, not a process it launches locally. Hosting the endpoint in the web app keeps one deployment,
one database connection policy and one read model: the board, office, run pages and MCP tools
cannot drift. A separate stdio server would need its own process, configuration and database
access, and would not be reachable by remote clients.

The endpoint is mapped by `AddAtriumMcp` / `MapAtriumMcp` in
`src/AgentAtrium.Web/Mcp/AtriumMcpServiceCollectionExtensions.cs`. It is deliberately not a public
internet surface.

## 2. Authentication and the preview boundary

Authentication is checked **before** the MCP transport sees a request
(`AtriumMcpAuthenticationExtensions`).

| Configuration | Behaviour |
|---|---|
| `Atrium:Mcp:Token` / `Atrium__Mcp__Token` set | Every request must send `Authorization: Bearer <token>`. Comparison is constant-time. A missing or wrong token is `401` with `WWW-Authenticate: Bearer`. |
| No token, `AllowLoopbackWithoutToken=true` (default) | Only a **direct** loopback caller (`127.0.0.1`, `::1`) is accepted. The peer address is captured before forwarded headers, and a request that carries `X-Forwarded-For` or whose address was rewritten by the proxy is refused. This is the local development/preview boundary. |
| No token, `AllowLoopbackWithoutToken=false` | Every request is refused. |
| `Atrium:Mcp:Enabled=false` | The endpoint is not mapped and requests read `404`. |

A configured token must be at least **24 characters**; startup validation fails a shorter token.

Behind Traefik the app sees the proxy address, not the original client, so the loopback fallback is
not a remote-access strategy. Any deployment reached through the LAN/VPN proxy must configure a
token. The app has no OAuth server and does not implement MCP OAuth discovery; use the bearer token.

`Program.cs` registers `UseAtriumClientOrigin()` **before** `UseAtriumForwardedHeaders()`. The MCP
guard compares that pre-forwarded peer address and refuses the loopback fallback whenever the
address was rewritten or the request carries `X-Forwarded-For`. Without this, a container on the
trusted Traefik network could send `X-Forwarded-For: 127.0.0.1` and be treated as local when no
token is configured. A token, when set, ignores the address entirely and is the only credential.

The guard is also the authentication boundary for this machine surface: a caller it authorises
gets an authenticated principal, so the app-wide cookie gate and the endpoint `[Authorize]`
fallback admit it without a browser cookie. The configured path therefore must not overlap an app,
auth or framework route. `AtriumMcpOptions.Validate` refuses a path such as `/api`, `/office`,
`/office-preview`, `/` or `/_blazor` at startup; a machine credential must never stand in for the
cookie on a human surface. `ReservedAppPaths` lists every routable page's first segment, and
`AtriumMcpAuthTests.McpPathOverEveryRealPageRoute_IsRejectedAtStartup` re-derives that list from the
committed `@page` directives, so adding a page without reserving its route fails the suite.

Configuration example (never commit the token):

```bash
export Atrium__Mcp__Token='replace-with-at-least-24-characters'
export Atrium__Mcp__Enabled=true
export Atrium__Mcp__Path=/mcp
```

`appsettings.json` carries the non-secret defaults:

```json
{
  "Atrium": {
    "Mcp": {
      "Enabled": true,
      "Path": "/mcp",
      "AllowLoopbackWithoutToken": true,
      "ServerName": "agentatrium-read-only",
      "ServerVersion": "1.0.0"
    }
  }
}
```

The middleware reads options at startup. Rotating the token or changing the path requires an app
restart (the same process restart that applies other configuration changes).

## 3. Client configuration

All examples keep the token in an environment variable. The host is the existing LAN/VPN preview
host; replace it with your own deployment.

### OpenCode V2

OpenCode V2 configures MCP servers under `mcp.servers` and uses Streamable HTTP for `type: remote`.
Disable OAuth because Atrium uses a static bearer token.

```jsonc
{
  "$schema": "https://opencode.ai/config.json",
  "mcp": {
    "servers": {
      "atrium": {
        "type": "remote",
        "url": "https://agent-atrium.ibolya.cz/mcp",
        "oauth": false,
        "headers": {
          "Authorization": "Bearer {env:ATRIUM_MCP_TOKEN}"
        }
      }
    }
  }
}
```

Then export `ATRIUM_MCP_TOKEN` in the environment that starts OpenCode. `opencode mcp list` shows
the server as connected when the handshake succeeds.

### Claude Code

CLI form:

```bash
claude mcp add --transport http atrium https://agent-atrium.ibolya.cz/mcp \
  --header "Authorization: Bearer $ATRIUM_MCP_TOKEN"
```

Project-scoped `.mcp.json` form (the `${...}` expansion keeps the secret out of the file):

```json
{
  "mcpServers": {
    "atrium": {
      "type": "http",
      "url": "https://agent-atrium.ibolya.cz/mcp",
      "headers": {
        "Authorization": "Bearer ${ATRIUM_MCP_TOKEN}"
      }
    }
  }
}
```

### Codex

`~/.codex/config.toml` (or a trusted project `.codex/config.toml`):

```toml
[mcp_servers.atrium]
url = "https://agent-atrium.ibolya.cz/mcp"
bearer_token_env_var = "ATRIUM_MCP_TOKEN"
```

Codex sends the named environment variable as `Authorization: Bearer ...`.

## 4. Tool catalog

Every read tool is annotated with `readOnlyHint: true`, `destructiveHint: false` and
`idempotentHint: true`. `knowledge.propose` is the single exception: it is annotated
`readOnlyHint: false`, `destructiveHint: false` and `idempotentHint: true`. The catalog is closed;
unknown tool names are rejected.

| Tool | Reads or writes | Parameters |
|---|---|---|
| `atrium_list_projects` | Persisted projects | `includeArchived`, `limit`, `offset` |
| `atrium_get_project` | One project | `projectId` |
| `atrium_list_tasks` | Task summaries | `projectId?`, `status?`, `priority?`, `role?`, `parentTaskId?`, `search?`, `includeDone`, `limit`, `offset` |
| `atrium_get_task` | Task detail: acceptance, dependencies, dependents, work scope, recent runs | `taskId` |
| `atrium_get_board` | Same snapshot the board renders: active tasks, done tasks, goals, agents, loop, supervisor | `projectId?` |
| `atrium_get_queue` | Claimable, archived-project, backoff, dependency wait, scope wait, attempts exhausted, blocked, review and active tasks | `projectId`, `limit` |
| `atrium_list_runs` | Persisted runs | `projectId?`, `taskId?`, `agentId?`, `status?`, `since?`, `limit`, `offset` |
| `atrium_get_run` | One run, bounded recent events, review and decision evidence | `runId` |
| `atrium_list_run_events` | One run's event timeline | `runId`, `type?`, `limit`, `offset` |
| `atrium_list_agents` | Agent roster, state and current task | `projectId?`, `state?`, `search?`, `limit`, `offset` |
| `atrium_get_agent` | One agent | `agentId` |
| `atrium_get_loop` | Durable loop row, stop reason, deadline, this project's roster capacity and the process-wide supervisor pool | `projectId` |
| `atrium_list_task_transitions` | Persisted `task.transitioned`, `task.retried`, `task.delegated`, `task.reassigned` and `review.pending` events | `projectId?`, `since?`, `limit`, `offset` |
| `atrium_get_metrics` | The `/metrics` dashboard read model: throughput, durations, queue waits, per-role utilization, trends and the evidence-based hiring projection | `projectId?`, `roleId?`, `windowDays`, `timeZoneId?` |
| `knowledge.list` | Active project- or role-scoped knowledge only. Proposed, rejected, archived and superseded rows are excluded | `projectId`, `scope?`, `roleId?`, `limit`, `offset` |
| `knowledge.search` | Active knowledge only, full-text and trigram search | `projectId`, `query?`, `scope?`, `roleId?`, `limit`, `offset` |
| `knowledge.get` | One active knowledge entry. A proposed id reads as not found | `projectId`, `entryId` |
| `knowledge.propose` | **Writes one Proposed knowledge entry.** Never activates, approves or rejects | `projectId`, `scope`, `title`, `body`, `roleId?`, `tags?`, `source?` |

The four `knowledge.*` tools read and write the **curation ledger** (`KnowledgeEntries`,
`KnowledgeEntryVersions`, `KnowledgeEntryAudits`). They do not read or write the prompt-injection
spine (`KnowledgeDocuments`, `KnowledgeCitations`). The two lanes and their boundary are specified
in [KNOWLEDGE.md](KNOWLEDGE.md) §3; in particular, an active curation entry is not yet copied into
a prompt, and `knowledge.propose` cannot write a document.

The MCP surface remains **propose-only**. The supervisor's trusted Orchestrator auto-curator
([KNOWLEDGE.md](KNOWLEDGE.md) §6.4) is not an MCP tool: a client cannot invoke it, cannot name its
stable keys and cannot approve, reject, edit or disable active knowledge through MCP.

### Knowledge tool contract

- `knowledge.list` and `knowledge.search` return only the curation service's active set. A proposed,
  rejected, archived or superseded row is invisible to both. They are not the prompt builder's
  input; the prompt lane is separate.
- `knowledge.search` uses `KnowledgeCurationService.SearchAsync`: PostgreSQL full-text
  (`SearchVector` + `websearch_to_tsquery('simple')`), `NormalizedTitle ILIKE` and, when `pg_trgm`
  is available, trigram title similarity at 0.3. It does **not** call the embedding provider.
- `knowledge.get` uses `GetActiveAsync`; an id that exists only as Proposed, Archived or Superseded
  is reported as not found.
- `knowledge.propose` maps its parameters to `KnowledgeProposeRequest`:
  - `projectId` selects the project and is checked before any write;
  - `scope` is `Project` or `Role`;
  - `roleId` is required for `Role` and rejected for `Project`;
  - `title` is at most 200 characters, `body` at most 20 000 characters after Markdown
    sanitization, and `tags` at most 32 entries of 64 characters;
  - `title`, `body` and `tags` pass the same `KnowledgeSecretScanner` and `KnowledgeContent`
    sanitization rules as the human curation API;
  - `source` is `Manual` (default), `Task`, `Run`, `Import` or `System`; any other label is
    recorded as a machine-source (`System`) proposal.
- The stored row always has `Status=Proposed` and author `agent:mcp`. The tool has no approve,
  reject, edit, pin, archive or supersede parameter. Repeating an identical proposal is idempotent;
  a changed body under the same title becomes a revision proposal, still Proposed. For `Role`
  scope, any existing Active/Proposed entry for that project + role is the revision target, even
  when its title differs.
- The proposal appears in the curation inbox (`GET /api/knowledge/{projectId}/inbox`) for a human
  decision. A role entry needs an administrator or a project member with `CanReview`; a project
  entry needs an administrator or the project owner and may never be self-approved. The same
  matrix is in [KNOWLEDGE.md](KNOWLEDGE.md) §6.1.

Resources:

| Resource | Reads |
|---|---|
| `atrium://read-only` | The read-only guarantee and catalog |
| `atrium://projects` | All active and archived projects |
| `atrium://projects/{projectId}` | One project |

### Filters and ordering

- Task status accepts `Backlog`, `Ready`, `Running`, `Review`, `Blocked`, `Done`, `Cancelled`.
  `includeDone=false` hides `Done` and `Cancelled`.
- Priority is `1` (highest) through `5`.
- `search` is a case-insensitive AND search over title, description, acceptance criteria, role and
  parent goal title. Terms are capped at eight.
- Tasks are ordered by priority, then creation time, then id — the same order the queue claims.
- Runs are newest first. Transition events are newest first.
- The board's active set is the same `TaskSearch.ActiveTasks` set the board renders; the done set is
  `Done` or `Cancelled`, matching the board's Done tab.

### Pagination and limits

- All paged tools accept `limit` and `offset`.
- Maximum `limit` is **200**. A value `<= 0` uses the tool default (50, or 100 for run events and
  queue categories). A negative offset becomes 0.
- Pages include `total`, `limit`, `offset` and `hasMore`, so an empty page can be distinguished from
  an empty project.
- The board snapshot and metrics are not paged; they are bounded by the project's persisted data
  and the requested window.
- `atrium_get_run` returns at most the 200 most recent events; use `atrium_list_run_events` for a
  complete paged timeline.
- Task detail includes at most 20 recent runs.
- Queue categories are individually capped by `limit`; the counts cover the full set.
- `atrium_get_loop` reports `projectCapacity` (this project's eligible roster, the same
  `projectCapacity` the loop API and panel show) and `poolCapacity` (the process-wide supervisor
  pool, which can span several projects). `maxConcurrentRuns` is the legacy name for
  `poolCapacity`; it keeps its old process-wide value so existing clients are not broken. A caller
  asking how many runs one project can start must read `projectCapacity`, never the pool.
- `atrium_get_queue` mirrors the claim predicate. `projectArchived` is `true` for an archived
  project, `readyCount` and `claimableCount` are then both `0`, and persisted `Ready` rows that
  would otherwise be claimable appear under `archived` with a wait reason instead of `claimable`.
  The read model and the authoritative `CountReadyAsync` therefore agree in every project state.

## 5. Errors

| Situation | Response |
|---|---|
| Missing/wrong bearer token | HTTP `401`, JSON `{ "error": "unauthorized", ... }`, before MCP |
| Unknown MCP tool | JSON-RPC error / tool error; no general mutation route exists (the only write is `knowledge.propose`) |
| Unknown project, task, run or agent id | MCP tool error: `Project '<id>' was not found.` |
| Metrics when no project exists | MCP tool error: `No project exists, so there are no metrics to read.` |
| Invalid status, priority or window | MCP tool error naming the valid values/bounds |
| `knowledge.propose` with a missing role id, a project scope plus role id, an over-limit title/body/tag, a missing title/body or a secret-bearing field | MCP tool error; no row is written |
| `knowledge.get` with an id that exists only as Proposed, Archived or Superseded | MCP tool error: the entry was not found or is not active |
| `knowledge.propose` with an unknown `source` label | Accepted and stored as `System`, not an error |
| Empty database | Empty pages and an empty board, not invented demo data |

The server never returns a fabricated success. There is no write result to fabricate.

## 6. Write guarantee

- The tool catalog is exactly the 18 methods on `AtriumMcpTools`. Seventeen are read-only. The only
  write is `knowledge.propose`, which stores a Proposed entry and has no route to activation,
  approval, rejection, editing, pinning, archiving or superseding. It writes the curation tables
  only; it cannot write `KnowledgeDocuments`, `KnowledgeCitations`, a task, a run or a project.
- There is no create-task, update-task, delete, approve, reject, start, pause, resume, stop, retry,
  merge, archive, restore or loop-control tool.
- `McpCatalogTests.ToolCatalog_IsExactlyTheReadOnlyAllowlist`,
  `McpCatalogTests.ToolCatalog_HasNoMutationOrControlVerbExceptTheDeliberateProposal` and
  `McpCatalogTests.ToolType_DependsOnlyOnReadServicesAndTheCurationProposalService` fail if a second
  write tool or an unexpected service dependency is added.
- Every read query service uses `AsNoTracking` and has no `SaveChanges` path. `knowledge.list`,
  `knowledge.search` and `knowledge.get` use the active-only curation reads; they never expose a
  proposed row.
- `atrium_get_loop` uses `ProjectLoopStore.GetAsync`, not `GetOrCreateAsync`. A project with no loop
  row reads as `Stopped` and **no row is written**;
  `McpServerTests.AgentsAndLoop_ReadPersistedState_AndCreatingNoLoopRowWritesNothing` proves the
  `ProjectLoops` table is still empty after the read.
- The supervisor remains the only writer of task, run, project and loop state. MCP tools cannot
  claim, release, requeue, block, start a run, approve a review or change a project.
- A read-only database role is not required for the read surface because the tool layer and the
  closed catalog enforce it. The propose exception writes only the knowledge tables through the
  same curation service a human uses; it cannot touch task, run or project tables.
- Post-run extraction is **not** an MCP tool. It is a deterministic, configuration-gated service
  inside the supervisor that creates Proposed rows from successful runs and reviewer verdicts. It
  also never activates anything.

## 7. Secret and data exposure

The MCP DTOs deliberately exclude:

- worker tokens and token hashes, worker path mappings and worker commands;
- role system prompts and permission JSON;
- OpenCode/provider passwords, URLs with credentials and OpenCode session ids;
- run prompt text, usage JSON, raw verify stdout/stderr and worktree paths;
- review reviewer session ids.

Persisted event payloads are parsed as JSON, sensitive keys (`token`, `secret`, `password`,
`authorization`, `apiKey`, `credential`, `privateKey`, `sessionId`, …) are replaced with
`[redacted]`, string values are scrubbed for bearer/assignment patterns, and the payload is bounded
to 4 KB. Free-text task descriptions, acceptance criteria and summaries are persisted user content;
they are returned as written and could themselves contain a secret if an author put one there.
Atrium does not add credentials to them.

`atrium_get_project` includes the repository path because it is project metadata, not a credential.
Omit that field in a client if your deployment treats local paths as sensitive.

## 8. Metrics

`atrium_get_metrics` does not define its own metrics. It maps its arguments to a
`MetricsQuery` and calls the same `IMetricsService` the `/metrics` page uses, then returns the
existing `MetricsDashboard` read model. Definitions, thresholds, trends, hiring evidence and
limitations live in [METRICS.md](METRICS.md); there is deliberately no second formula table here.

- `windowDays` is an **inclusive** number of local days ending today, mapped to the service's
  `Custom` preset (`MetricsPeriodPreset.Custom`). The default is 7 days; the bound is 1–365.
- `timeZoneId` sets where those day boundaries fall, using the same IANA/Windows resolution as the
  page. The default is UTC, and the response's `range` records the exact resolved instants.
- `roleId` scopes the dashboard to one role, exactly like the page's role filter.
- `projectId` selects the project. Omitted, the service uses the default active project. A project
  with no work returns the dashboard's honest `emptyReason` and zero counts.
- With no project at all the tool returns a typed error instead of an invented empty dashboard.

Because the tool returns the dashboard object, a client sees the same `summary`, `roles`, trend
series and `hiring` recommendations the page renders. `McpServerTests.Metrics_MatchTheMetricsDashboardForTheSameWindow`
asserts that equality for the same project and window.

## 9. Deployment and operations

- Keep the app behind the existing LAN/VPN reverse proxy. Do not publish `/mcp` publicly without an
  auth boundary; the bearer token is the boundary for remote clients.
- Set `Atrium__Mcp__Token` from a secret store or environment file. Do not put it in
  `appsettings.json` or the repository.
- Open `/mcp` only over HTTPS through the proxy. The endpoint sends `Cache-Control: no-store`.
- No CORS policy is enabled. Non-browser MCP clients do not need it; a browser client would need a
  deliberate, restrictive CORS policy first.
- Stateless mode means no `Mcp-Session-Id`, no GET stream and no resource subscriptions. This is
  intentional for a read-only, horizontally-safe surface.
- If the endpoint must be unavailable, set `Atrium__Mcp__Enabled=false` and restart; the route is not
  mapped.
- Reference deployments can pass `Atrium__Mcp__Token` through the preview/Komodo environment. The
  token is not baked into the image.

## 10. Tests

| What | Test |
|---|---|
| Closed catalog, one deliberate write exception and read-only service dependencies | `McpCatalogTests` |
| Bearer exact-match, loopback-only fallback, forwarded-request refusal and short-token refusal | `AtriumMcpAuthTests` (`SpoofedForwardedLoopback_FromAProxyNetworkPeer_IsStillRefused`) |
| A machine path that overlaps an app or framework route is refused at startup | `AtriumMcpAuthTests.McpPathOverAnAppRoute_IsRejectedAtStartup` |
| Every real page route (derived from the `@page` directives, including `/office-preview`) is reserved and refused as the machine path | `AtriumMcpAuthTests.McpPathOverEveryRealPageRoute_IsRejectedAtStartup` |
| Real Streamable HTTP handshake, tools/list annotations and no general mutation tool | `McpServerTests.HandshakeAndToolsList_ExposeTheReadOnlyCatalog` |
| `knowledge.propose` schema, Proposed-only persistence and active-only knowledge reads | `McpServerTests.KnowledgePropose_IsTheOnlyWrite_AndAlwaysPersistsProposed` |
| Auth refusal before the transport | `McpServerTests.MissingOrWrongBearerToken_IsRefusedBeforeTheTransport` |
| Loopback preview boundary and forwarded-request refusal | `McpServerTests.NoTokenOnLoopback_UsesThePreviewBoundary`, `McpServerTests.NoTokenOnLoopback_RefusesAForwardedRequest` |
| Project/task filters (project, status, priority, role, parent, search), pagination and task detail | `McpServerTests.ProjectsAndTasks_ApplyFiltersSearchAndPagination` |
| Queue categories, stop reason, dependency/scope waits and the archived-project equality | `McpServerTests.Queue_GroupsClaimableAndWaitStates`, `McpServerTests.Queue_ForAnArchivedProject_ReportsNoClaimableRowsAndMatchesReadyCount` |
| Run filters, run/event pagination, secret exclusion and event redaction | `McpServerTests.Runs_ApplyFiltersAndScrubEventPayloads` |
| Agent roster/no secrets and loop read without creating a row | `McpServerTests.AgentsAndLoop_ReadPersistedState_AndCreatingNoLoopRowWritesNothing` |
| Persisted loop deadline and status | `McpServerTests.Loop_ReturnsPersistedStopReasonAndDeadline` |
| Persisted loop stop reason and detail | `McpServerTests.Loop_ReturnsThePersistedStopReasonAndDetail` |
| Persisted task transitions with a `since` filter | `McpServerTests.TaskTransitions_ReadThePersistedTimeline` |
| Board active/done/goals/agents/loop | `McpServerTests.Board_ExposesActiveDoneGoalsAgentsAndLoop` |
| Metrics reads the reused `IMetricsService` dashboard (throughput, durations, utilization, hiring) | `McpServerTests.Metrics_ReturnThroughputDurationsUtilizationAndHiring` |
| The MCP metrics read equals the `/metrics` dashboard for the same project and window | `McpServerTests.Metrics_MatchTheMetricsDashboardForTheSameWindow` |
| A project with no work reports an honest metrics empty state | `McpServerTests.Metrics_ReportAnHonestEmptyStateForAProjectWithNoWork` |
| Empty/no-data state | `McpServerTests.EmptyDatabase_ReturnsEmptyPagesAndAnEmptyBoard` |
| Resource listing and reads | `McpServerTests.Resources_ListAndReadTheReadOnlyGuaranteeAndProjects` |
| Unknown tool and unknown ids | `McpServerTests.UnknownToolAndUnknownIds_ReturnTypedErrorsWithoutWriting` |
| A real `ModelContextProtocol.Client.McpClient` against the endpoint | `McpServerTests.RealMcpClient_ListsToolsAndCallsAReadTool` |
