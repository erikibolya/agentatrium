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
- `POST /api/workers/{id}/revoke` revokes a token and applies the command kill switch: the worker's next call is 401, its claims join the registry and refuse a revoked or absent worker, and its Pending commands are failed with `WorkerRevoked` so their waiters observe the revocation.
- `POST /api/worker/heartbeat` (Bearer token) updates machine/OS/version, repositories, path mappings and `LastSeenAt`. A worker is online for 180 seconds after the last heartbeat.
- `GET /api/worker/me` (Bearer token) reads the caller's worker without changing presence.
- `/workers` displays the registry and lets the operator create/revoke tokens.
- `AgentAtrium.Worker` is a Windows tray app. It stores server URL, token, repository root, OpenCode URL, path mappings and heartbeat interval, scans direct child git repositories and heartbeats every 30 seconds.

The execution slice adds:

- `Project.DefaultWorkerId` and an optional `AgentInstance.WorkerId` override, editable in `/settings`.
- `Run.WorkerId`. The server selects `agent.WorkerId ?? project.DefaultWorkerId`; a null value keeps the run on the server-local OpenCode.
- A durable `WorkerCommands` queue. The server enqueues OpenCode calls; the worker polls `POST /api/worker/commands/next`, executes them against its local OpenCode and posts the result to `/api/worker/commands/{id}/complete`.
- `WorkerOpenCodeRouter` implements `IOpenCodeRunApi`. For a run with a worker it routes session creation and all session calls through the command queue and persists the `session -> worker` owner and session kind in `OpenCodeSessionOwners`, so a restarted app keeps a worker-backed chat or review on its worker and lane instead of falling back to the local OpenCode; otherwise it calls the server-local OpenCode. A chat with no run is routed to `Project.DefaultWorkerId` when the project checkout is the session directory.
- Path mappings (`server prefix -> local prefix`) are reported by the worker. The server renders the builder and reviewer prompts with the worker-local worktree/repository/evidence paths; the worker maps the session directory before calling its OpenCode.
- The worker runs a command loop alongside the heartbeat. The server extends command leases from the periodic heartbeat, so a long `wait` stays alive; a dead worker's lease expires and the server request fails.

The worker-owned slice adds:

- `WorkerGitWorktreeService` implements `IWorktreeService` on the server. Every worktree call for a project with `DefaultWorkerId` (or a passed `Run.WorkerId`) is a typed command to that worker; projects without a worker keep the local service. The review merge guard reads the default-branch head with `git.resolveBranchHead` through this service, so it keys on the exact head the worker will merge into; a worker read failure fails the decision closed instead of skipping the repeated-merge cap. **Deployment order:** update the Windows worker before the server. An older worker reports the new kind as unknown, so the guard fails closed and the decision blocks until the worker is updated; it never falls back to a server-local clone.
- `WorktreeHandle.WorkerId` records which machine owns the checkout. All later calls (`IsDirty`, commit, diff, head, remove, merge, branch delete) route by that id, so a run stays on the machine that created it even if the project assignment changes.
- `WorkerCommandRunner` runs the verify/setup command on the worker that owns the run worktree. It also routes a worker-backed project's shared-checkout path (`Project.RepoPath`) to that project's default worker, so a project-level command such as the merge guard's `git rev-parse` never falls back to a server-local clone.
- The platform checkout sync uses the same bridge: `git.inspectCheckout` reads the worker-local
  integration checkout, `git.syncCheckout` merges its remote default and repairs auto-sync branches,
  and `forge.publishAutoSync`/`forge.supersedeAutoSync` push/close branches and open/close pull
  requests with the worker's own git credentials and authenticated `gh`. The server never opens the
  worker's repository path and never needs a local watchdog script.
