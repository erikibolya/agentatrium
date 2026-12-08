#!/usr/bin/env bash
#
# Holly-side Atrium deploy gate. This is the ONLY production deployer.
#
# GitHub-hosted runners cannot resolve the LAN/VPN-only maintenance host
# (`agent-atrium.ibolya.cz`), and the maintenance API must not be published to the internet or
# weakened just to let CI reach it. The workflow therefore only builds and publishes an image
# after its tests. This script runs on Holly, where the app is reachable, and owns the restart:
#
#   1. poll GHCR for the digest of ATRIUM_GATE_IMAGE;
#   2. compare it with the last successfully deployed digest recorded in the state file;
#   3. when it is new, call POST /api/maintenance/drain with wait;
#   4. run the deploy command ONLY on a Ready drain (a denial/timed-out drain runs nothing);
#   5. verify the new process: a different instance id, state Resumed, claimsBlocked=false and,
#      when configured, the running container image digest;
#   6. record the digest as deployed. On a failed deploy with the old app still reachable, abort
#      the drain so the loops are not left paused; the old container keeps running.
#
# One deployer only: disable Komodo's Global Auto Update schedule and the stack's auto-update
# before enabling this gate. The state lock also prevents two overlapping gate runs (for example
# an overlapping cron tick) from deploying twice.
#
# Usage:
#   holly-deploy-gate.sh [--once] [--watch] [--status] [--baseline] [--force] [--self-test]
#                        [-- <deploy command> [args...]]
#
#   --once      check once (default; suitable for cron/systemd timer)
#   --watch     poll until stopped (ATRIUM_GATE_WATCH_TIMEOUT_SECONDS, 0 = forever)
#   --status    print the last state and the remote digest, run no deploy
#   --baseline  record the current remote digest as deployed without draining/deploying
#   --force     deploy even when the remote digest equals the recorded deployed digest
#   --self-test run offline checks (digest parsing, state round-trip, lock)
#
# Deploy command:
#   Pass it after `--`, or set ATRIUM_GATE_DEPLOY_COMMAND. The gate fails closed before draining
#   when a new digest exists and no deploy command is configured.
#
# Environment:
#   ATRIUM_MAINTENANCE_URL                    required; base URL reachable from Holly
#   ATRIUM_GATE_IMAGE                         image reference, default
#                                             ghcr.io/erikibolya/agentatrium:dev
#   ATRIUM_GATE_DEPLOY_COMMAND                deploy command string (alternative to `-- args`)
#   ATRIUM_APP_IMAGE                          exported TO the deploy command as the drained
#                                             digest reference; compose.komodo.yaml reads it
#   ATRIUM_GATE_STATE_FILE                    default /var/lib/agentatrium/deploy-gate.state
#   ATRIUM_GATE_POLL_SECONDS                  watch interval, default 60
#   ATRIUM_GATE_WATCH_TIMEOUT_SECONDS         0 = forever, default 0
#   ATRIUM_GATE_VERIFY_TIMEOUT_SECONDS        wait for Resumed/reopened, default 180
#   ATRIUM_GATE_DEPLOY_TIMEOUT_SECONDS        deploy command budget, default 900
#   ATRIUM_GATE_LOCK_STALE_SECONDS            stale lock age, default 3600
#   ATRIUM_GATE_CONTAINER                     running container name/id for the digest check
#                                             (required unless ATRIUM_GATE_RUNNING_DIGEST_COMMAND
#                                             or ATRIUM_GATE_VERIFY_IMAGE=false is set)
#   ATRIUM_GATE_RUNNING_DIGEST_COMMAND        command that prints the running sha256 digest
#                                             (test/alternate runtime hook; overrides the docker
#                                             inspect lookup when ATRIUM_GATE_CONTAINER is set)
#   ATRIUM_GATE_DIGEST_COMMAND                command that prints the remote digest (test hook)
#   ATRIUM_GATE_REGISTRY_TOKEN                bearer token for a private registry
#   ATRIUM_GATE_REGISTRY_USERNAME/_PASSWORD   basic auth for a private registry
#   ATRIUM_GATE_VERIFY_IMAGE                  "false" skips the running-digest check
#   ATRIUM_MAINTENANCE_TIMEOUT_SECONDS        drain budget passed to the drain
#   ATRIUM_MAINTENANCE_ACTOR                  default holly-deploy-gate
#
# Exit codes: 0 no new digest, 10 deployed, 2 unreachable/registry error, 3 drain denied,
# 4 deploy failed (old container still running or unknown), 5 deploy verification failed,
# 17 another gate run holds the lock, 64 usage/configuration error, 73 the state directory is
# not writable (the gate refuses to drain without a durable digest record).

set -u

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
maintenance_script="$script_dir/atrium-maintenance.sh"

