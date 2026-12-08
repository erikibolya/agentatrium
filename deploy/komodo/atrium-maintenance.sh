#!/usr/bin/env bash
#
# Atrium deployment drain gate.
#
# The app exposes:
#   POST /api/maintenance/drain   pause every project loop and wait for live work to finish
#   GET  /api/maintenance/status  live drain report (counts + remaining work)
#   POST /api/maintenance/resume  resume the loops paused for the deploy
#   POST /api/maintenance/abort   cancel the deploy and resume the paused loops
#
# The deployer must run `drain` BEFORE it publishes a new image or restarts the app, and only
# proceed when this script exits 0. A `Ready` answer is the only answer that allows the restart.
# A timeout is a denial: the script prints the remaining work, aborts the drain (resuming the
# loops) and no image or restart happens. `finish` is the cleanup for a deploy that did not
# publish anything (build failure, cancelled publish): it aborts a still-paused drain.
# `wait-resumed` proves the new app process resumed the loops.
#
# Environment:
#   ATRIUM_MAINTENANCE_URL                    base URL, for example https://agent-atrium.ibolya.cz
#   ATRIUM_MAINTENANCE_ENABLED                "false" disables the gate
#   ATRIUM_MAINTENANCE_TIMEOUT_SECONDS        drain wait budget, default 300
#   ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS wait for the new app, default 180
#   ATRIUM_MAINTENANCE_POLL_SECONDS           status poll interval, default 5
#   ATRIUM_MAINTENANCE_ACTOR                  actor recorded on the drain, default ci-deploy
#   ATRIUM_MAINTENANCE_KEY                    deployment key sent in X-Atrium-Maintenance-Key
#                                             (must match Maintenance:ApiKey in the app)
#
# Exit codes: 0 success, 2 unreachable/unconfigured, 3 drain denied/timed out.
# The caller must fail closed: no restart unless this script exits 0.

set -u

POLL_SECONDS="${ATRIUM_MAINTENANCE_POLL_SECONDS:-5}"
RESUME_TIMEOUT_SECONDS="${ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS:-180}"
ACTOR="${ATRIUM_MAINTENANCE_ACTOR:-ci-deploy}"

# request() runs inside a command substitution, so the HTTP status cannot travel back through a
# shell variable. It is written to this file and read by http_status().
HTTP_STATUS_FILE="$(mktemp)"
trap 'rm -f "$HTTP_STATUS_FILE"' EXIT

json_field() {
  local body="$1"
  local name="$2"
  printf '%s' "$body" | sed -n 's/.*"'"$name"'"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' | head -n 1
}

json_number() {
  local body="$1"
  local name="$2"
  printf '%s' "$body" | sed -n 's/.*"'"$name"'"[[:space:]]*:[[:space:]]*\([0-9][0-9]*\).*/\1/p' | head -n 1
}

self_test() {
  local sample='{"state":"TimedOut","activeRunCount":2,"reviewerSessionCount":1,"message":"Drain timed out"}'
  local pretty='{
  "state": "Ready",
  "activeRunCount": 0
}'

  if [ "$(json_field "$sample" state)" != "TimedOut" ]; then
    echo "atrium-maintenance self-test failed: compact state parse." >&2
    return 1
  fi

  if [ "$(json_number "$sample" activeRunCount)" != "2" ]; then
    echo "atrium-maintenance self-test failed: compact activeRunCount parse." >&2
    return 1
  fi

  if [ "$(json_field "$pretty" state)" != "Ready" ]; then
    echo "atrium-maintenance self-test failed: pretty state parse." >&2
    return 1
  fi

  echo "atrium-maintenance self-test passed."
  return 0
}

base_url() {
  local url="${ATRIUM_MAINTENANCE_URL:-}"
  if [ -z "$url" ]; then
    echo "::warning::ATRIUM_MAINTENANCE_URL is not set; the drain gate cannot run." >&2
    return 2
  fi
  printf '%s' "${url%/}"
}

http_status() {
  cat "$HTTP_STATUS_FILE" 2>/dev/null || printf '000'
}

