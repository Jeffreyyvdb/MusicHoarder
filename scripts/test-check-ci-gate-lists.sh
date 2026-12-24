#!/usr/bin/env bash
# Regression tests for scripts/check-ci-gate-lists.sh.
#
# Verifies that:
#   - The live repo files pass.
#   - Dropping a job from ci-gate check_job fails.
#   - Dropping a job from Dependabot REQUIRED_CHECKS_JSON fails, including the
#     #1503 miss of semantic-release-dry-run-gate.
#   - Adding a job to needs without check_job fails.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHECKER="$ROOT/scripts/check-ci-gate-lists.sh"
LIVE_CI="$ROOT/.github/workflows/ci.yml"
LIVE_WAIT="$ROOT/scripts/dependabot-wait-for-ci.sh"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

passed=0
failed=0

run_case() {
  local name="$1"
  local expected_exit="$2"
  local expected_pattern="$3"
  local ci_file="$4"
  local wait_file="$5"
  local output=""
  local status=0

  if output="$(bash "$CHECKER" "$ci_file" "$wait_file" 2>&1)"; then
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

run_case "live-repo" 0 "ci-gate lists match" "$LIVE_CI" "$LIVE_WAIT"

# Reproduce the #1503 miss: ci-gate gained semantic-release-dry-run-gate, wait list did not.
wait_missing="$tmp_dir/wait-missing.sh"
awk '
  $0 == "  \"docker-builds-gate\"" { print; next }
  $0 == "  \"semantic-release-dry-run-gate\"" { next }
  { print }
' "$LIVE_WAIT" > "$wait_missing"
run_case "dependabot-wait-missing-dry-run-gate" 1 "Dependabot wait list does not match ci-gate.needs" \
  "$LIVE_CI" "$wait_missing"

ci_missing_check="$tmp_dir/ci-missing-check.yml"
awk '
  $0 ~ /check_job "semantic-release-dry-run-gate"/ { next }
  { print }
' "$LIVE_CI" > "$ci_missing_check"
run_case "ci-gate-check-job-missing" 1 "ci-gate.needs and ci-gate check_job names differ" \
  "$ci_missing_check" "$LIVE_WAIT"

ci_extra_need="$tmp_dir/ci-extra-need.yml"
awk '
  $0 == "      - semantic-release-dry-run-gate" {
    print
    print "      - invented-required-job"
    next
  }
  { print }
' "$LIVE_CI" > "$ci_extra_need"
run_case "ci-gate-needs-without-check-job" 1 "ci-gate.needs and ci-gate check_job names differ" \
  "$ci_extra_need" "$LIVE_WAIT"

echo
echo "passed=${passed} failed=${failed}"
if [ "$failed" -ne 0 ]; then
  exit 1
fi
