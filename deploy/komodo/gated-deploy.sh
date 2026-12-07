#!/usr/bin/env bash
#
# Gated app deploy for a non-CI path (Holly cron, a Komodo procedure or a human).
#
# Usage:
#   ATRIUM_MAINTENANCE_URL=https://agent-atrium.ibolya.cz \
#     bash deploy/komodo/gated-deploy.sh -- <deploy command> [args...]
#
# Example (use the real Komodo CLI/API command of the installation):
#   bash deploy/komodo/gated-deploy.sh -- komodo-cli deploy agentatrium-preview
#
# The script:
#   1. runs the app-wide drain and stops if it is not Ready (exit 3; the deploy command is never
#      started and the drain gate itself resumed the loops);
#   2. runs the deploy command only after a Ready drain;
#   3. waits for the new app process to report Resumed.
#
# A failed deploy command exits 4 and deliberately leaves the drain paused: the image may already
# be published, so resuming would let a later restart interrupt a live run. Fix the deploy, then
# run `atrium-maintenance.sh finish` (no image published) or let the new app resume.
#
# The scheduled Komodo Global Auto Update cannot call this script. It is safe only because the CI
# drain runs before the image publish, so a denied drain leaves no new digest for the schedule to
# pull. Disable the schedule, or route its deploy through this script, if any other publisher can
# write the tag.

set -u

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
maintenance_script="$script_dir/atrium-maintenance.sh"

if [ "${1:-}" != "--" ] || [ "$#" -lt 2 ]; then
  echo "usage: $0 -- <deploy command> [args...]" >&2
  exit 64
fi
shift

if ! bash "$maintenance_script" drain; then
  echo "::error::Atrium drain was not ready; the deploy command was not run." >&2
  exit 3
fi

echo "Drain is Ready; running the deploy command: $*"
if ! "$@"; then
  echo "::error::The deploy command failed after the drain. The loops stay paused because the image may already be published. Fix the deploy, then run deploy/komodo/atrium-maintenance.sh finish if no image was published." >&2
  exit 4
fi

bash "$maintenance_script" wait-resumed
