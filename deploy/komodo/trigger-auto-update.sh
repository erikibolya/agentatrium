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
#
# Exit status is always 0 unless the signing self-test fails. A missing,
# unreachable or rejecting Komodo only logs a warning: the publish job must
# stay green and Komodo's 15-minute Global Auto Update schedule is the fallback.

set -u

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

body="${KOMODO_WEBHOOK_BODY:-}"
if [ -z "$body" ]; then
  # Komodo's GitHub listener reads the branch from "ref" and strips refs/heads/.
  body="{\"ref\":\"${GITHUB_REF:-refs/heads/dev}\",\"repository\":\"${GITHUB_REPOSITORY:-erikibolya/AgentAtrium}\",\"after\":\"${GITHUB_SHA:-unknown}\",\"source\":\"github-actions\"}"
fi

response_file="$(mktemp)"
trap 'rm -f "$response_file"' EXIT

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
    echo "Komodo auto-update webhook accepted (HTTP $http_status)."
    ;;
  *)
    echo "::warning::Komodo auto-update webhook returned HTTP ${http_status:-unknown}. The 15-minute schedule remains the fallback."
    if [ -s "$response_file" ]; then
      echo "Komodo response: $(head -c 500 "$response_file")"
    fi
    ;;
esac

exit 0
