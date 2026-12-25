#!/usr/bin/env bash
# Runs shellcheck on all repository shell scripts, actionlint (with shellcheck on inline `run:`
# blocks) on all GitHub Actions workflows, and the action/Dockerfile pinning guardrails. Generated
# third-party wrappers (e.g. mobile/android/gradlew) are intentionally excluded.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

shellcheck_bin="$(command -v shellcheck || true)"
if [[ -z "$shellcheck_bin" ]]; then
  echo "error: shellcheck is required on PATH" >&2
  exit 1
fi

actionlint_bin="$(command -v actionlint || true)"
if [[ -z "$actionlint_bin" ]]; then
  echo "error: actionlint is required on PATH" >&2
  exit 1
fi

git_bin="$(command -v git || true)"
if [[ -z "$git_bin" ]]; then
  echo "error: git is required on PATH" >&2
  exit 1
fi

if ! "$git_bin" rev-parse --is-inside-work-tree >/dev/null 2>&1; then
  echo "error: must be run inside a git worktree to discover tracked shell scripts" >&2
  exit 1
fi

shell_scripts=()
while IFS= read -r -d '' path; do
  [[ -f "$path" ]] || continue
  if [[ "$path" == .githooks/* ]]; then
    IFS= read -r first_line < "$path" || true
    if [[ ! "$first_line" =~ ^#![[:space:]]*(/[^[:space:]]*/)?(env[[:space:]]+(-[[:alnum:]]+[[:space:]]+)*)?(ba|da|k|a)?sh([[:space:]]|$) ]]; then
      continue
    fi
  fi
  shell_scripts+=("$path")
done < <("$git_bin" ls-files -z -- '*.sh' '.githooks/*')

if [[ "${#shell_scripts[@]}" -eq 0 ]]; then
  echo "error: no tracked shell scripts discovered" >&2
  exit 1
fi

echo "Running shellcheck on ${#shell_scripts[@]} shell scripts..."
"$shellcheck_bin" --severity=style "${shell_scripts[@]}"

echo "Running actionlint on .github/workflows/..."
"$actionlint_bin" -shellcheck "$shellcheck_bin"

echo "Checking GitHub Actions commit SHA pinning..."
bash "$ROOT/scripts/check-action-pinning.sh"

echo "Checking Dependabot labels manifest..."
bash "$ROOT/scripts/check-dependabot-labels.sh"

echo "Running Dependabot labels regression tests..."
bash "$ROOT/scripts/test-check-dependabot-labels.sh"

echo "Checking Dockerfile image digest pinning..."
bash "$ROOT/scripts/check-dockerfile-pinning.sh"

echo "Running Dockerfile pinning regression tests..."
bash "$ROOT/scripts/test-check-dockerfile-pinning.sh"

echo "Running workflow concurrency regression tests..."
bash "$ROOT/scripts/test-check-workflow-concurrency.sh"

echo "Running workflow permissions regression tests..."
bash "$ROOT/scripts/test-check-workflow-permissions.sh"

echo "Running workflow cache isolation regression tests..."
bash "$ROOT/scripts/test-check-workflow-cache-isolation.sh"

echo "Checking ci-gate job lists..."
bash "$ROOT/scripts/check-ci-gate-lists.sh"

echo "Running ci-gate list regression tests..."
bash "$ROOT/scripts/test-check-ci-gate-lists.sh"

echo "Running Looping triage validation regression tests..."
bash "$ROOT/scripts/test-looping-validate-triage.sh"

echo "Running budget action regression tests..."
bash "$ROOT/scripts/test-budget-action.sh"

echo "Testing the preview slot check..."
bash "$ROOT/scripts/test-dokploy-preview-room.sh"

echo "Running looping verification verdict regression tests..."
bash "$ROOT/scripts/test-looping-apply-verification.sh"

echo "Checking mobile.yml native web protocol paths..."
bash "$ROOT/scripts/check-mobile-native-paths.sh"

echo "Running mobile native path regression tests..."
bash "$ROOT/scripts/test-check-mobile-native-paths.sh"

echo "Testing codeql-languages..."
bash "$ROOT/scripts/test-codeql-languages.sh"

echo "Checking Looping frontend verify parity with CI..."
bash "$ROOT/scripts/check-looping-verify-parity.sh"

echo "Running Looping verify parity regression tests..."
bash "$ROOT/scripts/test-check-looping-verify-parity.sh"

echo "Running Dependabot auto-merge regression tests..."
bash "$ROOT/scripts/test-dependabot-auto-merge.sh"

echo "Running main ruleset sync regression tests..."
bash "$ROOT/scripts/test-sync-main-ruleset.sh"

echo "Running ruleset drift issue regression tests..."
bash "$ROOT/scripts/test-sync-ruleset-drift-issue.sh"

echo "Running Dependabot App secrets issue regression tests..."
bash "$ROOT/scripts/test-sync-dependabot-app-secrets-issue.sh"

echo "Running PR preview GHCR prune regression tests..."
bash "$ROOT/scripts/test-pr-preview-ghcr-prune.sh"

echo "Checking pre-push hook parity with CI guardrails and tests..."
bash "$ROOT/scripts/check-pre-push-parity.sh"

echo "Running pre-push hook regression tests..."
bash "$ROOT/scripts/test-pre-push.sh"

echo "Running Aspire deploy path filter regression tests..."
bash "$ROOT/scripts/test-aspire-deploy-paths.sh"

echo "shellcheck, actionlint, action pinning, Dependabot labels, Dockerfile pinning, workflow concurrency, workflow permissions, cache isolation, ci-gate lists, triage validation, budget action, looping verdict, looping verify parity, mobile native paths, Dependabot auto-merge, ruleset drift, PR preview GHCR prune, pre-push parity, and Aspire deploy path checks passed"
