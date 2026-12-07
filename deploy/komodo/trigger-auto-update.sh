#!/usr/bin/env bash
#
# Trigger Komodo's Global Auto Update procedure (or a stack deploy) after a
# successful dev image push.
#
# GitHub Actions runs this after "Build and push" in .github/workflows/ci.yml.
# The request is signed exactly like a GitHub push webhook: HMAC-SHA256 of the
# raw JSON body in X-Hub-Signature-256, keyed with the Komodo webhook secret.
#
# Required environment for a real trigger:
#   KOMODO_AUTO_UPDATE_WEBHOOK_URL     Komodo procedure/stack webhook URL (secret)
#   KOMODO_AUTO_UPDATE_WEBHOOK_SECRET  matching webhook secret (secret)
# Optional:
#   KOMODO_WEBHOOK_BODY          JSON payload; defaults to a dev push body
#   KOMODO_AUTO_UPDATE_ENABLED   "false" disables the trigger without editing CI
#   ATRIUM_MAINTENANCE_URL       base URL of the app's maintenance API (drain gate)
#   ATRIUM_MAINTENANCE_TIMEOUT_SECONDS   drain wait budget, default 300
#
# When ATRIUM_MAINTENANCE_URL is set, the app is drained before the Komodo webhook is sent and
# the script waits for the new process to report that it resumed its loops. A drain that is not
# ready aborts the deploy: the webhook is not sent and the paused loops are resumed through
# POST /api/maintenance/abort. Without the URL the old best-effort behaviour remains, with a loud
# warning that a restart can interrupt a live run.
#
# Exit status is always 0 unless the signing self-test fails. A missing,
# unreachable or rejecting Komodo only logs a warning: the publish job must
# stay green and Komodo's 15-minute Global Auto Update schedule is the fallback.

set -u

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
maintenance_script="$script_dir/atrium-maintenance.sh"
drained=0
deploy_started=0
response_file=""

cleanup() {
  # One trap for the whole script: a later `trap ... EXIT` would replace this handler and a
  # failed webhook would leave every project paused.
  if [ -n "$response_file" ]; then
    rm -f "$response_file"
  fi

  # If the script exits after draining but before Komodo was triggered, the deploy did not
  # happen. Resume the loops instead of leaving every project paused.
  if [ "$drained" -eq 1 ] && [ "$deploy_started" -eq 0 ]; then
    ATRIUM_MAINTENANCE_URL="${ATRIUM_MAINTENANCE_URL:-}" \
      bash "$maintenance_script" abort || true
  fi
}
trap cleanup EXIT

signature_for() {
  local body="$1"
  local secret="$2"
  printf '%s' "$body" | openssl dgst -sha256 -hmac "$secret" | awk '{print $NF}'
}

self_test() {
  local body='{"ref":"refs/heads/dev"}'
  local secret='agentatrium-test-secret'
  local expected='7959ef5ddbe6577e0bf99a73737524426035440a80f706d85a14766c3e2328ec'
  local actual

  actual="sha256=$(signature_for "$body" "$secret")"
  if [ "$actual" != "sha256=$expected" ]; then
    echo "Komodo webhook signing self-test failed: expected sha256=$expected, got $actual." >&2
    return 1
  fi

  echo "Komodo webhook signing self-test passed."
}

case "${1:-}" in
  --self-test)
    self_test
    exit $?
    ;;
  --print-signature)
    # Used by the workflow contract test. The body and secret come from the
    # environment so no secret is ever written to a file or the command line.
    body="${KOMODO_WEBHOOK_BODY:-}"
    secret="${KOMODO_AUTO_UPDATE_WEBHOOK_SECRET:-}"
    printf 'sha256=%s\n' "$(signature_for "$body" "$secret")"
    exit 0
    ;;
esac

enabled="${KOMODO_AUTO_UPDATE_ENABLED:-true}"
case "$enabled" in
  false|FALSE|0|no|off)
    echo "Komodo auto-update trigger is disabled (KOMODO_AUTO_UPDATE_ENABLED=$enabled); the 15-minute schedule remains the fallback."
    exit 0
    ;;