- Typed git failures cross the worker boundary as a structured `WorkerCommandError`; the server rebuilds the `WorktreeException`, so `NothingToCommit` adoption, merge conflicts and stale/dirty-checkout safety keep their typed meaning instead of collapsing into `CommandFailed`.
- The worker executes `git.*` and `command.run` in `WorkerGitExecutor` using the same `GitWorktreeService` and `ProcessCommandRunner` as the server, after mapping the project paths.
- `Run.WorktreePath` stores the worker-local path. The server never opens it as a filesystem path; prompts are rendered with that path, and the worker maps it (or uses it as-is when there is no mapping).
- The project switcher on `/` reads `?project=<id>` and lists every persisted project, so a second project (for example `D:\dev\AgentAtrium`) can be selected without editing the database.

### Worker-owned live OpenCode projection

The board and office OpenCode card read the worker that owns the active run, never the app
container's server:

- `WorkerOpenCodeLiveService` sends the read-only `opencode.live` command to each worker with an
  active run. The worker runs `OpenCodeLiveProbe` against its own loopback OpenCode and returns
  health, active sessions, titles, directories, current tools, reasoning/waiting state and the
  fetch time in the board's existing live shape.
- The app caches a completed read briefly and serves a stale read immediately while the next
  bridge read runs in the background. A stale read carries `last seen <time> · refreshing` on the
  card, so it cannot read as a freshly live session; after the stale window the card reports that
  the worker has not answered yet. An unreachable worker is never replaced by the app's local
  OpenCode.
- The live probe has a 20 s worker deadline and a 25 s server ceiling. A busy OpenCode server can
  spend several seconds on `/api/info` and the per-session transcript reads; a missed deadline is
  shown as **live view delayed** with the last known sessions, not as an offline worker. Only a
  bridge that cannot answer at all is rendered as unreachable/offline.
- Completed `opencode.live` rows are pruned after five minutes (checked at most once a minute per
  worker). The live read is recurring telemetry, unlike a run's git/OpenCode commands, so it must
  not grow `WorkerCommands` for as long as a board is open.
- **Deployment order:** update the Windows worker to the build that understands `opencode.live`
  before relying on the worker card. An older worker reports the command kind as unknown; the card
  then honestly shows that worker as unreachable and does not fall back to the app container.

### Command lanes, deadlines and liveness

The worker never waits for a command to finish inside the poll loop. The loop claims the next
command as soon as the previous claim is handed to a lane, and each kind family executes on its own
bounded lane:

- `opencode.*` — starts at the configured width (`OpenCodeConcurrency`, eight by default) and then
  follows the server's lane capacity on every heartbeat, up to 64. The lane capacity is the
  active roster capped by the worker's effective hardware capacity, so a hire widens the lane but
  never past what the machine can serve. A smaller roster or an operator-lowered session cap
  narrows it again: only idle consumers retire, an executing command is never cancelled, and new
  claims respect the lower width as the excess consumers drain. A role with several agents can
  therefore run several sessions at once without raising a local setting. Session calls for one
  agent remain ordered by the supervisor; separate agents do not queue behind each other.
- `opencode.*` reviewer commands — one reserved slot (`OpenCodeReviewConcurrency`). The server
  marks every command of a review session with `reviewer: true` (create-session carries the
  explicit `OpenCodeSessionKind.Review`, later calls read it from the persisted session owner), so
  the reviewer lane never accepts builder work. A completed run's review therefore gets an
  OpenCode slot even when every run lane is busy and cannot hit its create-session deadline.
- `git.*` — one serial slot; a hung git operation cannot hold the OpenCode or verify lane.
- `command.run` — one slot for verify/setup; a long build only occupies this lane.
- `files.write` — one slot for intake attachments.
- `design.render` — one reserved slot for a worker-owned design render. A render builds the Web
  project and is CPU/RAM heavy, so it never occupies the git, verify or file lane.

Each lane has its own bounded queue (16 commands by default) and its own consumer tasks. The
heartbeat and the server's command-lease extension run independently of every lane, so a hung
command cannot stop presence or lease renewal.