# Posts a JSON body and prints the response body. The HTTP status is written to
# HTTP_STATUS_FILE (000 on transport failure) because callers run this in a subshell.
request() {
  local method="$1"
  local path="$2"
  local body="${3:-}"
  local max_time="${4:-30}"
  local url
  url="$(base_url)" || return 2

  local response_file
  response_file="$(mktemp)"
  local curl_exit=0
  local code=""
  local args=()
  if [ -n "$body" ]; then
    args+=(--data-binary "$body")
  fi
  if [ -n "${ATRIUM_MAINTENANCE_KEY:-}" ]; then
    args+=(--header "X-Atrium-Maintenance-Key: ${ATRIUM_MAINTENANCE_KEY}")
  fi
  code="$(curl \
    --silent --show-error \
    --output "$response_file" \
    --write-out '%{http_code}' \
    --max-time "$max_time" \
    --request "$method" \
    --header 'Content-Type: application/json' \
    --header 'User-Agent: AgentAtrium-DeployGate' \
    "${args[@]}" \
    "$url$path")" || curl_exit=$?

  if [ "$curl_exit" -ne 0 ]; then
    code="000"
  fi
  printf '%s' "$code" > "$HTTP_STATUS_FILE"

  cat "$response_file" 2>/dev/null || true
  rm -f "$response_file"
  return 0
}

# Prints the live report in a form a human and the CI log can read.
print_status() {
  local body="$1"
  local state
  state="$(json_field "$body" state)"
  local active
  active="$(json_number "$body" activeRunCount)"
  local reviews
  reviews="$(json_number "$body" reviewerSessionCount)"
  printf 'drain state=%s activeRuns=%s reviewerSessions=%s\n' \
    "${state:-unknown}" "${active:-?}" "${reviews:-?}"
  local message
  message="$(json_field "$body" message)"
  if [ -n "$message" ]; then
    printf 'message: %s\n' "$message"
  fi
}

drain() {
  local timeout="${ATRIUM_MAINTENANCE_TIMEOUT_SECONDS:-300}"
  local body
  body="$(printf '{"actor":"%s","timeoutSeconds":%s,"wait":true}' "$ACTOR" "$timeout")"

  local response
  response="$(request POST /api/maintenance/drain "$body" "$((timeout + 60))")" || return 2
  local state
  state="$(json_field "$response" state)"

  if [ "$(http_status)" = "000" ]; then
    echo "::warning::Atrium maintenance endpoint could not be reached; the deploy was not triggered." >&2
    echo "::warning::Attempting an abort in case the drain request reached the app before the response was lost." >&2
    abort || true
    return 2
  fi

  if [ "$(http_status)" = "404" ]; then
    echo "::warning::The running app returned HTTP 404 for /api/maintenance/drain: this image predates the drain API. This is the first-deploy bootstrap; merge the drain-capable image while no agent work is active, or set ATRIUM_MAINTENANCE_ENABLED=false for exactly one publish. See deploy/komodo/drain-before-deploy.md." >&2
    return 3
  fi

  print_status "$response"

  case "$state" in
    Ready)
      echo "Atrium drain is ready: no active run and no reviewer session remains."
      return 0
      ;;
    Draining)
      # The server returned before the wait completed (for example a proxy timeout). Poll the
      # status endpoint for the remaining budget instead of assuming the drain succeeded.
      local deadline=$((SECONDS + timeout))
      while [ "$SECONDS" -lt "$deadline" ]; do
        sleep "$POLL_SECONDS"
        response="$(request GET /api/maintenance/status '' 30)" || return 2
        state="$(json_field "$response" state)"
        if [ "$state" = "Ready" ]; then
          print_status "$response"
          echo "Atrium drain is ready: no active run and no reviewer session remains."
          return 0
        fi
        if [ "$state" != "Draining" ]; then
          print_status "$response"
          echo "::warning::Atrium drain stopped being Draining before it was Ready; the deploy was aborted." >&2
          abort
          return 3
        fi
      done
      echo "::warning::Atrium drain did not become Ready within ${timeout}s." >&2
      abort
      return 3
      ;;
    TimedOut)
      echo "::warning::Atrium drain timed out; the deploy was aborted and the loops were resumed." >&2
      abort
      return 3
      ;;
    Aborted|Resumed)
      echo "::warning::Atrium drain is already ${state}; no deploy was started." >&2
      return 3
      ;;
    *)
      echo "::warning::Atrium drain returned HTTP $(http_status) state '${state:-unknown}'; the deploy was aborted." >&2
      abort
      return 3
      ;;
  esac
}

# Waits for the new app process to report that it resumed the loops. This also proves that the
# new container is up and the maintenance API works. Startup recovery does the resume itself;
# the deployer only observes it.
wait_resumed() {
  local deadline=$((SECONDS + RESUME_TIMEOUT_SECONDS))
  local response
  local state

  while [ "$SECONDS" -lt "$deadline" ]; do
    response="$(request GET /api/maintenance/status '' 15)" || true
    state="$(json_field "$response" state)"

    case "$state" in
      Resumed)
        print_status "$response"
        echo "Atrium deploy completed: the new app resumed the paused loops."
        return 0
        ;;
      Idle|Aborted)
        echo "::warning::Atrium reports '${state}' after the deploy; no drained loops need a resume." >&2
        return 2
        ;;
    esac

    sleep "$POLL_SECONDS"
  done

  echo "::warning::The new Atrium process did not report 'Resumed' within ${RESUME_TIMEOUT_SECONDS}s. Startup recovery may still finish; check GET /api/maintenance/status." >&2
  return 3
}

