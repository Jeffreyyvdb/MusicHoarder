#!/usr/bin/env bash
# Regression tests for scripts/sync-main-ruleset.sh.
#
# Verifies that:
#   - `--check` exits 0 when live ruleset matches `.github/rulesets/main.json` (ignoring metadata
#     and array ordering), exits 1 with a unified diff on drift, and exits 2 on GitHub API errors.
#   - `--check` compares bypass actors only when the token can see them.
#   - `--verify-checks` confirms required checks (`ci-gate`, `conventional-commit`) appeared across
#     recent `main` commit check runs and recent PR head check runs, and fails with exit 1 when any
#     required check is missing.
#   - `--apply --verify-checks` aborts before PUT when preflight verification fails, and executes
#     PUT when preflight verification passes.
#   - Invalid CLI flag combinations exit with code 2.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SCRIPT="$ROOT/scripts/sync-main-ruleset.sh"
RULESET_FILE="$ROOT/.github/rulesets/main.json"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

mock_bin="$tmp_dir/bin"
mkdir -p "$mock_bin"

# Create a mock `gh` CLI controlled via MOCK_STATE_DIR.
cat <<'EOF' > "$mock_bin/gh"
#!/usr/bin/env bash
set -euo pipefail

state_dir="${MOCK_STATE_DIR:?}"
if [ "$#" -lt 1 ] || [ "$1" != "api" ]; then
  echo "unexpected gh subcommand: $*" >&2
  exit 1
fi
shift

method="GET"
endpoint=""
input_file=""

while [ "$#" -gt 0 ]; do
  case "$1" in
    --method)
      method="$2"
      shift 2
      ;;
    -H)
      shift 2
      ;;
    --input)
      input_file="$2"
      shift 2
      ;;
    *)
      endpoint="$1"
      shift
      ;;
  esac
done

printf '%s %s\n' "$method" "$endpoint" >> "$state_dir/calls.log"

case "${method} ${endpoint}" in
  "GET repos/test/repo/rulesets/16612368")
    if [ -f "$state_dir/fail-ruleset-get" ]; then
      echo "simulated API error" >&2
      exit 1
    fi
    cat "$state_dir/live-ruleset.json"
    ;;
  "PUT repos/test/repo/rulesets/16612368")
    if [ -n "$input_file" ]; then
      cp "$input_file" "$state_dir/put-payload.json"
    fi
    echo '{"id": 16612368}'
    ;;
  "GET repos/test/repo/commits?sha=main&per_page="*)
    cat "$state_dir/commits.json"
    ;;
  "GET repos/test/repo/pulls?state=all&base=main&sort=updated&direction=desc&per_page="*)
    cat "$state_dir/pulls.json"
    ;;
  "GET repos/test/repo/commits/"*"/check-runs?per_page=100")
    sha="${endpoint#repos/test/repo/commits/}"
    sha="${sha%/check-runs?per_page=100}"
    if [ -f "$state_dir/checks-${sha}.json" ]; then
      cat "$state_dir/checks-${sha}.json"
    else
      echo '{"check_runs": []}'
    fi
    ;;
  *)
    echo "unexpected mock gh api call: ${method} ${endpoint}" >&2
    exit 1
    ;;
esac
EOF
chmod +x "$mock_bin/gh"

passed=0
failed=0

reset_state() {
  local dir="$1"
  rm -rf "$dir"
  mkdir -p "$dir"
  : > "$dir/calls.log"
}

run_script() {
  local state_dir="$1"
  shift
  PATH="$mock_bin:$PATH" \
    MOCK_STATE_DIR="$state_dir" \
    REPO="test/repo" \
    RULESET_ID="16612368" \
    RULESET_FILE="$RULESET_FILE" \
    bash "$SCRIPT" "$@"
}

assert_eq() {
  local name="$1"
  local expected="$2"
  local actual="$3"
  if [ "$expected" != "$actual" ]; then
    echo "FAIL [$name]: expected '$expected', got '$actual'" >&2
    failed=$((failed + 1))
    return 1
  fi
  passed=$((passed + 1))
}

assert_contains() {
  local name="$1"
  local haystack="$2"
  local needle="$3"
  if [[ "$haystack" != *"$needle"* ]]; then
    echo "FAIL [$name]: expected output to contain '$needle'" >&2
    echo "--- actual ---" >&2
    echo "$haystack" >&2
    failed=$((failed + 1))
    return 1
  fi
  passed=$((passed + 1))
}

state="$tmp_dir/state"

# 1. --check clean match (with extra API metadata and reversed check order)
reset_state "$state"
jq '. + {id: 16612368, updated_at: "2026-12-22T00:00:00Z"} | (.rules[] | select(.type == "required_status_checks") | .parameters.required_status_checks) |= reverse | .rules |= reverse' "$RULESET_FILE" > "$state/live-ruleset.json"
status=0
out="$(run_script "$state" --check 2>&1)" || status=$?
assert_eq "check-clean-exit" "0" "$status"
assert_contains "check-clean-msg" "$out" "matches .github/rulesets/main.json"

