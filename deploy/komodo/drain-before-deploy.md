# Drain before an Atrium app deploy

AgentAtrium hosts the supervisor loops for every project in one app container. A container restart
during a deploy would lose an in-flight agent turn or reviewer session: the app's in-memory waiters
disappear, lease recovery marks the run failed/retried, and the same work can be duplicated. The
deployment drain makes the restart wait for live work or fail closed.

The drain is **app-wide**. Pausing only the Atrium project would still lose a run in another
project, so the gate pauses every running project loop and blocks every claim.

## The drain gates the restart, not the image publish

The authority is a **Holly-side deploy gate**, not the image publish:

- `.github/workflows/ci.yml` builds and publishes the image after its tests. It does **not** call
  the maintenance API and does **not** trigger Komodo. A GitHub-hosted runner cannot resolve the
  LAN/VPN-only `agent-atrium.ibolya.cz`, and the maintenance API must not be published or weakened
  to make the runner work.
- `deploy/komodo/holly-deploy-gate.sh` runs on Holly. It polls GHCR for a new digest, drains the
  app with wait, pulls/restarts **only** on a `Ready` drain, then verifies the new instance and
  the reopened gate.

The safety property is ordering: **the drain runs before the pull/restart**. A denied or timed-out
drain runs no deploy command and leaves the previous container serving, even though the new image
is already in GHCR. The old ordering (drain before push) no longer works on a GitHub-hosted runner;
the new ordering keeps the same fail-closed guarantee at the only place that can reach the app.

The full gate runbook, installation, single-deployer rule and failure table are in
[`holly-deploy-gate.md`](holly-deploy-gate.md).

### What CI does now

1. **Build and test** — restore, build, tests, web assets, deploy-script self-tests.
2. **Build image** — no push; a failure is provably "no image".
3. **Push image** — only after the build. A failed push is a real failure and the next green run
   repairs the tag.
4. **Explain the hand-off** — the run summary points at the Holly gate.

The workflow has no `ATRIUM_MAINTENANCE_URL` secret, no drain step, no Komodo trigger and no
`finish`/`paused-after-unknown-push` cleanup. Nothing in CI depends on an internal host being
reachable.

### What the Holly gate does now

1. Resolve the GHCR digest and compare it with the last deployed digest. A digest that is new to
   the state file but already runs is recorded as deployed without a drain; a no-op compose would
   not restart the process, so a normal deploy pass would fail verification.
2. Snapshot the live app drain state (the drain row's `instanceId` is logged but is only its
   creator, not a restart proof). Unreachable is a hard stop.
3. `POST /api/maintenance/drain` with wait. Only `Ready` continues.
4. Run the deploy command. A denied, timed-out or unreachable drain starts no deploy.
5. Verify `state=Resumed`, `resumedBy=startup`, `claimsBlocked=false` and, when configured, the
   running container digest. Only the new process's startup recovery writes `resumedBy=startup`;
   the drain row's `instanceId` never changes on a restart.
6. Record the digest as deployed. A failed deploy with the old container still reachable calls
   `POST /api/maintenance/abort` so the loops are not left paused.

The gate holds an atomic lock, and its single-deployer guard disables the Komodo Global Auto
Update schedule on every pass; the stack template keeps `auto_update = false`. One deployer only.

## What the app exposes

| Endpoint | Purpose |
|---|---|
| `POST /api/maintenance/drain` | Blocks claims, pauses every running loop, then waits for live work. `{"timeoutSeconds":300,"wait":true}`. |
| `GET /api/maintenance/status` | Live state, active run count, reviewer-session count, review-decision count, live worker-command count, paused project ids, instance id and a remaining-work list. The state is `Blocked`, never `Idle`, while the claim gate is closed without an active drain row. |
| `POST /api/maintenance/resume` | Marks the deploy successful and resumes the loops this drain paused. |
| `POST /api/maintenance/abort` | Cancels the deploy, resumes the paused loops and records any work that was still live. |

All four are local/LAN endpoints until the application authentication boundary exists. Do not
publish them to the internet.