state_file="${ATRIUM_GATE_STATE_FILE:-/var/lib/agentatrium/deploy-gate.state}"
lock_dir="$state_file.lock"
poll_seconds="${ATRIUM_GATE_POLL_SECONDS:-60}"
watch_timeout_seconds="${ATRIUM_GATE_WATCH_TIMEOUT_SECONDS:-0}"
verify_timeout_seconds="${ATRIUM_GATE_VERIFY_TIMEOUT_SECONDS:-180}"
deploy_timeout_seconds="${ATRIUM_GATE_DEPLOY_TIMEOUT_SECONDS:-900}"
lock_stale_seconds="${ATRIUM_GATE_LOCK_STALE_SECONDS:-3600}"
image="${ATRIUM_GATE_IMAGE:-ghcr.io/erikibolya/agentatrium:dev}"
actor="${ATRIUM_MAINTENANCE_ACTOR:-holly-deploy-gate}"
deploy_command="${ATRIUM_GATE_DEPLOY_COMMAND:-}"

mode="once"
force=0
deploy_args=()
lock_owned=0

state_deployed_digest=""
state_desired_digest=""
state_status=""
state_message=""
state_instance=""
state_updated_at=""
state_deployed_at=""

log() {
  printf 'atrium-deploy-gate: %s\n' "$*"
}

warn() {
  printf 'atrium-deploy-gate: WARNING: %s\n' "$*" >&2
}

fail() {
  printf 'atrium-deploy-gate: ERROR: %s\n' "$*" >&2
}

utc_now() {
  date -u '+%Y-%m-%dT%H:%M:%SZ'
}

# ---------------------------------------------------------------------------
# State
# ---------------------------------------------------------------------------

state_load() {
  state_deployed_digest=""
  state_desired_digest=""
  state_status=""
  state_message=""
  state_instance=""
  state_updated_at=""
  state_deployed_at=""

  [ -f "$state_file" ] || return 0

  local line key value
  while IFS= read -r line || [ -n "$line" ]; do
    case "$line" in
      ''|'#'*) continue ;;
    esac
    key="${line%%=*}"
    value="${line#*=}"
    case "$key" in
      deployed_digest) state_deployed_digest="$value" ;;
      desired_digest) state_desired_digest="$value" ;;
      status) state_status="$value" ;;
      message) state_message="$value" ;;
      instance_id) state_instance="$value" ;;
      updated_at) state_updated_at="$value" ;;
      deployed_at) state_deployed_at="$value" ;;
    esac
  done < "$state_file"
  return 0
}

# Proves the state directory exists and this user can create files in it BEFORE any drain. A gate
# that cannot persist the deployed digest would treat the same digest as new on the next tick and
# drain/restart the app repeatedly, so an unwritable state directory is a hard stop (exit 73).
state_writable() {
  local parent
  parent="$(dirname "$state_file")"
  if ! mkdir -p "$parent" 2>/dev/null; then
    fail "cannot create the state directory $parent."
    return 1
  fi

  local probe="$state_file.probe.$$"
  if ! : > "$probe" 2>/dev/null; then
    fail "the state directory $parent is not writable by $(id -un 2>/dev/null || printf 'this user')."
    return 1
  fi
  rm -f "$probe" 2>/dev/null || true
  return 0
}

state_write() {
  local parent
  parent="$(dirname "$state_file")"
  if ! mkdir -p "$parent" 2>/dev/null; then
    fail "cannot create the state directory $parent."
    return 1
  fi

  state_message="${state_message//$'\n'/ }"
  state_message="${state_message//$'\r'/ }"

  local tmp="$state_file.tmp.$$"
  {
    printf 'deployed_digest=%s\n' "$state_deployed_digest"
    printf 'desired_digest=%s\n' "$state_desired_digest"
    printf 'status=%s\n' "$state_status"
    printf 'message=%s\n' "$state_message"
    printf 'instance_id=%s\n' "$state_instance"
    printf 'updated_at=%s\n' "$state_updated_at"
    printf 'deployed_at=%s\n' "$state_deployed_at"
  } > "$tmp" || return 1
  mv "$tmp" "$state_file" || return 1
  return 0
}

state_print() {
  printf 'state_file=%s\n' "$state_file"
  printf 'deployed_digest=%s\n' "${state_deployed_digest:-<none>}"
  printf 'desired_digest=%s\n' "${state_desired_digest:-<none>}"
  printf 'status=%s\n' "${state_status:-<none>}"
  printf 'message=%s\n' "${state_message:-<none>}"
  printf 'instance_id=%s\n' "${state_instance:-<none>}"
  printf 'updated_at=%s\n' "${state_updated_at:-<none>}"
  printf 'deployed_at=%s\n' "${state_deployed_at:-<none>}"
}

