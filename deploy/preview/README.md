# AgentAtrium preview deployment on Holly

> **PREVIEW / LAN-VPN ONLY. NOT PRODUCTION.**
>
> This stack requires a first-party account session. Bootstrap the administrator from the
> deployment `.env`/secret store for the first start, then remove the password and disable the flag
> (see `docs/AUTH.md`). It controls shell-capable agents: keep the DNS name and Traefik route on the
> LAN/VPN only, never public. The Traefik allowlist is defense in depth, not the auth boundary. The
> real Holly deployment is a **Komodo stack**; this compose file is a preview template and rollback
> reference, not the long-lived operating configuration.

## What this preview proves

- AgentAtrium runs in a container against a **dedicated, isolated** OpenCode server in the same
  compose project, using HTTP Basic auth (`OpenCode__Username` / `OpenCode__Password`).
- PostgreSQL 17 runs beside it with a dedicated preview volume.
- The app reaches Traefik on `websecure` with the `cloudflare` resolver and the existing
  `traefik_network`. Traefik terminates TLS and forwards HTTP to the app; explicit forwarded-header
  handling makes HTTPS redirection safe behind the proxy.
- The Traefik router has a private-range IP allowlist as defense in depth for the LAN/VPN boundary.
- The app and OpenCode mount the same preview clone at `/workspace`, so session directories,
  worktrees and commits line up.

It does **not** prove production hardening. The image carries the .NET SDK so the preview can
restore and build inside a run worktree; the preview verifies with `dotnet build` because the app
container has no Docker socket. Production would use the ASP.NET runtime image and a separate,
Docker-enabled runner for the full test verify.

## Reviewer role in the preview

The seed maps **every** role to the same OpenCode `build` agent
(`AgentAtrium__Seed__AgentName: build`) because the dedicated 2.1.4 server exposes the built-in
`build`/`general`/`explore`/`plan` agents and the seeded Programmer/Reviewer/QA names are not
available. The M3 review gate still runs in a separate session with the read-only reviewer prompt
and the `Reviewer` role's `edit:"deny"`/`shell:"deny"` metadata, but the underlying `build` agent
may try to edit. The gate snapshots `HEAD` and the dirty state before and after the session and
discards the verdict with `ReviewerModifiedWorktree` if the checkout changed. In that case the
human sees a typed reviewer error and can still decide. This is a preview compromise, not a
read-only agent guarantee: a deployment that wants a stronger reviewer should map the Reviewer role
to a genuinely read-only OpenCode agent (for example `plan` or `explore` when its prompt and
permissions fit) instead of sharing `build`.

## AI role assistant agent in the preview

The role-library **Draft with AI** control runs a read-only OpenCode session with the neutral
`atrium-role-assistant` agent. The agent file is committed at
`deploy/opencode/agents/atrium-role-assistant.md`; the preview compose mounts that directory
read-only at `/etc/opencode/agents`, and the Komodo override repeats the mount so the live stack
gets it too. A runtime without the file rejects agent selection and the dialog shows the typed
unavailable state instead of creating a session. The assistant drafts into
`<project.RepoPath>/.atrium/role-assistant/<uuid>`, which the app and the dedicated OpenCode service
share at `/workspace`; review it once with a disabled `Atrium:RoleAssistant` configuration before
enabling it, then confirm a test draft through **Create role**.

## Why OpenCode is isolated

The shared `opencode` container on Holly mounts `/mnt/user`, the Docker socket and the shared
OpenCode data. Letting autonomous preview agents run there would give them the whole host and the
shared credentials. This stack therefore starts its **own** OpenCode service:

- image `opencode-dev:2.1.4` (override with `${OPENCODE_IMAGE}`);
- user `1000:1000`, `opencode serve --hostname 0.0.0.0 --port 4096`;
- only the preview clone `/mnt/user/Development/repos/AgentAtrium-preview` mounted at `/workspace`;
- no whole-`/mnt/user` mount, no Docker socket, no shared `opencode_internal` network and no shared
  `service.json`;
- a dedicated data volume for `/home/ubuntu/.local/share/opencode`;
- the model auth file mounted **read-only** at
  `/home/ubuntu/.local/share/opencode/auth.json` from
  `/mnt/user/ProgramDataSSD/OpenCode/data/auth.json`.

The shared OpenCode config directory is deliberately **not** mounted: it contains the shared
server password. No `opencode-config/opencode.jsonc` is needed for the preview; the project's
`AGENTS.md` inside the preview clone is enough project configuration. If the dedicated server ever
needs provider settings, add a non-secret `opencode-config/opencode.jsonc` under this directory and
mount that file only — never copy the shared config directory.

