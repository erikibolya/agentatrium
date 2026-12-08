# Holly-side Atrium deploy gate

This is the production deploy path for AgentAtrium. GitHub Actions only builds and publishes
`ghcr.io/erikibolya/agentatrium:dev` after its tests. The app restart is owned by
[`holly-deploy-gate.sh`](holly-deploy-gate.sh) on Holly, because a GitHub-hosted runner cannot
resolve the LAN/VPN-only `agent-atrium.ibolya.cz` and the maintenance API must not be published or
weakened to make CI reach it.

## Why the gate moved to Holly

The previous ordering drained in the `publish-image` job before the push. That works only when the
runner can reach the app. A GitHub-hosted runner gets curl exit 6 (`Could not resolve host`), the
job fails closed, and no image is published. Setting `ATRIUM_MAINTENANCE_ENABLED=false` makes the
publish green but also removes the drain, so the Komodo schedule can restart the app mid-run.

The gate separates the two jobs:

| Stage | Runs on | Responsibility |
|---|---|---|
| Build and publish | GitHub-hosted runner | Tests, build, push the image tags. No internal-host call and no Komodo deploy. |
| Drain, pull and restart | Holly | Poll GHCR, drain the app, deploy only on `Ready`, verify the new process, record the digest. |

Publishing an image is not deploying it. A denied drain leaves the new image in GHCR but the old
container keeps running; the gate retries on its next tick.

## Ordering and safety property

The gate is fail-closed and performs these steps in order:

1. **Resolve the GHCR digest** for `ATRIUM_GATE_IMAGE` (default
   `ghcr.io/erikibolya/agentatrium:dev`).
2. **Compare with the state file.** When the digest equals the last successfully deployed digest,
   nothing happens. `--force` redeploys the same digest.
3. **Snapshot the app.** The gate records the current `instanceId` and drain state from
   `GET /api/maintenance/status`. An unreachable app is a hard stop: no drain, no deploy.
4. **Drain with wait.** `POST /api/maintenance/drain` pauses every project loop, blocks claims
   and waits for active runs and reviewer sessions. Only a `Ready` answer continues.
5. **Deploy only on `Ready`.** The deploy command is not started after a denial, timeout or
   unreachable endpoint. A denied drain records `status=denied`, leaves `deployed_digest` at the
   old value and exits `3`.
6. **Verify the new process.** The gate requires all of:
   - a different `instanceId` than the pre-deploy snapshot (the process really restarted);
   - `state=Resumed` (startup recovery resumed the deploy-paused loops);
   - `claimsBlocked=false` (the gate is reopened for new work);
   - when a container name is configured, the running image digest equals the GHCR digest.
7. **Record the digest** as `deployed` only after that verification. A deploy that reports success
   without restarting the process is rejected.

The app-wide drain semantics are unchanged; the API reference, timeout/abort rules and startup
resume are in [`drain-before-deploy.md`](drain-before-deploy.md).

## One deployer only

Two independent deployers can race: one drains and restarts while the other pulls the same tag.
Disable the old path before enabling the gate.