# ---------------------------------------------------------------------------
# Lock: one deployer at a time. mkdir is atomic on every POSIX host, including Git Bash.
# ---------------------------------------------------------------------------

acquire_lock() {
  local parent
  parent="$(dirname "$lock_dir")"
  if ! mkdir -p "$parent" 2>/dev/null; then
    fail "cannot create the lock directory parent $parent."
    return 73
  fi

  if mkdir "$lock_dir" 2>/dev/null; then
    printf '%s\n' "$$" > "$lock_dir/pid" 2>/dev/null || true
    lock_owned=1
    return 0
  fi

  local pid=""
  if [ -f "$lock_dir/pid" ]; then
    pid="$(cat "$lock_dir/pid" 2>/dev/null || true)"
  fi

  # A dead local pid is a stale lock. An age limit covers a lock left by a different host or a
  # process that cannot be inspected.
  if [ -n "$pid" ] && ! kill -0 "$pid" 2>/dev/null; then
    warn "removing the stale lock left by pid $pid."
    rm -rf "$lock_dir" 2>/dev/null || true
    if mkdir "$lock_dir" 2>/dev/null; then
      printf '%s\n' "$$" > "$lock_dir/pid" 2>/dev/null || true
      lock_owned=1
      return 0
    fi
  fi

  if [ -d "$lock_dir" ] && [ -n "$(find "$lock_dir" -maxdepth 0 -mmin +$((lock_stale_seconds / 60)) 2>/dev/null)" ]; then
    warn "removing the lock older than ${lock_stale_seconds}s."
    rm -rf "$lock_dir" 2>/dev/null || true
    if mkdir "$lock_dir" 2>/dev/null; then
      printf '%s\n' "$$" > "$lock_dir/pid" 2>/dev/null || true
      lock_owned=1
      return 0
    fi
  fi

  # A failed mkdir with no lock directory left behind is a filesystem/permission problem, not a
  # competing deployer. Report it as a configuration failure so the service fails loudly.
  if [ ! -d "$lock_dir" ]; then
    fail "cannot create the lock directory $lock_dir (filesystem or permission error)."
    return 73
  fi

  return 17
}

release_lock() {
  if [ "$lock_owned" -eq 1 ]; then
    rm -rf "$lock_dir" 2>/dev/null || true
    lock_owned=0
  fi
}

trap release_lock EXIT INT TERM

# ---------------------------------------------------------------------------
# Image reference and registry digest
# ---------------------------------------------------------------------------

# Sets image_registry, image_repository and image_tag from a reference such as
# ghcr.io/erikibolya/agentatrium:dev.
parse_image() {
  local reference="$1"
  reference="${reference%%@*}"

  local first="${reference%%/*}"
  local rest
  if [ "$first" = "$reference" ]; then
    image_registry="docker.io"
    rest="$reference"
  elif printf '%s' "$first" | grep -Eq '[.:]|^localhost$'; then
    image_registry="$first"
    rest="${reference#*/}"
  else
    image_registry="docker.io"
    rest="$reference"
  fi

  image_repository="$rest"
  image_tag="latest"
  case "$rest" in
    *:*)
      image_tag="${rest##*:}"
      image_repository="${rest%:*}"
      ;;
  esac

  if [ "$image_registry" = "docker.io" ] && [ "${image_repository%%/*}" = "$image_repository" ]; then
    image_repository="library/$image_repository"
  fi
}

# Prints the immutable reference the deploy command must pull and run, for example
# ghcr.io/erikibolya/agentatrium@sha256:.... The tag is stripped (a digest reference cannot carry
# one) and the registry/repository keep their registry host. Injecting the digest, instead of
# leaving the deploy command on a moving tag, prevents a pull from racing past the drained revision.
deploy_image_reference() {
  local digest="$1"
  local reference="${image%%@*}"
  local last="${reference##*/}"
  case "$last" in
    *:*) reference="${reference%:*}" ;;
  esac
  printf '%s@%s\n' "$reference" "$digest"
}

digest_from_headers() {
  printf '%s\n' "$1" | tr -d '\r' | sed -n 's/^[Dd]ocker-[Cc]ontent-[Dd]igest:[[:space:]]*//p' | head -n 1
}

registry_token() {
  local registry="$1"
  local repository="$2"
  local token_url
  case "$registry" in
    ghcr.io)
      token_url="https://ghcr.io/token?scope=repository:${repository}:pull&service=ghcr.io"
      ;;
    docker.io)
      token_url="https://auth.docker.io/token?service=registry.docker.io&scope=repository:${repository}:pull"
      ;;
    *)
      token_url="https://${registry}/token?scope=repository:${repository}:pull&service=${registry}"
      ;;
  esac

  local body
  body="$(curl --silent --show-error --fail --max-time 20 "$token_url" 2>/dev/null)" || return 1
  printf '%s' "$body" \
    | sed -n 's/.*"\(token\|access_token\)"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\2/p' \
    | head -n 1
}

