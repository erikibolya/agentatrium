# Drain before an Atrium app deploy

AgentAtrium hosts the supervisor loops for every project in one app container. A Komodo image
refresh restarts that container, so an in-flight agent turn or reviewer session would be lost:
the app's in-memory waiters disappear, lease recovery marks the run failed/retried, and the same
work can be duplicated. The deployment drain makes the restart wait for live work or fail closed.

The drain is **app-wide**. Pausing only the Atrium project would still lose a run in another
project, so the gate pauses every running project loop and blocks every claim.

## What the app exposes

| Endpoint | Purpose |
|---|---|
| `POST /api/maintenance/drain` | Blocks claims, pauses every running loop, then waits for live work. `{"timeoutSeconds":300,"wait":true}`. |
| `GET /api/maintenance/status` | Live state, active run count, reviewer-session count, paused project ids and a remaining-work list. |
| `POST /api/maintenance/resume` | Marks the deploy successful and resumes the loops this drain paused. |
| `POST /api/maintenance/abort` | Cancels the deploy, resumes the paused loops and records any work that was still live. |

All four are local/LAN endpoints until the application authentication boundary exists. Do not
publish them to the internet.

### What counts as live work

- **Active run:** a run in `Starting`, `Running` or `WaitingForApproval`, in any project.
- **Reviewer session:** a `Review` task whose latest run succeeded and has neither a reviewer
  verdict nor a decision. The verdict is written only after the reviewer OpenCode session ends, so
  a missing verdict is the live reviewer gate (in flight or interrupted by a crash). A
  reviewer-approved run waiting for a human decision is durable: the restart cannot lose it, so it
  does not hold the deploy.

The drain returns `Ready` only when both counts are zero. `POST /drain` answers `200` for `Ready`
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

The deployer does not have to call resume, but the trigger does call `wait-resumed`: polling
`GET /api/maintenance/status` until `Resumed` also proves the new container is healthy and its
API works. `POST /api/maintenance/resume` remains available for a manual completion.

A drain assumes a **single app replica**. Two app processes sharing one database would see each
other's drain rows; do not scale the app horizontally without adding an instance heartbeat.

## Timeout and abort behaviour

- The wait budget is `Maintenance:DrainTimeoutSeconds` (default 300) and is clamped to
  `Maintenance:MaxDrainTimeoutSeconds` (default 3600). The CI variables
  `ATRIUM_MAINTENANCE_TIMEOUT_SECONDS` and `ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS` override the
  caller's budgets.
- A hung run or reviewer session is not allowed to freeze deploys forever. At the deadline the
  drain records `TimedOut` with the remaining run/review identifiers and leaves every loop
  paused.
- The CI gate treats `TimedOut` as a denial: it prints the remaining work, calls
  `POST /api/maintenance/abort` (which resumes the loops), and **does not send the Komodo
  webhook**. The deploy is skipped, not restarted mid-run.
- `POST /api/maintenance/abort` records `Aborted` and keeps the remaining counts in the report, so
  an aborted deploy is visible instead of silent. If the app process is unreachable, the caller
  must not restart it; the loops stay paused until a reachable resume/abort.
- A new process that starts after a crash during a drain reports `Resumed` with a message that
  the previous process did not finish the drain. Runs from the old process are not replayed by the
  drain; lease recovery remains the owner of stale leases.

## Komodo / CI wiring

`.github/workflows/ci.yml` passes these secrets/variables to the existing
`deploy/komodo/trigger-auto-update.sh`:

| Name | Kind | Meaning |
|---|---|---|
| `ATRIUM_MAINTENANCE_URL` | GitHub Actions **secret** | Base URL of the app, reachable from the runner (LAN/VPN or a self-hosted runner). |
| `ATRIUM_MAINTENANCE_TIMEOUT_SECONDS` | repository **variable** | Optional drain budget override. |
| `ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS` | repository **variable** | Optional wait for the new app to report `Resumed`. |
| `ATRIUM_MAINTENANCE_ENABLED` | repository **variable** | `false` disables the gate. |

Set the URL without a trailing slash and without credentials:

```bash
gh secret set ATRIUM_MAINTENANCE_URL --repo erikibolya/AgentAtrium
# optional:
gh variable set ATRIUM_MAINTENANCE_TIMEOUT_SECONDS --repo erikibolya/AgentAtrium --body 600
gh variable set ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS --repo erikibolya/AgentAtrium --body 240
```

The trigger then runs this order:

1. `deploy/komodo/atrium-maintenance.sh drain` → fail closed if not `Ready`;
2. send the signed Komodo webhook (no webhook if the drain failed);
3. `deploy/komodo/atrium-maintenance.sh wait-resumed` → report whether the new process resumed.

This CI step is dev-only. Any other deploy path — a release image, a manual Komodo deploy, a
Holly script or the scheduled Global Auto Update — must run the same drain first. The script is
the contract; call it with `ATRIUM_MAINTENANCE_URL` set and only restart when it exits `0`.

A drain failure exits the step with a GitHub warning and the step keeps `continue-on-error: true`,
so the image publish stays green while the deploy is skipped. If the trigger exits after draining
but before the webhook was accepted — an unreachable or non-2xx Komodo webhook, or any error in
between — its single `EXIT` trap calls `abort`, so the loops do not stay paused for a deploy that
never happened. The trigger must keep exactly one `EXIT` trap; a second `trap ... EXIT` replaces it
and silently disables this resume.

If `ATRIUM_MAINTENANCE_URL` is unset, the script keeps the old best-effort behaviour and logs a
loud warning: a restart can lose a live agent turn. Do not rely on that path in production.

### The scheduled Komodo path

The Komodo Global Auto Update schedule is not able to call the app. It is still a fallback for a
missed CI trigger, but it bypasses the drain. Before relying on the schedule for production:

- run the same gate from a Holly script immediately before the scheduled deploy, or
- disable the scheduled auto-update and keep the CI trigger as the only deploy path.

A Holly wrapper can use the same script; the app URL is on the LAN:

```bash
export ATRIUM_MAINTENANCE_URL='https://agent-atrium.ibolya.cz'
export ATRIUM_MAINTENANCE_TIMEOUT_SECONDS=300
bash deploy/komodo/atrium-maintenance.sh drain &&
  komodo-cli deploy agentatrium-preview &&
  bash deploy/komodo/atrium-maintenance.sh wait-resumed
```

`komodo-cli` is illustrative: use the actual Komodo CLI/API command of the installation. The
important rule is that no restart command runs unless `drain` exited `0`, and the wrapper never
starts a second deploy before the status reports `Resumed`.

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
the counts recorded when the drain began. `remainingWork` lists each blocking run or review by id
and title so a timeout is actionable.
