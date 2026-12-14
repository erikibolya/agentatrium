#!/usr/bin/env bash
#
# Holly-side Atrium deploy gate. This is the ONLY production deployer.
#
# GitHub-hosted runners cannot resolve the LAN/VPN-only maintenance host
# (`agent-atrium.ibolya.cz`), and the maintenance API must not be published to the internet or
# weakened just to let CI reach it. The workflow therefore only builds and publishes an image
# after its tests. This script runs on Holly, where the app is reachable, and owns the restart:
#
#   0. on EVERY pass, disable and verify the Komodo Global Auto Update schedule (the second
#      deployer); no drain and no deploy unless that state is verified;
#   1. poll GHCR for the digest of ATRIUM_GATE_IMAGE;
#   2. compare it with the last successfully deployed digest recorded in the state file; if the
#      desired digest is already the running container (a manual rollout, or a stale state file),
#      record it as deployed without draining or restarting anything;
#   3. when it is new, call POST /api/maintenance/drain with wait;
#   4. run the deploy command ONLY on a Ready drain (a denial/timed-out drain runs nothing);
#   5. verify the new process for the whole verify window: a normal `docker compose up -d app`
#      returns before ASP.NET listens, so the gate polls through the restart until the status
#      reports state Resumed, resumedBy=startup and claimsBlocked=false (only the new process's
#      startup recovery writes `startup`) and then verifies the running container image digest
#      (also polled). The drain row's instanceId is its creator and never changes on restart, so
#      it is NOT used as the restart proof;
#   6. record the digest as deployed. On a failed deploy with the old app still reachable, abort
#      the drain so the loops are not left paused; the old container keeps running.
#
# One deployer only: the schedule guard below is mandatory and runs before any deploy. The state
# lock also prevents two overlapping gate runs (for example an overlapping cron tick) from
# deploying twice.
#
# Usage:
#   holly-deploy-gate.sh [--once] [--watch] [--status] [--baseline] [--force] [--self-test]
#                        [--assert-single-deployer]
#                        [-- <deploy command> [args...]]
#
#   --once      check once (default; suitable for cron/systemd timer)
#   --watch     poll until stopped (ATRIUM_GATE_WATCH_TIMEOUT_SECONDS, 0 = forever)
#   --status    print the last state and the remote digest, run no deploy
#   --baseline  record the current remote digest as deployed without draining/deploying
#   --force     deploy even when the remote digest equals the recorded deployed digest
#   --self-test run offline checks (digest parsing, state round-trip, lock, guard parsing)
#   --assert-single-deployer
#               disable and verify the Komodo schedule, then exit (runbook self-test; no drain)
#
# Deploy command:
#   Pass it after `--`, or set ATRIUM_GATE_DEPLOY_COMMAND. The gate fails closed before draining
#   when a new digest exists and no deploy command is configured.
#
# Environment:
#   ATRIUM_MAINTENANCE_URL                    required; base URL reachable from Holly
#   ATRIUM_GATE_READY_URL                     optional readiness URL, default
#                                             ${ATRIUM_MAINTENANCE_URL}/api/health/ready
#   ATRIUM_GATE_ENV_FILE                      optional stack .env whose ATRIUM_APP_IMAGE pin is
#                                             rewritten to the verified digest after a deploy
#   ATRIUM_GATE_IMAGE                         image reference, default
#                                             ghcr.io/erikibolya/agentatrium:dev
#   ATRIUM_GATE_DEPLOY_COMMAND                deploy command string (alternative to `-- args`)
#   ATRIUM_APP_IMAGE                          exported TO the deploy command as the drained
#                                             digest reference; compose.komodo.yaml reads it
#   ATRIUM_GATE_STATE_FILE                    default /var/lib/agentatrium/deploy-gate.state
#   ATRIUM_GATE_SCHEDULE_COMMAND              the single-deployer guard, default
#                                             `bash deploy/komodo/komodo-schedule.sh ensure-disabled`
#                                             (Komodo Global Auto Update). It must print exactly
#                                             `disabled` as its last stdout line; otherwise the
#                                             gate refuses to deploy (exit 64).
#   ATRIUM_GATE_VERIFY_POLL_SECONDS           post-deploy status/digest poll interval, default 5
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
verify_poll_seconds="${ATRIUM_GATE_VERIFY_POLL_SECONDS:-5}"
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
# Single-deployer guard
#
# The Komodo Global Auto Update schedule is a second deployer: it restarts the app without the
# drain. The gate therefore disables and verifies it on EVERY pass, before it can drain or deploy.
# The default command reads the procedure and disables it only when needed; a re-enabled schedule
# is turned off on the next tick. The guard fails closed: when the state cannot be verified the
# gate records `single-deployer-unverified` and exits 64 without touching the app.
# ---------------------------------------------------------------------------

