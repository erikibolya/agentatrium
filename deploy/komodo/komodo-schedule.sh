#!/usr/bin/env bash
#
# Disable the Komodo Global Auto Update schedule (the "second deployer") before the Holly deploy
# gate may drain or restart Atrium.
#
# The gate runs this command on EVERY pass, not only at install time: a schedule that is
# re-enabled in Komodo is turned off again before the next deploy, and if it cannot be turned off
# (unreachable, rejected credentials, unverified response) the gate refuses to deploy. One
# deployer only: the gate pulls and restarts the image; no schedule may restart the app outside
# the drain.
#
# Modes:
#   ensure-disabled   read the procedure schedule and, when it is enabled, disable it; print
#                     exactly `disabled` as the last stdout line only when the state is verified.
#   --self-test       offline checks (request bodies, response parsing, id validation).
#
# Environment:
#   ATRIUM_GATE_KOMODO_URL             Komodo Core base URL reachable from Holly (required)
#   ATRIUM_GATE_KOMODO_API_KEY         Komodo API key (required)
#   ATRIUM_GATE_KOMODO_API_SECRET      Komodo API secret (required)
#   ATRIUM_GATE_KOMODO_PROCEDURE       id of the Global Auto Update procedure (required)
#   ATRIUM_GATE_KOMODO_TIMEOUT_SECONDS HTTP budget per request, default 20
#
# The credentials are sent in the X-Api-Key / X-Api-Secret headers (Komodo's documented API
# authentication) and are never printed. Create a service user with write access to the Atrium
# procedure only.
#
# Exit codes: 0 verified disabled, 2 not configured/unreachable/unreadable, 3 Komodo rejected the
# update or did not report schedule_enabled=false.

set -u

timeout_seconds="${ATRIUM_GATE_KOMODO_TIMEOUT_SECONDS:-20}"
http_code=""
last_body=""

log() {
  printf 'komodo-schedule: %s\n' "$*" >&2
}

# Rejects an id that would break out of the JSON string. Procedure ids from Komodo are
# alphanumeric slugs; this is a guard against operator typos, not a JSON encoder.
valid_id() {
  case "$1" in
    ''|*'"'*|*'\'*|*'
'*) return 1 ;;
  esac
  return 0
}

read_body_procedure() {
  printf '{"procedure":"%s"}' "$1"
}

update_body_procedure() {
  printf '{"id":"%s","config":{"schedule_enabled":false}}' "$1"
}

# Prints the value of a boolean key from a JSON response. Compact and pretty bodies are accepted
# because a proxy may reformat the response; the last occurrence wins.
json_bool() {
  printf '%s' "$1" | tr -d '\r\n' \
    | sed -n 's/.*"'"$2"'"[[:space:]]*:[[:space:]]*\(true\|false\).*/\1/p' \
    | tail -n 1
}

# POSTs to Komodo. Called without a subshell so http_code and last_body reach the caller. Returns
# non-zero only on a transport failure.
request() {
  local path="$1"
  local body="$2"
  local response_file
  response_file="$(mktemp)" || return 1

  local curl_exit=0
  http_code="$(curl \
    --silent --show-error \
    --output "$response_file" \
    --write-out '%{http_code}' \
    --max-time "$timeout_seconds" \
    --request POST \
    --header 'Content-Type: application/json' \
    --header "X-Api-Key: $api_key" \
    --header "X-Api-Secret: $api_secret" \
    --data-binary "$body" \
    "${url%/}$path")" || curl_exit=$?

  if [ "$curl_exit" -ne 0 ]; then
    http_code="000"
  fi

  last_body="$(cat "$response_file" 2>/dev/null || true)"
  rm -f "$response_file"
  return "$curl_exit"
}