# Prints the remote manifest digest. ATRIUM_GATE_DIGEST_COMMAND is the offline/test hook; the
# default path asks the registry over HTTPS with an anonymous or configured token.
registry_digest() {
  if [ -n "${ATRIUM_GATE_DIGEST_COMMAND:-}" ]; then
    bash -c "$ATRIUM_GATE_DIGEST_COMMAND"
    return $?
  fi

  parse_image "$image"
  local registry="$image_registry"
  local repository="$image_repository"
  local tag="$image_tag"

  local auth=()
  local token="${ATRIUM_GATE_REGISTRY_TOKEN:-}"
  if [ -n "$token" ]; then
    auth=(-H "Authorization: Bearer $token")
  elif [ -n "${ATRIUM_GATE_REGISTRY_USERNAME:-}" ]; then
    auth=(-u "${ATRIUM_GATE_REGISTRY_USERNAME}:${ATRIUM_GATE_REGISTRY_PASSWORD:-}")
  else
    token="$(registry_token "$registry" "$repository" || true)"
    if [ -n "$token" ]; then
      auth=(-H "Authorization: Bearer $token")
    fi
  fi

  local registry_host="$registry"
  if [ "$registry" = "docker.io" ]; then
    registry_host="registry-1.docker.io"
  fi

  local url="https://${registry_host}/v2/${repository}/manifests/${tag}"
  local headers
  headers="$(curl --silent --show-error --fail --max-time 20 \
    --dump-header - --output /dev/null \
    --header 'Accept: application/vnd.oci.image.index.v1+json' \
    --header 'Accept: application/vnd.docker.distribution.manifest.list.v2+json' \
    --header 'Accept: application/vnd.oci.image.manifest.v1+json' \
    --header 'Accept: application/vnd.docker.distribution.manifest.v2+json' \
    "${auth[@]}" \
    "$url" 2>/dev/null)" || return 1

  local digest
  digest="$(digest_from_headers "$headers")"
  if [ -n "$digest" ]; then
    printf '%s\n' "$digest"
    return 0
  fi

  # Some registries do not answer HEAD/dump-header the way GHCR does. Fall back to docker when
  # it is installed; it is already required for the running-digest check.
  if command -v docker >/dev/null 2>&1; then
    docker buildx imagetools inspect "$image" --format '{{.Manifest.Digest}}' 2>/dev/null && return 0
  fi
  return 1
}

# Prints every RepoDigest of the running container image, one sha256 digest per line. Returns
# non-zero when a digest was configured but cannot be read (a failed verification, not a skip).
running_digests() {
  if [ -n "${ATRIUM_GATE_RUNNING_DIGEST_COMMAND:-}" ]; then
    bash -c "$ATRIUM_GATE_RUNNING_DIGEST_COMMAND"
    return $?
  fi

  if [ -z "${ATRIUM_GATE_CONTAINER:-}" ]; then
    return 0
  fi

  local image_id
  image_id="$(docker inspect --format '{{.Image}}' "$ATRIUM_GATE_CONTAINER" 2>/dev/null)" || return 1
  docker image inspect --format '{{range .RepoDigests}}{{println .}}{{end}}' "$image_id" 2>/dev/null \
    | sed -n 's/.*@\(sha256:[0-9a-f]\{64\}\)$/\1/p'
  return 0
}

# ---------------------------------------------------------------------------
# Atrium maintenance primitives
# ---------------------------------------------------------------------------

maintenance_env() {
  ATRIUM_MAINTENANCE_URL="${ATRIUM_MAINTENANCE_URL:-}" \
  ATRIUM_MAINTENANCE_ENABLED="${ATRIUM_MAINTENANCE_ENABLED:-true}" \
  ATRIUM_MAINTENANCE_ACTOR="$actor" \
  ATRIUM_MAINTENANCE_TIMEOUT_SECONDS="${ATRIUM_MAINTENANCE_TIMEOUT_SECONDS:-300}" \
  ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS="$verify_timeout_seconds" \
  ATRIUM_MAINTENANCE_POLL_SECONDS="${ATRIUM_MAINTENANCE_POLL_SECONDS:-5}" \
  bash "$maintenance_script" "$@"
}

snapshot_value() {
  local snapshot="$1"
  local name="$2"
  printf '%s\n' "$snapshot" | sed -n "s/^${name}=//p" | head -n 1
}

record_denied() {
  local desired="$1"
  local message="$2"
  state_status="denied"
  state_desired_digest="$desired"
  state_message="$message"
  state_updated_at="$(utc_now)"
  state_write || warn "could not persist the denied status to $state_file."
  fail "deploy denied: $message"
  fail "the old container keeps running; the drain script aborted/resumed the loops itself."
}

