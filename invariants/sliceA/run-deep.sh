#!/usr/bin/env bash
# Deeper explicit-state runs of the slice A store checkers than CI runs by default.
# Usage: invariants/sliceA/run-deep.sh [depth]   (default 6)
set -euo pipefail
cd "$(dirname "$0")/../../frontend"
depth="${1:-6}"
PLAYER_INVARIANT_DEPTH="$depth" NATIVE_INVARIANT_DEPTH="$depth" SNAPSHOT_INVARIANT_DEPTH="$depth" \
  bunx vitest run --reporter=verbose --testTimeout=7200000 \
  src/lib/stores/player.invariants.test.ts \
  src/lib/native/native-audio.invariants.test.ts \
  src/lib/player-snapshot.invariants.test.ts
