#!/usr/bin/env bash
#
# Guards the three copies of the required CI job list against drifting apart.
#
# `ci-gate` in .github/workflows/ci.yml is the merge gate. Its `needs:` list, the
# `check_job` names in the same job, and the Dependabot wait baseline in
# scripts/dependabot-wait-for-ci.sh must name the same jobs. PR #1503 added
# `semantic-release-dry-run-gate` to `ci-gate` and left the Dependabot wait list
# behind; this check fails that class of miss.
#
# Usage:
#   bash scripts/check-ci-gate-lists.sh [ci.yml] [dependabot-wait-for-ci.sh]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CI_FILE="${1:-$ROOT/.github/workflows/ci.yml}"
WAIT_FILE="${2:-$ROOT/scripts/dependabot-wait-for-ci.sh}"

if [ ! -f "$CI_FILE" ]; then
  echo "::error::CI workflow not found: $CI_FILE"
  exit 1
fi
if [ ! -f "$WAIT_FILE" ]; then
  echo "::error::Dependabot wait script not found: $WAIT_FILE"
  exit 1
fi

extract_ci_gate_needs() {
  awk '
    $0 ~ /^  ci-gate:[[:space:]]*$/ { in_gate=1; next }
    in_gate && $0 ~ /^  [A-Za-z0-9_-]+:/ { exit }
    in_gate && $0 ~ /^    needs:[[:space:]]*$/ { in_needs=1; next }
    in_needs && $0 ~ /^      - / {
      sub(/^      - /, "")
      print
      next
    }
    in_needs && $0 ~ /^    [A-Za-z]/ { in_needs=0 }
  ' "$CI_FILE"
}

extract_ci_gate_check_jobs() {
  awk '
    $0 ~ /^  ci-gate:[[:space:]]*$/ { in_gate=1; next }
    in_gate && $0 ~ /^  [A-Za-z0-9_-]+:/ { exit }
    in_gate && match($0, /check_job "[^"]+"/) {
      name=$0
      sub(/^.*check_job "/, "", name)
      sub(/".*$/, "", name)
      print name
    }
  ' "$CI_FILE"
}

extract_wait_required_jobs() {
  awk '
    $0 ~ /^REQUIRED_CHECKS_JSON=/ { in_json=1; next }
    in_json && $0 ~ /^]/ { exit }
    in_json && match($0, /"[^"]+"/) {
      name=$0
      sub(/^[^"]*"/, "", name)
      sub(/".*$/, "", name)
      if (name != "ci-gate" && name != "conventional-commit") print name
    }
  ' "$WAIT_FILE"
}

sorted_unique() {
  printf '%s\n' "$@" | awk 'NF && !seen[$0]++' | LC_ALL=C sort
}

needs_jobs=()
while IFS= read -r job; do
  [ -n "$job" ] && needs_jobs+=("$job")
done < <(extract_ci_gate_needs)

check_jobs=()
while IFS= read -r job; do
  [ -n "$job" ] && check_jobs+=("$job")
done < <(extract_ci_gate_check_jobs)

wait_jobs=()
while IFS= read -r job; do
  [ -n "$job" ] && wait_jobs+=("$job")
done < <(extract_wait_required_jobs)

if [ "${#needs_jobs[@]}" -eq 0 ]; then
  echo "::error::ci-gate.needs is empty or unreadable in $CI_FILE"
  exit 1
fi
if [ "${#check_jobs[@]}" -eq 0 ]; then
  echo "::error::ci-gate check_job list is empty or unreadable in $CI_FILE"
  exit 1
fi
if [ "${#wait_jobs[@]}" -eq 0 ]; then
  echo "::error::Dependabot REQUIRED_CHECKS_JSON job list is empty or unreadable in $WAIT_FILE"
  exit 1
fi

needs_sorted="$(sorted_unique "${needs_jobs[@]}")"
check_sorted="$(sorted_unique "${check_jobs[@]}")"
wait_sorted="$(sorted_unique "${wait_jobs[@]}")"

failed=0

if [ "$needs_sorted" != "$check_sorted" ]; then
  echo "::error::ci-gate.needs and ci-gate check_job names differ."
  echo "needs:"
  printf '  %s\n' "${needs_jobs[@]}"
  echo "check_job:"
  printf '  %s\n' "${check_jobs[@]}"
  echo "A new required job goes in ci-gate.needs and in the check_job list in the same change."
  failed=1
fi

if [ "$needs_sorted" != "$wait_sorted" ]; then
  echo "::error::Dependabot wait list does not match ci-gate.needs."
  echo "ci-gate.needs:"
  printf '  %s\n' "${needs_jobs[@]}"
  echo "dependabot-wait-for-ci.sh REQUIRED_CHECKS_JSON (minus ci-gate and conventional-commit):"
  printf '  %s\n' "${wait_jobs[@]}"
  echo "Add every ci-gate.needs job to REQUIRED_CHECKS_JSON in scripts/dependabot-wait-for-ci.sh."
  failed=1
fi

if [ "$failed" -ne 0 ]; then
  exit 1
fi

echo "ci-gate lists match (${#needs_jobs[@]} jobs)."
