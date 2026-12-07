# Immediate Komodo auto-update after a dev image publish

A green merge to `dev` publishes `ghcr.io/erikibolya/agentatrium:dev`. Komodo's Global Auto
Update procedure still runs on its normal schedule (currently every 15 minutes), so without a
trigger a fresh image can sit in the registry until the next tick.

The `publish-image` job in `.github/workflows/ci.yml` now sends a signed Komodo webhook right after
the `Build and push` step succeeds. Komodo runs the Global Auto Update procedure, sees the new
`dev` digest and redeploys the stack. The scheduled run is unchanged and remains the fallback.

Before sending the webhook the trigger runs the app-wide deployment drain described in
[`drain-before-deploy.md`](drain-before-deploy.md). A drain that is not ready (or times out)
aborts the deploy and resumes the paused loops instead of restarting the app mid-run.

> The scheduled Global Auto Update path does not call the drain. Use it only as a fallback when no
> agent work is active, or gate it from Holly as described in the drain runbook.

The trigger is best effort by design:

- it runs only for a push to `dev`, after the image push step has completed successfully;
- a missing secret, an unreachable Komodo, a timeout or a non-2xx response logs a GitHub Actions
  warning and exits `0`, and the step also sets `continue-on-error: true`;
- the publish job stays green and the 15-minute schedule catches the missed update.

The signing and failure behaviour live in [`trigger-auto-update.sh`](trigger-auto-update.sh). The
script signs the raw JSON body with HMAC-SHA256, matching Komodo's GitHub webhook listener, and
puts the result in `X-Hub-Signature-256`. The known-vector self-test runs on every pull request:

```bash
bash deploy/komodo/trigger-auto-update.sh --self-test
```

## One-time setup

The deploy gate also needs `ATRIUM_MAINTENANCE_URL` (and optionally the timeout variables) as
described in [`drain-before-deploy.md`](drain-before-deploy.md). Without it the trigger logs a
warning and skips the drain, so a restart can interrupt a live run.

The URL and secret are GitHub Actions secrets; never commit them, put them in a compose file or
paste them into a task report.

1. In Komodo, open **Procedures → Global Auto Update → Config → Webhooks**. Confirm webhooks are
   enabled and copy the **Webhook URL** for the `dev` branch (or `__ANY__` if the procedure should
   accept every branch). The URL looks like:

   ```text
   https://<komodo-host>/listener/github/procedure/<procedure-id>/dev
   ```

   A stack deploy webhook works too: use the stack's **Deploy** URL, for example
   `/listener/github/stack/<stack-id>/deploy`. In that case the stack's branch must be `dev`,
   because Komodo compares it with the body's `ref`.

2. Generate a secret and set it in Komodo. Either:

   - set a **Webhook Secret** override on the Global Auto Update procedure (recommended: it can be
     rotated without changing the global secret), or
   - leave the override empty to use Komodo Core's `KOMODO_WEBHOOK_SECRET`.

   ```bash
   openssl rand -hex 32
   ```

3. Store the URL and secret as GitHub Actions secrets in the repository. Use the prompts so the
   values never appear in shell history:

   ```bash
   gh secret set KOMODO_AUTO_UPDATE_WEBHOOK_URL --repo erikibolya/AgentAtrium
   gh secret set KOMODO_AUTO_UPDATE_WEBHOOK_SECRET --repo erikibolya/AgentAtrium
   ```

   The UI equivalent is **Settings → Secrets and variables → Actions → New repository secret**.

4. Merge or push a change to `dev`. In the Actions run, the **Trigger Komodo auto-update** step
   should log `Komodo auto-update webhook accepted (HTTP 200)`. Komodo's activity log should show
   an authenticated webhook and a Global Auto Update run. If it does not, see troubleshooting
   below; the next scheduled run is still there.

Until the two secrets exist, the step logs a warning and skips. That is intentional: the first
merge after this change must not fail because the deployment hook is not configured yet.

## Rotate the webhook secret

Rotating the secret changes nothing about the schedule or the image tag.

1. Generate a new secret with `openssl rand -hex 32`.
2. Update the **Webhook Secret** override on the Komodo procedure (or Core's
   `KOMODO_WEBHOOK_SECRET` if no override is used).
