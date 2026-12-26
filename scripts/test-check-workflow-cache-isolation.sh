#!/usr/bin/env bash
# Regression tests for scripts/check-workflow-cache-isolation.sh.
#
# Verifies that:
#   - `workflow_dispatch` and `pull_request_target` jobs checking out a PR ref fail on ungated
#     Buildx `cache-to`, ungated `actions/cache` or `actions/cache/save`, official setup actions
#     (`setup-node`, `setup-python`, `setup-java`, `setup-dotnet`) with `cache` enabled, and
#     `gradle/actions/setup-gradle` without `pull_request` `if`, `cache-disabled: true`, or safe
#     `cache-read-only`.
#   - Properly gated steps, read-only `actions/cache/restore`, setup actions omitting `cache` or
#     setting `cache: false`, and workflows without `workflow_dispatch`/`pull_request_target`
#     PR-checkout jobs continue to pass.
#   - `push`-triggered workflows fail when multiple jobs (or any matrix job) invoke
#     `./.github/actions/setup-dotnet-cached` or `./.github/actions/setup-bun-cached` in write mode
#     for the same `(action, runs-on, working-directory)` key, while single writers, `read-only-cache:
#     'true'` secondary/matrix jobs, distinct `working-directory` values, and distinct `runs-on` OS
#     targets pass.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHECKER="$ROOT/scripts/check-workflow-cache-isolation.sh"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

# shellcheck source=scripts/lib/test-cases.sh
# shellcheck disable=SC1091
source "$ROOT/scripts/lib/test-cases.sh"

