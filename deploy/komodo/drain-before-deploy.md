# Drain before an Atrium app deploy

AgentAtrium hosts the supervisor loops for every project in one app container. A Komodo image
refresh restarts that container, so an in-flight agent turn or reviewer session would be lost:
the app's in-memory waiters disappear, lease recovery marks the run failed/retried, and the same
work can be duplicated. The deployment drain makes the restart wait for live work or fail closed.

The drain is **app-wide**. Pausing only the Atrium project would still lose a run in another
project, so the gate pauses every running project loop and blocks every claim.

## The drain gates the image, not just the webhook

The safety property is ordering: **the drain runs before the new image is published**. A denied or
timed-out drain leaves the previous `dev` image in GHCR, so the scheduled Komodo Global Auto Update
has no new digest to pull and cannot perform the restart the drain refused. Draining after the push
would leave the denied image in the registry, and the 15-minute schedule would restart the app
mid-run anyway.

`.github/workflows/ci.yml` therefore runs the steps in this order for every publish (a push to
`dev`, a push to `main` or a `v*` tag):

1. **Drain active Atrium work before publishing** — mandatory; a non-zero exit fails `publish-image`.
2. **Build image** — builds into the runner, without pushing. A failure here is provably "no image".
3. **Push image** — skipped when the drain is not `Ready` or the build failed, so no new digest
   exists. A failed push may already have updated the tag, so it is treated as an unknown outcome.
4. **Trigger Komodo auto-update** — sends the signed webhook after the publish and waits for the
   new process to report `Resumed`.
5. **Release the drain when no image was published** (`if: always()` and `steps.push.outcome ==
   'skipped'`) — aborts the drain and resumes the loops, because the push never started. A failed or
   cancelled push (`steps.push.outcome == 'failure' | 'cancelled'`) instead leaves the drain paused
   and prints the next action: the tag may already point at the new image.

If the webhook in step 4 fails after a successful publish, the drain is **not** aborted: the image
exists, and aborting would let the schedule restart mid-run. The loops stay paused until the
scheduled deploy (or a manual deploy) starts the new app, which resumes them at startup. That is the
honest "waiting for the deploy outcome" state.

The workflow's concurrency group only cancels pull-request runs. A `dev` push queues instead of
cancelling, so a drain cannot be left paused by a cancelled publish. If a run is cancelled or the
runner dies before the cleanup step, run `atrium-maintenance.sh abort` manually.

## What the app exposes

| Endpoint | Purpose |
|---|---|
| `POST /api/maintenance/drain` | Blocks claims, pauses every running loop, then waits for live work. `{"timeoutSeconds":300,"wait":true}`. |
| `GET /api/maintenance/status` | Live state, active run count, reviewer-session count, paused project ids and a remaining-work list. |
| `POST /api/maintenance/resume` | Marks the deploy successful and resumes the loops this drain paused. |
| `POST /api/maintenance/abort` | Cancels the deploy, resumes the paused loops and records any work that was still live. |

All four require the deployment key in the `X-Atrium-Maintenance-Key` header; with no
`Maintenance:ApiKey` configured, every request is `401`. They are machine endpoints, not human
pages, and are outside the cookie gate. Configure the key and do not publish them to the internet
without it.

### What counts as live work

- **Active run:** a run in `Starting`, `Running` or `WaitingForApproval`, in any project.
- **Pending claim:** a task claimed by a supervisor pipeline but whose `Run` row is not inserted
  yet. The executor resolves the project, agent and model before inserting the run; the in-memory
  in-flight registration is included so the drain cannot report `Ready` in that gap.
- **Reviewer session:** a `Review` task whose latest run succeeded and has neither a reviewer
  verdict nor a decision. The verdict is written only after the reviewer OpenCode session ends, so
  a missing verdict is the live reviewer gate (in flight or interrupted by a crash). A
  reviewer-approved run waiting for a human decision is durable: the restart cannot lose it, so it
  does not hold the deploy.

The drain returns `Ready` only when every count is zero. `POST /drain` answers `200` for `Ready`
and `409 Conflict` with the same report for `TimedOut`. The status endpoint always answers `200`.

## Durable state and automatic resume

Every drain is a row in `MaintenanceDrains`. It records the app instance that started it, the
paused project ids, the initial counts and the final report. Loops are paused with
`LoopStopReason.PausedForDeploy`, never `PausedByHuman`, so the restart can tell a deploy pause
from a human pause.

On startup the new app process:

1. reads the newest drain row;
2. if it belongs to a different process and is `Draining`, `Ready` or `TimedOut`, resumes every
   loop paused for the deploy and marks the row `Resumed`;
3. repairs deploy-paused loops left by a crash without a usable row;
4. never resumes a loop a human paused;
5. logs the outcome and keeps claims closed until the resume is committed.

