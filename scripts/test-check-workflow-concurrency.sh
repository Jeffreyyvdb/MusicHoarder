#!/usr/bin/env bash
# Regression tests for scripts/check-workflow-concurrency.sh.
#
# Verifies that:
#   - `push` to `main`, `schedule`, and `workflow_run` workflows fail when they set unconditional
#     `cancel-in-progress: true`.
#   - `workflow_run` workflows fail when they use an unfiltered shared top-level `concurrency.group`
#     (static, inputs-only, ref-only, inline flow mapping, or shorthand scalar).
#   - `workflow_run` workflows pass when they isolate non-matching completions into a per-run
#     `github.run_id` group, use an unconditionally unique per-run group, or omit top-level
#     concurrency.
#   - `push` to `main` + `pull_request` workflows with conditional cancellation and `pull_request`
#     workflows with `cancel-in-progress: true` continue to pass.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHECKER="$ROOT/scripts/check-workflow-concurrency.sh"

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

run_case "workflow-run-static-shared-group" 1 "unfiltered shared top-level concurrency.group" \
  "name: Deploy
on:
  workflow_run:
    workflows: ['CI']
    types: [completed]
    branches: [main]
concurrency:
  group: aspire-deploy-edge
  cancel-in-progress: false
jobs:
  deploy:
    runs-on: ubuntu-latest
    steps: []"

run_case "workflow-run-inputs-only-shared-group" 1 "unfiltered shared top-level concurrency.group" \
  "name: Deploy
on:
  workflow_run:
    workflows: ['CI']
    types: [completed]
    branches: [main]
  workflow_dispatch:
concurrency:
  group: aspire-deploy-\${{ inputs.version != '' && 'release' || 'edge' }}
  cancel-in-progress: false
jobs:
  deploy:
    runs-on: ubuntu-latest
    steps: []"

run_case "workflow-run-ref-shared-group" 1 "unfiltered shared top-level concurrency.group" \
  "name: Deploy
on: [workflow_run]
concurrency:
  group: \${{ github.workflow }}-\${{ github.ref }}
  cancel-in-progress: false
jobs:
  deploy:
    runs-on: ubuntu-latest
    steps: []"

run_case "workflow-run-conditional-run-id-without-conclusion" 1 "unfiltered shared top-level concurrency.group" \
  "name: Deploy
on: workflow_run
concurrency:
  group: deploy-\${{ inputs.version != '' && github.run_id || 'edge' }}
  cancel-in-progress: false
jobs:
  deploy:
    runs-on: ubuntu-latest
    steps: []"

run_case "workflow-run-inline-shared-group" 1 "unfiltered shared top-level concurrency.group" \
  "name: Deploy
on:
  workflow_run:
    workflows: ['CI']
    types: [completed]
concurrency: { group: deploy-edge, cancel-in-progress: false }
jobs:
  deploy:
    runs-on: ubuntu-latest
    steps: []"

run_case "workflow-run-shorthand-shared-group" 1 "unfiltered shared top-level concurrency.group" \
  "name: Deploy
on:
  workflow_run:
    workflows: ['CI']
    types: [completed]
concurrency: deploy-edge
jobs:
  deploy:
    runs-on: ubuntu-latest
    steps: []"

run_case "workflow-run-unconditional-cancel-block" 1 "Workflow triggers on workflow_run and sets unconditional 'cancel-in-progress: true'" \
  "name: Deploy
on:
  workflow_run:
    workflows: ['CI']
    types: [completed]
concurrency:
  group: deploy-\${{ github.run_id }}
  cancel-in-progress: true
jobs:
  deploy:
    runs-on: ubuntu-latest
    steps: []"

run_case "workflow-run-unconditional-cancel-inline" 1 "Workflow triggers on workflow_run and sets unconditional 'cancel-in-progress: true'" \
  "name: Deploy
on:
  workflow_run:
    workflows: ['CI']
    types: [completed]
