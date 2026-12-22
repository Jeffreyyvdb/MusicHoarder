#!/usr/bin/env bash
# Regression tests for .github/actions/budget/action.yml.
#
# Extracts the inline bash step from the composite action and verifies:
#   - Start recording writes BUDGET_STARTED_AT to GITHUB_ENV and exits 0.
#   - Passing runs (with and without warn_seconds, including elapsed == warn_seconds) exit 0
#     without emitting warnings or writing to GITHUB_STEP_SUMMARY.
#   - Warning-band runs (warn_seconds < elapsed <= seconds) exit 0, emit a ::warning annotation,
#     append to GITHUB_STEP_SUMMARY when set, and run cleanly when GITHUB_STEP_SUMMARY is unset.
#   - Hard-fail runs (elapsed > seconds) exit 1 with an ::error title=Over budget:: annotation.
#   - Invalid inputs (missing start, non-numeric, zero, negative, leading-zero, warn >= seconds,
#     or warn_seconds without seconds) fail fast with exit 1 and an ::error annotation.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ACTION_YML="$ROOT/.github/actions/budget/action.yml"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

# Extract the composite action's `run: |` block with its common indentation stripped.
ACTION_SCRIPT="$tmp_dir/budget.sh"
awk '
  /^[[:space:]]*run:[[:space:]]*\|[[:space:]]*$/ {
    in_run = 1
    indent = -1
    next
  }
  in_run {
    if ($0 ~ /^[[:space:]]*$/) {
      print ""
      next
    }
    match($0, /^[[:space:]]*/)
    if (indent == -1) {
      indent = RLENGTH
    }
    if (RLENGTH < indent) {
      exit
    }
    print substr($0, indent + 1)
  }
' "$ACTION_YML" > "$ACTION_SCRIPT"

if [[ ! -s "$ACTION_SCRIPT" ]]; then
  echo "FAIL: could not extract run block from $ACTION_YML" >&2
  exit 1
fi

# Deterministic `date +%s` stub so boundary assertions never flake across second boundaries.
FIXED_NOW=1700001000
mkdir -p "$tmp_dir/bin"
cat > "$tmp_dir/bin/date" <<EOF
#!/usr/bin/env bash
if [[ "\${1:-}" == "+%s" ]]; then
  echo "${FIXED_NOW}"
  exit 0
fi
exec /bin/date "\$@"
EOF
chmod +x "$tmp_dir/bin/date"

passed=0
failed=0

run_case() {
  local name="$1"
  local expected_exit="$2"
  local expected_pattern="$3"
  local forbidden_pattern="$4"
  local budget="$5"
  local warn_budget="$6"
  local started_at="$7"
  local use_summary="$8"

  local env_file="$tmp_dir/${name}.env"
  local summary_file="$tmp_dir/${name}.summary"
  : > "$env_file"
  : > "$summary_file"

  local output=""
  local status=0

  local -a env_args=(
    "PATH=$tmp_dir/bin:$PATH"
    "BUDGET=$budget"
    "WARN_BUDGET=$warn_budget"
    "GITHUB_ENV=$env_file"
  )
  if [[ -n "$started_at" ]]; then
    env_args+=("BUDGET_STARTED_AT=$started_at")
  fi
  if [[ "$use_summary" == "yes" ]]; then
    env_args+=("GITHUB_STEP_SUMMARY=$summary_file")
  fi

  if output="$(env -i "${env_args[@]}" bash -euo pipefail "$ACTION_SCRIPT" 2>&1)"; then
    status=0
  else
    status=$?
  fi

  if [[ "$status" -ne "$expected_exit" ]]; then
    echo "FAIL [$name]: expected exit ${expected_exit}, got ${status}" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return 1
  fi

  if [[ -n "$expected_pattern" && "$output" != *"$expected_pattern"* ]]; then
    echo "FAIL [$name]: output did not contain '${expected_pattern}'" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return 1
  fi

  if [[ -n "$forbidden_pattern" && "$output" == *"$forbidden_pattern"* ]]; then
    echo "FAIL [$name]: output unexpectedly contained '${forbidden_pattern}'" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return 1
  fi

  LAST_ENV_FILE="$env_file"
  LAST_SUMMARY_FILE="$summary_file"
  passed=$((passed + 1))
  return 0
}

# --- Start recording ---

if run_case "start-recording" 0 "" "::error" "" "" "" "yes"; then
  if ! grep -qx "BUDGET_STARTED_AT=${FIXED_NOW}" "$LAST_ENV_FILE"; then
    echo "FAIL [start-recording]: GITHUB_ENV did not record BUDGET_STARTED_AT=${FIXED_NOW}" >&2
    cat "$LAST_ENV_FILE" >&2
    passed=$((passed - 1))
    failed=$((failed + 1))
  fi
fi

# --- Passing runs ---

run_case "pass-no-warn" 0 "25s of a 30s budget" "::warning" \
  "30" "" "$((FIXED_NOW - 25))" "yes" || true