The deployer does not have to call resume: the new process does it, and the trigger's
`wait-resumed` polls `GET /api/maintenance/status` until `Resumed`, which also proves the new
container is healthy and its API works. `POST /api/maintenance/resume` remains available for a
manual completion.

A drain assumes a **single app replica**. Two app processes sharing one database would see each
other's drain rows; do not scale the app horizontally without adding an instance heartbeat.

## Timeout and abort behaviour

- The wait budget is `Maintenance:DrainTimeoutSeconds` (default 300) and is clamped to
  `Maintenance:MaxDrainTimeoutSeconds` (default 3600). The CI variables
  `ATRIUM_MAINTENANCE_TIMEOUT_SECONDS` and `ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS` override the
  caller's budgets.
- A hung run or reviewer session is not allowed to freeze deploys forever. At the deadline the
  drain records `TimedOut` with the remaining run/review identifiers and leaves every loop paused.
- Before the image publish, a `TimedOut` drain is a denial: `atrium-maintenance.sh drain` prints the
  remaining work, calls `POST /api/maintenance/abort` (which resumes the loops) and exits `3`. The
  `publish-image` job fails, the build and push steps never run, and no new image exists.
- A **failed or cancelled push** is not proof that the tag was not updated. The drain stays paused
  and the workflow prints the next action. Verify the `dev` digest, then deploy (the new app
  resumes) or run `atrium-maintenance.sh abort` only if the tag still points at the previous image.
- After a successful publish, nothing aborts the drain automatically. If the webhook is lost, the
  loops stay paused until the scheduled deploy (or a manual deploy) restarts the app and the new
  process resumes them. If no deploy will happen, run `atrium-maintenance.sh abort` yourself.
- `POST /api/maintenance/abort` records `Aborted` and keeps the remaining counts in the report, so
  an aborted deploy is visible instead of silent. If the app process is unreachable, the caller
  must not restart it; the loops stay paused until a reachable resume/abort.
- A new process that starts after a crash during a drain reports `Resumed` with a message that the
  previous process did not finish the drain. Runs from the old process are not replayed by the
  drain; lease recovery remains the owner of stale leases.

## First deploy: bootstrap order

The drain endpoint only exists in the drain-capable image. If `ATRIUM_MAINTENANCE_URL` points at an
older image, `/api/maintenance/drain` returns `404`, the gate denies, and every publish is skipped.
Do this once, in order:

0. **Before merging**, create the deployment key and set it on both sides: the GitHub secret
   `ATRIUM_MAINTENANCE_KEY` and the app environment `Maintenance__ApiKey`. The image that ships
   this change requires the key; the drain script exits immediately with an explicit error when the
   secret is missing, so nothing is published until the two values match.
1. Merge this change while no agent run is active, then publish the drain-capable image. Because
   the gate is already enabled for the first publish, set the repository variable
   `ATRIUM_MAINTENANCE_ENABLED` to `false` for exactly that one publish. The CI step logs that the
   drain is explicitly disabled and pushes. (The scheduled Global Auto Update cannot bootstrap this
   image: the enabled gate fails the publish before Build/Push, so no new digest exists for the
   schedule to pull.)
2. Wait until the new app container runs the drain-capable image.
3. Verify the endpoint and the configuration:

   ```bash
   curl -fsS "$ATRIUM_MAINTENANCE_URL/api/maintenance/status" \
     -H "X-Atrium-Maintenance-Key: $ATRIUM_MAINTENANCE_KEY"
   ```

   `200` with a JSON report means the bootstrap is complete. A `401` means the app key and the
   GitHub secret do not match.
4. Set `ATRIUM_MAINTENANCE_ENABLED` back to `true` (or delete it) and set
   `ATRIUM_MAINTENANCE_URL`. From then on the gate is mandatory.

Leaving `ATRIUM_MAINTENANCE_ENABLED=false` permanently is an explicit ungated-deploy decision; the
script warns that a restart can lose a live agent turn. Do not use it in normal operation.

## Komodo / CI wiring

`.github/workflows/ci.yml` passes these secrets/variables to the drain step and the trigger:

| Name | Kind | Meaning |
|---|---|---|
| `ATRIUM_MAINTENANCE_URL` | GitHub Actions **secret** | Base URL of the app, reachable from the runner (LAN/VPN or a self-hosted runner). |
| `ATRIUM_MAINTENANCE_TIMEOUT_SECONDS` | repository **variable** | Optional drain budget override. |
| `ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS` | repository **variable** | Optional wait for the new app to report `Resumed`. |
| `ATRIUM_MAINTENANCE_ENABLED` | repository **variable** | `false` disables the gate. Bootstrap only. |
| `ATRIUM_MAINTENANCE_KEY` | GitHub Actions **secret** | Deployment key sent as `X-Atrium-Maintenance-Key`; must equal the app's `Maintenance__ApiKey`. |
| `KOMODO_AUTO_UPDATE_WEBHOOK_URL` / `_SECRET` | GitHub Actions **secrets** | The signed Komodo trigger. |