The `opencode.*` width is a worker-side echo of the safe lane, not a second supervisor limit. The
supervisor still decides how many agents may run in parallel; the lane only has to be wide enough
not to serialize them. The worker heartbeat returns the number of agents on the server's active
roster capped by the worker's effective session capacity; the runtime compares it with the local
lane, starts consumers when the safe lane is larger, and retires idle consumers when it is smaller.
A hire therefore widens the live lane on the next heartbeat, without a restart; lowering the roster
or the operator cap narrows it the same way. 64 is the hard ceiling for one worker; a bigger
capacity registers another worker.

The configured width is the starting width, not a permanent floor: **OpenCode lanes (start)** in the
tray settings (or `OpenCodeConcurrency` in `%APPDATA%\AgentAtrium\worker.json`) is passed to the
runtime when the worker starts and applies on the next **Save & start**. The value is clamped to
1..64. Embedded hosts can pass `WorkerCommandRuntimeOptions` to `WorkerRuntime.StartAsync` or its
constructor; a worker with a smaller OpenCode box lowers the starting width there. The reported lane
width is visible in the tray status while the worker is running.

Every command also has an explicit deadline. `WorkerCommandTimeouts` in `AgentAtrium.Core` is the
single source of truth used by both the server waiters and the worker:

| Command | Deadline |
| --- | --- |
| `git.*` | 5 minutes (300 s) |
| `opencode.createSession`, `setAgent`, `messages`, `stats`, `diff`, `interrupt` | 2 minutes |
| `opencode.prompt` | 5 minutes |
| `opencode.wait` | payload deadline + 6 minutes, with a 1-minute floor |
| `command.run` | payload timeout + 5 minutes, or 6 hours when the payload timeout is infinite |
| `forge.*` | 5 minutes |
| `files.write` | 2 minutes |
| `design.render` | 15 minutes (project build plus every variant); the server waiter is 16 minutes |
| `worker.update` | 20 minutes (publish plus restart) |

### Worker-owned design render

Design Studio normally validates and renders on the server because the server owns the run
worktree. A worker-owned design run stores a worktree path that only exists on the worker, so the
server must not read it. The design render therefore follows the worktree:

- `Run.WorkerId == null` keeps the server-local path: `DesignRunService` reads the allowed-path
  diff and calls the shared `DesignRenderEngine` with the server worktree.
- A worker-owned run sends one typed `design.render` command through the durable worker bridge.
  The payload contains the project id, study id, server worktree path, adapter key, round, variant
  count, base ref/commit and the run/task ids. It carries no token, password or connection string;
  the path itself is not secret.
- The worker maps the server path through its existing `WorkerPathMapper`, reads the same
  `<base>...<commit>` allowed-path diff locally, and calls the **same** `DesignRenderEngine` and
  adapters the server uses. The design rules, manifest contract and security validator are never
  duplicated on the worker.
- The result carries success or the exact failure message, validation issues, the parsed manifest
  and every rendered variant (name, rationale, component path, HTML, CSS, byte counts and the
  SHA-256 content hash). The app verifies the hash and stores the bytes through its existing
  `IDesignArtifactStore`; artifacts, preview and review remain server-side. The worker needs no
  database or artifact store.
- A validation/rendering failure returns through the normal design failure path with the worker's
  exact message, restores the study to `BriefApproved` and lets the task retry. A transport,
  timeout or unavailable-worker error is an infrastructure failure, so the lifecycle requeues the
  task without spending an agent attempt.
- The worker renderer selects a runnable default: when `DesignIsolation` is empty it uses
  `bubblewrap` only on Linux with a configured pre-built `DesignRendererDllPath`, and otherwise
  process isolation with an isolated temp/home/profile environment (Windows workers have no
  bubblewrap namespace, and a worker without a pre-built renderer DLL cannot start the sandbox).
  Explicit `DesignIsolation=bubblewrap|docker|process` is honored as written. Process isolation
  always requires the explicit `DesignAllowUnsandboxedRenderer=true` opt-in, including when
  process isolation was selected automatically; without it the render fails with an actionable
  configuration error instead of running unsandboxed. Process mode resolves the Tailwind CLI from
  `DesignTailwindCliPath`, `DesignTailwindRoot`, the worktree, or a host/ancestor AgentAtrium
  checkout (so a fresh worktree with `web/src/app.css` but no `web/node_modules` still rebuilds
  Tailwind after `npm ci --prefix web` in the host checkout) and preserves `DesignNuGetCachePath`
  or the host NuGet package cache through `NUGET_PACKAGES`. `DesignRendererProjectPath` can point
  at a renderer project outside the worktree. The render budget is 14 minutes inside the
  15-minute command deadline. The server-side production sandbox remains unchanged.

