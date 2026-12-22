#!/usr/bin/env bash
# Regression tests for scripts/check-workflow-permissions.sh.
#
# Verifies that:
#   - Workflows missing top-level `permissions:` or declaring top-level write scopes fail.
#   - Read-only jobs (without `contents: write`) that invoke `actions/checkout` without
#     `persist-credentials: false` fail, whether `with:` is omitted, omits `persist-credentials`,
#     or sets `persist-credentials: true`.
#   - Read-only jobs that set `persist-credentials: false` (block, quoted, or inline flow mapping)
#     pass.
#   - Jobs that declare `contents: write` (block or inline mapping, before or after `steps:`) are
#     allowed to omit `persist-credentials: false`.
#   - Block scalars (e.g. `run: |`) mentioning `actions/checkout` are not misparsed as checkout steps.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHECKER="$ROOT/scripts/check-workflow-permissions.sh"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

passed=0
failed=0

run_case() {
  local name="$1"
  local expected_exit="$2"
  local expected_pattern="$3"
  local content="$4"
  local case_dir="$tmp_dir/$name"
  local workflow="$case_dir/test.yml"
  local output=""
  local status=0

  mkdir -p "$case_dir"
  printf '%s\n' "$content" > "$workflow"

  if output="$(bash "$CHECKER" "$case_dir" 2>&1)"; then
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

  if [[ -n "$expected_pattern" && "$output" != *"$expected_pattern"* ]]; then
    echo "FAIL [$name]: output did not contain '${expected_pattern}'" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi

  passed=$((passed + 1))
}

# --- Cases that MUST fail ---

run_case "missing-top-level-permissions" 1 "Missing top-level 'permissions:' block" \
  "name: CI
on: [push]
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
        with:
          persist-credentials: false"

run_case "top-level-write-permission" 1 "Top-level permission 'contents: write' is not read-only" \
  "name: CI
on: [push]
permissions:
  contents: write
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
        with:
          persist-credentials: false"

run_case "readonly-checkout-no-with" 1 "without 'persist-credentials: false'" \
  "name: CI
on: [pull_request]
permissions:
  contents: read
jobs:
  dotnet:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
      - run: echo ok"

run_case "readonly-checkout-with-without-persist-credentials" 1 "without 'persist-credentials: false'" \
  "name: Claude
on: [issue_comment]
permissions: {}
jobs:
  claude:
    runs-on: ubuntu-latest
    permissions:
      contents: read
      pull-requests: read
      id-token: write
    steps:
      - name: Checkout repository
        uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
        with:
          fetch-depth: 1"

run_case "readonly-checkout-persist-credentials-true" 1 "sets 'persist-credentials: true' instead of 'false'" \
  "name: CI
on: [pull_request]
permissions:
  contents: read
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
        with:
          persist-credentials: true"

run_case "readonly-checkout-persist-credentials-quoted-true" 1 "sets 'persist-credentials: 'true'' instead of 'false'" \
  "name: CI
on: [pull_request]
permissions:
  contents: read
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
        with:
          persist-credentials: 'true'"

run_case "write-job-does-not-leak-to-next-job" 1 "Job 'verify' (step 'actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1') invokes" \
  "name: Multi
on: [workflow_dispatch]
permissions:
  contents: read
jobs:
  publish:
    runs-on: ubuntu-latest
    permissions:
      contents: write
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1"

# --- Cases that MUST pass ---

run_case "readonly-checkout-persist-credentials-false-block" 0 "all 1 read-only checkout steps disable persisted credentials" \
  "name: CI
on: [pull_request]
permissions:
  contents: read
jobs:
  dotnet:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
        with:
          persist-credentials: false"

run_case "readonly-checkout-persist-credentials-false-quoted" 0 "all 1 read-only checkout steps disable persisted credentials" \
  "name: Claude
on: [issue_comment]
permissions: {}
jobs:
  claude:
    runs-on: ubuntu-latest
    permissions:
      contents: read
      id-token: write
    steps:
      - name: Checkout repository
        uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
        with:
          fetch-depth: 1
          persist-credentials: 'false'"

run_case "readonly-checkout-persist-credentials-false-inline" 0 "all 1 read-only checkout steps disable persisted credentials" \
  "name: CI
on: [pull_request]
permissions:
  contents: read
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
        with: { fetch-depth: 1, persist-credentials: false }"

run_case "contents-write-job-block-permissions-allowed" 0 "all 0 read-only checkout steps disable persisted credentials" \
  "name: Tool Pins
on: [workflow_dispatch]
permissions:
  contents: read
jobs:
  bump:
    runs-on: ubuntu-latest
    permissions:
      contents: write
      pull-requests: write
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1"

run_case "contents-write-job-inline-permissions-allowed" 0 "all 0 read-only checkout steps disable persisted credentials" \
  "name: Publish
on: [workflow_dispatch]
permissions: {}
jobs:
  publish:
    runs-on: ubuntu-latest
    permissions: { contents: write, pull-requests: write }
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
        with:
          fetch-depth: 0"

run_case "contents-write-job-permissions-after-steps-allowed" 0 "all 0 read-only checkout steps disable persisted credentials" \
  "name: Publish
on: [workflow_dispatch]
permissions: {}
jobs:
  publish:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
    permissions:
      contents: write"

run_case "block-scalar-mentioning-checkout-ignored" 0 "all 1 read-only checkout steps disable persisted credentials" \
  "name: CI
on: [pull_request]
permissions:
  contents: read
jobs:
  lint:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
        with:
          persist-credentials: false
      - name: Print example
        run: |
          cat <<'EOF'
          - uses: actions/checkout@v4
          EOF"

if [[ "$failed" -ne 0 ]]; then
  echo "Workflow permissions regression tests failed: ${failed} failed, ${passed} passed" >&2
  exit 1
fi

echo "Workflow permissions regression tests passed ✓ (${passed} cases)"