default_schedule_command() {
  printf "bash '%s' ensure-disabled" "$script_dir/komodo-schedule.sh"
}

# Prints the verdict from the guard output: the last line that is exactly `disabled`.
schedule_verdict() {
  printf '%s\n' "$1" | sed -n '/^disabled$/p' | tail -n 1
}

schedule_guard() {
  local command
  command="${ATRIUM_GATE_SCHEDULE_COMMAND:-$(default_schedule_command)}"

  local output=""
  local exit_code=0
  output="$(bash -c "$command" 2>&1)" || exit_code=$?

  if [ -n "$output" ]; then
    local line
    while IFS= read -r line; do
      log "single-deployer: $line"
    done <<< "$output"
  fi

  if [ "$exit_code" -eq 0 ] && [ "$(schedule_verdict "$output")" = "disabled" ]; then
    return 0
  fi

  state_status="single-deployer-unverified"
  state_message="the Komodo Global Auto Update schedule could not be disabled/verified (exit ${exit_code})"
  state_updated_at="$(utc_now)"
  state_write || warn "could not persist the single-deployer status to $state_file."

  fail "could not disable and verify the Komodo Global Auto Update schedule (guard exit ${exit_code})."
  fail "refusing to drain or deploy while a second deployer may restart the app."
  fail "check ATRIUM_GATE_KOMODO_* (see deploy/komodo/komodo-schedule.sh) and rerun."
  return 64
}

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

# Returns 0 when a configured running-image check reports the target digest. A missing or
# unreadable check returns 1 and leaves the decision to the normal drain/verify path: this
# shortcut must never turn a degraded host into a false "deployed".
desired_already_running() {
  local target="$1"
  if [ -z "${ATRIUM_GATE_CONTAINER:-}" ] && [ -z "${ATRIUM_GATE_RUNNING_DIGEST_COMMAND:-}" ]; then
    return 1
  fi
  local digests
  digests="$(running_digests 2>/dev/null)" || return 1
  [ -n "$digests" ] && printf '%s\n' "$digests" | grep -qx "$target"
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
    fail "no running-image revision check is configured. Set ATRIUM_GATE_CONTAINER or ATRIUM_GATE_RUNNING_DIGEST_COMMAND, or set ATRIUM_GATE_VERIFY_IMAGE=false to accept startup recovery (resumedBy=startup) as the restart proof."
    return 5
  fi

  # Docker can report the old container, or no digest yet, for a moment after the new container
  # answers HTTP. Poll for the same verify window instead of failing on one immediate inspect.
  local deadline=$((SECONDS + verify_timeout_seconds))
  local digests=""
  local last=""
  local readable=0
  while :; do
    if digests="$(running_digests)"; then
      readable=1
      last="$digests"
      if [ -n "$digests" ] && printf '%s\n' "$digests" | grep -qx "$target"; then
        log "running image digest matches the deployed digest: $target"
        return 0
      fi
    fi

    if [ "$SECONDS" -ge "$deadline" ]; then
      break
    fi
    sleep "$verify_poll_seconds"
  done

  if [ "$readable" -eq 0 ]; then
    fail "could not read the running container image digest; check ATRIUM_GATE_CONTAINER or ATRIUM_GATE_RUNNING_DIGEST_COMMAND."
    return 5
  fi

  if [ -z "$last" ]; then
    fail "the running container reported no image digest; the deployed revision cannot be verified."
    return 5
  fi

  fail "the running image digest does not match the deployed digest."
  printf 'expected: %s\nrunning:\n%s\n' "$target" "$last" >&2
  return 5
}

