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

shell_scripts=(
  scripts/dokploy-preview.sh
  scripts/test-pr-preview-ghcr-prune.sh
  scripts/check-action-pinning.sh
  scripts/check-aspire-compose-drift.sh
  scripts/check-dependabot-labels.sh
  scripts/check-dockerfile-pinning.sh
  scripts/test-budget-action.sh
  scripts/test-check-dependabot-labels.sh
  scripts/test-check-dockerfile-pinning.sh
  scripts/check-workflow-cache-isolation.sh
  scripts/test-check-workflow-cache-isolation.sh
  scripts/check-workflow-concurrency.sh
  scripts/test-check-workflow-concurrency.sh
  scripts/check-workflow-permissions.sh
  scripts/test-check-workflow-permissions.sh
  scripts/check-workflow-timeouts.sh
  scripts/dependabot-auto-merge-policy.sh
  scripts/dependabot-wait-for-ci.sh
  scripts/test-dependabot-auto-merge.sh
  scripts/install-git-hooks.sh
  scripts/lint-shell-and-workflows.sh
  scripts/looping-apply-verification.sh
  scripts/test-looping-apply-verification.sh
  scripts/looping-validate-triage.sh
  scripts/test-looping-validate-triage.sh
  scripts/sync-labels.sh
  scripts/sync-main-ruleset.sh
  scripts/test-sync-main-ruleset.sh
  scripts/sync-ruleset-drift-issue.sh
  scripts/test-sync-ruleset-drift-issue.sh
  .githooks/commit-msg
  .githooks/pre-push
  frontend/scripts/ci-checks.sh
  docker/api-entrypoint.sh
  invariants/player/run-deep.sh
)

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

echo "Running Looping triage validation regression tests..."
bash "$ROOT/scripts/test-looping-validate-triage.sh"

echo "Running budget action regression tests..."
bash "$ROOT/scripts/test-budget-action.sh"

echo "Running looping verification verdict regression tests..."
bash "$ROOT/scripts/test-looping-apply-verification.sh"

echo "Running Dependabot auto-merge regression tests..."
bash "$ROOT/scripts/test-dependabot-auto-merge.sh"

echo "Running main ruleset sync regression tests..."
bash "$ROOT/scripts/test-sync-main-ruleset.sh"

echo "Running ruleset drift issue regression tests..."
bash "$ROOT/scripts/test-sync-ruleset-drift-issue.sh"

echo "Running PR preview GHCR prune regression tests..."
bash "$ROOT/scripts/test-pr-preview-ghcr-prune.sh"

echo "shellcheck, actionlint, action pinning, Dependabot labels, Dockerfile pinning, workflow concurrency, workflow permissions, cache isolation, triage validation, budget action, looping verdict, Dependabot auto-merge, ruleset drift, and PR preview GHCR prune checks passed"