**Deployment order:** update the Windows worker before the app. An older worker routes
`design.render` to its git executor, which fails with `Unknown git command 'design.render'`; the
design run then fails closed with that message instead of falling back to a server-local read.

Two longer deadlines belong to presence rather than one command. A running command's lease is
**10 minutes** (`WorkerCommandTimeouts.CommandLease`); the worker heartbeat renews it. A worker is
**offline after 180 seconds** without a heartbeat (`WorkerCommandTimeouts.WorkerOfflineAfter`). The
board marks it **stale** after a warning window derived from the worker's own reported heartbeat
interval: three intervals, with a 90-second floor for the default 30-second heartbeat
(`WorkerHealthPolicy.StaleAfterFor`). A worker configured to beat every 120 seconds is therefore
online between beats instead of being reported stale forever, and an interval whose window reaches
past the 180-second presence window simply has no stale band and goes straight to offline. The
heartbeat carries `HeartbeatSeconds`; an older worker that does not report it keeps the 90-second
default. Platform maintenance fails a pending command for an offline worker
(`WorkerCommandFailureReason.WorkerOffline`) and a running command whose lease expired
(`CommandLeaseExpired`), records the typed reason on the command and writes one
`worker-command.stale` audit row through the idempotent audit store. The server waiter then sees a
normal failed command instead of holding the queue behind a dead worker. This cleanup is in-process;
no local watchdog script is needed.

Every heartbeat also reports the worker binary's build commit (`BuildCommit`, the source-revision
tail of the assembly informational version) and app version. A plain version such as `1.0.0` is not
a commit and is reported as no commit. `/api/workers` and the `/workers` page show the commit and
heartbeat age, and the loop API/panel show the same health for every worker assigned to a project
(default or agent override) with `Online`, `Stale`, `Offline`, `NeverSeen` or `Revoked` state.

