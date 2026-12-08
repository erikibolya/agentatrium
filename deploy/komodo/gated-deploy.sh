#!/usr/bin/env bash
#
# Gated app deploy for a one-off manual/diagnostic restart.
#
# Production deploys use deploy/komodo/holly-deploy-gate.sh on Holly, which also polls GHCR,
# verifies the new instance and the reopened gate, and releases the drain when a deploy fails.
# This wrapper is for a human/Komodo procedure that already knows the deploy command.
#
# Usage:
#   ATRIUM_MAINTENANCE_URL=https://agent-atrium.ibolya.cz \
#     bash deploy/komodo/gated-deploy.sh -- <deploy command> [args...]
#
# Example (pull the new GHCR image; a bare stack restart replays the old image):
#   bash deploy/komodo/gated-deploy.sh -- docker compose -f compose.yaml -f compose.komodo.yaml pull app
#
# The script:
#   1. runs the app-wide drain and stops if it is not Ready (exit 3; the deploy command is never
#      started and the drain gate itself resumed the loops);
#   2. runs the deploy command only after a Ready drain;
#   3. waits for the new app process to report Resumed.
#
# A failed deploy command exits 4 and deliberately leaves the drain paused: it cannot know whether
# the restart happened. Use the Holly gate for production: it proves the restart through startup
# recovery (`resumedBy=startup`), releases the drain when the old container is still running, and
# records a clear status.
#
# Never run the Komodo Global Auto Update schedule alongside this or the Holly gate. One deployer
# only; see deploy/komodo/holly-deploy-gate.md.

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