The auth file is a secret. Do not print it, copy it into the repository or attach it to a report.

Only the app joins `traefik_network`; the app, dedicated OpenCode and PostgreSQL share the private
`agentatrium-preview` stack network.

### Verified OpenCode image facts

The Holly local `opencode-dev:2.1.4` image was checked before this template was written:

| Fact | Value |
|---|---|
| Entrypoint | `null` |
| Cmd | `["opencode", "serve", "--hostname", "0.0.0.0", "--port", "4096"]` |
| User | `root` |
| WorkingDir | `/repos` |

Compose overrides the user to `1000:1000` and clears the entrypoint explicitly
(`entrypoint: []`) while keeping the same command, so a future image that gains an entrypoint
cannot produce `opencode opencode serve ...`. The service environment is `HOME=/home/ubuntu`,
`OPENCODE_PASSWORD` is the 2.1.4 serve password variable, the data volume is
`/home/ubuntu/.local/share/opencode`, and the model auth file is mounted read-only at
`/home/ubuntu/.local/share/opencode/auth.json`. The image's `/home/ubuntu` is not writable by
uid 1000, so the service also sets `XDG_STATE_HOME`, `XDG_CACHE_HOME` and `XDG_CONFIG_HOME` under
that writable data volume; without them `opencode serve` fails with `EACCES` on
`/home/ubuntu/.local/state`. Re-check these facts when the image tag changes.

## HTTPS and forwarded headers

Traefik terminates TLS and reaches the app over HTTP. The app configures `HttpsPort = 443` and
trusts `X-Forwarded-For` / `X-Forwarded-Proto` only from loopback and
`ForwardedHeaders__KnownNetworks` (default and preview value: Holly's `172.28.0.0/16` Traefik
network). A request through Traefik therefore stays HTTPS and is not redirected again; a direct
HTTP request would redirect to `https://<host>:443`. The app publishes no host port, but other
containers on the private stack network can still open an HTTP connection; they are outside the
trusted ranges and cannot spoof the scheme. Do not add the stack network to
`ForwardedHeaders__KnownNetworks`, and do not set `ASPNETCORE_FORWARDEDHEADERS_ENABLED` as well —
the explicit middleware is the only forwarded-headers setup.

## Network allowlist

The Traefik router also applies `agentatrium-preview-lan`, an `ipAllowList` middleware restricted
to `192.168.0.0/16`, `10.0.0.0/8` and `172.16.0.0/12`. This is **defense in depth, not the
application auth boundary**: the app still requires a signed-in account, but keep the network
allowlist as well. Check the exact source range your VPN uses before relying on it; if Traefik sees
a different range (or a proxy in front of it), update
`traefik.http.middlewares.agentatrium-preview-lan.ipallowlist.sourcerange` and test from both a
LAN/VPN client and an external one. If Cloudflare proxying is enabled in front of Traefik, Traefik
sees Cloudflare egress addresses rather than the client; use DNS-only for this preview or configure
Traefik's trusted forwarded-header IPs deliberately.

## Git identity for runs

The app container sets a dedicated commit identity (`AgentAtrium <agentatrium@local>`) through
`GIT_AUTHOR_*` and `GIT_COMMITTER_*`. Without it the supervisor's first real `git commit` fails
because the container has no global git identity. This preview identity must not be the human's.
If a different identity is required for preview commits, set all four env vars together.

## Prerequisites on Holly

- Docker and a **separate preview clone** at
  `/mnt/user/Development/repos/AgentAtrium-preview`. Do not use the main checkout as the preview
  project repository: every run creates worktrees and commits there.
- The local `opencode-dev:2.1.4` image (or the image named by `OPENCODE_IMAGE`).
- The model auth file at `/mnt/user/ProgramDataSSD/OpenCode/data/auth.json`, readable by uid 1000.
- Existing `traefik_network` and the Traefik/cloudflare resolver.
- The preview clone and the app/OpenCode containers writable by uid/gid `1000:1000`. The app image
  uses the SDK base image's existing `ubuntu` user (uid/gid 1000); the OpenCode service is fixed to
  the same user.

Check the non-secret facts (this never prints the auth file or a password):

```bash
stat -c '%U:%G %a' /mnt/user/ProgramDataSSD/OpenCode/data/auth.json   # uid 1000 must read it
docker image inspect "${OPENCODE_IMAGE:-opencode-dev:2.1.4}" --format '{{.Id}}'
docker network inspect traefik_network >/dev/null && echo "traefik network exists"
# The subnet must match ForwardedHeaders__KnownNetworks (172.28.0.0/16).
docker network inspect traefik_network --format '{{range .IPAM.Config}}{{.Subnet}}{{end}}'
```