1. **Disable Komodo Global Auto Update.** In Komodo, open the Global Auto Update procedure (or the
   stack's auto-update setting) and disable its schedule. The old 15-minute schedule must not run.
2. **Disable stack auto-update and auto-pull.** The Atrium stack must not pull/restart on its own.
   For a Komodo stack resource, set:

   ```toml
   [stack.config]
   auto_update = false
   auto_pull = false
   ```

   The preview runbook already uses `auto_pull = false`; the production stack must also have
   `auto_update = false`.
3. **Leave the GitHub workflow without a Komodo trigger.** `.github/workflows/ci.yml` has no
   `Trigger Komodo auto-update` step and no `KOMODO_AUTO_UPDATE_*` secret. CI publishes only.
4. **Let the gate own the lock.** The state file has an atomic `mkdir` lock. An overlapping cron
   tick or a second manual invocation exits `17` without deploying. The lock is removed on exit;
   a stale lock is cleaned by pid or age (`ATRIUM_GATE_LOCK_STALE_SECONDS`).

Verify the single-deployer rule after any Komodo change:

```bash
# No schedule should be enabled for the Atrium procedure/stack.
# In the Komodo UI: Procedures / Stacks -> the Atrium resource -> Schedule = disabled.
# The stack resource must contain auto_update = false.

# The gate state and lock live here by default:
sudo systemctl status agentatrium-deploy-gate.timer
sudo journalctl -u agentatrium-deploy-gate.service -n 50 --no-pager
cat /var/lib/agentatrium/deploy-gate.state
```

If the schedule is accidentally re-enabled, it can restart the app outside the drain. Stop it and
run the gate manually (`--once`) once the app is reachable.

## Install on Holly

The repository must be checked out on Holly at a path the service user can read. The gate itself
only needs `deploy/komodo/`; the deploy command needs the Komodo/Compose tooling of the
installation.

```bash
# 1. Check out the repository on Holly (example path; adapt to the host).
sudo install -d -o agentatrium -g docker /opt/agentatrium
sudo -u agentatrium git clone https://github.com/erikibolya/AgentAtrium /opt/agentatrium
# or copy an existing checkout and keep it updated on the deployment branch.

# 2. Create the environment file. It is a secret file; keep it out of git.
sudo install -d -m 0755 /etc/agentatrium
sudo install -m 0600 /dev/null /etc/agentatrium/deploy-gate.env
```

`/etc/agentatrium/deploy-gate.env` (mode 600):

```bash
# Required: reachable from Holly, never exposed publicly.
ATRIUM_MAINTENANCE_URL=https://agent-atrium.ibolya.cz

# The image tag the gate watches. Keep it to the tag CI writes after its tests.
ATRIUM_GATE_IMAGE=ghcr.io/erikibolya/agentatrium:dev

# The only deploy command. Use the real Komodo CLI/API or Compose command of this installation.
# The command runs only after a Ready drain.
ATRIUM_GATE_DEPLOY_COMMAND=komodo-cli deploy agentatrium-preview

# The running container for the digest check. Find it with `docker ps` after a deploy.
# Required unless ATRIUM_GATE_RUNNING_DIGEST_COMMAND or ATRIUM_GATE_VERIFY_IMAGE=false is set.
ATRIUM_GATE_CONTAINER=agentatrium-preview-app-1

# Optional budgets and state path.
ATRIUM_MAINTENANCE_TIMEOUT_SECONDS=300
ATRIUM_GATE_VERIFY_TIMEOUT_SECONDS=180
ATRIUM_GATE_DEPLOY_TIMEOUT_SECONDS=900
ATRIUM_GATE_STATE_FILE=/var/lib/agentatrium/deploy-gate.state

# Default true. Set false only if the runtime cannot expose a container digest; the new
# instance id is then the only restart proof.
# ATRIUM_GATE_VERIFY_IMAGE=true

# Only for a private GHCR package; never commit it.
# ATRIUM_GATE_REGISTRY_TOKEN=<token>
```

The maintenance API is unauthenticated and LAN/VPN-only. Do not put it behind a public URL, do not
add it to `ATRIUM_GATE_*` examples as a public host, and do not disable its drain to make a runner
work. The gate is the only thing that needs to reach it.

### systemd timer

The units in [`systemd/`](systemd/) run the gate every five minutes:

```bash
sudo cp deploy/komodo/systemd/agentatrium-deploy-gate.service /etc/systemd/system/
sudo cp deploy/komodo/systemd/agentatrium-deploy-gate.timer /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now agentatrium-deploy-gate.timer
```

Adjust `WorkingDirectory`, `User` and `Group` in the service to the checkout path and the deploy
user. The service needs Docker access for the running-digest check (`Group=docker` in the example);
use a dedicated group rather than root where possible.

A cron entry is equivalent:

```cron
*/5 * * * * . /etc/agentatrium/deploy-gate.env; bash /opt/agentatrium/deploy/komodo/holly-deploy-gate.sh --once >> /var/log/agentatrium-deploy-gate.log 2>&1
```

## Deploy command examples

The deploy command is the installation's pull-and-restart step. It must be safe to run only after
the drain; the gate enforces that ordering.

```bash
# Komodo CLI/API of the installation (illustrative name; use the real command).
ATRIUM_GATE_DEPLOY_COMMAND='komodo-cli deploy agentatrium-preview'

# Or a Compose pull + restart for a host-managed stack.
ATRIUM_GATE_DEPLOY_COMMAND='docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml pull app && docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml up -d app'

# Or pass arguments after -- for a manual run.
bash deploy/komodo/holly-deploy-gate.sh --once -- \
  docker compose --env-file .env -f compose.yaml up -d app
```

Do not put `docker push` in the deploy command. Publishing belongs to CI; the gate only deploys an
image that already exists in GHCR.

## Commands

```bash
# Offline checks used by CI and the runbook. No network, no deploy.
bash deploy/komodo/holly-deploy-gate.sh --self-test

# Show the last recorded state and the remote digest without deploying.
bash deploy/komodo/holly-deploy-gate.sh --status

# Record the current remote digest as the baseline, without draining or deploying.
# Use this once after installing the gate on a healthy app.
bash deploy/komodo/holly-deploy-gate.sh --baseline

# Run one gate pass (cron/timer mode).
bash deploy/komodo/holly-deploy-gate.sh --once

# Long-running poll (optional; the timer is the normal mode).
ATRIUM_GATE_POLL_SECONDS=60 bash deploy/komodo/holly-deploy-gate.sh --watch
```

`--baseline` is recommended for the first install: it records the digest that is already running,
so installation does not restart the app. Without a state file, the first `--once` treats the
current digest as new, drains and deploys it. That is safe but unnecessary when the app is already
healthy.

## Failure behaviour

| Situation | What the gate does | Old container |
|---|---|---|
| No new digest | Exits `0`; no drain, no deploy. | Keeps running. |
| Drain `TimedOut` / denied | Exits `3`, records `status=denied`; the drain script aborts and resumes the loops. The deploy command never runs. | Keeps running. |
| Drain endpoint unreachable | Exits `2`, records `status=unreachable`; no deploy. | Keeps running. |
| Deploy command fails, old app still reachable | Calls `POST /api/maintenance/abort` so the loops are not left paused, records `status=failed`, exits `4`. | Keeps running. |
| Deploy command fails, old app unreachable | Records `status=failed` with the abort command, exits `4`. It cannot resume a dead app. | Unknown; fix the deploy and start the old container. |
| Deploy restarts but never resumes | Calls abort explicitly if possible, records `status=failed`, exits `4`. | New container is up but not reopened; the state file says so. |
| New instance resumes but the running digest is wrong or unreadable | Records `status=failed`, exits `5`. The app is up and resumed; fix `ATRIUM_GATE_CONTAINER` or the image tag. | New container is up; the digest check failed. |
| Another gate run holds the lock | Exits `17`; no deploy. | Keeps running. |
| New digest but no deploy command / no URL | Exits `64` before draining; records `status=misconfigured`. | Keeps running. |

The state file is the source of truth. A `denied`/`failed` record keeps `deployed_digest` at the
old value, so the next tick retries the same digest; it never silently marks a failed deploy as
done.

## Runbook self-test

Run this on Holly after installing or changing the gate:

```bash
# 1. Offline checks: digest parser, state round-trip, lock.
bash /opt/agentatrium/deploy/komodo/holly-deploy-gate.sh --self-test
# expected: holly-deploy-gate self-test passed.

# 2. The app is reachable from Holly (and only from Holly/LAN/VPN).
curl -fsS "$ATRIUM_MAINTENANCE_URL/api/maintenance/status"
# expected: 200 with state, instanceId, claimsBlocked, activeRunCount, reviewerSessionCount.

# 3. Record the current digest without a restart.
bash /opt/agentatrium/deploy/komodo/holly-deploy-gate.sh --baseline
bash /opt/agentatrium/deploy/komodo/holly-deploy-gate.sh --status
# expected: pending=no.

# 4. Prove the denial path: make the app busy (start a run or a reviewer session), then run
#    --once. The gate must exit 3, print the remaining work, and the app must still report the old
#    instance id. With no live work the drain is Ready and the deploy runs.

# 5. Prove the success path: merge a dev change, wait for CI to publish, then run --once.
#    Expected: drain state=Ready, deploy command runs, wait-reopened reports Resumed,
#    claimsBlocked=false, instanceId changed, and the state file records deployed_digest.
```

The automated tests in `tests/AgentAtrium.Tests/Deploy/HollyDeployGateTests.cs` mirror steps 4 and
5 against a loopback maintenance API, including the denied drain, failed deploy, digest mismatch
and lock cases.

## Manual operations

```bash
# Status and drain state (safe, read-only).
bash deploy/komodo/atrium-maintenance.sh status
curl -fsS "$ATRIUM_MAINTENANCE_URL/api/maintenance/status"

# Manual drain/abort while diagnosing. Never restart the app outside the gate in normal operation.
curl -fsS -X POST "$ATRIUM_MAINTENANCE_URL/api/maintenance/drain" \
  -H 'Content-Type: application/json' \
  -d '{"actor":"human","timeoutSeconds":300,"wait":true}'
curl -fsS -X POST "$ATRIUM_MAINTENANCE_URL/api/maintenance/abort" \
  -H 'Content-Type: application/json' -d '{"actor":"human"}'

# The gate's last decision.
cat /var/lib/agentatrium/deploy-gate.state
sudo journalctl -u agentatrium-deploy-gate.service -n 100 --no-pager
```

## Troubleshooting

| Symptom | Check |
|---|---|
| `registry-error`, no deploy | GHCR is unreachable from Holly or the package is private. Set `ATRIUM_GATE_REGISTRY_TOKEN`, or verify `docker buildx imagetools inspect "$ATRIUM_GATE_IMAGE"`. |
| `unreachable` | `ATRIUM_MAINTENANCE_URL` is wrong or the app is down. Fix the app; do not make the API public. |
| `denied` on every tick | A run or reviewer session is still live. Check `remainingWork` in `GET /api/maintenance/status`; the drain aborts and resumes the loops after each denial. |
| `failed` with "old container still runs" | The deploy command failed before the restart. The gate aborted the drain; fix the command and rerun `--once`. The old container keeps serving. |
| `failed` with "new app did not reopen" | Inspect the new container's startup logs and its maintenance rows. The gate released the drain where possible. |
| `failed` with "digest does not match" | `ATRIUM_GATE_CONTAINER` points at the wrong container, or the deploy pulled a different tag/digest. The app is up; fix the tag and rerun. |
| `misconfigured` | Set `ATRIUM_MAINTENANCE_URL`, `ATRIUM_GATE_DEPLOY_COMMAND` (or `-- args`) and do not set `ATRIUM_MAINTENANCE_ENABLED=false`. |
| Exit `17` | Another gate run holds the lock. Check `ps` and the lock's pid; remove a stale lock only after confirming no deploy is in flight. |
| App restarted outside a drain | The Global Auto Update schedule or stack auto-update is still enabled. Disable it; the gate must be the only deployer. |
