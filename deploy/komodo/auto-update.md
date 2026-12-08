# Immediate Komodo auto-update after a dev image publish

A green merge to `dev` publishes `ghcr.io/erikibolya/agentatrium:dev`. Komodo's Global Auto
Update procedure still runs on its normal schedule (currently every 15 minutes), so without a
trigger a fresh image can sit in the registry until the next tick.

`publish-image` in `.github/workflows/ci.yml` now has this order:

1. **Drain active Atrium work before publishing** — app-wide drain, mandatory for every publish
   (`dev`, `main` and tags).
2. **Build image** — no push; a build failure is provably "no image".
3. **Push image** — only reached when the drain is `Ready` and the build succeeded.
4. **Trigger Komodo auto-update** — sends the signed webhook and waits for `Resumed`.
5. **Release the drain when no image was published** — aborts a still-paused drain only when the
   push step never started (`skipped`). A failed or cancelled push is an unknown outcome: the tag
   may already be new, so the drain stays paused with a clear next step.

The ordering is the safety property. A denied or timed-out drain fails step 1, so no new image
digest is published; the scheduled Global Auto Update has nothing new to pull and cannot restart
the app mid-run. Draining after the push would leave the refused image in GHCR, and the schedule
would perform the very restart the drain refused.

The drain runbook is [`drain-before-deploy.md`](drain-before-deploy.md), including the
first-deploy bootstrap and the non-CI wrapper.

The shared project checkout that the review gate merges into has its own preflight and explicit
sync/repair runbook: [`../../docs/CHECKOUT_SYNC.md`](../../docs/CHECKOUT_SYNC.md). Read it before
recovering a stale `dev`, a stale auto-sync PR or a `ReviewCheckoutNotReady`/`NoProgress` stop;
the app never replays a merge against a stale base. When a stale local auto-sync branch still has
a remote counterpart, the sync repairs the local default and returns the typed
`AutoSyncPullRequestOpen` blocker naming that remote branch; close or supersede the PR and run the
sync again rather than waiting for it to clear by itself.

## Failure behaviour

- A missing `ATRIUM_MAINTENANCE_URL` fails the **drain** step (the trigger also refuses to send a
  webhook when the gate is enabled and the URL is unset, including the CI path that sets
  `ATRIUM_MAINTENANCE_DRAINED=1`). The publish is skipped; nothing new is in GHCR. This is
  intentional: an unset URL must never silently deploy ungated.
- A drain that is denied or times out fails step 1 before the build. The drain script aborts its
  own drain, so the loops are resumed.
- A failed **build** never starts the push; the cleanup aborts and resumes the drain.
- A failed or cancelled **push** may already have updated the tag. The drain stays paused and the
  workflow prints the next action: verify the digest, then deploy or abort explicitly.
- A missing Komodo secret, an unreachable Komodo or a non-2xx response after a successful push
  only logs a warning and exits `0`. The image is already in GHCR, so the scheduled Global Auto
  Update still deploys it and the new process resumes the loops. The drain is **not** aborted in
  that case: aborting would let the schedule restart mid-run.
- `continue-on-error: true` on the trigger step keeps the image publish green; the warning names
  the failed URL/status.

The signing and failure behaviour live in [`trigger-auto-update.sh`](trigger-auto-update.sh). The
script signs the raw JSON body with HMAC-SHA256, matching Komodo's GitHub webhook listener, and
puts the result in `X-Hub-Signature-256`. The known-vector self-test runs on every pull request:

```bash
bash deploy/komodo/trigger-auto-update.sh --self-test
```

## One-time setup