The `stat` output is metadata only; never print the auth file contents.

## First deployment

1. **Create or refresh the preview clone** on the host:

   ```bash
   cd /mnt/user/Development/repos
   # First time: clone the same AgentAtrium repository into a dedicated directory.
   git clone https://github.com/erikibolya/agentatrium.git AgentAtrium-preview
   cd AgentAtrium-preview
   git switch dev
   git pull --ff-only
   ```

   Refresh the *preview* clone, not the main checkout. The stack builds from this clone's
   `deploy/preview` directory.

2. **Give the preview clone to uid/gid 1000** so both containers can create worktrees, edit files
   and commit:

   ```bash
   chown -R 1000:1000 /mnt/user/Development/repos/AgentAtrium-preview
   ```

   The app image uses the SDK base image's existing `ubuntu` user (uid/gid 1000) and checks the
   explicit `APP_UID`/`APP_GID` build args against it. Keep the preview clone at `1000:1000`; do
   not change the build args away from that pair with this base image.

3. **Create the env file from the secret source.** Never commit it:

   ```bash
   cd deploy/preview
   cp .env.example .env
   # Edit .env:
   #   OPENCODE_PASSWORD = a NEW random value for this dedicated server; do not reuse the shared
   #                        OpenCode server's password
   #   POSTGRES_PASSWORD = a new random value used only by this preview stack
   #   ATRIUM_BOOTSTRAP_PASSWORD = the first administrator password for one start only
   #   ATRIUM_MAINTENANCE_KEY = a long random value, also set as the CI drain secret
   chmod 600 .env
   ```

   Generate a password with `openssl rand -base64 32` (or the secret store). The same value is
   injected into the dedicated OpenCode service and the app, so they agree; it never leaves this
   stack.

4. **Build the app image:**

   ```bash
   cd /mnt/user/Development/repos/AgentAtrium-preview/deploy/preview
   docker compose build
   ```

   If the preview clone is owned by another uid/gid, fix the ownership rather than the build args:
   the SDK base image and the dedicated OpenCode service both use `1000:1000`.

   This local build is for review only. The live Komodo stack does not build: the
   `compose.komodo.yaml` override runs the published GHCR dev image and the Holly gate pulls the
   exact drained digest. See [`komodo.md`](komodo.md).

5. **Start the stack:**

   ```bash
   docker compose up -d
   docker compose ps
   docker compose logs --tail=50 opencode app
   ```

   The image healthcheck keeps a 30-second start period so the first migration can finish before
   health probes count; leave it as is unless a large existing database needs longer. The app
   only reports healthy after `/api/health` answers.

   On the first start the OpenCode data volume may be root-owned. If the `opencode` service logs a
   permission error, initialize it once and start again:

   ```bash
   docker compose run --rm --user root --entrypoint sh opencode \
     -c 'chown 1000:1000 /home/ubuntu/.local/share/opencode'
   docker compose up -d
   ```

6. **Verify health and the proxy path** through Traefik over LAN/VPN:

   ```bash
   curl -fsS https://agent-atrium.ibolya.cz/api/health
   # Exact 200 check inside the container; curl --fail alone accepts 3xx redirects.
   docker compose exec app sh -c \
     "curl -s -o /dev/null -w '%{http_code}' -H 'X-Forwarded-Proto: https' http://127.0.0.1:8080/api/health" \
     | grep -qx 200
   docker inspect --format '{{.State.Health.Status}}' "$(docker compose ps -q app)"
   ```

   Expected JSON: `{"status":"ok","service":"agentatrium"}` and health status `healthy`. A
   redirect loop here usually means forwarded headers were lost; check that Traefik sends
   `X-Forwarded-Proto` and that the app trusts the Traefik network. The app publishes no host
   port; do not expose it directly.

7. **Check the OpenCode badge.** Open <https://agent-atrium.ibolya.cz> on the LAN/VPN. The header
   must say **OpenCode live** (the detail tile says **Connected**). **OpenCode offline** means the
   dedicated `opencode` service is not up, the base URL/stack network is wrong, or the Basic auth
   password does not match. Check `docker compose logs opencode app`; never print the password or
   the auth file.