The maintenance API returns `401` without the deployment key. Set the same random value in the app
environment as `Maintenance__ApiKey` and in GitHub Actions as `ATRIUM_MAINTENANCE_KEY`. The CI
scripts send it on every request. Without the key the drain fails closed and no image is published.

The runner must be able to reach `ATRIUM_MAINTENANCE_URL`. The maintenance API is a machine surface
with its own key, not a browser session; do not expose it to the public internet without the key and
network protection. Use a self-hosted runner on the same LAN/VPN as the app, or run the gate from a
Holly/Komodo procedure through `gated-deploy.sh`. A GitHub-hosted runner cannot reach a LAN-only URL;
in that setup the drain step fails closed and no image is published until the gate moves to Holly.
The same reachability applies to `wait-resumed`.

Set the URL without a trailing slash and without credentials:

```bash
gh secret set ATRIUM_MAINTENANCE_URL --repo erikibolya/AgentAtrium
# optional:
gh variable set ATRIUM_MAINTENANCE_TIMEOUT_SECONDS --repo erikibolya/AgentAtrium --body 600
gh variable set ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS --repo erikibolya/AgentAtrium --body 240
```

The trigger still has a standalone mode for a manual invocation: it requires
`ATRIUM_MAINTENANCE_URL` when the gate is enabled and refuses to send the webhook without a drain,
even if the caller sets `ATRIUM_MAINTENANCE_DRAINED=1`. In CI it receives
`ATRIUM_MAINTENANCE_DRAINED=1` because step 1 already drained before the push; the URL is still
required so the pre-drained path cannot silently become an ungated deploy.

### The scheduled Komodo path

The Komodo Global Auto Update schedule cannot call the app. It is still a fallback for a missed CI
trigger, and it is safe for the images CI publishes because a denied drain publishes **no new
digest**. Two rules keep it safe:

- It must watch only the tag that CI writes after a `Ready` drain (`dev`). An image pushed by any
  other path (manual `docker push`, a hotfix script) is ungated; route that deploy through the
  wrapper below or disable the schedule first.
- Do not disable the schedule while a drained publish is waiting for its restart. If you must, run
  the gated wrapper explicitly so the restart happens.
- An image published after a `Ready` drain but never deployed is still eligible later. Before
  re-enabling the schedule, drain again or confirm that no run or reviewer session is live.

If the schedule is disabled, the CI webhook is the only deploy path, and a failed webhook leaves
the loops paused until you deploy or abort manually.

Release publishes (`main`/`v*` tags) run the same drain before Build/Push. A denied drain leaves the
previous `stable`/version digest in GHCR, so an auto-pulling production stack cannot restart
mid-run. After a green release publish the drain intentionally stays paused: the production deploy
(new app resumes at startup) or an explicit `atrium-maintenance.sh abort` completes it. If a stack
auto-pulls `stable`, its restart is therefore already gated by the publish-time drain; a manual
restart of an already-published image must still use `gated-deploy.sh` or wait for a publish-time
drain.

### Non-CI deploys

`deploy/komodo/gated-deploy.sh` runs the same gate before any restart command. Use it for a Holly
cron job, a Komodo procedure script or a manual deploy:

```bash
export ATRIUM_MAINTENANCE_URL='https://agent-atrium.ibolya.cz'
export ATRIUM_MAINTENANCE_TIMEOUT_SECONDS=300
bash deploy/komodo/gated-deploy.sh -- komodo-cli deploy agentatrium-preview
```

`komodo-cli` is illustrative: use the actual Komodo CLI/API command of the installation. If the
drain is not `Ready`, the script exits `3` and never runs the deploy command. If the deploy command
fails after a `Ready` drain, the script exits `4` and deliberately leaves the loops paused (the
image may already be published); run `atrium-maintenance.sh finish` if nothing was published, or
wait for the new app to resume.

## Manual operations

```bash
KEY_HEADER="X-Atrium-Maintenance-Key: $ATRIUM_MAINTENANCE_KEY"
curl -fsS "$ATRIUM_MAINTENANCE_URL/api/maintenance/status" -H "$KEY_HEADER"
curl -fsS -X POST "$ATRIUM_MAINTENANCE_URL/api/maintenance/drain" \
  -H "$KEY_HEADER" -H 'Content-Type: application/json' \
  -d '{"actor":"human","timeoutSeconds":300,"wait":false}'
# then poll status; abort if you are not deploying
curl -fsS -X POST "$ATRIUM_MAINTENANCE_URL/api/maintenance/abort" \
  -H "$KEY_HEADER" -H 'Content-Type: application/json' -d '{"actor":"human"}'
```

The report is the source of truth: `activeRunCount` and `reviewerSessionCount` are live reads, not
the counts recorded when the drain began. `remainingWork` lists each blocking run, pending claim or
review by id and title so a timeout is actionable.
