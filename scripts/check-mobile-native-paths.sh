#!/usr/bin/env bash
#
# Guards mobile.yml against skipping the web half of the native plugin protocol.
#
# The Capacitor plugins and `frontend/src/lib/native/` are one protocol. Commits such as
# #1485, #1505, #1510 and #1547 changed that directory without touching `mobile/`, so the
# path-filtered Mobile workflow never ran.
#
# Usage:
#   bash scripts/check-mobile-native-paths.sh [mobile.yml]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
MOBILE_FILE="${1:-$ROOT/.github/workflows/mobile.yml}"
NATIVE_PATH='frontend/src/lib/native/**'
NATIVE_CASE='frontend/src/lib/native/*'

if [ ! -f "$MOBILE_FILE" ]; then
  echo "::error::Mobile workflow not found: $MOBILE_FILE"
  exit 1
fi

push_paths="$(awk '
  $0 ~ /^  push:/ { in_push=1; next }
  in_push && $0 ~ /^  [a-z]/ { in_push=0 }
  in_push && $0 ~ /^    paths:/ { in_paths=1; next }
  in_paths && $0 ~ /^    [a-z]/ { in_paths=0 }
  in_paths && $0 ~ /^      - / { print }
' "$MOBILE_FILE")"

pr_paths="$(awk '
  $0 ~ /^  pull_request:/ { in_pr=1; next }
  in_pr && $0 ~ /^  [a-z]/ { in_pr=0 }
  in_pr && $0 ~ /^    paths:/ { in_paths=1; next }
  in_paths && $0 ~ /^    [a-z]/ { in_paths=0 }
  in_paths && $0 ~ /^      - / { print }
' "$MOBILE_FILE")"

if ! grep -Fq "\"${NATIVE_PATH}\"" <<< "$push_paths"; then
  echo "::error::mobile.yml push paths must include \"${NATIVE_PATH}\"."
  echo "A change to the web half of the native plugin protocol must start Mobile CI."
  exit 1
fi

if ! grep -Fq "\"${NATIVE_PATH}\"" <<< "$pr_paths"; then
  echo "::error::mobile.yml pull_request paths must include \"${NATIVE_PATH}\"."
  echo "A change to the web half of the native plugin protocol must start Mobile CI."
  exit 1
fi

if ! grep -Fq "|${NATIVE_CASE})" "$MOBILE_FILE"; then
  echo "::error::mobile.yml platform detection must treat ${NATIVE_CASE} as both iOS and Android."
  echo "The native web protocol is shared; a native-only change must run both mobile jobs."
  exit 1
fi

echo "mobile.yml watches ${NATIVE_PATH} and runs both platforms for native web protocol changes."