abort() {
  local response
  response="$(request POST /api/maintenance/abort "{\"actor\":\"${ACTOR}\"}" 30)" || return 2
  local state
  state="$(json_field "$response" state)"
  print_status "$response"
  if [ "$state" = "Aborted" ]; then
    echo "Atrium deploy aborted; paused loops were resumed."
    return 0
  fi
  echo "::warning::Atrium abort did not return 'Aborted' (state '${state:-unknown}', HTTP $(http_status)). The loops may still be paused." >&2
  return 3
}

resume() {
  local response
  response="$(request POST /api/maintenance/resume "{\"actor\":\"${ACTOR}\"}" 30)" || return 2
  local state
  state="$(json_field "$response" state)"
  print_status "$response"
  if [ "$state" = "Resumed" ]; then
    echo "Atrium loops resumed."
    return 0
  fi
  echo "::warning::Atrium resume returned state '${state:-unknown}' (HTTP $(http_status))." >&2
  return 3
}

# Cleanup for a deploy that did not publish a new image. A Ready/Draining/TimedOut drain is
# aborted (loops resumed) because nothing new exists for a restart to pick up. A Resumed/Aborted/
# Idle drain needs no action. Never use this after the image was published and the deploy is still
# pending: resuming would let the scheduled restart interrupt a live run.
finish() {
  local response
  response="$(request GET /api/maintenance/status '' 30)" || return 2
  if [ "$(http_status)" = "000" ]; then
    echo "::warning::Atrium maintenance endpoint could not be reached; the drain state is unknown. If loops are paused, run abort once the app is reachable." >&2
    return 2
  fi

  local state
  state="$(json_field "$response" state)"
  print_status "$response"

  case "$state" in
    Draining|Ready|TimedOut)
      echo "No new image was published; releasing the drain and resuming the paused loops."
      abort
      return $?
      ;;
    Resumed|Aborted|Idle)
      echo "Atrium drain is already ${state}; nothing to release."
      return 0
      ;;
    *)
      echo "::warning::Atrium maintenance status returned '${state:-unknown}' (HTTP $(http_status)); check GET /api/maintenance/status and the loops manually." >&2
      return 3
      ;;
  esac
}

status() {
  local response
  response="$(request GET /api/maintenance/status '' 30)" || return 2
  if [ "$(http_status)" = "000" ]; then
    echo "::warning::Atrium maintenance endpoint could not be reached." >&2
    return 2
  fi
  print_status "$response"
  return 0
}

enabled="${ATRIUM_MAINTENANCE_ENABLED:-true}"
case "$enabled" in
  false|FALSE|0|no|off)
    echo "Atrium maintenance gate is disabled (ATRIUM_MAINTENANCE_ENABLED=$enabled)."
    exit 0
    ;;
esac

# The app returns 401 for every maintenance request without its key. Fail here with an actionable
# message instead of letting the drain look like a network/auth mystery. Still fail closed: no
# image is published without a matching key.
case "${1:-}" in
  drain|wait-resumed|abort|resume|finish|status)
    # A missing URL is reported by base_url() with the URL message; only insist on the key once
    # there is an endpoint to call.
    if [ -n "${ATRIUM_MAINTENANCE_URL:-}" ] && [ -z "${ATRIUM_MAINTENANCE_KEY:-}" ]; then
      echo "::error::ATRIUM_MAINTENANCE_KEY is not set; the maintenance API returns 401 without the deployment key." >&2
      echo "::error::Set the GitHub secret ATRIUM_MAINTENANCE_KEY to the same value as the app's Maintenance__ApiKey. See docs/AUTH.md section 6." >&2
      exit 2
    fi
    ;;
esac

case "${1:-}" in
  --self-test)
    self_test
    exit $?
    ;;
  drain)
    drain
    exit $?
    ;;
  wait-resumed)
    wait_resumed
    exit $?
    ;;
  abort)
    abort
    exit $?
    ;;
  resume)
    resume
    exit $?
    ;;
  finish)
    finish
    exit $?
    ;;
  status)
    status
    exit $?
    ;;
  *)
    echo "usage: $0 [--self-test|drain|wait-resumed|abort|resume|finish|status]" >&2
    exit 64
    ;;
esac