# Polls GET /api/maintenance/status for the whole verify window after the deploy command. A normal
# `docker compose up -d app` returns before Kestrel/ASP.NET is listening, and the old container
# stops answering while it is recreated, so one immediate snapshot would record a healthy restart
# as a failure.
#
# The restart proof is startup recovery, not the instance id: `MaintenanceStatusView` reports the
# drain row's creator in `instanceId`, and the app never rewrites it when a new process resumes the
# drain. Only the new process's startup recovery sets `resumedBy=startup`. Requiring that marker is
# correct even when the previous tick ended in a denied drain or a failed deploy, when the old
# drain row still carries the same creator id.
#
# Sets verified_state/verified_instance/verified_resumed_by/verified_blocked/verified_reachable;
# returns:
#   0 the new process recovered the drain at startup (Resumed, resumedBy=startup, claimsBlocked=false)
#   3 the app reports Resumed but has not fully reopened (missing startup marker, or claimsBlocked)
#   4 the app is reachable but the drain is not reopened (the old container still answers)
#   5 the app was unreachable for the whole window
await_reopened() {
  local deadline=$((SECONDS + verify_timeout_seconds))
  local snapshot=""
  local state=""
  local instance=""
  local resumed_by=""
  local blocked=""
  local unreachable_polls=0

  verified_state=""
  verified_instance=""
  verified_resumed_by=""
  verified_blocked=""
  verified_reachable=0

  while :; do
    snapshot="$(maintenance_env snapshot 2>/dev/null || true)"
    state="$(snapshot_value "$snapshot" state)"
    instance="$(snapshot_value "$snapshot" instanceId)"
    resumed_by="$(snapshot_value "$snapshot" resumedBy)"
    blocked="$(snapshot_value "$snapshot" claimsBlocked)"

    if [ -n "$state" ] && [ "$state" != "unknown" ]; then
      verified_reachable=1
      verified_state="$state"
      verified_instance="$instance"
      verified_resumed_by="$resumed_by"
      verified_blocked="$blocked"
      unreachable_polls=0
      if [ "$state" = "Resumed" ] && [ "$resumed_by" = "startup" ] && [ "$blocked" = "false" ]; then
        return 0
      fi
    else
      unreachable_polls=$((unreachable_polls + 1))
      if [ "$unreachable_polls" -eq 1 ]; then
        log "the app is not answering the maintenance status yet (restart in progress); still polling."
      fi
    fi

    if [ "$SECONDS" -ge "$deadline" ]; then
      break
    fi
    sleep "$verify_poll_seconds"
  done

  if [ "$verified_reachable" -eq 0 ]; then
    return 5
  fi
  if [ "$verified_state" = "Resumed" ]; then
    return 3
  fi
  return 4
}

# The restarted process must report the current schema, not just answer HTTP. This is the check
# that turns a failed migration into a failed deploy instead of a healthy container on an old
# schema. The app starts Kestrel only after DatabaseInitializer has applied migrations, so a
# readiness 200 here is proof that the new process owns a migrated database.
verify_schema_ready() {
  local url="${ATRIUM_GATE_READY_URL:-${ATRIUM_MAINTENANCE_URL%/}/api/health/ready}"
  local deadline=$((SECONDS + verify_timeout_seconds))
  local code=""
  local body_file
  body_file="$(mktemp)"

  while :; do
    code="$(curl --silent --show-error --max-time 20 \
      --output "$body_file" --write-out '%{http_code}' "$url" 2>/dev/null || true)"
    if [ "$code" = "200" ]; then
      log "readiness reports a migrated schema: $url"
      rm -f "$body_file"
      return 0
    fi

    if [ "$SECONDS" -ge "$deadline" ]; then
      break
    fi
    sleep "$verify_poll_seconds"
  done

  fail "the restarted app did not report a migrated schema at $url (last HTTP ${code:-none})."
  if [ -s "$body_file" ]; then
    sed -n '1,3p' "$body_file" >&2 || true
  fi
  rm -f "$body_file"
  return 5
}

# Keeps the declared stack pin equal to the digest the gate actually deployed, so a manual
# `docker compose up -d` or a host recovery cannot silently start an older image. The rewrite is
# atomic and preserves the file mode (0600 in production). A failure here is a warning: the image
# is already verified and running, but the next operator action would use a stale pin.
update_env_pin() {
  local digest="$1"
  local env_file="${ATRIUM_GATE_ENV_FILE:-}"
  if [ -z "$env_file" ]; then
    return 0
  fi
  if [ ! -f "$env_file" ] || [ ! -w "$env_file" ]; then
    warn "cannot rewrite the image pin: $env_file is missing or not writable."
    return 1
  fi

  parse_image "$image"
  local reference="${image_registry}/${image_repository}@${digest}"
  local tmp
  tmp="$(mktemp "${env_file}.pin.XXXXXX")" || return 1
  if ! awk -v value="$reference" '
      BEGIN { replaced = 0 }
      /^ATRIUM_APP_IMAGE=/ { print "ATRIUM_APP_IMAGE=" value; replaced = 1; next }
      { print }
      END { if (!replaced) print "ATRIUM_APP_IMAGE=" value }
    ' "$env_file" > "$tmp"; then
    rm -f "$tmp"
    return 1
  fi
  chmod --reference="$env_file" "$tmp" 2>/dev/null || chmod 600 "$tmp"
  if ! mv "$tmp" "$env_file"; then
    rm -f "$tmp"
    return 1
  fi
  log "stack image pin updated to $reference"
  return 0
}