record_failed() {
  local desired="$1"
  local message="$2"
  state_status="failed"
  state_desired_digest="$desired"
  state_message="$message"
  state_updated_at="$(utc_now)"
  state_write || warn "could not persist the failed status to $state_file."
}

# Returns non-zero when the deployed digest cannot be written. The caller must NOT report a
# successful deploy in that case: without the recorded digest the next tick treats the same remote
# digest as new and drains/restarts the app again.
record_deployed() {
  local desired="$1"
  local instance="$2"
  local message="$3"
  state_status="deployed"
  state_deployed_digest="$desired"
  state_desired_digest="$desired"
  state_instance="$instance"
  state_message="$message"
  state_updated_at="$(utc_now)"
  state_deployed_at="$state_updated_at"
  state_write
}

# ---------------------------------------------------------------------------
# Deploy command
# ---------------------------------------------------------------------------

run_with_timeout() {
  if command -v timeout >/dev/null 2>&1; then
    timeout "$deploy_timeout_seconds" "$@"
  else
    "$@"
  fi
}

run_deploy() {
  if [ "${#deploy_args[@]}" -gt 0 ]; then
    run_with_timeout "${deploy_args[@]}"
    return $?
  fi
  if [ -n "$deploy_command" ]; then
    run_with_timeout bash -c "$deploy_command"
    return $?
  fi
  return 127
}

verify_running_digest() {
  local target="$1"
  if [ "${ATRIUM_GATE_VERIFY_IMAGE:-true}" = "false" ]; then
    log "running-image digest verification is disabled (ATRIUM_GATE_VERIFY_IMAGE=false)."
    return 0
  fi

  if [ -z "${ATRIUM_GATE_CONTAINER:-}" ] && [ -z "${ATRIUM_GATE_RUNNING_DIGEST_COMMAND:-}" ]; then
    fail "no running-image revision check is configured. Set ATRIUM_GATE_CONTAINER or ATRIUM_GATE_RUNNING_DIGEST_COMMAND, or set ATRIUM_GATE_VERIFY_IMAGE=false to accept the instance id as the only restart proof."
    return 5
  fi

  local digests
  digests="$(running_digests)" || {
    fail "could not read the running container image digest; check ATRIUM_GATE_CONTAINER or ATRIUM_GATE_RUNNING_DIGEST_COMMAND."
    return 5
  }

  if [ -z "$digests" ]; then
    fail "the running container reported no image digest; the deployed revision cannot be verified."
    return 5
  fi

  if ! printf '%s\n' "$digests" | grep -qx "$target"; then
    fail "the running image digest does not match the deployed digest."
    printf 'expected: %s\nrunning:\n%s\n' "$target" "$digests" >&2
    return 5
  fi

  log "running image digest matches the deployed digest: $target"
  return 0
}

# Called after a deploy command (success or failure). Proves the new process actually restarted
# and reopened the gate, and never leaves the loops paused when the old container still runs.
finish_deploy() {
  local old_instance="$1"
  local desired="$2"
  local deploy_exit="$3"

  # A failed deploy command may still have restarted the app (for example a webhook fired and the
  # response was lost). Inspect the live process before assuming the old container is still there.
  local snapshot=""
  snapshot="$(maintenance_env snapshot 2>/dev/null || true)"
  local current_instance
  current_instance="$(snapshot_value "$snapshot" instanceId)"
  local current_state
  current_state="$(snapshot_value "$snapshot" state)"

  if [ -n "$current_instance" ] && [ "$current_instance" != "$old_instance" ]; then
    log "a new app instance is live ($current_instance); waiting for it to reopen the gate."
    if maintenance_env wait-reopened "$old_instance"; then
      if verify_running_digest "$desired"; then
        if ! record_deployed "$desired" "$current_instance" "deploy command exited ${deploy_exit}; the new instance was verified."; then
          fail "the new app is live and verified, but the deployed digest could not be persisted to $state_file."
          fail "refusing to report a successful deploy: without the state file the next tick would drain and restart the app again."
          fail "give the service a writable state directory (StateDirectory=agentatrium in the unit, or install -d -o <user> /var/lib/agentatrium), then record the running digest with --baseline."
          return 73
        fi
        log "deploy verified (deploy command exit ${deploy_exit})."
        return 0
      fi
      record_failed "$desired" "the new app is live but its running image digest does not match $desired."
      return 5
    fi

    # The new process is up but did not reopen the gate. Try an explicit abort so the drain does
    # not keep the loops paused; the caller sees the failure either way.
    warn "the new app did not report Resumed/claimsBlocked=false; releasing the drain explicitly."
    local after
    after="$(maintenance_env snapshot 2>/dev/null || true)"
    if [ -z "$after" ]; then
      record_failed "$desired" "the new app instance became unreachable before it reopened the gate; the drain state is unknown."
      fail "the new container is unreachable; check its logs and GET /api/maintenance/status before retrying."
      return 4
    fi
    maintenance_env abort || warn "the explicit abort failed; check GET /api/maintenance/status."
    record_failed "$desired" "the new app instance did not reopen the gate (state '${current_state:-unknown}')."
    return 4
  fi

  if [ -z "$snapshot" ] || [ "$current_state" = "unknown" ]; then
    record_failed "$desired" "the deploy failed and the app is unreachable; the drain stays paused because it cannot be resumed safely."
    fail "the app is unreachable after the failed deploy. Start the old container or fix the deploy, then run:"
    fail "  ATRIUM_MAINTENANCE_URL=<url> bash deploy/komodo/atrium-maintenance.sh abort"
    return 4
  fi

  # The old process is still answering. Release a drain that is still paused; nothing was
  # restarted, so keeping the loops paused would be a self-inflicted outage.
  case "$current_state" in
    Ready|Draining|TimedOut)
      log "the old container is still running (state ${current_state}); releasing the drain."
      if maintenance_env abort; then
        record_failed "$desired" "the deploy command exited ${deploy_exit}; the old container still runs and the drain was aborted (loops resumed)."
        fail "deploy failed; the old container still runs and the loops were resumed."
      else
        record_failed "$desired" "the deploy command exited ${deploy_exit}; the old container still runs but the abort failed."
        fail "deploy failed and the abort failed; run atrium-maintenance.sh abort once the app is reachable."
      fi
      return 4
      ;;
    Resumed|Aborted|Idle)
      record_failed "$desired" "the deploy command exited ${deploy_exit}; the app reports ${current_state} and the loops are not paused."
      fail "deploy failed; the old container still runs and the loops are not paused."
      return 4
      ;;
    *)
      record_failed "$desired" "the deploy command exited ${deploy_exit}; the drain state '${current_state}' is unknown."
      fail "deploy failed with an unknown drain state; check GET /api/maintenance/status."
      return 4
      ;;
  esac
}