concurrency: { cancel-in-progress: true, group: deploy-\${{ github.run_id }} }
jobs:
  deploy:
    runs-on: ubuntu-latest
    steps: []"

run_case "push-main-unconditional-cancel" 1 "Workflow triggers on push to main and sets unconditional 'cancel-in-progress: true'" \
  "name: CI
on:
  push:
    branches: [main]
concurrency:
  group: ci-\${{ github.ref }}
  cancel-in-progress: true
jobs:
  test:
    runs-on: ubuntu-latest
    steps: []"

run_case "schedule-unconditional-cancel" 1 "Workflow triggers on schedule and sets unconditional 'cancel-in-progress: true'" \
  "name: Nightly
on:
  schedule:
    - cron: '0 0 * * *'
concurrency:
  group: nightly
  cancel-in-progress: true
jobs:
  run:
    runs-on: ubuntu-latest
    steps: []"

# --- Cases that MUST pass ---

run_case "workflow-run-isolated-multiline-group" 0 "workflow concurrency check passed" \
  "name: Build & push
on:
  workflow_run:
    workflows: ['CI']
    types: [completed]
    branches: [main]
  workflow_dispatch:
concurrency:
  group: >-
    aspire-deploy-\${{
      inputs.version != '' && 'release' ||
      ((github.event_name == 'workflow_dispatch' ||
        (github.event_name == 'workflow_run' &&
         github.event.workflow_run.event == 'push' &&
         github.event.workflow_run.conclusion == 'success' &&
         github.event.workflow_run.head_repository.full_name == github.repository))
       && 'edge'
       || format('ignored-{0}', github.run_id))
    }}
  cancel-in-progress: false
jobs:
  gate:
    runs-on: ubuntu-latest
    steps: []"

run_case "workflow-run-unconditional-per-run-group" 0 "workflow concurrency check passed" \
  "name: Followup
on:
  workflow_run:
    workflows: ['CI']
    types: [completed]
concurrency:
  group: followup-\${{ github.run_id }}
  cancel-in-progress: false
jobs:
  run:
    runs-on: ubuntu-latest
    steps: []"

run_case "workflow-run-inline-isolated-group" 0 "workflow concurrency check passed" \
  "name: Inline
on:
  workflow_run:
    workflows: ['CI']
    types: [completed]
concurrency: { group: \${{ github.event.workflow_run.conclusion == 'success' && 'deploy' || format('ignored-{0}', github.run_id) }}, cancel-in-progress: false }
jobs:
  run:
    runs-on: ubuntu-latest
    steps: []"

run_case "workflow-run-job-level-concurrency-only" 0 "workflow concurrency check passed" \
  "name: JobLevel
on:
  workflow_run:
    workflows: ['CI']
    types: [completed]
jobs:
  deploy:
    if: github.event.workflow_run.conclusion == 'success'
    concurrency:
      group: deploy-edge
      cancel-in-progress: false
    runs-on: ubuntu-latest
    steps: []"

run_case "push-main-conditional-cancel" 0 "workflow concurrency check passed" \
  "name: CI
on:
  push:
    branches: [main]
  pull_request:
    branches: [main]
concurrency:
  group: ci-\${{ github.ref }}
  cancel-in-progress: \${{ github.event_name == 'pull_request' }}
jobs:
  test:
    runs-on: ubuntu-latest
    steps: []"

run_case "pull-request-only-cancel-true" 0 "workflow concurrency check passed" \
  "name: PR Preview
on:
  pull_request:
    branches: [main]
concurrency:
  group: preview-\${{ github.event.pull_request.number }}
  cancel-in-progress: true
jobs:
  preview:
    runs-on: ubuntu-latest
    steps: []"

if [[ "$failed" -ne 0 ]]; then
  echo "Workflow concurrency regression tests failed: ${failed} failed, ${passed} passed" >&2
  exit 1
fi

echo "Workflow concurrency regression tests passed ✓ (${passed} cases)"
