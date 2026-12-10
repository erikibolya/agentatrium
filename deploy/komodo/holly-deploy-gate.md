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

0. **Disable and verify the second deployer.** Before any digest poll, drain or deploy, the gate
   runs the single-deployer guard (`ATRIUM_GATE_SCHEDULE_COMMAND`, default
   [`komodo-schedule.sh`](komodo-schedule.sh) `ensure-disabled`). It reads the Komodo Global Auto
   Update procedure and disables its schedule when needed, then requires the verified answer
   `disabled`. No verification means no drain and no deploy (exit `64`,
   `status=single-deployer-unverified`). The guard runs on every pass, so a re-enabled schedule is
   turned off again on the next tick.
1. **Resolve the GHCR digest** for `ATRIUM_GATE_IMAGE` (default
   `ghcr.io/erikibolya/agentatrium:dev`).
2. **Compare with the state file and the running container.** When the digest equals the last
   successfully deployed digest, nothing happens. When it is new to the state file but the same
   digest already runs (a manual rollout, or a state file written before the image was deployed),
   the gate records it as deployed without draining: a no-op compose would never restart the old
   process, so the normal verification would fail. `--force` redeploys the same digest.
3. **Snapshot the app.** The gate logs the current drain state and the drain row's `instanceId`
   from `GET /api/maintenance/status`. `instanceId` is the row's creator and does not change when
   the process restarts; it is diagnostic only. An unreachable app is a hard stop: no drain, no
   deploy.
4. **Drain with wait.** `POST /api/maintenance/drain` pauses every project loop, blocks claims
   and waits for active runs and reviewer sessions. Only a `Ready` answer continues.
5. **Deploy only on `Ready`.** The deploy command is not started after a denial, timeout or
   unreachable endpoint. A denied drain records `status=denied`, leaves `deployed_digest` at the
   old value and exits `3`. Before starting it, the gate exports `ATRIUM_APP_IMAGE` as
   `<repository>@<drained digest>` so the deploy command pulls and runs exactly the revision that
   was drained, not a tag that could move in between.
