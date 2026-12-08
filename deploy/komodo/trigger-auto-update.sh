#!/usr/bin/env bash
#
# Trigger Komodo's Global Auto Update procedure (or a stack deploy) for a manual, gated deploy.
#
# CI no longer runs this script. The production deployer is deploy/komodo/holly-deploy-gate.sh on
# Holly: the GitHub-hosted runner cannot reach the LAN/VPN-only maintenance API, and the Komodo
# Global Auto Update schedule must stay disabled so there is one deployer only. Keep this script for a
# manual gated path, or use it as the Holly gate's deploy command with
# ATRIUM_MAINTENANCE_DRAINED=1.
#
# The signing is identical to a GitHub push webhook: HMAC-SHA256 of the raw JSON body in
# X-Hub-Signature-256, keyed with the Komodo webhook secret.
#
# Required environment for a real trigger:
#   KOMODO_AUTO_UPDATE_WEBHOOK_URL     Komodo procedure/stack webhook URL (secret)
#   KOMODO_AUTO_UPDATE_WEBHOOK_SECRET  matching webhook secret (secret)
# Optional:
#   KOMODO_WEBHOOK_BODY          JSON payload; defaults to a dev push body
#   KOMODO_AUTO_UPDATE_ENABLED   "false" disables the trigger without editing CI
#   ATRIUM_MAINTENANCE_URL       base URL of the app's maintenance API (drain gate)
#   ATRIUM_MAINTENANCE_TIMEOUT_SECONDS   drain wait budget, default 300
#   ATRIUM_MAINTENANCE_DRAINED   "1" when the caller already drained before the deploy
#   ATRIUM_MAINTENANCE_ENABLED   "false" explicitly skips the drain (bootstrap only)
#
# This script never wakes Komodo without a drain:
#   - with ATRIUM_MAINTENANCE_DRAINED=1 the caller already drained (the Holly gate path);
#   - otherwise it performs the drain itself;
#   - an unset URL while the gate is enabled is a hard error and no webhook is sent, even when
#     the caller claims it already drained.
#
# If the webhook cannot be sent after a successful drain, the app is still paused. The drain
# deliberately stays paused instead of aborting: let the Holly gate (or a manual deploy) finish
# and the new process resumes the loops. See deploy/komodo/holly-deploy-gate.md.
#
# Exit status is 0 for the best-effort post-publish path; only a missing drain gate is a hard
# error (exit 1) so a workflow cannot silently deploy ungated.

set -u

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
maintenance_script="$script_dir/atrium-maintenance.sh"
drained=0
response_file=""

cleanup() {
  if [ -n "$response_file" ]; then
    rm -f "$response_file"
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
    echo "Komodo auto-update trigger is disabled (KOMODO_AUTO_UPDATE_ENABLED=$enabled); the old 15-minute schedule must stay disabled; the Holly deploy gate is the only deployer."
    exit 0
    ;;
esac

url="${KOMODO_AUTO_UPDATE_WEBHOOK_URL:-}"
secret="${KOMODO_AUTO_UPDATE_WEBHOOK_SECRET:-}"

if [ -z "$url" ]; then
  echo "::warning::KOMODO_AUTO_UPDATE_WEBHOOK_URL is not set; skipping the manual Komodo trigger. The old 15-minute schedule must stay disabled; the Holly deploy gate is the only deployer."
  exit 0
fi

if [ -z "$secret" ]; then
  echo "::warning::KOMODO_AUTO_UPDATE_WEBHOOK_SECRET is not set; skipping the manual Komodo trigger. The old 15-minute schedule must stay disabled; the Holly deploy gate is the only deployer."
  exit 0
fi

maintenance_url="${ATRIUM_MAINTENANCE_URL:-}"
gate_enabled="${ATRIUM_MAINTENANCE_ENABLED:-true}"
already_drained="${ATRIUM_MAINTENANCE_DRAINED:-0}"

case "$gate_enabled" in
  false|FALSE|0|no|off)
    echo "::warning::ATRIUM_MAINTENANCE_ENABLED=$gate_enabled explicitly disables the drain gate; the deploy is UNGATED and a restart can lose a live agent turn. Use this only for the first drain-capable image (bootstrap); see deploy/komodo/drain-before-deploy.md."
    ;;
  *)
    if [ -z "$maintenance_url" ]; then
      echo "::error::ATRIUM_MAINTENANCE_URL is not set and the Atrium drain gate is enabled. Refusing to wake Komodo: the app would restart without draining active runs and reviewer sessions. Set the secret, or set ATRIUM_MAINTENANCE_ENABLED=false only for the one-time bootstrap deploy."
      exit 1
    fi

    if [ "$already_drained" = "1" ]; then
      # The Holly gate drained before it ran this deploy command; a second drain would be
      # redundant. The URL is still required so this path cannot become an ungated deploy just
      # because the caller set the flag.
      drained=1
      echo "Atrium drain already completed before this deploy; not draining again."
    else
      echo "Draining active Atrium work before the Komodo deploy..."
      if ! ATRIUM_MAINTENANCE_URL="$maintenance_url" \
        ATRIUM_MAINTENANCE_TIMEOUT_SECONDS="${ATRIUM_MAINTENANCE_TIMEOUT_SECONDS:-300}" \
        ATRIUM_MAINTENANCE_ACTOR="${ATRIUM_MAINTENANCE_ACTOR:-ci-deploy}" \
        ATRIUM_MAINTENANCE_KEY="${ATRIUM_MAINTENANCE_KEY:-}" \
        bash "$maintenance_script" drain; then
        echo "::error::Atrium drain was not ready; the Komodo deploy was aborted instead of restarting mid-run."
        exit 1
      fi
      drained=1
    fi
    ;;
esac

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
  echo "::warning::Komodo auto-update webhook could not be reached (curl exit $curl_exit). The old 15-minute schedule must stay disabled; the Holly deploy gate is the only deployer."
  if [ "$drained" -eq 1 ]; then
    echo "::warning::The drain is STILL PAUSED. Do not start another deploy until the new image is running and GET /api/maintenance/status reports Resumed. If no deploy will happen, run deploy/komodo/atrium-maintenance.sh abort."
  fi
  exit 0
fi

case "$http_status" in
  2??)
    echo "Komodo auto-update webhook accepted (HTTP $http_status)."
    if [ "$drained" -eq 1 ]; then
      echo "Waiting for the new Atrium app to resume the loops paused for the deploy..."
      if ! ATRIUM_MAINTENANCE_URL="$maintenance_url" \
        ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS="${ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS:-180}" \
        ATRIUM_MAINTENANCE_KEY="${ATRIUM_MAINTENANCE_KEY:-}" \
        bash "$maintenance_script" wait-resumed; then
        echo "::warning::The new Atrium process did not confirm the resume yet. Startup recovery should still resume the loops when it becomes healthy; check GET /api/maintenance/status. Do not start another deploy until it reports Resumed."
      fi
    fi
    ;;
  *)
    echo "::warning::Komodo auto-update webhook returned HTTP ${http_status:-unknown}. The old 15-minute schedule must stay disabled; the Holly deploy gate is the only deployer."
    if [ -s "$response_file" ]; then
      echo "Komodo response: $(head -c 500 "$response_file")"
    fi
    if [ "$drained" -eq 1 ]; then
      echo "::warning::The drain is STILL PAUSED. If no deploy will happen, run deploy/komodo/atrium-maintenance.sh abort."
    fi
    ;;
esac

exit 0
