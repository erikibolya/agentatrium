# AgentAtrium workers (cluster fabric)

AgentAtrium is the control plane. A **worker** is any computer that can run project work with its own local repository and its own OpenCode. The model is the same one RedLine uses: the server owns tasks, leases and review policy; the worker owns the checkout, OpenCode session and git operations.

```
                    Atrium server (Holly or any host)
                    ├─ PostgreSQL: projects, tasks, runs, reviews
                    ├─ worker registry: tokens, presence, repositories
                    └─ board / office / runs / workers UI
                              ▲
                              │ HTTPS, worker token, heartbeat
          ┌───────────────────┼───────────────────┐
          │                   │                   │
     erik-pc              colleague-pc        holly-worker
     local repo           local repo          local repo
     local OpenCode       local OpenCode      local OpenCode
```

A logical Atrium agent (Milo, Aria, Nova) is a project-scoped identity. A run creates an OpenCode session on the worker assigned to that agent/project, titled with the agent name and task title. The Atrium run persists the worker id and OpenCode session id, so the UI can show where it ran.

## Current slices: registry, presence and OpenCode execution

The first slice adds:

- `Workers` table: one row per machine, one unique name, a SHA-256 token hash and the last reported repositories.
- `POST /api/workers` creates a worker and returns its raw token **once**. Only the hash is stored.
- `GET /api/workers` lists workers with online/offline state and reported repositories.
- `POST /api/workers/{id}/revoke` revokes a token; the worker's next heartbeat is 401.
- `POST /api/worker/heartbeat` (Bearer token) updates machine/OS/version, repositories, path mappings and `LastSeenAt`. A worker is online for 180 seconds after the last heartbeat.
- `GET /api/worker/me` (Bearer token) reads the caller's worker without changing presence.
- `/workers` displays the registry and lets the operator create/revoke tokens.
- `AgentAtrium.Worker` is a Windows tray app. It stores server URL, token, repository root, OpenCode URL, path mappings and heartbeat interval, scans direct child git repositories and heartbeats every 30 seconds.

The execution slice adds:

- `Project.DefaultWorkerId` and an optional `AgentInstance.WorkerId` override, editable in `/settings`.
- `Run.WorkerId`. The server selects `agent.WorkerId ?? project.DefaultWorkerId`; a null value keeps the run on the server-local OpenCode.
- A durable `WorkerCommands` queue. The server enqueues OpenCode calls; the worker polls `POST /api/worker/commands/next`, executes them against its local OpenCode and posts the result to `/api/worker/commands/{id}/complete`.
- `WorkerOpenCodeRouter` implements `IOpenCodeRunApi`. For a run with a worker it routes session creation and all session calls through the command queue and caches the `session -> worker` mapping; otherwise it calls the server-local OpenCode.
- Path mappings (`server prefix -> local prefix`) are reported by the worker. The server renders the builder and reviewer prompts with the worker-local worktree/repository/evidence paths; the worker maps the session directory before calling its OpenCode.
- The worker runs a command loop alongside the heartbeat. The server extends command leases from the periodic heartbeat, so a long `wait` stays alive; a dead worker's lease expires and the server request fails.

The server still owns git: it creates the worktree, runs verify, commits, checks the reviewer's read-only state, merges and prunes. A worker must see the worktree through a shared mount (for example `/mnt/user/Development` mapped to `Z:\`); the tray settings have one server/local prefix pair. A worker-owned local checkout and worker-side git/merge are the next slice.

## Tray app

Build and run:

```powershell
dotnet run --project src/AgentAtrium.Worker
```

Settings are stored at `%APPDATA%\AgentAtrium\worker.json`. The token is currently stored in the user's profile file; it is revocable and is never logged. A later slice can move it to DPAPI/Windows Credential Manager.

The tray menu shows `Online`/`Error`, the last heartbeat, the reported repositories, the active command, **Send heartbeat now**, **Settings…**, **Open Atrium** and **Exit**. Closing the settings window leaves the tray app running.

For a worker that runs on the same host as the server, leave the path mappings empty. For a Windows PC that sees the Holly share, use the **project's server `RepoPath` as the server prefix** — in the live preview that is `/workspace`, which is the same directory as `Z:\repos\AgentAtrium-preview` on the PC. Set `Server path prefix` to `/workspace` and `Local path prefix` to `Z:\repos\AgentAtrium-preview`; both must point at the same files. A standalone Holly worker can use `/workspace` or its host path, whichever the server stores.

## Token and security model

- The worker token is created in `/workers`; it is shown once and stored only as a SHA-256 hash.
- Worker endpoints require `Authorization: Bearer <token>`.
- A revoked token is rejected immediately.
- The registry API is an unauthenticated local/LAN surface until the M5 auth boundary, like the loop and review APIs. Do not expose it publicly before M5.
- The token identifies the machine, not a human. A worker can only report its own presence/repositories; it cannot create claims or read other workers.
- Repositories are worker-local paths. The server stores them for display and future routing; the server never uses them as its own filesystem path.

## Next slices

1. **Worker-owned worktree.** Move worktree creation, commit, verify, merge and prune to the worker so it can use a local checkout that is not mounted on the server. The server keeps the queue/run/review authority and exchanges typed commands; the worker reports commit/diff/verify evidence. This removes the shared-filesystem requirement.
2. **Claims and leases.** Let a worker claim task work directly (`next`/heartbeat/release) instead of only receiving OpenCode commands; the server caps concurrency and keeps one branch owner.
3. **Live activity.** Add a worker activity endpoint with the last step/log lines and a live session transcript in the run page.
4. **Assignment UI.** The current `/settings` selects one worker for a project and an optional override per agent. Add online/repo matching and fallback when the assigned worker is offline.
5. **Tray packaging.** Installer/autostart, Windows service mode for headless PCs, update check and a dedicated OpenCode-server setting.

## Why this shape

The current single-node preview runs the supervisor and OpenCode in one Holly stack. That is useful for development, but it cannot use a PC's authenticated OpenCode. The first execution slice keeps the deterministic server-side loop, git and review policy, and moves only the OpenCode session runtime to the selected worker. The next slice moves the repository worktree itself so a worker can use a completely local checkout.

RedLine's bridge is the reference for the operational contract: server authority, worker-initiated calls, heartbeat/lease, per-project device assignment and a visible online/offline status. AgentAtrium keeps its own task/review model and does not reuse RedLine code.