# Called after a deploy command (success or failure). Proves the new process actually restarted
# and recovered the drain at startup, and never leaves the loops paused when the old container
# still runs.
finish_deploy() {
  local desired="$1"
  local deploy_exit="$2"

  log "waiting up to ${verify_timeout_seconds}s for the restarted app to recover the drain at startup..."
  local poll=0
  await_reopened || poll=$?

  case "$poll" in
    0)
      log "the restarted app is live and recovered the drain at startup (state=${verified_state}, resumedBy=${verified_resumed_by}, claimsBlocked=false)."
      if verify_running_digest "$desired"; then
        if ! verify_schema_ready; then
          record_failed "$desired" "the new app is live but readiness did not report a migrated schema."
          return 5
        fi
        if ! record_deployed "$desired" "$verified_instance" "deploy command exited ${deploy_exit}; the new process recovered the drain at startup."; then
          fail "the new app is live and verified, but the deployed digest could not be persisted to $state_file."
          fail "refusing to report a successful deploy: without the state file the next tick would drain and restart the app again."
          fail "give the service a writable state directory (StateDirectory=agentatrium in the unit, or install -d -o <user> /var/lib/agentatrium), then record the running digest with --baseline."
          return 73
        fi
        update_env_pin "$desired" || warn "the deploy is verified, but the stack image pin was not updated."
        log "deploy verified (deploy command exit ${deploy_exit})."
        return 0
      fi
      record_failed "$desired" "the new app is live but its running image digest does not match $desired."
      return 5
      ;;
    3)
      if [ "$verified_state" = "Resumed" ] && [ "$verified_resumed_by" = "startup" ]; then
        # The new process recovered the drain at startup, but claimsBlocked never cleared: the gate
        # is still holding new work, so the deploy is not healthy yet. Release the drain anyway so
        # the loops are not left paused, and report the blocked gate instead of a missing marker.
        warn "the app recovered the drain at startup but claimsBlocked='${verified_blocked:-unknown}' is not false; the reopened gate is still blocking new work."
        maintenance_env abort >/dev/null 2>&1 || warn "the explicit abort failed; check GET /api/maintenance/status."
        record_failed "$desired" "the app recovered the drain at startup (resumedBy=startup) but claimsBlocked stayed '${verified_blocked:-unknown}'; the deploy could not be verified."
        fail "the deploy did not prove a healthy reopen: claimsBlocked never became false. Check GET /api/maintenance/status and the new container's logs."
        return 4
      fi
      # The app reports Resumed but resumedBy is not `startup`: a previous explicit resume or an
      # app that never restarted, not proof of the deploy. Release the drain anyway so the loops are
      # not left paused, and report the deploy as unverified.
      warn "the app reports Resumed but resumedBy='${verified_resumed_by:-none}', not 'startup'; the restart cannot be proven."
      maintenance_env abort >/dev/null 2>&1 || warn "the explicit abort failed; check GET /api/maintenance/status."
      record_failed "$desired" "the app reports Resumed without the startup-recovery marker (resumedBy='${verified_resumed_by:-none}'); the restart could not be proven."
      fail "the deploy did not prove a restart: startup recovery never reported resumedBy=startup. Check the new container's startup logs and GET /api/maintenance/status."
      return 4
      ;;
    5)
      record_failed "$desired" "the app is unreachable after the deploy command; the drain state is unknown."
      fail "the app did not answer the maintenance status for the whole ${verify_timeout_seconds}s window after the deploy command (exit ${deploy_exit})."
      fail "if the container did not restart, start the old container; then run:"
      fail "  ATRIUM_MAINTENANCE_URL=<url> bash deploy/komodo/atrium-maintenance.sh abort"
      return 4
      ;;
    *)
      # 4: the app is reachable but the drain is not reopened after the deploy command exited.
      case "$verified_state" in
        Ready|Draining|TimedOut)
          log "the old container is still running (state ${verified_state}); releasing the drain."
          if maintenance_env abort >/dev/null 2>&1; then
            record_failed "$desired" "the deploy command exited ${deploy_exit}; the old container still runs and the drain was aborted (loops resumed)."
            fail "deploy failed; the old container still runs and the loops were resumed."
          else
            record_failed "$desired" "the deploy command exited ${deploy_exit}; the old container still runs but the abort failed."
            fail "deploy failed and the abort failed; run atrium-maintenance.sh abort once the app is reachable."
          fi
          return 4
          ;;
        Resumed|Aborted|Idle)
          record_failed "$desired" "the deploy command exited ${deploy_exit}; the app reports ${verified_state} and the loops are not paused."
          fail "deploy failed; the app did not prove a startup recovery and the loops are not paused."
          return 4
          ;;
        *)
          record_failed "$desired" "the deploy command exited ${deploy_exit}; the drain state '${verified_state:-unknown}' is unknown."
          fail "deploy failed with an unknown drain state; check GET /api/maintenance/status."
          return 4
          ;;
      esac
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

  # One deployer only. This runs on every pass, before the registry poll and before any drain: a
  # re-enabled Komodo schedule is disabled again, and an unverifiable schedule stops the pass.
  if ! schedule_guard; then
    return 64
  fi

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

  # The registry digest can be new to the state file but already running: a manual rollout, or a
  # state file written before the image was deployed. Draining and running a no-op compose would
  # leave the old process running and fail verification, because compose does not restart an
  # unchanged container. Reconcile the state instead; the desired revision already serves.
  if [ "$force" -ne 1 ] && desired_already_running "$desired"; then
    log "the desired digest is already running; recording it as deployed without a drain."
    if ! record_deployed "$desired" "" "the desired digest was already running; no restart was needed."; then
      fail "the desired digest is already running but the deployed state could not be recorded."
      return 73
    fi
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
  local before_resumed_by
  before_resumed_by="$(snapshot_value "$before" resumedBy)"
  # instanceId is the drain row's creator, not the running process, and is logged only for support.
  log "new digest $desired; pre-deploy drain state=$before_state instance=${old_instance:-unknown} resumedBy=${before_resumed_by:-none}."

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

  finish_deploy "$desired" "$deploy_exit"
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

  # The single-deployer guard accepts only an explicit `disabled` verdict from the schedule
  # command; noise or a failure must stop the gate.
  local guard_output=$'komodo-schedule: reading the procedure\nkomodo-schedule: disabling it\ndisabled'
  if [ "$(schedule_verdict "$guard_output")" != "disabled" ]; then
    fail "self-test: the single-deployer verdict was not parsed."
    failures=$((failures + 1))
  fi
  if [ -n "$(schedule_verdict 'komodo-schedule: unreachable')" ]; then
    fail "self-test: an unreachable guard output produced a verdict."
    failures=$((failures + 1))
  fi

  if [ "$(snapshot_value $'state=Ready\ninstanceId=abc' instanceId)" != "abc" ]; then
    fail "self-test: the maintenance snapshot was not parsed."
    failures=$((failures + 1))
  fi

  if [ "$(snapshot_value $'state=Resumed\nresumedBy=startup\nclaimsBlocked=false' resumedBy)" != "startup" ]; then
    fail "self-test: the startup-recovery marker was not parsed."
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

  # A desired digest that already runs is reconciled, not drained. An unconfigured or unreadable
  # running-digest source must not be mistaken for "already running".
  local self_test_digest="sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
  if ! ATRIUM_GATE_CONTAINER="" ATRIUM_GATE_RUNNING_DIGEST_COMMAND="printf '%s\n' $self_test_digest" \
       desired_already_running "$self_test_digest"; then
    fail "self-test: an already-running digest was not recognized."
    failures=$((failures + 1))
  fi
  if ATRIUM_GATE_CONTAINER="" ATRIUM_GATE_RUNNING_DIGEST_COMMAND="printf '%s\n' sha256:ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff" \
       desired_already_running "$self_test_digest"; then
    fail "self-test: a different running digest was accepted as already running."
    failures=$((failures + 1))
  fi
  if ATRIUM_GATE_CONTAINER="" ATRIUM_GATE_RUNNING_DIGEST_COMMAND="" \
       desired_already_running "$self_test_digest"; then
    fail "self-test: an unconfigured running-digest source was treated as already running."
    failures=$((failures + 1))
  fi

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

# Disables and verifies the Komodo Global Auto Update schedule, then exits. Used by the runbook
# self-test and by the installer; it never drains, pulls or restarts the app.
assert_single_deployer() {
  if ! state_writable; then
    fail "the gate state directory is not writable; the single-deployer check cannot record its result."
    return 73
  fi
  state_load
  if ! schedule_guard; then
    return 64
  fi
  log "single deployer verified: the Komodo Global Auto Update schedule is disabled."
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
                            [--assert-single-deployer] [-- <deploy command> [args...]]
USAGE
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    --once) mode="once" ;;
    --watch) mode="watch" ;;
    --status) mode="status" ;;
    --baseline) mode="baseline" ;;
    --assert-single-deployer) mode="assert-single-deployer" ;;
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
  assert-single-deployer)
    assert_single_deployer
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