6. **Verify the new process.** The gate requires all of:
   - `state=Resumed` (startup recovery resumed the deploy-paused loops);
   - `resumedBy=startup` (only the new process's startup recovery writes this marker; the drain
     row's `instanceId` is its creator and is deliberately not used as the restart proof);
   - `claimsBlocked=false` (the gate is reopened for new work);
   - when a container name is configured, the running image digest equals the GHCR digest;
   - `GET /api/health/ready` returns `200` (the new process applied every migration and owns the
     schema it was built for). A failed migration therefore fails the deploy instead of leaving a
     healthy container on an old schema.

   A normal `docker compose up -d app` returns before ASP.NET is listening, and the old container
   stops answering while it is recreated. The verification therefore **polls**
   `GET /api/maintenance/status` for the whole `ATRIUM_GATE_VERIFY_TIMEOUT_SECONDS` window
   (`ATRIUM_GATE_VERIFY_POLL_SECONDS`, default 5) instead of trusting one immediate snapshot, and
   polls the running digest the same way. A short unreachable window is a restart in progress, not
   a failed deploy. A `Resumed` status without `resumedBy=startup` (for example a previous explicit
   resume) is not accepted as a restart proof.
7. **Record the digest durably** as `deployed` only after that verification, then rewrite the
   optional stack `.env` pin (`ATRIUM_GATE_ENV_FILE`) to the same digest so a manual
   `docker compose up -d` cannot start an older image. A deploy that reports success without
   restarting the process is rejected. If the digest cannot be written to the state
   file, the pass fails loudly with exit `73` instead of reporting a deploy: a lost digest would make
   the next tick drain and restart the same image again. The gate checks that the state directory is
   writable *before* it drains, so a bad install never restarts the app.

The app-wide drain semantics are unchanged; the API reference, timeout/abort rules and startup
resume are in [`drain-before-deploy.md`](drain-before-deploy.md).

## One deployer only

Two independent deployers can race: one drains and restarts while the other pulls the same tag.
The gate is the only deployer, and it enforces that mechanically instead of relying on a handoff.

1. **The gate disables Komodo Global Auto Update itself.** On every pass, before any digest poll,
   drain or deploy, the single-deployer guard runs
   [`komodo-schedule.sh ensure-disabled`](komodo-schedule.sh). It reads
   `POST /read/GetProcedure` and, when `config.schedule_enabled` is true, writes
   `POST /write/UpdateProcedure` with `{"id":"<procedure>","config":{"schedule_enabled":false}}`,
   then requires `schedule_enabled=false` in the response. The guard prints exactly `disabled`
   only on that verified state. A re-enabled schedule is turned off again on the next tick, and a
   gate pass that cannot verify it records `status=single-deployer-unverified` and exits `64`
   **without draining or restarting anything**.
2. **Disable stack auto-update and auto-pull.** The Atrium stack must not pull/restart on its own.
   For a Komodo stack resource, set:

   ```toml
   [stack.config]
   auto_update = false
   auto_pull = false
   ```

   The live template in [`deploy/preview/komodo.md`](../preview/komodo.md) already contains both,
   so the versioned stack cannot auto-update.
3. **Leave the GitHub workflow without a Komodo trigger.** `.github/workflows/ci.yml` has no
   `Trigger Komodo auto-update` step and no `KOMODO_AUTO_UPDATE_*` secret. CI publishes only.
4. **Let the gate own the lock.** The state file has an atomic `mkdir` lock. An overlapping cron
   tick or a second manual invocation exits `17` without deploying. The lock is removed on exit;
   a stale lock is cleaned by pid or age (`ATRIUM_GATE_LOCK_STALE_SECONDS`).

### The single-deployer guard

The guard is part of the deployed gate, not an operator promise:

- The gate calls it on every `--once`/`--watch` pass and in `--assert-single-deployer` mode.
- The default command is `bash deploy/komodo/komodo-schedule.sh ensure-disabled`; override it with
  `ATRIUM_GATE_SCHEDULE_COMMAND` only to point at the same guarantee for another scheduler. Never
  replace it with a constant that always prints `disabled`.
- It needs `ATRIUM_GATE_KOMODO_URL`, `ATRIUM_GATE_KOMODO_API_KEY`,
  `ATRIUM_GATE_KOMODO_API_SECRET` and `ATRIUM_GATE_KOMODO_PROCEDURE` in the gate environment file.
  Use a Komodo service user that can write the Atrium procedure; the key and secret are secrets and
  stay out of git.
- The Komodo API call is the same one the Komodo UI makes. Record the verification below.

```bash
# A. The only timer that may deploy the app is the gate timer.
sudo systemctl list-timers --all | grep -i atrium
# expected: agentatrium-deploy-gate.timer; no Komodo auto-update entry for Atrium.

# B. The stack config says auto_update=false / auto_pull=false.
#    In Komodo: Stacks -> agentatrium-preview -> Config; record the two fields.

# C. The workflow has no Komodo trigger or webhook secret.
! grep -nE 'Trigger Komodo auto-update|KOMODO_AUTO_UPDATE_WEBHOOK' .github/workflows/ci.yml

# D. The gate can disable and verify the schedule from Holly.
bash /opt/agentatrium/deploy/komodo/holly-deploy-gate.sh --assert-single-deployer
# expected: single deployer verified: the Komodo Global Auto Update schedule is disabled.

# E. The gate state and lock live here by default.
sudo systemctl status agentatrium-deploy-gate.timer
sudo journalctl -u agentatrium-deploy-gate.service -n 50 --no-pager
cat /var/lib/agentatrium/deploy-gate.state
```

If the schedule is accidentally re-enabled while the gate timer is running, the next pass disables
it again before it can deploy. If the guard cannot reach Komodo the gate stops deploying and says
so in the state file and the journal; it never drains the app as a side effect of that failure.

## Install on Holly

The repository must be checked out on Holly at a path the service user can read. The gate itself
only needs `deploy/komodo/`; the deploy command needs the Komodo/Compose tooling of the
installation.

```bash
# 1. Check out the repository on Holly (example path; adapt to the host).
sudo install -d -o agentatrium -g docker /opt/agentatrium
sudo -u agentatrium git clone https://github.com/erikibolya/AgentAtrium /opt/agentatrium
# or copy an existing checkout and keep it updated on the deployment branch.

# 2. Give the gate a writable state directory for the deployed digest and the lock.
#    The systemd unit below also sets StateDirectory=agentatrium, which creates this path; do it
#    explicitly here as well so a cron install and the first manual run work.
sudo install -d -o agentatrium -g docker -m 0750 /var/lib/agentatrium

# 3. Create the environment file. It is a secret file; keep it out of git.
sudo install -d -m 0755 /etc/agentatrium
sudo install -m 0600 /dev/null /etc/agentatrium/deploy-gate.env
```

The service user must own `/var/lib/agentatrium` (or `/var/lib/<name>` when
`ATRIUM_GATE_STATE_FILE` is changed). The gate probes this directory before it drains and exits
`73` when it cannot write, so a permission mistake shows up as a failed service, not a restart
loop.

`/etc/agentatrium/deploy-gate.env` (mode 600):

```bash
# Required: reachable from Holly, never exposed publicly.
ATRIUM_MAINTENANCE_URL=https://agent-atrium.ibolya.cz

# Required: the deployment key sent as X-Atrium-Maintenance-Key. Must equal the app's
# Maintenance__ApiKey. The maintenance API returns 401 without it and atrium-maintenance.sh
# fails closed before calling it.
ATRIUM_MAINTENANCE_KEY=<same value as Maintenance__ApiKey>

# The image tag the gate watches. Keep it to the tag CI writes after its tests.
ATRIUM_GATE_IMAGE=ghcr.io/erikibolya/agentatrium:dev

# The only deploy command. It must PULL the image the gate drained and restart the stack.
# The gate exports ATRIUM_APP_IMAGE as ghcr.io/erikibolya/agentatrium@sha256:<drained digest>;
# compose.komodo.yaml reads it, so `pull` and `up` use exactly that revision. A bare
# `komodo-cli deploy` that replays the stack's last image is NOT a valid gate command: it never
# pulls the new GHCR digest and the running-digest check below would fail forever.
ATRIUM_GATE_DEPLOY_COMMAND='cd /mnt/user/appdata/komodo/periphery/stacks/agentatrium-preview && docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml pull app && docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml up -d app'

# The running container for the digest check. Find it with `docker ps` after a deploy.
# Required unless ATRIUM_GATE_RUNNING_DIGEST_COMMAND or ATRIUM_GATE_VERIFY_IMAGE=false is set.
ATRIUM_GATE_CONTAINER=agentatrium-preview-app-1

# The single-deployer guard. The gate disables the Komodo Global Auto Update schedule on every
# pass and refuses to deploy when it cannot verify that state. Keep this default unless another
# scheduler needs the same treatment. Use a service user scoped to the Atrium procedure.
ATRIUM_GATE_SCHEDULE_COMMAND='bash /opt/agentatrium/deploy/komodo/komodo-schedule.sh ensure-disabled'
ATRIUM_GATE_KOMODO_URL=https://komodo.ibolya.cz
ATRIUM_GATE_KOMODO_API_KEY=<service-user-api-key>
ATRIUM_GATE_KOMODO_API_SECRET=<service-user-api-secret>
ATRIUM_GATE_KOMODO_PROCEDURE=<global-auto-update-procedure-id>

# Optional budgets and state path.
ATRIUM_MAINTENANCE_TIMEOUT_SECONDS=300
ATRIUM_GATE_VERIFY_TIMEOUT_SECONDS=180
ATRIUM_GATE_VERIFY_POLL_SECONDS=5
ATRIUM_GATE_DEPLOY_TIMEOUT_SECONDS=900
ATRIUM_GATE_STATE_FILE=/var/lib/agentatrium/deploy-gate.state

# Default true. Set false only if the runtime cannot expose a container digest; startup recovery
# (state=Resumed, resumedBy=startup, claimsBlocked=false) is then the only restart proof.
# ATRIUM_GATE_VERIFY_IMAGE=true

# Only for a private GHCR package; never commit it.
# ATRIUM_GATE_REGISTRY_TOKEN=<token>
```

The maintenance API is a machine surface with its own deployment key, not a browser session. It
returns `401` without `ATRIUM_MAINTENANCE_KEY`, and it stays LAN/VPN-only anyway. Do not put it
behind a public URL, do not add it to `ATRIUM_GATE_*` examples as a public host, and do not disable
its drain to make a runner work. The gate is the only thing that needs to reach it.

### systemd timer

The units in [`systemd/`](systemd/) run the gate every five minutes. Enable the timer only after
`--assert-single-deployer` passes: the gate's guard, not the timer, is what keeps the Komodo
schedule off, and the first pass applies it.

```bash
sudo cp deploy/komodo/systemd/agentatrium-deploy-gate.service /etc/systemd/system/
sudo cp deploy/komodo/systemd/agentatrium-deploy-gate.timer /etc/systemd/system/
sudo systemctl daemon-reload
# Preflight: the guard must be able to disable and verify the Komodo schedule.
bash /opt/agentatrium/deploy/komodo/holly-deploy-gate.sh --assert-single-deployer
sudo systemctl enable --now agentatrium-deploy-gate.timer
```

Adjust `WorkingDirectory`, `User` and `Group` in the service to the checkout path and the deploy
user. The service needs Docker access for the running-digest check (`Group=docker` in the example);
use a dedicated group rather than root where possible. The unit sets
`StateDirectory=agentatrium` / `StateDirectoryMode=0750`, so systemd creates
`/var/lib/agentatrium` owned by `User=:Group=` before `ExecStart`. If you change
`ATRIUM_GATE_STATE_FILE`, change the StateDirectory (or create and chown the new parent) with it.

A cron entry is equivalent. `set -a` is required: the env file assigns shell variables and cron
starts a fresh shell, so without allexport the gate child process sees none of the
`ATRIUM_GATE_*` settings and refuses at the single-deployer guard.

```cron
*/5 * * * * set -a; . /etc/agentatrium/deploy-gate.env; set +a; bash /opt/agentatrium/deploy/komodo/holly-deploy-gate.sh --once >> /var/log/agentatrium-deploy-gate.log 2>&1
```

The unit lists the expected gate outcomes in `SuccessExitStatus=0 2 3 4 5 10 17`, so a denied
drain, an unreachable registry or API, a failed deploy and an overlapping run do not mark the
timer unit failed; the state file and journal carry the status. A configuration error (`64`) and an
unwritable state directory (`73`) still fail the unit.

## Deploy command examples

The deploy command is the installation's pull-and-restart step. It must pull the GHCR image and it
must be safe to run only after the drain; the gate enforces that ordering and supplies the exact
digest.

```bash
# Recommended: pull + restart the live compose stack. ATRIUM_APP_IMAGE is set by the gate to the
# drained digest, so both commands use the same revision.
ATRIUM_GATE_DEPLOY_COMMAND='cd /mnt/user/appdata/komodo/periphery/stacks/agentatrium-preview \
  && docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml pull app \
  && docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml up -d app'

# Or pass the same command after -- for a manual run.
bash deploy/komodo/holly-deploy-gate.sh --once -- \
  docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml pull app

# A Komodo procedure deploy is acceptable ONLY if the procedure itself pulls the new GHCR digest
# (for example a Komodo stack update that runs `docker compose pull`). A plain
# `komodo-cli deploy`/stack restart replays the old image, never satisfies the running-digest
# check, and is not a valid gate command.
```

`ATRIUM_APP_IMAGE` is exported to both forms (`-- args` and `ATRIUM_GATE_DEPLOY_COMMAND`) as
`ghcr.io/erikibolya/agentatrium@sha256:<digest>`. `deploy/preview/compose.komodo.yaml` reads it and
drops `build`, so the live container runs the merged dev image.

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
| No new digest | Exits `0`; no drain, no deploy. The single-deployer guard still runs and disables a re-enabled schedule. | Keeps running. |
| Komodo schedule cannot be disabled/verified | Exits `64` before the digest poll and before any drain; records `status=single-deployer-unverified`. | Keeps running; nothing was drained. |
| Drain `TimedOut` / denied | Exits `3`, records `status=denied`; the drain script aborts and resumes the loops. The deploy command never runs. | Keeps running. |
| Drain endpoint unreachable | Exits `2`, records `status=unreachable`; no deploy. | Keeps running. |
| Deploy command fails, old app still reachable | Polls the verify window, then calls `POST /api/maintenance/abort` so the loops are not left paused, records `status=failed`, exits `4`. | Keeps running. |
| Deploy command fails, old app unreachable for the whole verify window | Records `status=failed` with the abort command, exits `4`. It cannot resume a dead app. | Unknown; fix the deploy and start the old container. |
| Deploy restarts but never resumes | Polls the verify window, calls abort explicitly if possible, records `status=failed`, exits `4`. | New container is up but not reopened; the state file says so. |
| App reports `Resumed` without `resumedBy=startup` | Treats it as an unproven restart (a previous explicit resume is not proof), aborts if possible, records `status=failed`, exits `4`. | Depends on the deploy; the state file names the missing startup marker. |
| App reports `Resumed`/`resumedBy=startup` but `claimsBlocked` stays true | Treats it as an unverified reopen (the gate still blocks new work), aborts if possible, records `status=failed`, exits `4`. The status names `claimsBlocked`, not a missing marker. | Depends on the deploy; the state file names the blocked gate. |
| Deploy restarts with a short unreachable window | The status and running-digest checks keep polling through the restart and record `deployed` once the new process reports `Resumed`/`resumedBy=startup`/`claimsBlocked=false`. | New container is up and verified. |
| New instance resumes but the running digest is wrong or unreadable | Records `status=failed`, exits `5`. The app is up and resumed; fix `ATRIUM_GATE_CONTAINER` or the image tag. | New container is up; the digest check failed. |
| Another gate run holds the lock | Exits `17`; no deploy. | Keeps running. |
| State directory unwritable | Exits `73` before draining; prints the `StateDirectory`/`install -d` fix. A verified deploy whose digest cannot be persisted also exits `73` instead of reporting success. | Keeps running. |
| New digest but no deploy command / no URL | Exits `64` before draining; records `status=misconfigured`. | Keeps running. |

The state file is the source of truth. A `denied`/`failed` record keeps `deployed_digest` at the
old value, so the next tick retries the same digest; it never silently marks a failed deploy as
done. The pre-drain write probe and the mandatory post-deploy write mean a permission problem can
never turn a verified deploy into a repeated restart.

## Runbook self-test

Run this on Holly after installing or changing the gate:

```bash
# 1. Offline checks: image/digest parsing, deploy digest reference, state round-trip (including
#    the unwritable-directory refusal), the lock and the single-deployer verdict parsing.
bash /opt/agentatrium/deploy/komodo/holly-deploy-gate.sh --self-test
# expected: holly-deploy-gate self-test passed.

# 1a. Offline checks for the Komodo schedule helper (request bodies, response parsing, id guard).
bash /opt/agentatrium/deploy/komodo/komodo-schedule.sh --self-test
# expected: komodo-schedule self-test passed.

# 1b. The state directory the timer uses is writable by the service user.
sudo -u agentatrium test -w /var/lib/agentatrium && echo "state directory writable"

# 1c. The gate can actually disable the Komodo Global Auto Update schedule. This does not drain,
#     pull or restart anything.
bash /opt/agentatrium/deploy/komodo/holly-deploy-gate.sh --assert-single-deployer
# expected: single deployer verified: the Komodo Global Auto Update schedule is disabled.

# 2. The app is reachable from Holly (and only from Holly/LAN/VPN).
curl -fsS "$ATRIUM_MAINTENANCE_URL/api/maintenance/status"   -H "X-Atrium-Maintenance-Key: $ATRIUM_MAINTENANCE_KEY"
# expected: 200 with state, instanceId (the drain row's creator), resumedBy, claimsBlocked,
# activeRunCount, reviewerSessionCount.

# 3. Record the current digest without a restart.
bash /opt/agentatrium/deploy/komodo/holly-deploy-gate.sh --baseline
bash /opt/agentatrium/deploy/komodo/holly-deploy-gate.sh --status
# expected: pending=no.

# 4. Prove the denial path: make the app busy (start a run or a reviewer session), then run
#    --once. The gate must exit 3, print the remaining work, and the app must still report the
#    denied drain (no startup recovery occurred). With no live work the drain is Ready and the
#    deploy runs.

# 5. Prove the success path: merge a dev change, wait for CI to publish, then run --once.
#    Expected: drain state=Ready, deploy command runs, the gate polls through the restart until the
#    new process reports Resumed with resumedBy=startup and claimsBlocked=false, the running digest
#    matches, and the state file records deployed_digest. A short unreachable window is normal and
#    is not a failure.
```

The automated tests in `tests/AgentAtrium.Tests/Deploy/HollyDeployGateTests.cs` mirror steps 4 and
5 against a loopback maintenance API, including the denied drain, a restart with a temporary
unreachable window, a failed deploy, digest mismatch, the single-deployer guard and the lock.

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
| `failed` with "startup-recovery marker" / `resumedBy` | The status says `Resumed` but `resumedBy` is not `startup`: the new process did not recover the drain (or a previous explicit resume is still recorded). Inspect the new container's startup logs and `MaintenanceStartupService`; the gate released the drain where possible. |
| `failed` with "claimsBlocked" | The status says `Resumed`/`resumedBy=startup`, but `claimsBlocked` stayed true: the reopened gate still blocks new work. Check `GET /api/maintenance/status` and the new container's logs; the gate aborted the drain where possible. |
| `failed` with "digest does not match" | `ATRIUM_GATE_CONTAINER` points at the wrong container, or the deploy pulled a different tag/digest. The app is up; fix the tag and rerun. |
| `misconfigured` | Set `ATRIUM_MAINTENANCE_URL`, `ATRIUM_GATE_DEPLOY_COMMAND` (or `-- args`) and do not set `ATRIUM_MAINTENANCE_ENABLED=false`. |
| `single-deployer-unverified` / exit `64` before any drain | The gate could not read or disable the Komodo Global Auto Update schedule. Check `ATRIUM_GATE_KOMODO_*` (URL, service-user key/secret, procedure id) and run `--assert-single-deployer`. Nothing was drained or restarted. |
| Exit `17` | Another gate run holds the lock. Check `ps` and the lock's pid; remove a stale lock only after confirming no deploy is in flight. |
| App restarted outside a drain | The Global Auto Update schedule was re-enabled and the gate has not run yet. Run the gate (`--once`) so its guard disables the schedule; the stack template keeps `auto_update = false`. |
