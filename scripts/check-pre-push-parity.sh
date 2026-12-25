#!/usr/bin/env bash
#
# Guards .githooks/pre-push against drifting from CI's shell guardrails and script tests.
#
# Every `scripts/check-*.sh` and `scripts/test-*.sh` invoked by `scripts/lint-shell-and-workflows.sh`
# or `.github/workflows/ci.yml` must be wired for execution in `.githooks/pre-push` so local pushes
# fail fast before remote CI runners start.
#
# Usage:
#   bash scripts/check-pre-push-parity.sh [lint-script] [ci-workflow] [pre-push-hook]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
LINT_SCRIPT="${1:-$ROOT/scripts/lint-shell-and-workflows.sh}"
CI_WORKFLOW="${2:-$ROOT/.github/workflows/ci.yml}"
PRE_PUSH_HOOK="${3:-$ROOT/.githooks/pre-push}"

for path in "$LINT_SCRIPT" "$CI_WORKFLOW" "$PRE_PUSH_HOOK"; do
  if [[ ! -f "$path" ]]; then
    echo "::error::pre-push parity input not found: $path"
    exit 1
  fi
done

mapfile -t ci_scripts < <(
  {
    grep -Eo 'scripts/(check|test)-[A-Za-z0-9._-]+\.sh' "$LINT_SCRIPT" || true
    grep -Eo 'scripts/(check|test)-[A-Za-z0-9._-]+\.sh' "$CI_WORKFLOW" || true
  } | sort -u
)

if [[ "${#ci_scripts[@]}" -eq 0 ]]; then
  echo "::error::No scripts/check-*.sh or scripts/test-*.sh invocations found in $LINT_SCRIPT or $CI_WORKFLOW"
  exit 1
fi

missing=()
for script in "${ci_scripts[@]}"; do
  case "$script" in
    scripts/check-*.sh)
      if ! grep -Fq "bash \"\$root/${script}\"" "$PRE_PUSH_HOOK"; then
        missing+=("$script")
      fi
      ;;
    scripts/test-*.sh)
      if ! grep -Fq "add_script_test \"${script}\"" "$PRE_PUSH_HOOK" \
        && ! grep -Fq "bash \"\$root/${script}\"" "$PRE_PUSH_HOOK"; then
        missing+=("$script")
      fi
      ;;
  esac
done

if [[ "${#missing[@]}" -gt 0 ]]; then
  rel_hook="${PRE_PUSH_HOOK#"$ROOT"/}"
  for script in "${missing[@]}"; do
    echo "::error file=${rel_hook}::CI runs ${script} but ${rel_hook} does not execute it."
  done
  exit 1
fi

echo "pre-push parity check passed (${#ci_scripts[@]} CI check/test scripts wired in .githooks/pre-push)"
