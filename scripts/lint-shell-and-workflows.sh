#!/usr/bin/env bash
# Runs shellcheck on all repository shell scripts, actionlint (with shellcheck on inline `run:`
# blocks) on all GitHub Actions workflows, and the action/Dockerfile pinning guardrails. Generated
# third-party wrappers (e.g. mobile/android/gradlew) are intentionally excluded.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

for tool in shellcheck actionlint git; do
  if ! command -v "$tool" >/dev/null 2>&1; then
    echo "error: $tool is required on PATH" >&2
    exit 1
  fi
done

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
done < <(git ls-files -z -- '*.sh' '.githooks/*')

if [[ "${#shell_scripts[@]}" -eq 0 ]]; then
  echo "error: no tracked shell scripts discovered" >&2
  exit 1
fi

echo "Running shellcheck on ${#shell_scripts[@]} shell scripts..."
shellcheck --severity=style "${shell_scripts[@]}"

echo "Running actionlint on .github/workflows/..."
actionlint

checks=(
  scripts/check-action-pinning.sh
  scripts/check-dependabot-labels.sh
  scripts/test-check-dependabot-labels.sh
  scripts/check-dockerfile-pinning.sh
  scripts/test-check-dockerfile-pinning.sh
  scripts/test-check-workflow-concurrency.sh
  scripts/test-check-workflow-permissions.sh
  scripts/test-check-workflow-cache-isolation.sh
  scripts/check-ci-gate-lists.sh
  scripts/test-check-ci-gate-lists.sh
  scripts/test-looping-validate-triage.sh
  scripts/test-budget-action.sh
  scripts/test-dokploy-preview-room.sh
  scripts/test-looping-apply-verification.sh
  scripts/check-mobile-native-paths.sh
  scripts/test-check-mobile-native-paths.sh
  scripts/test-codeql-languages.sh
  scripts/check-looping-verify-parity.sh
  scripts/test-check-looping-verify-parity.sh
  scripts/test-dependabot-auto-merge.sh
  scripts/test-sync-main-ruleset.sh
  scripts/test-sync-ruleset-drift-issue.sh
  scripts/test-sync-dependabot-app-secrets-issue.sh
  scripts/test-pr-preview-ghcr-prune.sh
  scripts/check-pre-push-parity.sh
  scripts/test-pre-push.sh
  scripts/test-aspire-deploy-paths.sh
)
for check in "${checks[@]}"; do
  echo "Running ${check}..."
  bash "$ROOT/$check"
done

echo "all checks passed"
