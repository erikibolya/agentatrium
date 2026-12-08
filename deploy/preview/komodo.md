# Komodo live stack runbook — AgentAtrium preview

This is the reproducible live deployment for `agentatrium-preview`. The Docker Compose template
in this directory is for local review and manual starts; **Komodo owns the live stack** with
`files_on_host = true`. Do not edit a live stack through `docker compose` while Komodo manages it.

> LAN/VPN only. The app requires a first-party account session; bootstrap the administrator from
> the deployment secret store for the first start (see `docs/AUTH.md`). The Traefik IP allowlist is
> defense in depth, not auth. Keep the route off the public internet.

## Paths

| Purpose | Path |
|---|---|
| Source/build clone | `/mnt/user/Development/repos/AgentAtrium-preview` |
| Live Komodo stack directory | `/mnt/user/appdata/komodo/periphery/stacks/agentatrium-preview` |
| Compose files in the live directory | `compose.yaml`, `compose.komodo.yaml` |
| Environment file | `.env` (relative to run directory, mode 600) |
| Model auth file | `/mnt/user/ProgramDataSSD/OpenCode/data/auth.json` (read-only mount) |
| Preview project repo | `/mnt/user/Development/repos/AgentAtrium-preview` -> `/workspace` in both app and OpenCode |

The live Periphery stack root on Holly is `/mnt/user/appdata/komodo/periphery/stacks`, verified
against the live `gablora` stack (`/mnt/user/appdata/komodo/periphery/stacks/gablora`). If Komodo's
stack root is ever reconfigured, change the table, the `run_directory` below and the
`agentatrium-preview` copy commands together. The run directory must be the path as the Komodo
Server/Periphery sees it, not a path inside the Komodo UI container.

## 1. Prepare the source checkout

The preview clone is both the image source and the project repository the supervisor runs against.
Keep it on `dev` and owned by `1000:1000`:

```bash
cd /mnt/user/Development/repos/AgentAtrium-preview
git fetch origin
git switch dev
git pull --ff-only
chown -R 1000:1000 /mnt/user/Development/repos/AgentAtrium-preview
```

The app image runs as the SDK base image's existing `ubuntu` user (uid/gid 1000). The dedicated
OpenCode service also runs as `1000:1000`.

## 2. Use the published GHCR image

The live stack runs the image CI publishes after its tests:

```
ghcr.io/erikibolya/agentatrium:dev
```

`compose.komodo.yaml` drops the `build` section and sets
`image: ${ATRIUM_APP_IMAGE:-ghcr.io/erikibolya/agentatrium:dev}`. The Holly deploy gate exports
`ATRIUM_APP_IMAGE` as the exact digest it drained for
(`ghcr.io/erikibolya/agentatrium@sha256:...`), so `docker compose pull app && docker compose up -d app`
pulls and restarts exactly the merged dev revision. Do not point the live stack at
`agentatrium-preview:local`: the gate verifies the running GHCR digest, so a local-only tag can
never pass verification.

A local source build remains possible for review only, never for the live update path:

```bash
cd /mnt/user/Development/repos/AgentAtrium-preview
docker compose -f deploy/preview/compose.yaml build
```

The first rollout of the gate must pull the current `dev` image once; see
[`deploy/komodo/drain-before-deploy.md`](../komodo/drain-before-deploy.md) for the bootstrap order.

## 3. Sync the live stack files

Create the run directory and copy only the deployment files. Keep the existing `.env`; never
overwrite a real secret file from the repository:

```bash
install -d -m 0755 /mnt/user/appdata/komodo/periphery/stacks/agentatrium-preview
cd /mnt/user/Development/repos/AgentAtrium-preview/deploy/preview
install -m 0644 compose.yaml compose.komodo.yaml /mnt/user/appdata/komodo/periphery/stacks/agentatrium-preview/

# First time only: create .env from the secret source, then chmod 600.
# OPENCODE_PASSWORD = new random value for the dedicated OpenCode service.
# POSTGRES_PASSWORD = new random value for this preview database.
# Do not copy the shared OpenCode server password or the auth file into this directory.
test -f /mnt/user/appdata/komodo/periphery/stacks/agentatrium-preview/.env \
  || install -m 0600 .env.example /mnt/user/appdata/komodo/periphery/stacks/agentatrium-preview/.env
chmod 600 /mnt/user/appdata/komodo/periphery/stacks/agentatrium-preview/.env
```

The live stack directory should contain:

```
compose.yaml
compose.komodo.yaml
.env
```

`compose.komodo.yaml` is the no-build override:

```yaml
services:
  app:
    build: !reset null
```

It requires Docker Compose 2.24+ (`!reset`). Verify before deploying:

```bash
cd /mnt/user/appdata/komodo/periphery/stacks/agentatrium-preview
docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml config --quiet
```

Do not print the `.env` values or paste them into a report.

## 4. Provision the auth-file mount

The OpenCode service mounts the model auth file read-only:

```
/mnt/user/ProgramDataSSD/OpenCode/data/auth.json
  -> /home/ubuntu/.local/share/opencode/auth.json:ro
```

Check metadata and readability without printing contents:

```bash
stat -c '%U:%G %a' /mnt/user/ProgramDataSSD/OpenCode/data/auth.json
# uid 1000 must be able to read it; adjust ACL/group ownership deliberately if it cannot.
```

The image's `/home/ubuntu` is not writable by uid 1000. The OpenCode service keeps
`XDG_STATE_HOME`, `XDG_CACHE_HOME` and `XDG_CONFIG_HOME` under the writable data volume
(`/home/ubuntu/.local/share/opencode/{state,cache,config}`); without those paths `opencode serve`
fails with `EACCES` on `/home/ubuntu/.local/state` before it listens.

Do **not** mount the shared OpenCode config directory. It contains the shared server password.
The project `AGENTS.md` in `/workspace` is enough project configuration for the preview.

## 5. Create or update the Komodo Stack

Use a Resource Sync TOML block (or enter the same values in the Komodo UI):

```toml
[[stack]]
name = "agentatrium-preview"
[stack.config]
server = "holly"
files_on_host = true
run_directory = "/mnt/user/appdata/komodo/periphery/stacks/agentatrium-preview"
file_paths = ["compose.yaml", "compose.komodo.yaml"]
env_file_path = ".env"
project_name = "agentatrium-preview"
auto_update = false
auto_pull = false
run_build = false
```

- `files_on_host = true` makes Komodo use the copied host files; `file_paths` is relative to
  `run_directory`.
- `env_file_path = ".env"` points Komodo at the secret file in the run directory. Supply
  `POSTGRES_PASSWORD` and `OPENCODE_PASSWORD` there from the secret source. If the stack uses
  Komodo-managed environment values instead, put them in the Stack `environment` field and let
  Komodo write `.env` at this path; never put them in `compose.yaml`.
- `auto_update = false` is required: the Holly deploy gate is the only deployer and drains the app
  before a restart. A Komodo auto-update tick would restart outside the drain. See
  [`deploy/komodo/holly-deploy-gate.md`](../komodo/holly-deploy-gate.md).
- `auto_pull = false` is required so nothing pulls/restarts outside the gate. The gate's deploy
  command runs `docker compose pull app` itself with the exact drained digest; a Komodo auto-pull
  would be a second deployer that skips the drain.
- `run_build = false` is required because the live stack deliberately has no `build` section; it
  runs the published GHCR image.
- `server = "holly"` must be the Komodo Server resource name. `project_name` keeps the Compose
  project stable even if the Stack name is changed.

## 6. First start and health

Deploy the Stack through the Holly deploy gate. The gate drains the app, exports
`ATRIUM_APP_IMAGE` as the drained digest, then runs the pull/up deploy command in the run directory.
For a controlled first manual check only, run the same compose command there. The first start
applies migrations and seeds exactly once. Do not use the Komodo deploy button as the normal update
path: it restarts without the drain.