The deploy gate needs `ATRIUM_MAINTENANCE_URL` (and optionally the timeout variables) as described
in [`drain-before-deploy.md`](drain-before-deploy.md). Without it the drain step fails closed and
no image is published. Configure it after the drain-capable image runs; otherwise
`/api/maintenance/drain` returns `404`. The first-deploy bootstrap is documented in the runbook.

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
   gh secret set ATRIUM_MAINTENANCE_URL --repo erikibolya/AgentAtrium
   gh secret set ATRIUM_MAINTENANCE_KEY --repo erikibolya/AgentAtrium
   ```

   Set the same key in the app environment as `Maintenance__ApiKey`. The maintenance API returns
   `401` without it; the CI drain fails closed.

   The UI equivalent is **Settings → Secrets and variables → Actions → New repository secret**.

4. Merge or push a change to `dev`. In the Actions run, the drain step should log
   `Atrium drain is ready`, the **Trigger Komodo auto-update** step should log
   `Komodo auto-update webhook accepted (HTTP 200)`, and the new container should report
   `Resumed`. Komodo's activity log should show an authenticated webhook and a Global Auto Update
   run. If it does not, see troubleshooting below; the next scheduled run picks up the already
   published image.

## The scheduled path

The Global Auto Update schedule cannot call the drain. It is safe **only** because CI drains before
it publishes: a denied drain leaves the previous digest, so the schedule is a no-op. Keep this true:

- The Atrium stack must watch only the tag CI writes after a `Ready` drain (`dev`). Do not push that
  tag by hand.
- If another pipeline can publish the `dev` tag, disable the schedule or route that deploy through
  `deploy/komodo/gated-deploy.sh`.
- Do not disable the schedule while a drained publish is waiting for its restart, or the loops stay
  paused until you deploy or abort manually.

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
   ATRIUM_MAINTENANCE_DRAINED=1 \
   bash deploy/komodo/trigger-auto-update.sh
   ```

   Expected output: `Komodo auto-update webhook accepted (HTTP 200)`.

5. Remove the old value from Komodo and delete any local copy. A request signed with the old
   secret now returns `401 Unauthorized` in Komodo's log.

The change is not zero-downtime: between steps 2 and 3 one side has the new secret and the other
the old one. Do the two updates back to back. A failed trigger in that window only means the next
15-minute run performs the deploy. The drain from the CI publish stays paused until that deploy.

If the procedure is recreated, its URL changes. Update `KOMODO_AUTO_UPDATE_WEBHOOK_URL` as well;
the secret can stay the same if the override is recreated with the same value.

## Disable the trigger

Disabling the trigger does not disable the drain step. The publish still drains before pushing;
the schedule then deploys the image.

- **Soft off, no workflow edit:** set the repository variable `KOMODO_AUTO_UPDATE_ENABLED` to
  `false`. The trigger logs that it is disabled and exits without a request.

  ```bash
  gh variable set KOMODO_AUTO_UPDATE_ENABLED --repo erikibolya/AgentAtrium --body false
  ```

  Set it to `true`, or delete the variable, to turn the trigger back on.

- **Remove the credentials:** delete the `KOMODO_AUTO_UPDATE_WEBHOOK_URL` secret (and optionally
  the secret). The trigger logs a warning and skips; the publish stays green.

  ```bash
  gh secret delete KOMODO_AUTO_UPDATE_WEBHOOK_URL --repo erikibolya/AgentAtrium
  ```

- **Permanent removal:** delete the `Trigger Komodo auto-update` step from
  `.github/workflows/ci.yml`. Keep the schedule; a green dev publish still deploys within 15
  minutes, after a `Ready` drain.

## Troubleshooting

| Symptom | Check |
|---|---|
| Drain step fails with `ATRIUM_MAINTENANCE_URL is not set` | Configure the secret. The step fails closed on purpose: no image is published. |
| Drain step fails with HTTP 404 | The running image predates the drain API. Follow the first-deploy bootstrap in `drain-before-deploy.md`. |
| Drain step reports `TimedOut` | An active run or reviewer session was still live. The drain script aborted and resumed the loops; no image was published. Check `GET /api/maintenance/status` → `remainingWork`, clear or wait for the run/review, then re-run the deploy. Do not restart the app by hand. |
| `401 Unauthorized` from Komodo | The GitHub secret and the Komodo override/Core secret do not match. Re-enter both; the signature is over the exact JSON body. |
| `400 Bad Request` | The procedure or stack id in the URL does not exist, or the body is not valid JSON. Copy the URL from the resource's Webhooks page again. |
| `404 Not Found` from Komodo | Wrong listener path. Procedure URLs end in `/listener/github/procedure/<id>/<branch>`; stack deploy URLs end in `/listener/github/stack/<id>/deploy`. |
| `curl` timeout or `Could not resolve host` after a successful drain | The image is published and the drain stays paused so the schedule cannot restart mid-run. Fix the URL or runner connectivity; the scheduled run deploys and resumes. If the schedule is disabled, run `atrium-maintenance.sh abort` or deploy through `gated-deploy.sh`. |
| Komodo accepts the hook but nothing deploys | The stack is not enabled for auto-update, the image tag changed but the stack is pinned to another tag, or the procedure failed. Check the Komodo procedure run and the stack's auto-update setting. The loops stay paused until that deploy or an explicit abort. |

The webhook URL is stored as a secret because it identifies a privileged procedure; it is not
itself authentication. The HMAC secret is the authentication. Do not log request headers, and do
not add the URL or secret to a compose file, `appsettings.json` or the repository.