# 2. --check drift detection (missing required_status_checks rule)
reset_state "$state"
jq '.rules |= map(select(.type != "required_status_checks"))' "$RULESET_FILE" > "$state/live-ruleset.json"
status=0
out="$(run_script "$state" --check 2>&1)" || status=$?
assert_eq "check-drift-exit" "1" "$status"
assert_contains "check-drift-diff" "$out" '+            "context": "ci-gate"'

# 2b. --check ignores bypass_actors when the API leaves it out (read-only token)
reset_state "$state"
jq 'del(.bypass_actors)' "$RULESET_FILE" > "$state/live-ruleset.json"
status=0
out="$(run_script "$state" --check 2>&1)" || status=$?
assert_eq "check-hidden-bypass-exit" "0" "$status"
assert_contains "check-hidden-bypass-note" "$out" "bypass_actors is not visible"

# 2c. --check reports a visible bypass list that differs, including an empty one
reset_state "$state"
jq '.bypass_actors = []' "$RULESET_FILE" > "$state/live-ruleset.json"
status=0
out="$(run_script "$state" --check 2>&1)" || status=$?
assert_eq "check-bypass-drift-exit" "1" "$status"
assert_contains "check-bypass-drift-diff" "$out" '"actor_type": "RepositoryRole"'

# 3. --check API error exits 2 (not 1, so workflow does not treat outages as drift)
reset_state "$state"
touch "$state/fail-ruleset-get"
status=0
out="$(run_script "$state" --check 2>&1)" || status=$?
assert_eq "check-api-error-exit" "2" "$status"
assert_contains "check-api-error-msg" "$out" "failed to fetch live ruleset"

# 4. --verify-checks passes when ci-gate is on main commit and conventional-commit is on recent PR
reset_state "$state"
echo '[{"sha": "mainsha1"}]' > "$state/commits.json"
echo '[{"head": {"sha": "prsha1"}}]' > "$state/pulls.json"
echo '{"check_runs": [{"name": "ci-gate"}]}' > "$state/checks-mainsha1.json"
echo '{"check_runs": [{"name": "conventional-commit"}]}' > "$state/checks-prsha1.json"
status=0
out="$(run_script "$state" --verify-checks 2>&1)" || status=$?
assert_eq "verify-checks-pass-exit" "0" "$status"
assert_contains "verify-checks-pass-msg" "$out" "preflight check passed"

# 5. --verify-checks fails when conventional-commit is missing
reset_state "$state"
echo '[{"sha": "mainsha1"}]' > "$state/commits.json"
echo '[{"head": {"sha": "prsha1"}}]' > "$state/pulls.json"
echo '{"check_runs": [{"name": "ci-gate"}]}' > "$state/checks-mainsha1.json"
echo '{"check_runs": [{"name": "dotnet"}]}' > "$state/checks-prsha1.json"
status=0
out="$(run_script "$state" --verify-checks 2>&1)" || status=$?
assert_eq "verify-checks-missing-exit" "1" "$status"
assert_contains "verify-checks-missing-msg" "$out" "conventional-commit"

# 6. --apply --verify-checks aborts before PUT when preflight fails
reset_state "$state"
echo '[{"sha": "mainsha1"}]' > "$state/commits.json"
echo '[]' > "$state/pulls.json"
echo '{"check_runs": [{"name": "dotnet"}]}' > "$state/checks-mainsha1.json"
status=0
out="$(run_script "$state" --apply --verify-checks 2>&1)" || status=$?
assert_eq "apply-verify-abort-exit" "1" "$status"
assert_contains "apply-verify-abort-msg" "$out" "preflight verification failed"
if [ -f "$state/put-payload.json" ]; then
  echo "FAIL [apply-verify-abort-no-put]: PUT should not have been executed" >&2
  failed=$((failed + 1))
else
  passed=$((passed + 1))
fi

# 7. --apply --verify-checks executes PUT when preflight passes
reset_state "$state"
echo '[{"sha": "mainsha1"}]' > "$state/commits.json"
echo '[{"head": {"sha": "prsha1"}}]' > "$state/pulls.json"
echo '{"check_runs": [{"name": "ci-gate"}]}' > "$state/checks-mainsha1.json"
echo '{"check_runs": [{"name": "conventional-commit"}]}' > "$state/checks-prsha1.json"
status=0
out="$(run_script "$state" --apply --verify-checks 2>&1)" || status=$?
assert_eq "apply-verify-pass-exit" "0" "$status"
assert_contains "apply-verify-pass-msg" "$out" "updated ruleset 16612368"
if [ -f "$state/put-payload.json" ]; then
  passed=$((passed + 1))
else
  echo "FAIL [apply-verify-pass-put]: expected PUT payload to be written" >&2
  failed=$((failed + 1))
fi

# 8. Invalid CLI combinations exit 2
reset_state "$state"
status=0
run_script "$state" --check --apply >/dev/null 2>&1 || status=$?
assert_eq "invalid-check-apply" "2" "$status"

status=0
run_script "$state" --check --verify-checks >/dev/null 2>&1 || status=$?
assert_eq "invalid-check-verify" "2" "$status"

if [ "$failed" -ne 0 ]; then
  echo "sync-main-ruleset tests failed: ${failed} failed, ${passed} passed" >&2
  exit 1
fi

echo "sync-main-ruleset regression tests passed (${passed} assertions) ✓"
