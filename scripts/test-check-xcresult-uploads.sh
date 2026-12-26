#!/usr/bin/env bash
# Regression tests for scripts/check-xcresult-uploads.sh.
#
# Verifies that:
#   - Uploading raw .xcresult paths (single-line, trailing slash, non-.tar.gz archive,
#     multi-line block scalar, or inline flow `with:`) fails.
#   - Omitting `timeout-minutes` or setting an invalid value fails.
#   - Omitting `continue-on-error` or setting `continue-on-error: false` fails.
#   - Compressed `.xcresult.tar.gz` uploads with positive integer `timeout-minutes` and
#     `continue-on-error: true`, as well as non-`.xcresult` artifact uploads, pass.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHECKER="$ROOT/scripts/check-xcresult-uploads.sh"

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

run_case "raw-xcresult-path" 1 "uploads uncompressed .xcresult path" \
  "name: iOS
on: workflow_dispatch
jobs:
  ios:
    runs-on: xcode-27
    timeout-minutes: 45
    steps:
      - name: Upload bundle
        if: failure()
        timeout-minutes: 3
        continue-on-error: true
        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9 # v7.0.2
        with:
          name: ios-xcresult
          path: \${{ runner.temp }}/plugin-tests.xcresult"

run_case "raw-xcresult-trailing-slash" 1 "uploads uncompressed .xcresult path" \
  "name: iOS
on: workflow_dispatch
jobs:
  ios:
    runs-on: xcode-27
    timeout-minutes: 45
    steps:
      - name: Upload bundle
        timeout-minutes: 3
        continue-on-error: true
        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9
        with:
          path: \${{ runner.temp }}/plugin-tests.xcresult/"

run_case "non-tar-gz-xcresult-archive" 1 "uploads uncompressed .xcresult path" \
  "name: iOS
on: workflow_dispatch
jobs:
  ios:
    runs-on: xcode-27
    timeout-minutes: 45
    steps:
      - name: Upload bundle
        timeout-minutes: 3
        continue-on-error: true
        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9
        with:
          path: \${{ runner.temp }}/plugin-tests.xcresult.zip"

run_case "multiline-path-with-raw-xcresult" 1 "uploads uncompressed .xcresult path" \
  "name: iOS
on: workflow_dispatch
jobs:
  ios:
    runs-on: xcode-27
    timeout-minutes: 45
    steps:
      - name: Upload bundle
        timeout-minutes: 3
        continue-on-error: true
        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9
        with:
          path: |
            \${{ runner.temp }}/test.log
            \${{ runner.temp }}/plugin-tests.xcresult"

run_case "inline-with-raw-xcresult" 1 "uploads uncompressed .xcresult path" \
  "name: iOS
on: workflow_dispatch
jobs:
  ios:
    runs-on: xcode-27
    timeout-minutes: 45
    steps:
      - timeout-minutes: 3
        continue-on-error: true
        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9
        with: { name: ios-xcresult, path: \${{ runner.temp }}/plugin-tests.xcresult }"

run_case "missing-timeout-minutes" 1 "without 'timeout-minutes'" \
  "name: iOS
on: workflow_dispatch
jobs:
  ios:
    runs-on: xcode-27
    timeout-minutes: 45
    steps:
      - name: Upload bundle
        if: failure()
        continue-on-error: true
        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9
        with:
          name: ios-xcresult
          path: \${{ runner.temp }}/plugin-tests.xcresult.tar.gz"

run_case "invalid-timeout-minutes-zero" 1 "has invalid 'timeout-minutes: 0'" \
  "name: iOS
on: workflow_dispatch
jobs:
  ios:
    runs-on: xcode-27
    timeout-minutes: 45
    steps:
      - name: Upload bundle
        timeout-minutes: 0
        continue-on-error: true
        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9
        with:
          path: \${{ runner.temp }}/plugin-tests.xcresult.tar.gz"

run_case "missing-continue-on-error" 1 "without 'continue-on-error: true'" \
  "name: iOS
on: workflow_dispatch
jobs:
  ios:
    runs-on: xcode-27
    timeout-minutes: 45
    steps:
      - name: Upload bundle
        if: failure()
        timeout-minutes: 3
        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9
        with:
          name: ios-xcresult
          path: \${{ runner.temp }}/plugin-tests.xcresult.tar.gz"

run_case "continue-on-error-false" 1 "without 'continue-on-error: true'" \
  "name: iOS
on: workflow_dispatch
jobs:
  ios:
    runs-on: xcode-27
    timeout-minutes: 45
    steps:
      - name: Upload bundle
        if: failure()
        timeout-minutes: 3
        continue-on-error: false
        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9
        with:
          name: ios-xcresult
          path: \${{ runner.temp }}/plugin-tests.xcresult.tar.gz"

# --- Cases that MUST pass ---

run_case "valid-compressed-bounded-upload" 0 "xcresult uploads check passed" \
  "name: iOS
on: workflow_dispatch
jobs:
  ios:
    runs-on: xcode-27
    timeout-minutes: 45
    steps:
      - name: Upload iOS plugin test result bundle on failure
        if: failure()
        timeout-minutes: 3
        continue-on-error: true
        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9 # v7.0.2
        with:
          name: ios-testflight-plugin-xcresult-\${{ github.run_id }}-\${{ github.run_attempt }}
          path: \${{ runner.temp }}/plugin-tests.xcresult.tar.gz
          if-no-files-found: ignore
          retention-days: 14"

run_case "valid-quoted-and-dash-uses" 0 "xcresult uploads check passed" \
  "name: iOS
on: workflow_dispatch
jobs:
  ios:
    runs-on: xcode-27
    timeout-minutes: 45
    steps:
      - uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9
        timeout-minutes: 3
        continue-on-error: 'true'
        with:
          path: '\${{ runner.temp }}/plugin-tests.xcresult.tar.gz'"

run_case "valid-multiline-path-with-compressed-xcresult" 0 "xcresult uploads check passed" \
  "name: iOS
on: workflow_dispatch
jobs:
  ios:
    runs-on: xcode-27
    timeout-minutes: 45
    steps:
      - name: Upload bundle and logs
        timeout-minutes: 3
        continue-on-error: true
        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9
        with:
          path: |
            \${{ runner.temp }}/test.log
            \${{ runner.temp }}/plugin-tests.xcresult.tar.gz"

run_case "non-xcresult-upload-allowed" 0 "xcresult uploads check passed" \
  "name: CI
on: push
jobs:
  build:
    runs-on: ubuntu-latest
    timeout-minutes: 15
    steps:
      - uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9
        with:
          name: build-logs
          path: \${{ runner.temp }}/build.log"

run_case "workflow-without-uploads-allowed" 0 "xcresult uploads check passed" \
  "name: CI
on: push
jobs:
  lint:
    runs-on: ubuntu-latest
    timeout-minutes: 5
    steps:
      - run: echo ok"

if [[ "$failed" -ne 0 ]]; then
  echo "xcresult uploads regression tests failed: ${failed} failed, ${passed} passed" >&2
  exit 1
fi

echo "xcresult uploads regression tests passed ✓ (${passed} cases)"