```bash
cd /mnt/user/appdata/komodo/periphery/stacks/agentatrium-preview

# Controlled first manual check only; the gate is the normal deployer.
docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml pull app
docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml up -d

docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml ps
docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml logs --tail=50 opencode app
```

Health through Traefik over LAN/VPN:

```bash
curl -fsS https://agent-atrium.ibolya.cz/api/health
# exact 200, not just a 3xx that curl --fail accepts:
docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml exec app sh -c \
  "curl -s -o /dev/null -w '%{http_code}' -H 'X-Forwarded-Proto: https' http://127.0.0.1:8080/api/health" \
  | grep -qx 200
docker inspect --format '{{.State.Health.Status}}' \
  "$(docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml ps -q app)"
```

Expected: `{"status":"ok","service":"agentatrium"}` and `healthy`. The badge must say **OpenCode
live**; if not, check `opencode` logs and the dedicated password, never print the password or
auth file.

First-run seed values are in `compose.yaml`: project `AgentAtrium Preview`, repo `/workspace`,
verify `dotnet build AgentAtrium.slnx`, model `opencode/big-pickle`, agent `build`, and demo data
disabled. A non-empty database is not reseeded. The dedicated server exposes the free
`opencode/*` models; the shared server's `anthropic/*` list is not available to the isolated
service.

If the dedicated OpenCode data volume is root-owned on first start, initialize it once:

```bash
docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml run --rm --user root --entrypoint sh \
  opencode -c 'chown 1000:1000 /home/ubuntu/.local/share/opencode'
```

## 7. Update and rollback

The Holly deploy gate polls GHCR for a new `dev` digest, drains the app and pulls/restarts it only
on a `Ready` drain. Its deploy command is the only pull/up for the live stack:

```bash
ATRIUM_GATE_DEPLOY_COMMAND='cd /mnt/user/appdata/komodo/periphery/stacks/agentatrium-preview && docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml pull app && docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml up -d app'
```

The gate sets `ATRIUM_APP_IMAGE` to the drained digest, so the pull and the running container
target the same revision. Do not trigger a Komodo Global Auto Update, a stack auto-update or a bare
`docker compose up` in normal operation; each would restart the app outside the drain. See
[`deploy/komodo/holly-deploy-gate.md`](../komodo/holly-deploy-gate.md) and the single-deployer
guard in [`deploy/komodo/auto-update.md`](../komodo/auto-update.md).

For a manual preview rebuild, copy refreshed compose files and deploy through the gate (or, for a
diagnostic-only restart, through `gated-deploy.sh`). Do not let the live stack build from an
uncommitted checkout.

Rollback options:

```bash
# Stop the manual/stack containers; keep database and OpenCode volumes.
docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml down

# Last resort: also delete preview data (destructive; ask first outside a throwaway preview).
# docker compose --env-file .env -f compose.yaml -f compose.komodo.yaml down -v
```

In Komodo, stop the Stack and deploy the previous image tag/commit. The image tag is the rollback
unit; the database volume is not versioned, so a schema rollback needs a migration decision.

## 8. Security reminders

- The preview requires a first-party account session; bootstrap the administrator from the secret
  store for the first start (`docs/AUTH.md`). Keep the Traefik route on LAN/VPN and keep the IP
  allowlist.
- The OpenCode auth file is a read-only secret; never copy it into git, chat or a report.
- The dedicated OpenCode service has only the preview clone at `/workspace`; no Docker socket and
  no whole-`/mnt/user` mount. Do not attach it to the shared `opencode_internal` network or mount
  the shared config directory.
- Verify the Holly `traefik_network` is still `172.28.0.0/16`; if not, update
  `ForwardedHeaders__KnownNetworks` in `compose.yaml` and the router allowlist together.