esac

url="${KOMODO_AUTO_UPDATE_WEBHOOK_URL:-}"
secret="${KOMODO_AUTO_UPDATE_WEBHOOK_SECRET:-}"

if [ -z "$url" ]; then
  echo "::warning::KOMODO_AUTO_UPDATE_WEBHOOK_URL is not set; skipping the immediate Komodo trigger. The 15-minute schedule remains the fallback."
  exit 0
fi

if [ -z "$secret" ]; then
  echo "::warning::KOMODO_AUTO_UPDATE_WEBHOOK_SECRET is not set; skipping the immediate Komodo trigger. The 15-minute schedule remains the fallback."
  exit 0
fi

maintenance_url="${ATRIUM_MAINTENANCE_URL:-}"
if [ -n "$maintenance_url" ]; then
  echo "Draining active Atrium work before the Komodo deploy..."
  if ! ATRIUM_MAINTENANCE_URL="$maintenance_url" \
    ATRIUM_MAINTENANCE_TIMEOUT_SECONDS="${ATRIUM_MAINTENANCE_TIMEOUT_SECONDS:-300}" \
    ATRIUM_MAINTENANCE_ACTOR="${ATRIUM_MAINTENANCE_ACTOR:-ci-deploy}" \
    bash "$maintenance_script" drain; then
    echo "::warning::Atrium drain was not ready; the Komodo deploy was aborted instead of restarting mid-run. The 15-minute schedule remains the fallback but must be gated the same way before it is relied on."
    exit 0
  fi
  drained=1
else
  echo "::warning::ATRIUM_MAINTENANCE_URL is not set; the Komodo deploy cannot drain active runs or reviewer sessions. A restart may lose a live agent turn. Configure the drain gate as described in deploy/komodo/drain-before-deploy.md."
fi

body="${KOMODO_WEBHOOK_BODY:-}"
if [ -z "$body" ]; then
  # Komodo's GitHub listener reads the branch from "ref" and strips refs/heads/.
  body="{\"ref\":\"${GITHUB_REF:-refs/heads/dev}\",\"repository\":\"${GITHUB_REPOSITORY:-erikibolya/AgentAtrium}\",\"after\":\"${GITHUB_SHA:-unknown}\",\"source\":\"github-actions\"}"
fi

response_file="$(mktemp)"

curl_exit=0
http_status="$(curl \
  --silent --show-error \
  --output "$response_file" \
  --write-out '%{http_code}' \
  --max-time 20 \
  --retry 2 --retry-delay 2 --retry-connrefused \
  --request POST "$url" \
  --header 'Content-Type: application/json' \
  --header 'X-GitHub-Event: push' \
  --header 'User-Agent: AgentAtrium-CI' \
  --header "X-Hub-Signature-256: sha256=$(signature_for "$body" "$secret")" \
  --data-binary "$body")" || curl_exit=$?

if [ "$curl_exit" -ne 0 ]; then
  echo "::warning::Komodo auto-update webhook could not be reached (curl exit $curl_exit). The 15-minute schedule remains the fallback."
  exit 0
fi

case "$http_status" in
  2??)
    deploy_started=1
    echo "Komodo auto-update webhook accepted (HTTP $http_status)."
    if [ "$drained" -eq 1 ]; then
      echo "Waiting for the new Atrium app to resume the loops paused for the deploy..."
      if ! ATRIUM_MAINTENANCE_URL="$maintenance_url" \
        ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS="${ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS:-180}" \
        bash "$maintenance_script" wait-resumed; then
        echo "::warning::The new Atrium process did not confirm the resume. Startup recovery should still resume the loops; check GET /api/maintenance/status. Do not start another deploy until it reports Resumed."
      fi
    fi
    ;;
  *)
    echo "::warning::Komodo auto-update webhook returned HTTP ${http_status:-unknown}. The 15-minute schedule remains the fallback."
    if [ -s "$response_file" ]; then
      echo "Komodo response: $(head -c 500 "$response_file")"
    fi
    ;;
esac

exit 0
