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

## Current slice: registry and presence

This branch adds the first piece:

- `Workers` table: one row per machine, one unique name, a SHA-256 token hash and the last reported repositories.
- `POST /api/workers` creates a worker and returns its raw token **once**. Only the hash is stored.
- `GET /api/workers` lists workers with online/offline state and reported repositories.
- `POST /api/workers/{id}/revoke` revokes a token; the worker's next heartbeat is 401.
- `POST /api/worker/heartbeat` (Bearer token) updates machine/OS/version, repositories and `LastSeenAt`. A worker is online for 180 seconds after the last heartbeat.
- `GET /api/worker/me` (Bearer token) reads the caller's worker without changing presence.
- `/workers` displays the registry and lets the operator create/revoke tokens.
- `AgentAtrium.Worker` is a Windows tray app. It stores server URL, token, repository root, OpenCode URL and heartbeat interval, scans direct child git repositories and heartbeats every 30 seconds.

This slice does **not** claim tasks, run OpenCode or merge. The tray app is deliberately honest: it reports presence and repositories only.

## Tray app

Build and run:

```powershell
dotnet run --project src/AgentAtrium.Worker
```

Settings are stored at `%APPDATA%\AgentAtrium\worker.json`. The token is currently stored in the user's profile file; it is revocable and is never logged. A later slice can move it to DPAPI/Windows Credential Manager.

The tray menu shows `Online`/`Error`, the last heartbeat, the reported repositories, **Send heartbeat now**, **Settings…**, **Open Atrium** and **Exit**. Closing the settings window leaves the tray app running.

## Token and security model

- The worker token is created in `/workers`; it is shown once and stored only as a SHA-256 hash.
- Worker endpoints require `Authorization: Bearer <token>`.
- A revoked token is rejected immediately.
- The registry API is an unauthenticated local/LAN surface until the M5 auth boundary, like the loop and review APIs. Do not expose it publicly before M5.
- The token identifies the machine, not a human. A worker can only report its own presence/repositories; it cannot create claims or read other workers.
- Repositories are worker-local paths. The server stores them for display and future routing; the server never uses them as its own filesystem path.

## Next slices

1. **Claims and remote builder.** Add worker assignment (`Project.DefaultWorkerId`, optional `AgentInstance.WorkerId`), `POST /api/worker/next`, claim lease/heartbeat/release, and a worker-side run pipeline. The worker reports events, commit, diff, verify output and summary; the server persists the run and lifecycle.
2. **Remote review and merge.** The reviewer session runs on the same worker in the retained worktree. The server applies the approved/rejected/error policy and asks the worker to merge/prune. A merge conflict is reported as `ReviewMergeFailed`.
3. **Live activity.** `GET /api/workers/activity` with the last step/log lines, like RedLine's `/agent` view; the run page shows the worker and a live transcript.
4. **Assignment UI.** Pick the default worker per project and optionally pin an agent (Milo on `erik-pc`, Aria on `holly-worker`). Fallback goes only to an online worker that reported the repository.
5. **Tray packaging.** Installer/autostart, Windows service mode for headless PCs, update check and a dedicated OpenCode-server setting.

## Why this shape

The current single-node preview runs the supervisor and OpenCode in one Holly stack. That is useful for development, but it cannot use a PC's local checkout or its authenticated OpenCode. The worker fabric keeps the existing deterministic server-side loop and review policy while moving the repository/OpenCode half to the machine that owns it.

RedLine's bridge is the reference for the operational contract: server authority, worker-initiated calls, heartbeat/lease, per-project device assignment and a visible online/offline status. AgentAtrium keeps its own task/review model and does not reuse RedLine code.