ensure_disabled() {
  url="${ATRIUM_GATE_KOMODO_URL:-}"
  api_key="${ATRIUM_GATE_KOMODO_API_KEY:-}"
  api_secret="${ATRIUM_GATE_KOMODO_API_SECRET:-}"
  local procedure="${ATRIUM_GATE_KOMODO_PROCEDURE:-}"

  if [ -z "$url" ] || [ -z "$api_key" ] || [ -z "$api_secret" ] || [ -z "$procedure" ]; then
    log "ATRIUM_GATE_KOMODO_URL, ATRIUM_GATE_KOMODO_API_KEY, ATRIUM_GATE_KOMODO_API_SECRET and ATRIUM_GATE_KOMODO_PROCEDURE are required."
    log "without them the gate cannot disable or verify the Global Auto Update schedule and will not deploy."
    return 2
  fi

  if ! valid_id "$procedure"; then
    log "ATRIUM_GATE_KOMODO_PROCEDURE contains characters that are not valid in a procedure id."
    return 2
  fi

  # Read first: an already-disabled schedule is left untouched, so the gate does not rewrite the
  # Komodo procedure on every five-minute tick.
  if ! request /read/GetProcedure "$(read_body_procedure "$procedure")"; then
    log "Komodo is unreachable at ${url%/}; the Global Auto Update schedule cannot be verified."
    return 2
  fi
  case "$http_code" in
    2??) ;;
    *)
      log "Komodo /read/GetProcedure returned HTTP ${http_code}: $(printf '%.300s' "$last_body")"
      return 2
      ;;
  esac

  if [ "$(json_bool "$last_body" schedule_enabled)" = "false" ]; then
    printf 'disabled\n'
    return 0
  fi

  log "the Global Auto Update procedure '$procedure' is scheduled; disabling it before the deploy."
  if ! request /write/UpdateProcedure "$(update_body_procedure "$procedure")"; then
    log "Komodo is unreachable at ${url%/}; the schedule could not be disabled."
    return 2
  fi
  case "$http_code" in
    2??) ;;
    *)
      log "Komodo /write/UpdateProcedure returned HTTP ${http_code}: $(printf '%.300s' "$last_body")"
      return 3
      ;;
  esac

  if [ "$(json_bool "$last_body" schedule_enabled)" != "false" ]; then
    log "Komodo accepted the procedure update but did not report schedule_enabled=false."
    return 3
  fi

  printf 'disabled\n'
  return 0
}

self_test() {
  local failures=0

  if [ "$(read_body_procedure 'global-auto-update')" != '{"procedure":"global-auto-update"}' ]; then
    log "self-test: the procedure read body is wrong."
    failures=$((failures + 1))
  fi

  if [ "$(update_body_procedure 'global-auto-update')" \
       != '{"id":"global-auto-update","config":{"schedule_enabled":false}}' ]; then
    log "self-test: the procedure update body is wrong."
    failures=$((failures + 1))
  fi

  if [ "$(json_bool '{"config":{"schedule_enabled":false}}' schedule_enabled)" != "false" ]; then
    log "self-test: compact schedule_enabled=false was not parsed."
    failures=$((failures + 1))
  fi

  if [ "$(json_bool '{
  "config": {
    "schedule": "Every 15 minutes",
    "schedule_enabled": true
  }
}' schedule_enabled)" != "true" ]; then
    log "self-test: pretty schedule_enabled=true was not parsed."
    failures=$((failures + 1))
  fi

  if [ -n "$(json_bool '{"config":{}}' schedule_enabled)" ]; then
    log "self-test: a missing schedule_enabled produced a value."
    failures=$((failures + 1))
  fi

  if valid_id 'bad"id'; then
    log "self-test: an id with a quote was accepted."
    failures=$((failures + 1))
  fi

  if ! valid_id 'global-auto-update'; then
    log "self-test: a normal procedure id was rejected."
    failures=$((failures + 1))
  fi

  if [ "$failures" -ne 0 ]; then
    log "komodo-schedule self-test failed with $failures error(s)."
    return 1
  fi

  echo "komodo-schedule self-test passed."
  return 0
}

case "${1:-}" in
  ensure-disabled)
    ensure_disabled
    exit $?
    ;;
  --self-test)
    self_test
    exit $?
    ;;
  *)
    echo "usage: $0 [ensure-disabled|--self-test]" >&2
    exit 64
    ;;
esac