# ---------------------------------------------------------------------------
# One gate pass
# ---------------------------------------------------------------------------

gate_pass() {
  # Refuse to drain when the deployed digest could not be persisted afterwards. This runs before
  # the lock and before any network call, so a bad install can never restart the app repeatedly.
  if ! state_writable; then
    fail "the gate state directory is not writable; refusing to drain or deploy."
    fail "install a writable state directory for the service user (StateDirectory=agentatrium in the unit, or: sudo install -d -o <user> /var/lib/agentatrium)."
    return 73
  fi

  local lock_result=0
  acquire_lock || lock_result=$?
  if [ "$lock_result" -eq 73 ]; then
    return 73
  fi
  if [ "$lock_result" -ne 0 ]; then
    fail "another deploy-gate run holds $lock_dir; refusing a second deployer."
    return 17
  fi

  state_load

  local desired
  if ! desired="$(registry_digest)" || [ -z "$desired" ]; then
    fail "could not resolve the remote digest for $image."
    state_status="registry-error"
    state_message="could not resolve the remote digest for $image"
    state_updated_at="$(utc_now)"
    state_write || true
    return 2
  fi

  if [ "$force" -ne 1 ] && [ "$desired" = "$state_deployed_digest" ]; then
    log "no new image digest for $image (deployed $desired)."
    return 0
  fi

  if [ "${#deploy_args[@]}" -eq 0 ] && [ -z "$deploy_command" ]; then
    fail "a new digest ($desired) is available but no deploy command is configured."
    fail "pass the deploy command after -- or set ATRIUM_GATE_DEPLOY_COMMAND."
    state_status="misconfigured"
    state_desired_digest="$desired"
    state_message="new digest $desired but no deploy command is configured"
    state_updated_at="$(utc_now)"
    state_write || true
    return 64
  fi

  if [ -z "${ATRIUM_MAINTENANCE_URL:-}" ]; then
    fail "ATRIUM_MAINTENANCE_URL is not set; refusing to deploy ungated."
    state_status="misconfigured"
    state_desired_digest="$desired"
    state_message="ATRIUM_MAINTENANCE_URL is not set"
    state_updated_at="$(utc_now)"
    state_write || true
    return 64
  fi

  case "${ATRIUM_MAINTENANCE_ENABLED:-true}" in
    false|FALSE|0|no|off)
      fail "ATRIUM_MAINTENANCE_ENABLED=${ATRIUM_MAINTENANCE_ENABLED} disables the drain; the Holly gate refuses to deploy ungated."
      state_status="misconfigured"
      state_desired_digest="$desired"
      state_message="the maintenance gate is disabled"
      state_updated_at="$(utc_now)"
      state_write || true
      return 64
      ;;
  esac

  local before
  if ! before="$(maintenance_env snapshot)"; then
    fail "the Atrium maintenance API is unreachable; no deploy was started."
    state_status="unreachable"
    state_desired_digest="$desired"
    state_message="the maintenance API is unreachable"
    state_updated_at="$(utc_now)"
    state_write || true
    return 2
  fi

  local old_instance
  old_instance="$(snapshot_value "$before" instanceId)"
  local before_state
  before_state="$(snapshot_value "$before" state)"
  log "new digest $desired; pre-deploy drain state=$before_state instance=${old_instance:-unknown}."

  log "draining active Atrium work before pulling the image..."
  local drain_exit=0
  maintenance_env drain || drain_exit=$?
  if [ "$drain_exit" -ne 0 ]; then
    if [ "$drain_exit" -eq 2 ]; then
      fail "the maintenance API was unreachable during the drain; no deploy was started."
      state_status="unreachable"
      state_desired_digest="$desired"
      state_message="the maintenance API was unreachable during the drain"
      state_updated_at="$(utc_now)"
      state_write || true
      return 2
    fi
    record_denied "$desired" "the drain was not Ready; no image was pulled and the old container keeps running."
    return 3
  fi

  # The deploy command must pull and run exactly the revision that was drained, not a moving tag
  # that could advance between the poll and the pull. Compose files read ATRIUM_APP_IMAGE.
  ATRIUM_APP_IMAGE="$(deploy_image_reference "$desired")"
  export ATRIUM_APP_IMAGE
  log "drain is Ready; deploying $ATRIUM_APP_IMAGE."
  local deploy_exit=0
  run_deploy || deploy_exit=$?

  if [ "$deploy_exit" -ne 0 ]; then
    warn "the deploy command exited $deploy_exit."
  fi

  finish_deploy "$old_instance" "$desired" "$deploy_exit"
  local result=$?

  if [ "$result" -eq 0 ]; then
    return 10
  fi
  return "$result"
}

