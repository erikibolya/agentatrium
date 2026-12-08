# Komodo auto-update must be disabled — the Holly gate is the only deployer

A green merge to `dev` publishes `ghcr.io/erikibolya/agentatrium:dev`. Publishing is not
deploying. The app restart is owned by [`holly-deploy-gate.sh`](holly-deploy-gate.sh) on Holly,
because a GitHub-hosted runner cannot resolve the LAN/VPN-only `agent-atrium.ibolya.cz` and the
maintenance API must not be exposed publicly or weakened to make the runner work.

## What changed

The old 15-minute Komodo Global Auto Update path must be off: it cannot call the drain, so a
schedule tick would restart the app mid-run. It is also redundant, because the Holly gate polls
GHCR and deploys the same image after a `Ready` drain. The gate disables the schedule itself on
every pass (see below), so this is no longer an operator-only promise.

The workflow now:

1. builds and tests;
2. builds the image without pushing;
3. pushes the image tags;
4. writes a run-summary hand-off to the Holly gate.

It does **not**:

- call `ATRIUM_MAINTENANCE_URL` or any internal host;
- send a `KOMODO_AUTO_UPDATE_WEBHOOK_URL` request;
- run `atrium-maintenance.sh finish` or keep a CI-side drain paused.

The drain/restart runbook is [`drain-before-deploy.md`](drain-before-deploy.md); the Holly gate
installation, single-deployer rule and failure table are in
[`holly-deploy-gate.md`](holly-deploy-gate.md).

## One deployer only

The gate is the only deployer. It enforces this itself and the versioned configuration removes
the other paths:

1. **Global Auto Update procedure/schedule:** the gate's single-deployer guard disables the live
   schedule on every pass through `komodo-schedule.sh` and refuses to deploy when it cannot verify
   `schedule_enabled=false`. A Resource Sync must not re-enable it; if it does, the gate turns it
   off again before the next deploy.
2. **Stack auto-update:** set `auto_update = false` on the stack resource. Keep
   `auto_pull = false`; the gate's deploy command runs `docker compose pull app` itself with the
   exact drained GHCR digest, so a Komodo auto-pull would deploy outside the drain.
3. **No CI webhook:** leave `.github/workflows/ci.yml` without a Komodo trigger. The gate runs the
   deploy command itself. Delete the now-unused `KOMODO_AUTO_UPDATE_WEBHOOK_URL`,
   `KOMODO_AUTO_UPDATE_WEBHOOK_SECRET` and `ATRIUM_MAINTENANCE_URL` GitHub Actions secrets; they
   cannot make the runner reach the internal host and must not be reintroduced.

The gate also holds an atomic state lock, so overlapping timer ticks or manual runs cannot deploy
twice. Together with the guard, there is one deployer only.

### The gate disables the live schedule itself

The **live** Komodo Global Auto Update schedule is made on Holly and is not versioned here, so the
repository cannot rely on a one-time operator edit. Instead, the Holly gate enforces it on every
pass: before it polls GHCR, drains or deploys, it runs
[`komodo-schedule.sh`](komodo-schedule.sh) `ensure-disabled`. That reads the Global Auto Update
procedure and, when `config.schedule_enabled` is true, writes
`POST /write/UpdateProcedure` with `schedule_enabled=false`, then requires the verified answer.
If the schedule cannot be disabled or verified, the gate records
`status=single-deployer-unverified` and exits `64` **without draining or restarting anything**, so
the gate can never be the second deployer and cannot act while another one may be live.

The stack template still sets `auto_update = false` / `auto_pull = false`, and the workflow still
has no Komodo trigger, so no versioned path pulls or restarts the app outside the gate.

Record the verification on Holly:

```bash
# A. The gate disables and verifies the schedule (no drain, no deploy).
bash /opt/agentatrium/deploy/komodo/holly-deploy-gate.sh --assert-single-deployer

# B. Only the gate timer may deploy Atrium.
sudo systemctl list-timers --all | grep -i atrium

# C. No Komodo trigger or webhook secret in the workflow.
! grep -nE 'Trigger Komodo auto-update|KOMODO_AUTO_UPDATE_WEBHOOK' .github/workflows/ci.yml

# D. The gate owns the state and the lock.
cat /var/lib/agentatrium/deploy-gate.state
```

A schedule re-enabled in Komodo is disabled again on the next gate tick. The gate keeps its own
`status=deployed` record only after a verified drain and restart; the runbook in
[`holly-deploy-gate.md`](holly-deploy-gate.md) carries the full single-deployer guard details.

## Manual trigger script (legacy, gated)

`trigger-auto-update.sh` remains in the repository for a manual, gated deploy. It is not called by
CI and must not be run from a GitHub-hosted runner.

- With `ATRIUM_MAINTENANCE_DRAINED=1` the caller has already drained (for example the Holly gate
  passed its `Ready` drain); the script sends the signed webhook and observes `Resumed`.
- Without that flag it performs the drain itself and refuses to send the webhook on a denial.
- It refuses to wake Komodo when `ATRIUM_MAINTENANCE_URL` is unset while the gate is enabled, even
  if the caller sets `ATRIUM_MAINTENANCE_DRAINED=1`. An unset URL must never become an ungated
  deploy.

The signing and failure behaviour live in [`trigger-auto-update.sh`](trigger-auto-update.sh). The
script signs the raw JSON body with HMAC-SHA256, matching Komodo's GitHub webhook listener, and
puts the result in `X-Hub-Signature-256`. The known-vector self-test runs on every pull request:

```bash
bash deploy/komodo/trigger-auto-update.sh --self-test
```

### Manual webhook setup

The webhook URL/secret are only needed for the legacy manual path. Never put them in a compose
file, `appsettings.json` or the repository.

1. In Komodo, open the procedure's **Config → Webhooks**. Copy the **Webhook URL** for the `dev`
   branch (or `__ANY__`).

   ```text
   https://<komodo-host>/listener/github/procedure/<procedure-id>/dev
   ```

2. Generate a secret and set it in Komodo (a **Webhook Secret** override on the procedure, or
   Core's `KOMODO_WEBHOOK_SECRET`):

   ```bash
   openssl rand -hex 32
   ```

3. Store the values for the manual run. Do not add them to the GitHub workflow:

   ```bash
3. Store the values for the manual run. Do not add them to the GitHub workflow:

   ```bash
   export KOMODO_AUTO_UPDATE_WEBHOOK_URL='<url>'
   export KOMODO_AUTO_UPDATE_WEBHOOK_SECRET='<secret>'
   export ATRIUM_MAINTENANCE_URL='https://<atrium-host>'
   export ATRIUM_MAINTENANCE_KEY='<same value as Maintenance__ApiKey>'
   ```

   The maintenance API returns `401` without the deployment key, and
   `atrium-maintenance.sh` fails closed before calling it when `ATRIUM_MAINTENANCE_KEY` is
   missing.

4. Run it through the gate (or with a drain already completed):

   ```bash
   ATRIUM_MAINTENANCE_DRAINED=1 \
   KOMODO_WEBHOOK_BODY='{"ref":"refs/heads/dev"}' \
   bash deploy/komodo/trigger-auto-update.sh
   ```

   Expected output: `Komodo auto-update webhook accepted (HTTP 200)`.

### Rotate the webhook secret

1. Generate a new secret with `openssl rand -hex 32`.
2. Update the **Webhook Secret** override on the Komodo procedure (or Core's
   `KOMODO_WEBHOOK_SECRET` if no override is used).
3. Update `KOMODO_AUTO_UPDATE_WEBHOOK_SECRET` wherever the manual run reads it.
4. Verify with a signed request:

   ```bash
   KOMODO_AUTO_UPDATE_WEBHOOK_URL='<url>' \
   KOMODO_AUTO_UPDATE_WEBHOOK_SECRET='<new secret>' \
   KOMODO_WEBHOOK_BODY='{"ref":"refs/heads/dev"}' \
   ATRIUM_MAINTENANCE_DRAINED=1 \
   bash deploy/komodo/trigger-auto-update.sh
   ```

   Expected output: `Komodo auto-update webhook accepted (HTTP 200)`.

5. Remove the old value from Komodo and delete any local copy. A request signed with the old
   secret now returns `401 Unauthorized` in Komodo's log.

The change is not zero-downtime: between steps 2 and 3 one side has the new secret and the other
the old one. Do the two updates back to back. A failed manual trigger changes nothing about the
gate; the gate still polls GHCR on its timer.

If the procedure is recreated, its URL changes. Update the manual URL as well; the secret can stay
the same if the override is recreated with the same value.

## Disable the legacy trigger

- **Soft off:** set `KOMODO_AUTO_UPDATE_ENABLED=false` for the manual run. The script logs that it
  is disabled and exits without a request.
- **Remove the credentials:** delete the local URL/secret copies. The script logs a warning and
  skips.
- **Permanent removal:** delete `deploy/komodo/trigger-auto-update.sh` and its test once no manual
  gated path needs it. The Holly gate does not depend on the webhook.

## Troubleshooting

| Symptom | Check |
|---|---|
| CI is green but the app did not restart | The Holly gate timer is not running, or it has not seen a new digest. Check `systemctl status agentatrium-deploy-gate.timer`, `--status` and the state file. |
| App restarted without a drain | Global Auto Update or stack auto-update is still enabled. Run the gate (`--once`) so its guard disables the schedule, and keep `auto_update = false`; the gate must be the only deployer. |
| Gate says `denied` | A run or reviewer session is live. Check `remainingWork`; the drain aborted and resumed the loops. The old container still runs. |
| Gate says `failed` with the old container running | The deploy command failed before the restart. The gate aborted the drain; fix the command and rerun `--once`. |
| `401 Unauthorized` from Komodo (manual path) | The webhook secret and the Komodo override/Core secret do not match. Re-enter both; the signature is over the exact JSON body. |
| `400 Bad Request` | The procedure or stack id in the URL does not exist, or the body is not valid JSON. |
| `404 Not Found` from Komodo | Wrong listener path. Procedure URLs end in `/listener/github/procedure/<id>/<branch>`; stack deploy URLs end in `/listener/github/stack/<id>/deploy`. |
| `curl timeout` or `Could not resolve host` from a CI runner | Expected: the internal host is not reachable from GitHub. Use the Holly gate; do not expose the maintenance API. |
| Komodo accepts the hook but nothing deploys | For the legacy path, the stack auto-update is now disabled. Use the gate's deploy command instead. |

The webhook URL is stored as a secret because it identifies a privileged procedure; it is not
itself authentication. The HMAC secret is the authentication. Do not log request headers, and do
not add the URL or secret to a compose file, `appsettings.json` or the repository.