### What counts as live work

- **Active run:** a run in `Starting`, `Running` or `WaitingForApproval`, in any project.
- **Pending claim:** a task claimed by a supervisor pipeline but whose `Run` row is not inserted
  yet. The executor resolves the project, agent and model before inserting the run; the in-memory
  in-flight registration is included so the drain cannot report `Ready` in that gap.
- **Reviewer session:** a `Review` task whose latest run succeeded, has neither a reviewer
  verdict nor a decision, and either belongs to a `Running` project loop or holds a live
  `ReviewAttempt` (`Pending`/`Prompted` with a future lease). The verdict is written only after the
  reviewer OpenCode session ends, so a missing verdict is the live reviewer gate (in flight or
  holding its durable attempt). The drain pauses every Running loop; a `Review` row left in a
  stopped or paused loop has no scheduler to advance it, so it is durable work the next process
  resumes after the restart, not live work for this deploy. A reviewer-approved run waiting for a
  human decision is durable too and does not hold the deploy.
- **Review decision:** a task with a live `DecisionClaimToken`/`DecisionClaimUntil`. A human or
  autonomous approve takes the claim before it merges and releases it only after the worktree and
  branch prune, so the claim covers the whole shared-checkout mutation. A reject/request-changes
  also holds it while it transitions the task. An expired claim is not live; a crashed decision
  leaves it to expire instead of blocking the deploy forever.
- **Live worker command:** a non-terminal `WorkerCommands` row a worker can still execute: a
  `Pending` row with a future `ExpiresAt` (or the legacy no-deadline row) or a `Running` row with
  a future `LeaseUntil` (or the legacy row the heartbeat still renews). Expired rows are ignored
  even before the stale-command sweep settles them. The drain is app-wide, so every such command
  counts, not just commands for one project's default worker.

The drain returns `Ready` only when every count is zero. A repeated `POST /drain` joins a `Draining`
row and renews its deadline to at least `now + timeoutSeconds` (a longer existing budget is never
shortened), so a retried deploy does not inherit an expired deadline from a cancelled waiter. A
`Ready` row is reused only while every count is still zero; work that appeared after it was
recorded opens a fresh `Draining` row with a fresh budget. `POST /drain` answers `200` for `Ready`
and `409 Conflict` with the same report for `TimedOut`. The status endpoint always answers `200`.

## Durable state and automatic resume

Every drain is a row in `MaintenanceDrains`. It records the app instance that started it, the
paused project ids, the initial counts and the final report. The row's `instanceId` is its creator;
the app never rewrites it when a new process restarts, so it is not a restart proof. Loops are
paused with `LoopStopReason.PausedForDeploy`, never `PausedByHuman`, so the restart can tell a
deploy pause from a human pause.

On startup the new app process:

1. reads the newest drain row;
2. if it belongs to a different process and is `Draining`, `Ready` or `TimedOut`, resumes every
   loop paused for the deploy and marks the row `Resumed`;
3. repairs deploy-paused loops left by a crash without a usable row;
4. never resumes a loop a human paused;
5. logs the outcome and keeps claims closed until the resume is committed.

The deployer does not have to call resume: the new process does it. The gate polls
`GET /api/maintenance/status` for the whole verify window until `Resumed` with
`resumedBy=startup` and `claimsBlocked=false`; the maintenance script's `wait-reopened`
implements the same strict check for a manual run. `resumedBy=startup` is written only by the new
process's startup recovery, so it proves the restart even when the previous drain row's
`instanceId` (its creator) never changes. That also proves the new container is healthy and its API
works. `POST /api/maintenance/resume` remains available for a manual completion; it writes the
caller's actor, not `startup`, so it is not accepted as a restart proof.

A drain assumes a **single app replica**. Two app processes sharing one database would see each
other's drain rows; do not scale the app horizontally without adding an instance heartbeat.

## Timeout and abort behaviour

- The wait budget is `Maintenance:DrainTimeoutSeconds` (default 300) and is clamped to
  `Maintenance:MaxDrainTimeoutSeconds` (default 3600). `ATRIUM_MAINTENANCE_TIMEOUT_SECONDS` and
  `ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS` override the caller's budgets.
