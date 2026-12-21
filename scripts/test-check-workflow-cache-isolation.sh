#!/usr/bin/env bash
# Regression tests for scripts/check-workflow-cache-isolation.sh.
#
# Verifies that:
#   - `workflow_dispatch` and `pull_request_target` jobs checking out a PR ref fail on ungated
#     Buildx `cache-to`, local `setup-bun-cached`/`setup-dotnet-cached` without safe
#     `read-only-cache`, ungated `actions/cache` or `actions/cache/save`, official setup actions
#     (`setup-node`, `setup-python`, `setup-java`, `setup-dotnet`) with `cache` enabled, and
#     `gradle/actions/setup-gradle` without `pull_request` `if`, `cache-disabled: true`, or safe
#     `cache-read-only`.
#   - Properly gated steps, read-only `actions/cache/restore`, setup actions omitting `cache` or
#     setting `cache: false`, and workflows without `workflow_dispatch`/`pull_request_target`
#     PR-checkout jobs continue to pass.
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

run_case "buildx-ungated-cache-to" 1 "sets 'cache-to' without gating" \
  "name: Preview
on:
  pull_request:
  workflow_dispatch:
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: docker/build-push-action@v6
        with:
          cache-to: type=gha,mode=max"

run_case "buildx-unsafe-fallback-cache-to" 1 "sets 'cache-to' without gating" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: docker/build-push-action@v6
        with:
          cache-to: \${{ github.event_name == 'pull_request' && 'type=gha' || 'type=gha,scope=fallback' }}"

run_case "buildx-or-in-if" 1 "sets 'cache-to' without gating" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - if: github.event_name == 'pull_request' || github.event_name == 'workflow_dispatch'
        uses: docker/build-push-action@v6
        with:
          cache-to: type=gha,mode=max"

run_case "setup-bun-missing-read-only-cache" 1 "without 'read-only-cache'" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: perf"

run_case "setup-dotnet-unsafe-read-only-cache" 1 "unsafe 'read-only-cache: 'false''" \
  "name: Preview
on:
  pull_request_target:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: \${{ github.event.pull_request.head.sha }}
      - uses: ./.github/actions/setup-dotnet-cached
        with:
          read-only-cache: 'false'"

run_case "actions-cache-ungated" 1 "invokes 'actions/cache@v4' without gating" \
  "name: Preview
on:
  pull_request:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - name: Cache Playwright browsers
        uses: actions/cache@v4
        with:
          path: ~/.cache/ms-playwright
          key: playwright-linux"

run_case "actions-cache-negative-if" 1 "invokes 'actions/cache@v4' without gating" \
  "name: Preview
on:
  pull_request:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - if: github.event_name != 'workflow_dispatch'
        uses: actions/cache@v4
        with:
          path: ~/.cache/ms-playwright
          key: playwright-linux"

run_case "actions-cache-save-ungated" 1 "invokes 'actions/cache/save@v4' without gating" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: actions/cache/save@v4
        with:
          path: ~/.cache/ms-playwright
          key: playwright-linux"

run_case "actions-cache-or-in-if" 1 "invokes 'actions/cache@v4' without gating" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - if: github.event_name == 'pull_request' || github.event_name == 'workflow_dispatch'
        uses: actions/cache@v4
        with:
          path: ~/.cache/ms-playwright
          key: playwright-linux"

run_case "setup-node-cache-npm-ungated" 1 "invokes 'actions/setup-node@v4' with 'cache: npm' without gating" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: actions/setup-node@v4
        with:
          node-version: '24'
          cache: npm"

run_case "setup-python-cache-pip-ungated" 1 "invokes 'actions/setup-python@v5' with 'cache: pip' without gating" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: actions/setup-python@v5
        with:
          python-version: '3.12'
          cache: pip"

run_case "setup-java-cache-gradle-ungated" 1 "invokes 'actions/setup-java@v4' with 'cache: gradle' without gating" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: actions/setup-java@v4
        with:
          distribution: temurin
          java-version: '21'
          cache: gradle"

run_case "setup-dotnet-cache-true-ungated" 1 "invokes 'actions/setup-dotnet@v4' with 'cache: true' without gating" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '10.0.x'
          cache: true"

run_case "setup-node-inline-with-cache-ungated" 1 "invokes 'actions/setup-node@v4' with 'cache: 'npm'' without gating" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: actions/setup-node@v4
        with: { node-version: '24', cache: 'npm' }"

run_case "setup-gradle-default-ungated" 1 "invokes 'gradle/actions/setup-gradle@v4' without isolating its cache" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: gradle/actions/setup-gradle@v4"

run_case "setup-gradle-cache-disabled-false" 1 "invokes 'gradle/actions/setup-gradle@v4' without isolating its cache" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: gradle/actions/setup-gradle@v4
        with:
          cache-disabled: false"

run_case "setup-gradle-unsafe-cache-read-only" 1 "unsafe 'cache-read-only:" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: gradle/actions/setup-gradle@v4
        with:
          cache-read-only: \${{ github.event_name == 'workflow_dispatch' }}"