The platform also knows its own build commit (the Web assembly's informational version) and
compares every worker against it. CI passes the pushed commit as the image `SOURCE_COMMIT` build
argument because the Docker context excludes `.git`; the SDK then stamps the same
`AssemblyInformationalVersion` the worker gets from its checkout. The typed state is
`WorkerBuildState.Current`, `WorkerBuildState.Stale` or `WorkerBuildState.Unknown`; `Stale` means
both commits are known and differ, while `Unknown` covers an older worker without a commit and a
platform build without one. The API exposes `ExpectedBuildCommit`, `BuildState`,
`BuildDriftReason` and `IsStaleWorker`; the workers page and the loop panel render the same values
with a distinct `Stale build` badge.

### Platform-triggered worker update

A worker is a manually deployed binary, so the platform owns the update instead of a local watchdog
or scheduled script:

- Every heartbeat advertises `worker.update` only when the worker can resolve its own AgentAtrium
  source checkout: `updateSourcePath` from `worker.json`, or the first ancestor of the install
  directory that contains `src/AgentAtrium.Worker/AgentAtrium.Worker.csproj`. It never advertises
  the capability for a project repository. A worker that predates this feature has no capability
  and needs one manual update; after that the platform owns it.
- `POST /api/workers/{id}/update` enqueues one documented `worker.update` command and returns
  immediately. The payload carries the platform's `ExpectedCommit` and no source path; the worker
  builds its own checkout. The workers page exposes the same call as **Update worker** and reports
  the queued command.
- The request is refused with a typed reason: `RunsActive` for a `Starting`, `Running` or
  `WaitingForApproval` run, `RunsActive` for a task that is already claimed
  (`TaskItems.Status = Running` with a `ClaimedAgentId` resolving to this worker) even before its
  `Run` row and first bridge command exist, `RunsActive` for any other pending/running bridge
  command, `ReviewerSessionActive` for an OpenCode command marked `reviewer: true`,
  `UpdateAlreadyQueued`, `WorkerOffline`, `WorkerRevoked`, `WorkerNotFound`, or `UpdateUnsupported`
  when the worker did not advertise the capability. The checked task claim is the same worker
  resolution the queue uses (agent override, else the project default). `UpdateAlreadyQueued` also
  covers a scheduled update whose restart the worker has not yet confirmed with a heartbeat, so a
  second attempt cannot start a second applier beside the first.
- `UpdateAlreadyQueued` is also enforced in the database: a partial unique index allows at most one
  `Pending`/`Running` `worker.update` row per worker, so two concurrent requests cannot both queue a
  restart. The losing request gets the same typed refusal instead of a database error.
- The staging workspace is a sibling of the install directory:
  `<install-parent>/.<install-name>.update-<id>/` with `staging/`, `backup/`, `applier/`,
  `plan.json`, `applied.json` and `plan.log`. Keeping it beside the install is what guarantees the
  same volume, so the applier can use atomic directory moves; a directory under `%TEMP%` may live on
  another volume, where Windows refuses `Directory.Move`. A move that still fails falls back to a
  copy-and-delete, but the sibling layout is the normal path. If the copy fallback fails partway, the
  applier deletes the partial install before restoring the backup, and it never starts a directory
  whose restore did not complete; the backup stays on disk for manual recovery.
- The worker publishes `src/AgentAtrium.Worker/AgentAtrium.Worker.csproj` into `staging/` and reads
  the staged assembly's product version. If `ExpectedCommit` is set, the staged commit must exist
  and match it; otherwise the command fails before the old process is stopped and the operator syncs
  the checkout.
- Only after a successful publish does the worker write `plan.json` and spawn a detached applier.
  The applier is a copy of the **staged** build (`applier/AgentAtrium.Worker.exe --apply-update
  <plan>`), so it always understands the flag even when the install directory still holds an older
  binary. The applier waits for the old process, moves the install to `backup/`, swaps `staging/`
  into place and starts the new worker. On any failure it restores and starts the old build; a failed
  publish never starts the applier at all.
- The old worker is stopped by its process id only (`Process.Kill(entireProcessTree: false)`) after
  the graceful-exit wait expires. The applier is a child of the old worker, so a process-tree kill
  would include the calling applier; Windows rejects that with `Cannot be used to terminate a
  process tree containing the calling process` and leaves the old worker alive and the install
  locked. Killing only the old worker pid lets the applier continue to swap the staged build,
  start the new worker and wait for `applied.json`; the applier must never use a tree kill for the
  old worker.
- The new worker is started with `AGENTATRIUM_UPDATE_CONFIRMATION=<applied.json>` and writes that
  file only after the server accepts a heartbeat. The applier keeps `backup/` until the file reports
  the staged commit, so a build that starts and immediately crashes is rolled back instead of
  leaving a broken install. The worker card then flips from `Stale build` to `Build current`; the
  heartbeat is the authoritative confirmation. A leftover update workspace is removed by the next
  update attempt.

The worker settings (`%APPDATA%\AgentAtrium\worker.json`) accept `updateInstallDirectory`,
`updateSourcePath`, `updateDotnetPath` and `updateBuildConfiguration`; the install directory defaults
to the running worker's base directory and the source defaults to the ancestor walk described above.
These fields have no control in the tray Settings form, so **Save & start** merges the form's
connection fields onto the stored config and keeps them; a normal settings save never drops the
self-update paths. Edit `worker.json` directly (then restart the tray) to change them.
No local scheduled script or watchdog is required.

The update lane is separate from git, verify and OpenCode, so the publish cannot serialize project
work. The claim predicate refuses new task claims while a `worker.update` command is pending or
running, and `WorkerCommandService.EnqueueAsync` refuses every other bridge command with
`WorkerUpdateInProgressException`. The idle decision at enqueue time therefore cannot be undone by
a claimed task, a run, reviewer or chat session started during the build. The server still owns the
idle gate: do not rely on a local trigger to decide when it is safe to restart.

The idle check and the insert are one critical section. `WorkerUpdateService` runs both inside
`WorkerCommandService.GuardedAsync`, a PostgreSQL transaction-scoped advisory lock keyed by the
worker; every bridge enqueue takes the same lock. A prompt or reviewer command therefore either
commits before the idle check (which then refuses the update with `RunsActive`) or arrives after the
`worker.update` row (and is refused with `WorkerUpdateInProgressException`). It can never land in
the gap between the check and the insert. The partial unique index remains the cross-instance
backstop for two simultaneous update requests.

The guard also outlives the command. The worker completes `worker.update` as soon as the detached
applier is started, minutes before the applier stops the old process and the new build heartbeats.
Until a heartbeat arrives after that completion, the worker stays unavailable for new bridge work
and the claim predicate keeps refusing tasks; a command enqueued in that window could otherwise be
claimed by the process the applier is about to stop. The guard ends at the first heartbeat after the
completion, or after `WorkerCommandTimeouts.UpdateGuardWindow` (15 minutes) when the worker never
comes back, so a worker that fails to restart cannot block the board indefinitely.

When a deadline expires the worker cancels the executor's linked token, waits a short grace period
(5 seconds by default) and abandons an executor that ignores cancellation. It then posts
`CompleteCommandAsync` with `WorkerCommandResultRequest(false, null, "…timed out…")` using
`CancellationToken.None`, so the server records a failed command instead of timing out its own
waiter. A failed result post is swallowed into the tray status; the runtime stays `Online`, the
heartbeat continues and the next command is still claimed. `StopAsync` cancels every lane and
bounds the wait for a wedged executor (30 seconds), then disposes the client and executor when the
abandoned work actually ends.

A project whose `RepoPath` is a worker-local checkout does not need a shared mount and should have no server-prefix mapping. A worker that shares a Holly mount (the earlier preview setup) can keep the `/workspace` mapping for prompts; the worktree path the server stores is already worker-local.

Evidence capture for a worker-owned run is delegated to the worker: `files.prepareEvidence` creates the ignored `.agentatrium/evidence` folder and `files.captureEvidence` returns the manifest and accepted images as base64. The server copies them into its durable evidence store. The completion route accepts up to 64 MiB, so the ~33 MiB base64 JSON of the existing 25 MiB capture cap fits with almost two times margin instead of hitting Kestrel's 30,000,000-byte default. A result above 56 MiB or a body above the route limit is rejected with the typed `TooLarge` outcome, never a silent loss. The worker keeps its five-minute execution deadline while the server waits two extra minutes for the post, and the client's completion budget is five minutes.

Once the waiting caller has read a capture, the completed `WorkerCommands` row is compacted to a short receipt (path, file count and byte count). The evidence store is the only durable copy of the bytes, so the database does not retain a duplicate base64 snapshot. Terminal non-live command receipts are deleted after seven days by platform maintenance; project deletion removes terminal `files.write` and evidence receipts for the project's runs immediately. Ordinary git/OpenCode receipts stay as diagnostic history.

On Windows, a merge can succeed while prune fails with `Permission denied` because the local OpenCode server still holds the worktree directory for the builder or reviewer session. The decision records `merged=true` with `pruneError`; do not redo the merge. Close the session (or restart the local OpenCode server), then retry prune. A second retry after the first `git worktree remove` partially succeeded can report "is not a working tree" because git removed the registration before failing on the files; the folder can then be deleted manually. Closing the session before prune is the next fix.

## Hardware discovery and the effective session cap

A worker reports a hardware profile and the app never schedules more sessions than the machines
that run them can serve. The probe is cheap and bounded: it reads the runtime's logical core count,
the physical core count when the platform exposes it (`GetLogicalProcessorInformationEx` on Windows,
`/proc/cpuinfo` on Linux), total/available memory, the OS and architecture, and an optional NVIDIA
GPU through a two-second `nvidia-smi` query when the tool is present. It never benchmarks, never
blocks a heartbeat (the profile is cached and refreshed every 10 minutes), and never reports a GPU
the host did not name. On Windows the kernel32 call is a single cheap query, not WMI, so the real
worker host reports the same physical-core count the formula uses.

The recommended capacity is conservative and deliberately simple. The model runs through an API,
so one session is local CPU/RAM work (OpenCode, edits, git, builds and tests); the GPU is reported
for diagnostics and future local-inference adapters, but it is **not** part of this formula:

```
physical = profile.PhysicalCores                       // when reported
physical = ceil(profile.LogicalCores / 2)              // otherwise: assume SMT
cpuSlots = max(1, (physical - 1) * 2)                  // one core reserve, two API sessions/core
ramSource = AvailableRamBytes ?? TotalRamBytes
ramSlots = max(1, (ramSource - 4 GiB) / 1 GiB)         // keep 4 GiB reserve, 1 GiB/session
recommended = clamp(min(cpuSlots, ramSlots), 1, 12)
```

The one-core reserve and 1 GiB/session are enough because a session is mostly waiting on the
remote provider. The lightweight command lane stays at `CommandRunConcurrency = 1` and git at
`GitConcurrency = 1`; full test/verify suites have their own lane with a separate cap (below) so
they do not consume coding slots. The 4 GiB reserve absorbs a build/verify spike. If any of those
lanes are widened, revisit this formula. Two sessions per remaining physical core is deliberately
not 1:1 with cores; a slow provider only holds its slot longer. The GPU badge on the worker card
stays visible, but it never lowers the session count. A local inference worker needs a separate
adapter and formula; the shared default must not assume VRAM is consumed by API calls.

An operator can set a per-worker cap on `/workers`. The override may only **lower** the effective
cap: `effective = min(override, recommended)`. The page rejects a value above the recommendation
(with the allowed range in the message) instead of silently changing it. Both values and the formula
are shown on the worker card; clearing the override returns to the recommendation. A legacy row
with an override above the recommendation is clamped on the next heartbeat, so it cannot widen the
machine.

### Separate full-suite cap

The run/session cap answers how many coding runs may start. Full `dotnet test`/verify suites are a
second, independent limit because each one starts a build, a test host, a database and temp
tree; two to four suites is the recommended range on a shared worker, and **2** is the default —
never the hardware session maximum of 12. The value is shown on the worker card next to the session
capacity and has its own operator override (`WorkerTestSuiteCapacity`), persisted in
`Worker.TestSuiteCapacityOverride`/`EffectiveTestSuiteCapacity`. A `command.run` marked
`fullTestSuite` is routed to `WorkerCommandLane.TestSuite`, whose width follows that cap; lowering
the suite cap never reduces `OpenCodeLaneWidth` (the coding sessions stay active), and raising it
does not raise the session cap. With two concurrent isolated worktrees each suite uses its own
`bin`/`obj`, test host, PostgreSQL container/database and temp directory.

A worker that has never reported hardware is treated as the conservative **2-session default**
everywhere: the worker card shows `effective 2`, the cluster pool adds 2 for it, and the claim
predicate caps it at 2. It is never treated as unlimited. This keeps the displayed value identical
to the value the scheduler enforces; a mixed fleet keeps the unprobed worker in the sum instead of
silently dropping it once an upgraded worker reports a cap.

Provider latency is remote; the local work is CPU/RAM bound. The formula does not try to measure
latency per tick. A slow provider only makes a session hold its slot longer; the cap limits
concurrent sessions and the supervisor waits for a free lane instead of queueing a createSession.
The fixed reserve (two cores and 4 GiB for the OS, the worker, git and verify) plus the 12-session
ceiling is deliberately conservative. Observed saturation is visible in the loop's
`waiting for worker lane` status, the boost dialog's current agent count, and the per-project share
plan; an operator can lower the override when a machine is slower than its core count suggests.
The probe reads available RAM at probe time, so a machine already under memory pressure recommends
fewer sessions.

The cap is enforced in four places:

- **Heartbeat.** The response carries the recommended and effective capacity; `AgentCapacity` is
  the roster total capped by the effective value, so a hire never widens a worker past its hardware.
  A worker without a profile reports the conservative default instead of an unbounded lane.
- **Claims.** The durable claim joins the agent's worker (its `WorkerId` override or the project's
  `DefaultWorkerId`) and first requires that worker to be non-revoked and inside its heartbeat-aware
  online window. A revoked or offline worker therefore leaves the task `Ready` instead of starting a
  claim that would immediately fail and spend an agent attempt; a null worker is the server-local
  path. The same statement then refuses the task while the worker's `Running` tasks already equal its
  effective capacity. The task stays `Ready`; the supervisor reports `waiting for worker lane` with
  the worker name and cap instead of starting a `createSession` that would queue and time out. The
  claim takes a transaction-scoped PostgreSQL advisory lock for each worker that can run the
  project's work, so two supervisor instances cannot both see a free slot and oversubscribe the
  same machine. The reviewer and live lanes keep their own reserved workers, so a review is not
  blocked by a full run lane.