- A hung run or reviewer session is not allowed to freeze deploys forever. At the deadline the
  drain records `TimedOut` with the remaining run/review identifiers and leaves every loop paused.
- A `TimedOut` drain is a denial: `atrium-maintenance.sh drain` prints the remaining work, calls
  `POST /api/maintenance/abort` (which resumes the loops) and exits `3`. The Holly gate starts no
  deploy command, records `status=denied`, and the old container keeps running.
- A **deploy command failure** with the old app still reachable is also released: the gate calls
  `POST /api/maintenance/abort` so the loops do not stay paused for a restart that never happened.
  The old container keeps serving and the state file records `status=failed`.
- If the old app is unreachable after a failed deploy, the gate cannot resume it. The state file
  records the failure and the command to run once the app is back.
- `POST /api/maintenance/abort` records `Aborted` and keeps the remaining counts in the report, so
  an aborted deploy is visible instead of silent.
- A new process that starts after a crash during a drain reports `Resumed` with a message that the
  previous process did not finish the drain. Runs from the old process are not replayed by the
  drain; lease recovery remains the owner of stale leases.

## First deploy: bootstrap order

The drain endpoint only exists in the drain-capable image. The Holly gate requires the app to be
reachable and drain-capable. If `ATRIUM_MAINTENANCE_URL` points at an older image,
`/api/maintenance/drain` returns `404`, the gate denies and no deploy happens. Do this once, in
order:

1. Merge this change while no agent run is active, and publish the drain-capable image from CI.
   CI no longer calls the gate, so the publish is green even though the running image is older.
2. Deploy the image once with the old path (manual Komodo deploy) while no run or reviewer session
   is live. This is the only ungated restart, and it exists solely to install the drain-capable app.
3. Set the deployment key on both sides before the first gate run: `ATRIUM_MAINTENANCE_KEY` in the
   Holly gate environment file and `Maintenance__ApiKey` in the app environment, with the same
   random value. The maintenance API returns `401` without it and `atrium-maintenance.sh` fails
   closed before calling it, so the gate cannot drain until the two values match.
4. Verify the endpoint and the configuration from Holly:

   ```bash
   curl -fsS "$ATRIUM_MAINTENANCE_URL/api/maintenance/status" \
     -H "X-Atrium-Maintenance-Key: $ATRIUM_MAINTENANCE_KEY"
   ```

   `200` with a JSON report means the bootstrap is complete. A `401` means the app key and the gate
   environment key do not match.