# The lock is per pass, not per process: the watch loop runs many passes in one process and must
# release it after each one. The EXIT trap is the safety net for a single --once run.
check_once() {
  local result=0
  gate_pass || result=$?
  release_lock
  return "$result"
}

# ---------------------------------------------------------------------------
# Modes
# ---------------------------------------------------------------------------

self_test() {
  local saved_state_file="$state_file"
  local saved_lock_dir="$lock_dir"
  local tmp
  tmp="$(mktemp -d)" || return 1
  state_file="$tmp/gate.state"
  lock_dir="$state_file.lock"

  local failures=0

  parse_image "ghcr.io/erikibolya/agentatrium:dev"
  if [ "$image_registry" != "ghcr.io" ] || [ "$image_repository" != "erikibolya/agentatrium" ] || [ "$image_tag" != "dev" ]; then
    fail "self-test: ghcr.io image parsing failed ($image_registry/$image_repository:$image_tag)."
    failures=$((failures + 1))
  fi

  parse_image "agentatrium:dev"
  if [ "$image_registry" != "docker.io" ] || [ "$image_repository" != "library/agentatrium" ] || [ "$image_tag" != "dev" ]; then
    fail "self-test: docker.io image parsing failed ($image_registry/$image_repository:$image_tag)."
    failures=$((failures + 1))
  fi

  local header_text
  header_text=$'HTTP/2 200\r\nDocker-Content-Digest: sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\r\n'
  if [ "$(digest_from_headers "$header_text")" != "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" ]; then
    fail "self-test: digest header parsing failed."
    failures=$((failures + 1))
  fi

  local saved_image="$image"
  image="ghcr.io/erikibolya/agentatrium:dev"
  if [ "$(deploy_image_reference "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")" \
       != "ghcr.io/erikibolya/agentatrium@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" ]; then
    fail "self-test: the deploy image reference did not strip the tag and keep the registry path."
    failures=$((failures + 1))
  fi
  image="$saved_image"

  state_deployed_digest="sha256:old"
  state_desired_digest="sha256:new"
  state_status="deployed"
  state_message="message with = and spaces"
  state_instance="00000000-0000-0000-0000-000000000002"
  state_updated_at="2026-12-08T10:00:00Z"
  state_deployed_at="2026-12-08T09:59:00Z"
  if ! state_write; then
    fail "self-test: state write failed."
    failures=$((failures + 1))
  fi
  state_load
  if [ "$state_deployed_digest" != "sha256:old" ] || [ "$state_status" != "deployed" ] || [ "$state_message" != "message with = and spaces" ]; then
    fail "self-test: state round-trip failed."
    failures=$((failures + 1))
  fi

  # A deployed digest that cannot be persisted must be reported as a failure, never as a pass.
  if ! record_deployed "sha256:round-trip" "00000000-0000-0000-0000-000000000003" "self-test"; then
    fail "self-test: record_deployed did not persist a writable state file."
    failures=$((failures + 1))
  fi

  # A blocked state parent must be rejected before anything is drained.
  : > "$tmp/blocked"
  local probe_state_file="$state_file"
  state_file="$tmp/blocked/gate.state"
  if state_writable 2>/dev/null; then
    fail "self-test: state_writable accepted a path whose parent is a regular file."
    failures=$((failures + 1))
  fi
  # The post-deploy record must return failure so the caller never reports a verified deploy
  # whose digest was lost.
  if record_deployed "sha256:blocked" "00000000-0000-0000-0000-000000000004" "blocked" 2>/dev/null; then
    fail "self-test: record_deployed reported success for an unwritable state file."
    failures=$((failures + 1))
  fi
  state_file="$probe_state_file"

  if ! acquire_lock; then
    fail "self-test: the first lock acquisition failed."
    failures=$((failures + 1))
  fi
  if acquire_lock; then
    fail "self-test: a second lock acquisition unexpectedly succeeded."
    failures=$((failures + 1))
    release_lock
  fi
  release_lock

  if ! mkdir -p "$(dirname "$state_file")" 2>/dev/null; then
    :
  fi
  if [ -f "$state_file.tmp.$$" ]; then
    fail "self-test: a temporary state file was left behind."
    failures=$((failures + 1))
  fi

  state_file="$saved_state_file"
  lock_dir="$saved_lock_dir"
  rm -rf "$tmp" 2>/dev/null || true

  if [ "$failures" -ne 0 ]; then
    fail "holly-deploy-gate self-test failed with $failures error(s)."
    return 1
  fi

  echo "holly-deploy-gate self-test passed."
  return 0
}

