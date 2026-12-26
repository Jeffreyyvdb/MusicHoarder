#!/usr/bin/env bash
# Regression tests for scripts/check-dependabot-labels.sh.
#
# Verifies that:
#   - A fixture where all Dependabot labels exist in labels.json passes (block and flow styles).
#   - A fixture referencing a missing ecosystem label fails with an actionable error.
#   - A multi-entry dependabot.yml fixture passes when all labels are declared and fails when
#     a later entry introduces an undeclared label.
#   - Invalid labels.json manifests (bad hex color or duplicate names) are rejected.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHECKER="$ROOT/scripts/check-dependabot-labels.sh"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

# shellcheck source=scripts/lib/test-cases.sh
# shellcheck disable=SC1091
source "$ROOT/scripts/lib/test-cases.sh"

run_case() {
  local name="$1"
  local expected_exit="$2"
  local expected_pattern="$3"
  local dependabot_content="$4"
  local labels_content="$5"
  local case_dir="$tmp_dir/$name"
  local dependabot_file="$case_dir/dependabot.yml"
  local labels_file="$case_dir/labels.json"

  mkdir -p "$case_dir"
  printf '%s\n' "$dependabot_content" > "$dependabot_file"
  printf '%s\n' "$labels_content" > "$labels_file"
  run_expect "$name" "$expected_exit" "$expected_pattern" bash "$CHECKER" "$dependabot_file" "$labels_file"
}

VALID_LABELS='[
  {"name": "dependencies", "color": "0366d6", "description": "Dependency updates"},
  {"name": "bun", "color": "f472b6", "description": "Bun updates"},
  {"name": "docker", "color": "2496ed", "description": "Docker updates"},
  {"name": "python", "color": "3572a5", "description": "Python updates"}
]'

# --- Cases that MUST pass ---

run_case "all-labels-exist" 0 "Dependabot labels check passed" \
  "version: 2
updates:
  - package-ecosystem: 'bun'
    directory: '/frontend'
    schedule:
      interval: 'weekly'
    labels:
      - 'dependencies'
      - 'bun'" \
  "$VALID_LABELS"

run_case "flow-style-labels-exist" 0 "Dependabot labels check passed" \
  "version: 2
updates:
  - package-ecosystem: 'docker'
    directory: '/'
    schedule:
      interval: 'weekly'
    labels: ['dependencies', \"docker\"]" \
  "$VALID_LABELS"

run_case "multi-entry-all-declared" 0 "Dependabot labels check passed" \
  "version: 2
updates:
  - package-ecosystem: 'bun'
    directory: '/frontend'
    schedule:
      interval: 'weekly'
    labels:
      - 'dependencies'
      - 'bun'
  - package-ecosystem: 'docker'
    directory: '/'
    schedule:
      interval: 'weekly'
    labels:
      - 'dependencies'
      - 'docker'
  - package-ecosystem: 'pip'
    directory: '/invariants'
    schedule:
      interval: 'weekly'
    labels:
      - 'dependencies'
      - 'python'" \
  "$VALID_LABELS"

# --- Cases that MUST fail ---

run_case "missing-ecosystem-label" 1 "Dependabot label 'gradle' is not declared" \
  "version: 2
updates:
  - package-ecosystem: 'gradle'
    directory: '/mobile/android'
    schedule:
      interval: 'weekly'
    labels:
      - 'dependencies'
      - 'gradle'" \
  "$VALID_LABELS"

run_case "multi-entry-missing-label-in-later-entry" 1 "Dependabot label 'gradle' is not declared" \
  "version: 2
updates:
  - package-ecosystem: 'bun'
    directory: '/frontend'
    schedule:
      interval: 'weekly'
    labels:
      - 'dependencies'
      - 'bun'
  - package-ecosystem: 'docker'
    directory: '/'
    schedule:
      interval: 'weekly'
    labels:
      - 'dependencies'
      - 'docker'
  - package-ecosystem: 'gradle'
    directory: '/mobile/android'
    schedule:
      interval: 'weekly'
    labels:
      - 'dependencies'
      - 'gradle'" \
  "$VALID_LABELS"

run_case "invalid-manifest-color" 1 "Labels manifest must be a JSON array" \
  "version: 2
updates:
  - package-ecosystem: 'bun'
    directory: '/frontend'
    labels:
      - 'dependencies'" \
  '[{"name": "dependencies", "color": "#0366d6", "description": "Leading hash is invalid"}]'

run_case "duplicate-manifest-names-case-insensitive" 1 "Labels manifest must be a JSON array" \
  "version: 2
updates:
  - package-ecosystem: 'bun'
    directory: '/frontend'
    labels:
      - 'dependencies'" \
  '[
    {"name": "dependencies", "color": "0366d6", "description": "Lowercase"},
    {"name": "Dependencies", "color": "0366d6", "description": "Duplicate case"}
  ]'

if [[ "$failed" -ne 0 ]]; then
  echo "Dependabot labels regression tests failed: ${failed} failed, ${passed} passed" >&2
  exit 1
fi

echo "Dependabot labels regression tests passed ✓ (${passed} cases)"