- **Pool width.** `HardwareAwareSupervisorCapacity` reads the roster on every refill and caps the
  total pool at the sum of the online workers' effective capacities (or the roster when no worker
  is online). Two workers add capacity independently; a revoked worker stops counting. An online
  worker without a profile contributes the conservative default.
- **Boosts.** A temporary boost adds logical agents (one fixed role, a task-set snapshot, or the
  auto mode's role-by-role demand), but the service counts every active agent that resolves to the
  worker, across all projects sharing it, and reduces the requested count to the worker's remaining
  capacity after the reviewer/live reserve. It refuses a boost when the worker is already full, and
  serializes simultaneous boosts (and the auto scheduler's wake/reaper passes) with an advisory
  lock. The boost dialog shows the cap, the available slots and the active/free work lanes before
  and while the operator runs it.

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
- A revoked token is rejected immediately. The claim SQL also joins the registry and requires `RevokedAt IS NULL` plus a live presence window, so a command cannot be claimed in the auth-to-claim window. Revocation fails the worker's Pending commands at once; Running commands stop being renewed and are settled by the revoked branch of the maintenance sweep (or by a heartbeat lease extension that races the revoke), with a `worker-command.revoked` audit row.
- The registry API (`/api/workers`) follows the first-party cookie boundary; an anonymous call returns `401`. Worker-facing calls (`/api/worker/*`) keep their per-worker bearer token and return `401` without it.
- The token identifies the machine, not a human. A worker can only report its own presence/repositories; it cannot create claims or read other workers.
- Repositories are worker-local paths. The server stores them for display and future routing; the server never uses them as its own filesystem path.

## Next slices

1. **Evidence retention and serving.** Keep the durable evidence store bounded per project and stream worker-captured images through the review API; the capture/upload path and its 64 MiB completion transport are in place.
2. **Claims and leases.** Let a worker claim task work directly (`next`/heartbeat/release) instead of only receiving OpenCode commands; the server caps concurrency and keeps one branch owner.
3. **Live activity.** Add a worker activity endpoint with the last step/log lines and a live session transcript in the run page.
4. **Assignment UI.** The current `/settings` selects one worker for a project and an optional override per agent. Add online/repo matching and fallback when the assigned worker is offline.
5. **Tray packaging.** Installer/autostart, Windows service mode for headless PCs and a tray prompt
   for the platform-queued update (the self-update command itself is documented above).

## Why this shape

The current single-node preview runs the supervisor and OpenCode in one Holly stack. That is useful for development, but it cannot use a PC's authenticated OpenCode. The first execution slice keeps the deterministic server-side loop, git and review policy, and moves only the OpenCode session runtime to the selected worker. The next slice moves the repository worktree itself so a worker can use a completely local checkout.

RedLine's bridge is the reference for the operational contract: server authority, worker-initiated calls, heartbeat/lease, per-project device assignment and a visible online/offline status. AgentAtrium keeps its own task/review model and does not reuse RedLine code.