baseline() {
  if ! state_writable; then
    fail "the gate state directory is not writable; the baseline cannot be recorded."
    return 73
  fi

  local desired
  if ! desired="$(registry_digest)" || [ -z "$desired" ]; then
    fail "could not resolve the remote digest for $image."
    return 2
  fi
  state_load
  if ! record_deployed "$desired" "$state_instance" "baseline recorded without a deploy."; then
    fail "the baseline digest could not be persisted to $state_file."
    return 73
  fi
  log "baseline recorded: $desired (no drain, pull or restart)."
  return 0
}

print_status_mode() {
  state_load
  state_print
  local desired
  if desired="$(registry_digest)" && [ -n "$desired" ]; then
    printf 'remote_digest=%s\n' "$desired"
    if [ "$desired" = "$state_deployed_digest" ]; then
      printf 'pending=no\n'
    else
      printf 'pending=yes\n'
    fi
  else
    printf 'remote_digest=<unreachable>\n'
    printf 'pending=unknown\n'
  fi
  return 0
}

watch() {
  local deadline=0
  if [ "$watch_timeout_seconds" -gt 0 ]; then
    deadline=$((SECONDS + watch_timeout_seconds))
  fi

  while :; do
    check_once
    local result=$?
    case "$result" in
      0|10)
        ;;
      17)
        warn "a gate run is already active; waiting for the next tick."
        ;;
      2)
        warn "the registry or maintenance API is unreachable; retrying."
        ;;
      3)
        warn "the drain was denied; will retry when the current work finishes."
        ;;
      4|5)
        warn "the deploy failed; the old container is the running app. Fix the deploy before retrying."
        ;;
      64)
        fail "configuration error; stopping the watch loop."
        return 64
        ;;
      73)
        fail "the gate state directory is not writable; stopping the watch loop."
        return 73
        ;;
      *)
        warn "unexpected gate exit $result; retrying."
        ;;
    esac

    if [ "$deadline" -gt 0 ] && [ "$SECONDS" -ge "$deadline" ]; then
      log "watch timeout reached."
      return 0
    fi
    sleep "$poll_seconds"
  done
}

usage() {
  cat >&2 <<'USAGE'
usage: holly-deploy-gate.sh [--once] [--watch] [--status] [--baseline] [--force] [--self-test]
                            [-- <deploy command> [args...]]
USAGE
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    --once) mode="once" ;;
    --watch) mode="watch" ;;
    --status) mode="status" ;;
    --baseline) mode="baseline" ;;
    --force) force=1 ;;
    --self-test) mode="self-test" ;;
    --)
      shift
      deploy_args=("$@")
      break
      ;;
    -h|--help|help)
      usage
      exit 0
      ;;
    *)
      fail "unknown argument: $1"
      usage
      exit 64
      ;;
  esac
  shift
done

case "$mode" in
  self-test)
    self_test
    exit $?
    ;;
  status)
    print_status_mode
    exit $?
    ;;
  baseline)
    baseline
    exit $?
    ;;
  watch)
    watch
    exit $?
    ;;
  once)
    check_once
    exit $?
    ;;
  *)
    usage
    exit 64
    ;;
esac