5. Install the gate with a writable state directory, record the baseline, and give it the Komodo
   credentials so its single-deployer guard can disable the Global Auto Update schedule (see
   [`holly-deploy-gate.md`](holly-deploy-gate.md#the-single-deployer-guard)). The gate disables the
   live schedule itself on every pass; the stack template keeps `auto_update = false`:

   ```bash
   sudo install -d -o agentatrium -g docker -m 0750 /var/lib/agentatrium
   bash deploy/komodo/holly-deploy-gate.sh --self-test
   bash deploy/komodo/holly-deploy-gate.sh --assert-single-deployer
   bash deploy/komodo/holly-deploy-gate.sh --baseline
   bash deploy/komodo/holly-deploy-gate.sh --status
   ```

   From then on the gate is mandatory. Do not leave `ATRIUM_MAINTENANCE_ENABLED=false` in the
   gate environment: the gate refuses to deploy when the drain is explicitly disabled. The gate
   exits `73` before draining if the state directory is not writable, so it can never restart the
   same digest on every tick.

## Komodo / CI wiring

The gate is configured entirely on Holly. The GitHub workflow no longer receives maintenance
secrets. The gate environment is documented in [`holly-deploy-gate.md`](holly-deploy-gate.md):

| Name | Kind | Meaning |
|---|---|---|
| `ATRIUM_MAINTENANCE_URL` | Holly env file | Base URL of the app, reachable from Holly (LAN/VPN). Never public. |
| `ATRIUM_MAINTENANCE_KEY` | Holly env file | Deployment key sent as `X-Atrium-Maintenance-Key`; must equal the app's `Maintenance__ApiKey`. |
| `ATRIUM_GATE_IMAGE` | Holly env file | Image tag to poll, default `ghcr.io/erikibolya/agentatrium:dev`. |
| `ATRIUM_GATE_DEPLOY_COMMAND` | Holly env file | The only deploy command; runs only after `Ready`. |
| `ATRIUM_GATE_CONTAINER` | Holly env file | Running container for the digest check. |
| `ATRIUM_MAINTENANCE_TIMEOUT_SECONDS` | Holly env file | Optional drain budget override. |
| `ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS` | Holly env file | Optional wait for the new app to report `Resumed`. |
| `ATRIUM_GATE_STATE_FILE` | Holly env file | Last deployed digest and status. |

The maintenance API is a machine surface with its own deployment key, not a browser session. It
returns `401` without the key, so do not expose it to the public internet even with the key
configured. The GitHub runner does not need to reach it. A GitHub-hosted runner cannot reach a
LAN-only URL; that is now expected, not a failed gate.

### The scheduled Komodo path must be disabled

Komodo Global Auto Update must not run. It cannot call the drain, so any schedule tick would be a
second deployer that can restart the app mid-run. The gate's single-deployer guard disables the
live schedule itself, on every pass, and refuses to deploy when it cannot verify
`schedule_enabled=false`:

- the gate runs `komodo-schedule.sh ensure-disabled` with `ATRIUM_GATE_KOMODO_*` credentials;
- set `auto_update = false` and `auto_pull = false` on the stack resource (the gate pulls the
  drained GHCR digest itself);
- leave the CI workflow without a Komodo webhook trigger.

The gate's lock prevents two gate runs from overlapping, and the gate's single-deployer guard
disables the live Komodo Global Auto Update schedule on every pass and refuses to deploy when it
cannot verify that state. The guard details and the evidence to record are in
`holly-deploy-gate.md`; the live Komodo schedule is not versioned in this repository, so the gate
writes `schedule_enabled=false` itself before it drains.

## Non-CI and manual deploys

Use the gate, not a bare restart:

```bash
export ATRIUM_MAINTENANCE_URL='https://agent-atrium.ibolya.cz'
export ATRIUM_GATE_DEPLOY_COMMAND='<the installation deploy command>'
bash deploy/komodo/holly-deploy-gate.sh --once
```

For a one-off diagnostic restart with a custom command, `gated-deploy.sh` still runs a deploy
command only after a `Ready` drain:

```bash
export ATRIUM_MAINTENANCE_URL='https://agent-atrium.ibolya.cz'
export ATRIUM_MAINTENANCE_TIMEOUT_SECONDS=300
bash deploy/komodo/gated-deploy.sh -- \
  docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml pull app
```

The command should pull the new GHCR image; a stack restart that replays the old image is not a
deploy. If the drain is not `Ready`, `gated-deploy.sh` exits `3` and never runs the deploy command.
If the deploy command fails after a `Ready` drain, it exits `4` and leaves the loops paused because
it cannot know whether the image was published; use the full Holly gate for production deploys,
which verifies the instance and releases the drain when the old container is still running.

## Manual operations

```bash
curl -fsS "$ATRIUM_MAINTENANCE_URL/api/maintenance/status"
curl -fsS -X POST "$ATRIUM_MAINTENANCE_URL/api/maintenance/drain" \
  -H 'Content-Type: application/json' \
  -d '{"actor":"human","timeoutSeconds":300,"wait":false}'
# then poll status; abort if you are not deploying
curl -fsS -X POST "$ATRIUM_MAINTENANCE_URL/api/maintenance/abort" \
  -H 'Content-Type: application/json' -d '{"actor":"human"}'
```

The report is the source of truth: `activeRunCount` and `reviewerSessionCount` are live reads, not
the counts recorded when the drain began. `remainingWork` lists each blocking run, pending claim or
review by id and title so a timeout is actionable.