3. Update the GitHub Actions secret `KOMODO_AUTO_UPDATE_WEBHOOK_SECRET` to the same value.
4. Verify with a signed request:

   ```bash
   KOMODO_AUTO_UPDATE_WEBHOOK_URL='<url>' \
   KOMODO_AUTO_UPDATE_WEBHOOK_SECRET='<new secret>' \
   KOMODO_WEBHOOK_BODY='{"ref":"refs/heads/dev"}' \
   bash deploy/komodo/trigger-auto-update.sh
   ```

   Expected output: `Komodo auto-update webhook accepted (HTTP 200)`.

5. Remove the old value from Komodo and delete any local copy. A request signed with the old
   secret now returns `401 Unauthorized` in Komodo's log.

The change is not zero-downtime: between steps 2 and 3 one side has the new secret and the other
the old one. Do the two updates back to back. A failed trigger in that window only means the next
15-minute run performs the deploy.

If the procedure is recreated, its URL changes. Update `KOMODO_AUTO_UPDATE_WEBHOOK_URL` as well;
the secret can stay the same if the override is recreated with the same value.

## Disable the trigger

The scheduled Global Auto Update keeps working in every option below; it is never disabled here.

- **Soft off, no workflow edit (recommended):** set the repository variable
  `KOMODO_AUTO_UPDATE_ENABLED` to `false`. The step logs that it is disabled and exits without a
  request.

  ```bash
  gh variable set KOMODO_AUTO_UPDATE_ENABLED --repo erikibolya/AgentAtrium --body false
  ```

  Set it to `true`, or delete the variable, to turn the trigger back on.

- **Remove the credentials:** delete the `KOMODO_AUTO_UPDATE_WEBHOOK_URL` secret (and optionally
  the secret). The step logs a warning, skips, and the publish stays green.

  ```bash
  gh secret delete KOMODO_AUTO_UPDATE_WEBHOOK_URL --repo erikibolya/AgentAtrium
  ```

- **Permanent removal:** delete the `Trigger Komodo auto-update` step from
  `.github/workflows/ci.yml`. Keep the Komodo schedule; a green dev publish still deploys within
  15 minutes.

## Troubleshooting

| Symptom | Check |
|---|---|
| `401 Unauthorized` from Komodo | The GitHub secret and the Komodo override/Core secret do not match. Re-enter both; remember the signature is over the exact JSON body. |
| `400 Bad Request` | The procedure or stack id in the URL does not exist, or the body is not valid JSON. Copy the URL from the resource's Webhooks page again. |
| `404 Not Found` | Wrong listener path. Procedure URLs end in `/listener/github/procedure/<id>/<branch>`; stack deploy URLs end in `/listener/github/stack/<id>/deploy`. |
| `curl` timeout or `Could not resolve host` | The GitHub-hosted runner cannot reach Komodo. Expose only `/listener` through a public reverse proxy (keep the UI and API private), or run the job on a self-hosted runner on the same network. Use HTTPS: the signature protects integrity, not the URL or the body's confidentiality. |
| Step logs a warning but the job is green | Expected. The image publish succeeded; the schedule is the fallback. Check the warning text for the missing secret, HTTP status or curl exit code. |
| Drain warning: not ready or timed out | An active run or reviewer session was still live. The webhook was not sent and the loops were resumed by `atrium-maintenance.sh abort`. Check `GET /api/maintenance/status` → `remainingWork`, clear or wait for the run/review, then re-run the deploy. Do not restart the app by hand. |
| `Komodo auto-update webhook could not be reached` after a successful drain | The deploy did not happen. The trigger's `EXIT` trap called `abort`, so the loops are resumed; fix the webhook URL or runner connectivity and re-run. Do not restart the app to "unstick" a drain. |
| Komodo accepts the hook but nothing deploys | The stack is not enabled for auto-update, the image tag changed but the stack is pinned to another tag, or the procedure failed. Check the Komodo procedure run and the stack's auto-update setting. |

The webhook URL is stored as a secret because it identifies a privileged procedure; it is not
itself authentication. The HMAC secret is the authentication. Do not log request headers, and do
not add the URL or secret to a compose file, `appsettings.json` or the repository.
