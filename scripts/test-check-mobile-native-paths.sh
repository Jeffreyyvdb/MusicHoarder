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

passed=0
failed=0

run_case() {
  local name="$1"
  local expected_exit="$2"
  local expected_pattern="$3"
  local mobile_file="$4"
  local output=""
  local status=0

  if output="$(bash "$CHECKER" "$mobile_file" 2>&1)"; then
    status=0
  else
    status=$?
  fi

  if [[ "$status" -ne "$expected_exit" ]]; then
    echo "FAIL [$name]: expected exit ${expected_exit}, got ${status}" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi
  if [[ -n "$expected_pattern" ]] && ! grep -Eq "$expected_pattern" <<< "$output"; then
    echo "FAIL [$name]: output did not match /$expected_pattern/" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi
  echo "PASS [$name]"
  passed=$((passed + 1))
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