run_case() {
  local name="$1"
  local expected_exit="$2"
  local expected_pattern="$3"
  local content="$4"
  local case_dir="$tmp_dir/$name"
  local workflow="$case_dir/test.yml"

  mkdir -p "$case_dir"
  printf '%s\n' "$content" > "$workflow"
  run_expect "$name" "$expected_exit" "$expected_pattern" bash "$CHECKER" "$case_dir"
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

run_case "buildx-dispatch-passes-not-a-pull-request" 1 "sets 'cache-to' without gating" \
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
      - if: github.event_name != 'pull_request'
        uses: docker/build-push-action@v6
        with:
          cache-to: type=gha,mode=max"

run_case "step-that-starts-with-with" 1 "without gating on" \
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
      - with:
          path: ~/.cache/ms-playwright
          key: playwright-linux
        uses: actions/cache@v4"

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

run_case "buildx-pr-gated-cache-to" 1 "writes Buildx caches on pull_request" \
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

run_case "actions-cache-pr-only-if" 1 "invokes 'actions/cache' with 'if: github.event_name == 'pull_request'' in a pull_request workflow" \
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
          key: playwright-linux"

# --- Cases that MUST pass ---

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

run_case "actions-cache-restore-pr-and-dispatch" 0 "workflow cache isolation check passed" \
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

run_case "push-merge-group-only-allowed" 0 "workflow cache isolation check passed" \
  "name: CI
on: [push, merge_group]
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

# --- Pull request cache-write restriction cases ---

# --- Cases that MUST fail ---

run_case "pr-setup-python-cache-pip" 1 "enables 'cache: pip' on 'actions/setup-python@6d4fd22b20465ccc0f7354476588e8df7c9ca0e0'" \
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

run_case "pr-setup-gradle-default" 1 "without 'cache-read-only' or 'cache-disabled: true'" \
  "name: Mobile
on:
  push:
    branches: [main]
  pull_request:
    branches: [main]
jobs:
  android:
    runs-on: ubuntu-latest
    steps:
      - uses: gradle/actions/setup-gradle@v4
        with:
          validate-wrappers: true"

run_case "pr-setup-gradle-cache-disabled-false" 1 "without 'cache-read-only' or 'cache-disabled: true'" \
  "name: Mobile
on:
  pull_request:
    branches: [main]
jobs:
  android:
    runs-on: ubuntu-latest
    steps:
      - uses: gradle/actions/setup-gradle@v4
        with:
          cache-disabled: false"

run_case "pr-setup-gradle-cache-read-only-false" 1 "allows cache writes on pull requests" \
  "name: Mobile
on:
  push:
    branches: [main]
  pull_request:
    branches: [main]
jobs:
  android:
    runs-on: ubuntu-latest
    steps:
      - uses: gradle/actions/setup-gradle@v4
        with:
          cache-read-only: false"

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

run_case "pr-ungated-actions-cache-save" 1 "invokes ungated 'actions/cache/save'" \
  "name: CI
on:
  pull_request:
    branches: [main]
jobs:
  py:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/cache/save@55cc8345863c7cc4c66a329aec7e433d2d1c52a9
        with:
          path: ~/.cache/pip
          key: pip-test"

run_case "pr-push-non-push-gated-actions-cache-save" 1 "invokes 'actions/cache/save' with 'if: steps.restore.outputs.cache-hit != 'true'' in a pull_request workflow" \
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
      - if: steps.restore.outputs.cache-hit != 'true'
        uses: actions/cache/save@55cc8345863c7cc4c66a329aec7e433d2d1c52a9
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
      - uses: actions/setup-python@6d4fd22b20465ccc0f7354476588e8df7c9ca0e0
        with:
          python-version: '3.13'
      - if: github.event_name == 'push' && github.ref == 'refs/heads/main'
        uses: actions/cache@55cc8345863c7cc4c66a329aec7e433d2d1c52a9
        with:
          path: ~/.cache/pip
          key: pip-main
      - if: github.event_name == 'push' && github.ref == 'refs/heads/main'
        uses: actions/cache/save@55cc8345863c7cc4c66a329aec7e433d2d1c52a9
        with:
          path: ~/.cache/pip
          key: pip-main-save
      - if: github.event_name != 'push' || github.ref != 'refs/heads/main'
        uses: actions/cache/restore@55cc8345863c7cc4c66a329aec7e433d2d1c52a9
        with:
          path: ~/.cache/pip
          key: pip-main
      - uses: docker/build-push-action@c3c9e263c25d99ce0380d002d59b67737d91b0dc
        with:
          cache-to: \${{ github.event_name == 'push' && github.ref == 'refs/heads/main' && 'type=gha,mode=max' || '' }}"

run_case "pr-setup-actions-omit-or-disable-cache-and-gradle-read-only" 0 "workflow cache isolation check passed" \
  "name: Mobile
on:
  push:
    branches: [main]
  pull_request:
    branches: [main]
jobs:
  android:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/setup-node@v4
        with:
          node-version: '26'
      - uses: actions/setup-python@v5
        with:
          python-version: '3.13'
          cache: ''
      - uses: actions/setup-java@v4
        with:
          distribution: temurin
          java-version: '21'
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '10.0.x'
          cache: false
      - if: github.event_name == 'push' && github.ref == 'refs/heads/main'
        uses: actions/setup-node@v4
        with:
          node-version: '26'
          cache: npm
      - uses: gradle/actions/setup-gradle@v4
        with:
          validate-wrappers: true
          cache-read-only: \${{ github.event_name != 'push' || github.ref != 'refs/heads/main' }}
      - uses: gradle/actions/setup-gradle@v4
        with:
          cache-read-only: true
      - uses: gradle/actions/setup-gradle@v4
        with:
          cache-disabled: true
      - if: github.event_name != 'pull_request'
        uses: gradle/actions/setup-gradle@v4"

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
      - uses: gradle/actions/setup-gradle@v4
        with:
          cache-read-only: \${{ github.event_name != 'push' || github.ref != 'refs/heads/main' }}
      - uses: gradle/actions/setup-gradle@v4
        with:
          cache-read-only: true
      - uses: docker/build-push-action@c3c9e263c25d99ce0380d002d59b67737d91b0dc
        with:
          cache-from: type=gha,scope=ci-docker-api"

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
      - uses: actions/cache@v4
        with:
          path: ~/.cache/tool
          key: tool-linux"

# --- Single main cache writer cases (push workflows) ---

# --- Cases that MUST fail ---

run_case "push-duplicate-dotnet-writers" 1 "duplicates main cache writer 'dotnet-checks' for ./.github/actions/setup-dotnet-cached" \
  "name: CI
on:
  push:
    branches: [main]
  pull_request:
    branches: [main]
jobs:
  dotnet-checks:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-dotnet-cached
  invariants:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-dotnet-cached"

run_case "push-duplicate-bun-writers-same-dir" 1 "duplicates main cache writer 'frontend' for ./.github/actions/setup-bun-cached (runs-on: ubuntu-latest, working-directory: frontend)" \
  "name: CI
on:
  push:
    branches: [main]
jobs:
  frontend:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: frontend
  invariants:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-bun-cached"

run_case "push-duplicate-bun-writer-read-only-false" 1 "duplicates main cache writer 'frontend' for ./.github/actions/setup-bun-cached" \
  "name: CI
on:
  push:
    branches: [main]
jobs:
  frontend:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: frontend
  release-dry-run:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: frontend
          read-only-cache: 'false'"

run_case "push-matrix-dotnet-writer" 1 "Matrix job 'dotnet-tests' (step 'Setup .NET') invokes ./.github/actions/setup-dotnet-cached (runs-on: ubuntu-latest) in write mode" \
  "name: CI
on:
  push:
    branches: [main]
jobs:
  dotnet-tests:
    runs-on: ubuntu-latest
    strategy:
      fail-fast: false
      matrix:
        shard: [1, 2]
    steps:
      - name: Setup .NET
        uses: ./.github/actions/setup-dotnet-cached"

run_case "push-matrix-bun-writer" 1 "Matrix job 'web-shards' (step './.github/actions/setup-bun-cached') invokes ./.github/actions/setup-bun-cached (runs-on: ubuntu-latest, working-directory: frontend) in write mode" \
  "name: CI
on:
  push:
    branches: [main]
jobs:
  web-shards:
    runs-on: ubuntu-latest
    strategy:
      matrix:
        shard: [1, 2]
    steps:
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: frontend"

# --- Cases that MUST pass ---

run_case "push-single-main-writer-with-read-only-secondary-and-matrix" 0 "workflow cache isolation check passed" \
  "name: CI
on:
  push:
    branches: [main]
  pull_request:
    branches: [main]
jobs:
  dotnet-checks:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-dotnet-cached
  dotnet-tests:
    runs-on: ubuntu-latest
    strategy:
      fail-fast: false
      matrix:
        shard: [1, 2]
    steps:
      - uses: ./.github/actions/setup-dotnet-cached
        with:
          read-only-cache: 'true'
  frontend:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: frontend
  invariants:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-dotnet-cached
        with:
          read-only-cache: 'true'
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: frontend
          read-only-cache: 'true'"

run_case "push-distinct-bun-working-directories" 0 "workflow cache isolation check passed" \
  "name: CI
on:
  push:
    branches: [main]
jobs:
  frontend:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: frontend
  perf:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: perf"

run_case "push-distinct-runs-on-os-targets" 0 "workflow cache isolation check passed" \
  "name: Mobile
on:
  push:
    branches: [main]
jobs:
  ios:
    runs-on: xcode-27
    steps:
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: mobile
  android:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: mobile"

run_case "non-push-multiple-setup-writers-allowed" 0 "workflow cache isolation check passed" \
  "name: Release
on:
  workflow_dispatch:
jobs:
  build-a:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: frontend
  build-b:
    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/setup-bun-cached
        with:
          working-directory: frontend"

if [[ "$failed" -ne 0 ]]; then
  echo "Workflow cache isolation regression tests failed: ${failed} failed, ${passed} passed" >&2
  exit 1
fi

echo "Workflow cache isolation regression tests passed ✓ (${passed} cases)"