if run_case "pass-below-warn" 0 "70s of a 150s budget (warn at 90s)" "::warning" \
  "150" "90" "$((FIXED_NOW - 70))" "yes"; then
  if [[ -s "$LAST_SUMMARY_FILE" ]]; then
    echo "FAIL [pass-below-warn]: GITHUB_STEP_SUMMARY should be empty" >&2
    cat "$LAST_SUMMARY_FILE" >&2
    passed=$((passed - 1))
    failed=$((failed + 1))
  fi
fi

if run_case "pass-at-warn-boundary" 0 "90s of a 150s budget (warn at 90s)" "::warning" \
  "150" "90" "$((FIXED_NOW - 90))" "yes"; then
  if [[ -s "$LAST_SUMMARY_FILE" ]]; then
    echo "FAIL [pass-at-warn-boundary]: GITHUB_STEP_SUMMARY should be empty" >&2
    cat "$LAST_SUMMARY_FILE" >&2
    passed=$((passed - 1))
    failed=$((failed + 1))
  fi
fi

# --- Warning-band runs ---

if run_case "warn-band-exceeds-warn" 0 "::warning title=Near budget::This job took 91s; soft warning threshold is 90s (hard budget is 150s)." "::error" \
  "150" "90" "$((FIXED_NOW - 91))" "yes"; then
  if ! grep -q "91s (soft warning 90s, hard budget 150s)" "$LAST_SUMMARY_FILE"; then
    echo "FAIL [warn-band-exceeds-warn]: GITHUB_STEP_SUMMARY missing warning line" >&2
    cat "$LAST_SUMMARY_FILE" >&2
    passed=$((passed - 1))
    failed=$((failed + 1))
  fi
fi

if run_case "warn-band-at-hard-boundary" 0 "::warning title=Near budget::This job took 150s; soft warning threshold is 90s (hard budget is 150s)." "::error" \
  "150" "90" "$((FIXED_NOW - 150))" "yes"; then
  if ! grep -q "150s (soft warning 90s, hard budget 150s)" "$LAST_SUMMARY_FILE"; then
    echo "FAIL [warn-band-at-hard-boundary]: GITHUB_STEP_SUMMARY missing warning line" >&2
    cat "$LAST_SUMMARY_FILE" >&2
    passed=$((passed - 1))
    failed=$((failed + 1))
  fi
fi

run_case "warn-band-unset-summary" 0 "::warning title=Near budget::This job took 367s; soft warning threshold is 360s (hard budget is 480s)." "::error" \
  "480" "360" "$((FIXED_NOW - 367))" "no" || true

# --- Hard-fail runs ---

run_case "hard-fail-no-warn" 1 "::error title=Over budget::This job took 31s; its budget is 30s." "::warning" \
  "30" "" "$((FIXED_NOW - 31))" "yes" || true

run_case "hard-fail-with-warn" 1 "::error title=Over budget::This job took 151s; its budget is 150s." "::warning" \
  "150" "90" "$((FIXED_NOW - 151))" "yes" || true

# --- Invalid inputs ---

run_case "missing-start" 1 "::error title=Budget::No start recorded." "" \
  "30" "" "" "yes" || true

run_case "invalid-seconds-non-numeric" 1 "::error title=Budget::Invalid 'seconds' value 'abc'." "" \
  "abc" "" "$((FIXED_NOW - 10))" "yes" || true

run_case "invalid-seconds-zero" 1 "::error title=Budget::Invalid 'seconds' value '0'." "" \
  "0" "" "$((FIXED_NOW - 10))" "yes" || true

run_case "invalid-seconds-negative" 1 "::error title=Budget::Invalid 'seconds' value '-5'." "" \
  "-5" "" "$((FIXED_NOW - 10))" "yes" || true

run_case "invalid-seconds-leading-zero" 1 "::error title=Budget::Invalid 'seconds' value '09'." "" \
  "09" "" "$((FIXED_NOW - 10))" "yes" || true

run_case "invalid-warn-non-numeric" 1 "::error title=Budget::Invalid 'warn_seconds' value 'fast'." "" \
  "150" "fast" "$((FIXED_NOW - 10))" "yes" || true

run_case "invalid-warn-zero" 1 "::error title=Budget::Invalid 'warn_seconds' value '0'." "" \
  "150" "0" "$((FIXED_NOW - 10))" "yes" || true

run_case "invalid-warn-equal-seconds" 1 "::error title=Budget::'warn_seconds' (90) must be less than 'seconds' (90)." "" \
  "90" "90" "$((FIXED_NOW - 10))" "yes" || true

run_case "invalid-warn-greater-than-seconds" 1 "::error title=Budget::'warn_seconds' (120) must be less than 'seconds' (90)." "" \
  "90" "120" "$((FIXED_NOW - 10))" "yes" || true

run_case "invalid-warn-without-seconds" 1 "::error title=Budget::'warn_seconds' requires 'seconds' to be set." "" \
  "" "90" "" "yes" || true

if [[ "$failed" -ne 0 ]]; then
  echo "Budget action regression tests failed: ${failed} failed, ${passed} passed" >&2
  exit 1
fi

echo "Budget action regression tests passed ✓ (${passed} cases)"