# --- Cases that MUST pass ---

run_case "buildx-pr-gated-cache-to" 0 "workflow cache isolation check passed" \
  "name: Preview
on:
  pull_request:
  workflow_dispatch:
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: docker/build-push-action@v6
        with:
          cache-from: type=gha
          cache-to: \${{ github.event_name == 'pull_request' && 'type=gha,mode=max' || '' }}"

run_case "buildx-omits-cache-to" 0 "workflow cache isolation check passed" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: docker/build-push-action@v6
        with:
          cache-from: type=gha"

run_case "buildx-pr-only-if" 0 "workflow cache isolation check passed" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - if: github.event_name == 'pull_request'
        uses: docker/build-push-action@v6
        with:
          cache-to: type=gha,mode=max"

run_case "setup-bun-and-dotnet-safe-read-only-cache" 0 "workflow cache isolation check passed" \
  "name: Preview
on:
  pull_request:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: ./.github/actions/setup-bun-cached
        with:
          read-only-cache: \${{ github.event_name != 'pull_request' && 'true' || 'false' }}
      - uses: ./.github/actions/setup-dotnet-cached
        with:
          read-only-cache: 'true'"

run_case "actions-cache-pr-only-if-and-restore" 0 "workflow cache isolation check passed" \
  "name: Preview
on:
  pull_request:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - if: github.event_name == 'pull_request'
        uses: actions/cache@v4
        with:
          path: ~/.cache/ms-playwright
          key: playwright-linux
      - if: github.event_name != 'pull_request'
        uses: actions/cache/restore@v4
        with:
          path: ~/.cache/ms-playwright
          key: playwright-linux
      - if: \${{ github.event_name == 'pull_request' && steps.foo.outputs.hit != 'true' }}
        uses: actions/cache/save@v4
        with:
          path: ~/.cache/ms-playwright
          key: playwright-linux"

run_case "actions-cache-restore-ungated" 0 "workflow cache isolation check passed" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: actions/cache/restore@v4
        with:
          path: ~/.cache/ms-playwright
          key: playwright-linux"

run_case "setup-actions-omit-or-disable-cache" 0 "workflow cache isolation check passed" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: actions/setup-node@v4
        with:
          node-version: '24'
      - uses: actions/setup-python@v5
        with:
          python-version: '3.12'
          cache: ''
      - uses: actions/setup-java@v4
        with:
          distribution: temurin
          java-version: '21'
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '10.0.x'
          cache: false"

run_case "setup-actions-pr-only-if-with-cache" 0 "workflow cache isolation check passed" \
  "name: Preview
on:
  pull_request:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - if: github.event_name == 'pull_request'
        uses: actions/setup-node@v4
        with:
          node-version: '24'
          cache: npm
      - if: github.event_name == 'pull_request'
        uses: actions/setup-python@v5
        with:
          python-version: '3.12'
          cache: pip
      - if: github.event_name == 'pull_request'
        uses: actions/setup-java@v4
        with:
          distribution: temurin
          java-version: '21'
          cache: gradle
      - if: github.event_name == 'pull_request'
        uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '10.0.x'
          cache: true"

run_case "setup-gradle-pr-only-if" 0 "workflow cache isolation check passed" \
  "name: Preview
on:
  pull_request:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - if: github.event_name == 'pull_request'
        uses: gradle/actions/setup-gradle@v4"

run_case "setup-gradle-cache-disabled-true" 0 "workflow cache isolation check passed" \
  "name: Preview
on:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: gradle/actions/setup-gradle@v4
        with:
          cache-disabled: true"

run_case "setup-gradle-cache-read-only-safe" 0 "workflow cache isolation check passed" \
  "name: Preview
on:
  pull_request:
  workflow_dispatch:
jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: gradle/actions/setup-gradle@v4
        with:
          cache-read-only: \${{ github.event_name != 'pull_request' }}
      - uses: gradle/actions/setup-gradle@v4
        with:
          cache-read-only: true"

run_case "pull-request-push-merge-group-only-allowed" 0 "workflow cache isolation check passed" \
  "name: CI
on: [pull_request, push, merge_group]
jobs:
  ci:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: refs/pull/1/head
      - uses: actions/cache@v4
        with:
          path: ~/.cache/tool
          key: tool-linux
      - uses: actions/setup-python@v5
        with:
          cache: pip
      - uses: gradle/actions/setup-gradle@v4"

run_case "workflow-dispatch-without-pr-checkout-allowed" 0 "workflow cache isolation check passed" \
  "name: Manual
on:
  workflow_dispatch:
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
      - uses: actions/cache@v4
        with:
          path: ~/.cache/tool
          key: tool-linux
      - uses: actions/setup-node@v4
        with:
          cache: npm
      - uses: gradle/actions/setup-gradle@v4"

if [[ "$failed" -ne 0 ]]; then
  echo "Workflow cache isolation regression tests failed: ${failed} failed, ${passed} passed" >&2
  exit 1
fi

echo "Workflow cache isolation regression tests passed ✓ (${passed} cases)"
