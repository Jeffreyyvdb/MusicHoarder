#!/usr/bin/env bash
# Regression tests for scripts/check-looping-verify-parity.sh.
#
# Verifies that:
#   - The live repo files pass.
#   - The pre-fix Looping frontend trio fails, reproducing the hole left after #1527.
#   - A looping.yml that runs ci-checks.sh while the apply allowlist still names the
#     old commands fails.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHECKER="$ROOT/scripts/check-looping-verify-parity.sh"
LIVE_LOOPING="$ROOT/.github/workflows/looping.yml"
LIVE_CI="$ROOT/.github/workflows/ci.yml"
LIVE_APPLY="$ROOT/scripts/looping-apply-verification.sh"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

passed=0
failed=0

run_case() {
  local name="$1"
  local expected_exit="$2"
  local expected_pattern="$3"
  local looping_file="$4"
  local ci_file="$5"
  local apply_file="$6"
  local output=""
  local status=0

  if output="$(bash "$CHECKER" "$looping_file" "$ci_file" "$apply_file" 2>&1)"; then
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

run_case "live-repo" 0 "Looping frontend verify matches" "$LIVE_LOOPING" "$LIVE_CI" "$LIVE_APPLY"

old_looping="$tmp_dir/looping-old.yml"
python3 - <<PY
from pathlib import Path
text = Path("$LIVE_LOOPING").read_text()
old = '''          if [[ "\$TOUCHED_FRONTEND" == "true" ]]; then
            run_check "bash frontend/scripts/ci-checks.sh" bash frontend/scripts/ci-checks.sh
          fi'''
new = '''          if [[ "\$TOUCHED_FRONTEND" == "true" ]]; then
            run_check "bun --cwd frontend run check" bun --cwd frontend run check
            run_check "bun --cwd frontend run lint" bun --cwd frontend run lint
            run_check "bun --cwd frontend run test" bun --cwd frontend run test
          fi'''
if old not in text:
    raise SystemExit('live looping.yml no longer has the ci-checks.sh frontend block')
Path("$old_looping").write_text(text.replace(old, new, 1))
PY
run_case "old-frontend-trio" 1 "same frontend gate as ci.yml" "$old_looping" "$LIVE_CI" "$LIVE_APPLY"

old_apply="$tmp_dir/apply-old.sh"
python3 - <<PY
from pathlib import Path
text = Path("$LIVE_APPLY").read_text()
text = text.replace(
    '"bash frontend/scripts/ci-checks.sh"',
    '"bun --cwd frontend run check",\n    "bun --cwd frontend run lint",\n    "bun --cwd frontend run test"',
    1,
)
Path("$old_apply").write_text(text)
PY
run_case "apply-allowlist-old-commands" 1 "allowed_checks must include" "$LIVE_LOOPING" "$LIVE_CI" "$old_apply"

echo
echo "passed=${passed} failed=${failed}"
if [ "$failed" -ne 0 ]; then
  exit 1
fi
