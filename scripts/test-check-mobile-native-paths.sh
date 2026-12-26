#!/usr/bin/env bash
# Regression tests for scripts/check-mobile-native-paths.sh.
#
# Verifies that:
#   - The live mobile.yml passes.
#   - Dropping frontend/src/lib/native/** from the trigger paths fails, reproducing
#     the skip that let #1485, #1505, #1510 and #1547 change native web code without Mobile CI.
#   - Leaving the trigger path in place but omitting it from platform detection fails.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHECKER="$ROOT/scripts/check-mobile-native-paths.sh"
LIVE_MOBILE="$ROOT/.github/workflows/mobile.yml"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

# shellcheck source=scripts/lib/test-cases.sh
# shellcheck disable=SC1091
source "$ROOT/scripts/lib/test-cases.sh"

run_case() {
  local name="$1"
  local expected_exit="$2"
  local expected_pattern="$3"
  local mobile_file="$4"
  local before=$failed

  run_expect "$name" "$expected_exit" "$expected_pattern" bash "$CHECKER" "$mobile_file"
  if [[ "$failed" -eq "$before" ]]; then
    echo "PASS [$name]"
  fi
}

run_case "live-repo" 0 "watches frontend/src/lib/native" "$LIVE_MOBILE"

dropped_paths="$tmp_dir/mobile-dropped-paths.yml"
python3 - <<PY
from pathlib import Path
text = Path("$LIVE_MOBILE").read_text()
needle = '      - "frontend/src/lib/native/**"\n'
if text.count(needle) < 2:
    raise SystemExit('live mobile.yml no longer lists frontend/src/lib/native/** on both triggers')
Path("$dropped_paths").write_text(text.replace(needle, ''))
PY
run_case "dropped-native-trigger-paths" 1 "push paths must include" "$dropped_paths"

dropped_case="$tmp_dir/mobile-dropped-case.yml"
python3 - <<PY
from pathlib import Path
text = Path("$LIVE_MOBILE").read_text()
old = '.github/workflows/mobile.yml|.github/actions/setup-bun-cached/*|mobile/*|frontend/src/lib/native/*'
new = '.github/workflows/mobile.yml|.github/actions/setup-bun-cached/*|mobile/*'
if old not in text:
    raise SystemExit('live mobile.yml no longer detects frontend/src/lib/native/* as both platforms')
Path("$dropped_case").write_text(text.replace(old, new, 1))
PY
run_case "dropped-native-platform-detection" 1 "platform detection must treat" "$dropped_case"

echo
echo "passed=${passed} failed=${failed}"
if [ "$failed" -ne 0 ]; then
  exit 1
fi
