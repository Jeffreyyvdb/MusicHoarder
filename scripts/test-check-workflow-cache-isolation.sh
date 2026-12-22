#!/usr/bin/env bash
# Regression tests for scripts/check-workflow-cache-isolation.sh.
#
# Verifies that:
#   - `workflow_dispatch` / `pull_request_target` workflows checking out a PR ref fail on ungated
#     Buildx `cache-to` or `setup-bun-cached` / `setup-dotnet-cached` without safe `read-only-cache`.
#   - `pull_request` workflows fail on ungated `setup-bun-cached`, `setup-dotnet-cached`,
#     `actions/setup-python` with `cache: pip`, ungated `actions/cache`, or ungated Buildx `cache-to`.
#   - Properly gated `main`-only cache writes and read-only restores pass.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHECKER="$ROOT/scripts/check-workflow-cache-isolation.sh"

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

run_case "pr-ungated-setup-dotnet" 1 "without 'read-only-cache'" \
  "name: CI
on:
  push:
    branches: [main]
  pull_request:
    branches: [main]
jobs:
  dotnet:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-dotnet-cached"

run_case "pr-ungated-setup-bun" 1 "without 'read-only-cache'" \
  "name: CI
on:
  pull_request:
    branches: [main]
jobs:
  frontend:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: frontend"

run_case "pr-setup-bun-read-only-false" 1 "allows cache writes on pull requests" \
  "name: CI
on:
  pull_request:
    branches: [main]
jobs:
  frontend:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: frontend
          read-only-cache: 'false'"

run_case "pr-setup-python-cache-pip" 1 "enables 'cache: pip' on 'actions/setup-python'" \
  "name: CI
on:
  push:
    branches: [main]
  pull_request:
    branches: [main]
jobs:
  py:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/setup-python@6d4fd22b20465ccc0f7354476588e8df7c9ca0e0
        with:
          python-version: '3.13'
          cache: pip"

run_case "pr-ungated-actions-cache" 1 "invokes ungated 'actions/cache'" \
  "name: CI
on:
  pull_request:
    branches: [main]
jobs:
  py:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/cache@55cc8345863c7cc4c66a329aec7e433d2d1c52a9
        with:
          path: ~/.cache/pip
          key: pip-test"

run_case "pr-ungated-buildx-cache-to" 1 "sets ungated 'cache-to'" \
  "name: CI
on:
  push:
    branches: [main]
  pull_request:
    branches: [main]
jobs:
  docker:
    runs-on: ubuntu-latest
    steps:
      - uses: docker/build-push-action@c3c9e263c25d99ce0380d002d59b67737d91b0dc
        with:
          context: .
          cache-to: type=gha,mode=max"

run_case "dispatch-pr-checkout-ungated-dotnet" 1 "Workflow triggers on workflow_dispatch and checks out a PR ref" \
  "name: Manual PR check
on:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
        with:
          ref: refs/pull/123/head
      - uses: ./.github/actions/setup-dotnet-cached"

run_case "pr-target-ungated-buildx" 1 "Workflow triggers on pull_request_target and checks out a PR ref" \
  "name: PR target build
on:
  pull_request_target:
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
        with:
          ref: \${{ github.event.pull_request.head.sha }}
      - uses: docker/build-push-action@c3c9e263c25d99ce0380d002d59b67737d91b0dc
        with:
          cache-to: type=gha,mode=max"

# --- Cases that MUST pass ---

run_case "pr-main-gated-all-caches" 0 "workflow cache isolation check passed" \
  "name: CI
on:
  push:
    branches: [main]
  pull_request:
    branches: [main]
jobs:
  all:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-dotnet-cached
        with:
          read-only-cache: \${{ github.event_name != 'push' || github.ref != 'refs/heads/main' }}
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: frontend
          read-only-cache: \${{ github.event_name != 'push' || github.ref != 'refs/heads/main' }}
      - uses: actions/setup-python@6d4fd22b20465ccc0f7354476588e8df7c9ca0e0
        with:
          python-version: '3.13'
      - if: github.event_name == 'push' && github.ref == 'refs/heads/main'
        uses: actions/cache@55cc8345863c7cc4c66a329aec7e433d2d1c52a9
        with:
          path: ~/.cache/pip
          key: pip-main
      - if: github.event_name != 'push' || github.ref != 'refs/heads/main'
        uses: actions/cache/restore@55cc8345863c7cc4c66a329aec7e433d2d1c52a9
        with:
          path: ~/.cache/pip
          key: pip-main
      - uses: docker/build-push-action@c3c9e263c25d99ce0380d002d59b67737d91b0dc
        with:
          cache-to: \${{ github.event_name == 'push' && github.ref == 'refs/heads/main' && 'type=gha,mode=max' || '' }}"

run_case "dispatch-pr-checkout-read-only-true" 0 "workflow cache isolation check passed" \
  "name: PR preview
on:
  pull_request:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
        with:
          ref: refs/pull/123/head
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: perf
          read-only-cache: 'true'
      - uses: docker/build-push-action@c3c9e263c25d99ce0380d002d59b67737d91b0dc
        with:
          cache-to: \${{ github.event_name == 'pull_request' && 'type=gha,mode=max,scope=pr-api' || '' }}"

run_case "non-pr-workflow-ungated-allowed" 0 "workflow cache isolation check passed" \
  "name: Release
on:
  schedule:
    - cron: '0 7 * * 1'
  workflow_dispatch:
jobs:
  release:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-dotnet-cached
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: frontend"

if [[ "$failed" -ne 0 ]]; then
  echo "Workflow cache isolation regression tests failed: ${failed} failed, ${passed} passed" >&2
  exit 1
fi

echo "Workflow cache isolation regression tests passed ✓ (${passed} cases)"