8. **Check the seeded project and paths.** The first start migrates and seeds exactly once:

   | Setting | Value |
   |---|---|
   | Project | `AgentAtrium Preview` |
   | Repo path (container) | `/workspace` |
   | Repo path (host) | `/mnt/user/Development/repos/AgentAtrium-preview` |
   | Default branch | `dev` |
   | Verify | `dotnet build AgentAtrium.slnx` |
   | Model | `opencode/big-pickle` |
   | Agent name | `build` |
   | Demo data | disabled |

   **Model.** The isolated dedicated server's model list in this environment contains the free
   `opencode/*` models; it does not expose the local `anthropic/claude-sonnet-5-5` or the
   Designer/QA `openai/*` defaults. The preview therefore pins every seeded role to
   `opencode/big-pickle`. If the target server exposes different models, override
   `AgentAtrium__Seed__Model` deliberately before the first seed; a model the server does not
   expose fails at model selection during the run. The model can also be corrected per role in
   the existing database only before the next claim; the env override applies to a fresh seed.

   **Agent name.** The dedicated server exposes only the built-in agents `build`, `general`,
   `explore` and `plan`. The seeded role names (`programmer`, `reviewer`, `qa`, …) do not exist
   there, and a run would fail at `SetAgentAsync`. `AgentAtrium__Seed__AgentName=build` therefore
   points every seeded role at the built-in `build` agent. Remove the override (or set another
   existing agent name) if the target server defines custom agents.

   **Demo data.** `AgentAtrium__Seed__IncludeDemoData=false` seeds only the project, roles, agents
   and the `Stopped` loop row. It creates no demo tasks, runs, run events or approval, and every
   agent starts `Idle` with no current task and zero cost. This avoids the demo `Running` rows
   looking like real work and a fake active run keeping the supervisor polling. The board and runs
   pages are empty on purpose; there is no task-creation UI yet. To inspect the demo board, use a
   fresh database with `IncludeDemoData=true` and never start the loop on it.

   A non-empty database is never reseeded, so changing `AgentAtrium__Seed__*` later does not edit
   the existing project. Change the project and roles deliberately instead. Orchestrator-side
   task SQL should use the preview project name `AgentAtrium Preview`, not the local/real
   `AgentAtrium` project.

9. **Worktree root.** Runs create linked worktrees under the preview clone:

   ```
   /workspace/.atrium/worktrees/<task-id>                                    (container)
   /mnt/user/Development/repos/AgentAtrium-preview/.atrium/worktrees/<task-id>  (host)
   ```

   The branch is `atrium/<task-id>`. Worktrees are retained after success and failure for review.
   `.atrium/` is self-ignoring, so the main checkout stays clean. The app user must be able to
   create and remove these directories, run `git worktree` and commit. The dedicated OpenCode user
   is the same uid/gid, so agent edits and app commits do not fight over ownership.

10. **First Start.** Open the board, check the loop panel, and press **Start**. With the clean
    preview seed there are no tasks yet, so the loop starts, finds nothing claimable and stops with
    `QueueEmpty` — that is the expected proof that the control surface and worker work. Do not use
    the demo seed for a real Start: its `Running` tasks and demo run are fixtures, not safe work.
    Once real tasks exist, the supervisor claims the highest-priority ready task, creates a
    worktree, opens an OpenCode session in it, prompts, waits, verifies and records the run.

    > **Verify scope:** the preview verifies with `dotnet build AgentAtrium.slnx` because the app
    > container has no Docker socket; the full `dotnet test` suite needs Testcontainers and a
    > Docker-enabled runner, which is later work. The local default seed still uses
    > `dotnet test AgentAtrium.slnx`. Do not mount the host Docker socket into this preview app just
    > to make tests pass.

## Auth and secrets

- `OPENCODE_PASSWORD` is generated for the dedicated preview server and shared only between its
  `opencode` service and the app. Do not reuse the shared server's password.
- The app reads it as `OpenCode__Password`. It is never in `appsettings.json`, the image or this
  repository. `OpenCodeOptions.ToString()` masks it, and no startup log prints it.
- Empty `OpenCode__Password` means "no Authorization header", which is what local unauthenticated
  servers need.
- `/mnt/user/ProgramDataSSD/OpenCode/data/auth.json` is mounted read-only. Never mount the shared
  OpenCode config directory or copy the auth file into the repo.
- There is no `service.json`, no Docker socket and no whole-`/mnt/user` mount in this stack.

## Rollback

The preview is disposable, but the database and OpenCode data volumes are not:

```bash
cd /mnt/user/Development/repos/AgentAtrium-preview/deploy/preview

# Stop and remove the app, dedicated opencode, database, networks. Keep named volumes.
docker compose down

# DESTRUCTIVE: also deletes the preview database, run history, approvals and OpenCode state.
# Ask before running this outside a throwaway preview.
# docker compose down -v
```

To roll back only the app image, rebuild `agentatrium-preview:local` from the previous commit and
`docker compose up -d app`. The dedicated OpenCode image is independent of the app image.

## Komodo live stack

The real deployment is a Komodo Stack with `files_on_host = true`. See
[`komodo.md`](komodo.md) for the live stack directory, resource fields, the
`compose.komodo.yaml` override without `build` (it runs the published GHCR dev image, not the
local-only tag), the auth-file mount, ownership, first start and health check. Do not hand-edit a
live stack that Komodo manages.

## Design renderer sandbox

Design variants are Razor components, so they are C# and must be treated as untrusted. The app
image includes `bubblewrap`, Node 20 and a pre-installed Tailwind CLI. Before each render the
adapter takes a sanitized source snapshot that excludes `.git`, `.env`, `appsettings*.json`,
`secrets.json` and signing material. The renderer sees only that snapshot (read-only), copies it
into a writable temp tree, builds it there, rebuilds Tailwind from the real source (including the
new Design Lab components), and runs inside a user/mount/pid/network namespace: only the temp
output is writable, there is no network, and `prlimit` bounds CPU/address space/file size. The app
container needs `security_opt: seccomp=unconfined` for bubblewrap to create user namespaces; the
untrusted code still runs inside that namespace, not in the app.

If the host cannot use user namespaces, set `DesignStudio:Isolation=docker` and use the renderer
image from `deploy/design-renderer/Dockerfile` with a Docker socket. That mode gives the renderer
a sibling container with `--network none`, a read-only root, and CPU/memory/pids limits. Never set
`DesignStudio:AllowUnsandboxedRenderer=true` in a deployment.

## Design live preview (D5)

The on-demand live preview is disabled unless every preview key is configured. It starts a
preview-only container on an `--internal` network, publishes only a loopback port, runs read-only
with a non-root user and a dedicated preview database, and is stopped by its TTL or by the studio
`Stop live preview` action. The static snapshot remains the default and the fallback.

```yaml
environment:
  DesignStudio__LivePreviewEnabled: "true"
  DesignStudio__PreviewRetentionHours: "4"
  DesignStudio__PreviewImage: agentatrium-design-preview:dev
  DesignStudio__PreviewNetwork: atrium-design-preview
  DesignStudio__PreviewBindAddress: 127.0.0.1
  DesignStudio__PreviewDatabaseConnection: "Host=preview-db;Database={database};Username=preview;Password=${PREVIEW_DB_PASSWORD}"
  DesignStudio__PreviewSigningKey: ${PREVIEW_SIGNING_KEY}
  DesignStudio__PreviewLaunchTimeoutSeconds: "120"
```

`PREVIEW_SIGNING_KEY` must be at least 32 random characters, and `PREVIEW_DB_PASSWORD` belongs to a
preview-only database. Both come from the deployment secret store; never commit them. The preview
image must be built from the design branch and must serve the selected variant against the preview
database. The platform proxies the running instance as an opaque-origin sandbox (`sandbox
allow-scripts`, no `allow-same-origin`, `connect-src 'none'`, `form-action 'none'`), so
agent-authored preview code cannot read the platform session or call production APIs. Without a
Docker socket or a configured preview host, leave `LivePreviewEnabled` off: the studio then shows no
live action and keeps the static preview.

See [`docs/DESIGN_PREVIEW.md`](../../docs/DESIGN_PREVIEW.md) for the lifecycle, isolation flags,
knowledge proposal and test inventory.

## Operating rules

- **Komodo owns the real deployment.** Create/refresh the application stack in Komodo with the
  same environment values (secrets from Komodo's secret store), not by hand-editing a live
  compose file. This directory is the source of truth for the template; `komodo.md` is the live
  runbook.
- Keep the dedicated OpenCode container dedicated. Do not attach it to the shared opencode network,
  mount the shared config/data or the Docker socket, or give it the whole `/mnt/user` root.
- Do not expose the route publicly and do not remove the LAN/VPN boundary until M5 provides
  authentication, authorization and an audit trail.
- Do not put real passwords, tokens, auth files or `.env` files in git. The examples use
  `change-me` only.
- One worktree per run. Never point two supervisors at the same checkout.
- Stop the loop before taking the stack down mid-run; a restart recovers expired leases through
  the queue, but a clean stop is easier to reason about.
