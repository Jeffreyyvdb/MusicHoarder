# shellcheck shell=bash
# Shared counters and run-and-compare for guard regression tests.
passed=0
failed=0

run_expect() {
  local name="$1"
  local expected_exit="$2"
  local expected_text="$3"
  shift 3
  local output=""
  local status=0

  if output="$("$@" 2>&1)"; then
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

  if [[ -n "$expected_text" && "$output" != *"$expected_text"* ]]; then
    echo "FAIL [$name]: output did not contain '${expected_text}'" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi

  passed=$((passed + 1))
}
