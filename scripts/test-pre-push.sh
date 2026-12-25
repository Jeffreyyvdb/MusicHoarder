#!/usr/bin/env bash
# Regression tests for .githooks/pre-push and scripts/check-pre-push-parity.sh.
#
# Verifies that:
#   - scripts/check-pre-push-parity.sh passes on the live repo and fails when CI invokes an
#     unhooked scripts/check-*.sh or scripts/test-*.sh (including when a test script appears only
#     in a trigger pattern without add_script_test).
#   - .githooks/pre-push routes matching pushes to the newly wired guardrails and all 16
#     scripts/test-*.sh suites, deduplicates suites when multiple triggers match, and propagates
#     non-zero exit codes.
#   - jq-dependent guardrails and test suites are skipped with a clear stderr notice when jq is
#     absent from PATH, while non-jq checks still run.
#   - .githooks/pre-push and the parity scripts pass `shellcheck --severity=style` when shellcheck
#     is installed on PATH.
set -euo pipefail

# From a git hook GIT_DIR names the real repository, and the fixture below must never touch that.
mapfile -t git_env < <(git rev-parse --local-env-vars)
unset "${git_env[@]}"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PRE_PUSH="$ROOT/.githooks/pre-push"
PARITY_CHECKER="$ROOT/scripts/check-pre-push-parity.sh"
LINT_SCRIPT="$ROOT/scripts/lint-shell-and-workflows.sh"
CI_WORKFLOW="$ROOT/.github/workflows/ci.yml"
REAL_SHELLCHECK="$(command -v shellcheck || true)"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

passed=0
failed=0

pass_case() {
  echo "PASS: $1"
  passed=$((passed + 1))
}

fail_case() {
  echo "FAIL: $1 ($2)" >&2
  failed=$((failed + 1))
}

# 1. Parity checker tests
run_parity_case() {
  local name="$1"
  local expected_exit="$2"
  local expected_pattern="$3"
  local lint_file="$4"
  local ci_file="$5"
  local hook_file="$6"

  local output=""
  local actual_exit=0
  output="$(bash "$PARITY_CHECKER" "$lint_file" "$ci_file" "$hook_file" 2>&1)" || actual_exit=$?

  if [[ "$actual_exit" -ne "$expected_exit" ]]; then
    fail_case "$name" "expected exit $expected_exit, got $actual_exit; output: $output"
    return
  fi

  if [[ -n "$expected_pattern" ]] && ! grep -Fq -- "$expected_pattern" <<< "$output"; then
    fail_case "$name" "expected output containing '$expected_pattern'; got: $output"
    return
  fi

  pass_case "$name"
}

run_parity_case "parity-live-repo" 0 "pre-push parity check passed" "$LINT_SCRIPT" "$CI_WORKFLOW" "$PRE_PUSH"

lint_missing_check="$tmp_dir/lint-missing-check.sh"
cp "$LINT_SCRIPT" "$lint_missing_check"
cat <<'EOF' >> "$lint_missing_check"

bash "$ROOT/scripts/check-unhooked-example.sh"
EOF
run_parity_case "parity-detects-unhooked-check" 1 "scripts/check-unhooked-example.sh" "$lint_missing_check" "$CI_WORKFLOW" "$PRE_PUSH"

lint_missing_test="$tmp_dir/lint-missing-test.sh"
cp "$LINT_SCRIPT" "$lint_missing_test"
cat <<'EOF' >> "$lint_missing_test"

bash "$ROOT/scripts/test-unhooked-example.sh"
EOF
hook_trigger_only="$tmp_dir/pre-push-trigger-only"
cp "$PRE_PUSH" "$hook_trigger_only"
printf '\n# scripts/test-unhooked-example.sh)\n' >> "$hook_trigger_only"
run_parity_case "parity-detects-unhooked-test" 1 "scripts/test-unhooked-example.sh" "$lint_missing_test" "$CI_WORKFLOW" "$hook_trigger_only"

ci_missing_check="$tmp_dir/ci-missing-check.yml"
cp "$CI_WORKFLOW" "$ci_missing_check"
printf '\n        run: bash scripts/check-ci-only-example.sh\n' >> "$ci_missing_check"
run_parity_case "parity-detects-unhooked-ci-check" 1 "scripts/check-ci-only-example.sh" "$LINT_SCRIPT" "$ci_missing_check" "$PRE_PUSH"

# 2. Pre-push routing, deduplication, failure propagation, and missing-jq tests
repo_dir="$tmp_dir/repo"
mkdir -p "$repo_dir/.githooks" "$repo_dir/scripts" "$repo_dir/.github/workflows" \
  "$repo_dir/.github/actions/budget" "$repo_dir/.github/rulesets"
cp "$PRE_PUSH" "$repo_dir/.githooks/pre-push"
chmod +x "$repo_dir/.githooks/pre-push"

# Create stub scripts for every check-*.sh and test-*.sh invoked in CI
mapfile -t all_ci_scripts < <(
  {
    grep -Eo 'scripts/(check|test)-[A-Za-z0-9._-]+\.sh' "$LINT_SCRIPT" || true
    grep -Eo 'scripts/(check|test)-[A-Za-z0-9._-]+\.sh' "$CI_WORKFLOW" || true
  } | sort -u
)

for rel in "${all_ci_scripts[@]}"; do
  cat > "$repo_dir/$rel" <<EOF
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "$rel" >> "\${PRE_PUSH_TEST_LOG:?}"
[[ -z "\${GIT_DIR:-}" ]] || printf 'GIT_DIR is set\n' >> "\${PRE_PUSH_TEST_LOG}"
if [[ "\${PRE_PUSH_FAIL_SCRIPT:-}" == "$rel" ]]; then
  exit 1
fi
EOF
  chmod +x "$repo_dir/$rel"
done

# Stub actionlint and shellcheck so routing tests stay fast and isolated from host binaries
mock_bin="$tmp_dir/mock-bin"
mkdir -p "$mock_bin"
cat > "$mock_bin/shellcheck" <<'EOF'
#!/usr/bin/env bash
exit 0
EOF
cat > "$mock_bin/actionlint" <<'EOF'
#!/usr/bin/env bash
exit 0
EOF
chmod +x "$mock_bin/shellcheck" "$mock_bin/actionlint"

# Restricted PATH without jq (plus stub shellcheck/actionlint)
no_jq_bin="$tmp_dir/no-jq-bin"
mkdir -p "$no_jq_bin"
for cmd in bash sh awk sed grep tr sort uniq cut head tail cat git mktemp rm mkdir cp mv chmod dirname basename env printf wc; do
  cmd_path="$(command -v "$cmd" 2>/dev/null || true)"
  [[ -n "$cmd_path" ]] && ln -s "$cmd_path" "$no_jq_bin/$cmd"
done
ln -s "$mock_bin/shellcheck" "$no_jq_bin/shellcheck"
ln -s "$mock_bin/actionlint" "$no_jq_bin/actionlint"

git -C "$repo_dir" init -q -b main
git -C "$repo_dir" config user.name "Test"
git -C "$repo_dir" config user.email "test@example.com"
git -C "$repo_dir" add -A
git -C "$repo_dir" commit -q -m "initial"
base_sha="$(git -C "$repo_dir" rev-parse HEAD)"
git -C "$repo_dir" update-ref refs/remotes/origin/main "$base_sha"

run_hook_case() {
  local name="$1"
  local files_csv="$2"
  local expected_csv="$3"
  local custom_path="${4:-$mock_bin:$PATH}"
  local fail_script="${5:-}"
  local expected_exit="${6:-0}"
  local expected_stderr="${7:-}"

  git -C "$repo_dir" reset -q --hard "$base_sha"
  git -C "$repo_dir" clean -qfd

  IFS=',' read -r -a files <<< "$files_csv"
  for f in "${files[@]}"; do
    mkdir -p "$repo_dir/$(dirname "$f")"
    printf '# change for %s\n' "$name" >> "$repo_dir/$f"
    git -C "$repo_dir" add "$f"
  done
  git -C "$repo_dir" commit -q -m "test: $name"
  local head_sha
  head_sha="$(git -C "$repo_dir" rev-parse HEAD)"

  local log_file="$tmp_dir/${name}.log"
  : > "$log_file"
  local stderr_file="$tmp_dir/${name}.stderr"

  local actual_exit=0
  (
    cd "$repo_dir"
    PATH="$custom_path" \
      PRE_PUSH_TEST_LOG="$log_file" \
      PRE_PUSH_FAIL_SCRIPT="$fail_script" \
      bash "$repo_dir/.githooks/pre-push" <<< "refs/heads/main $head_sha refs/heads/main $base_sha" \
      >/dev/null 2>"$stderr_file"
  ) || actual_exit=$?

  if [[ "$actual_exit" -ne "$expected_exit" ]]; then
    fail_case "$name" "expected exit $expected_exit, got $actual_exit; stderr: $(cat "$stderr_file")"
    return
  fi

  if [[ -n "$expected_stderr" ]] && ! grep -Fq -- "$expected_stderr" "$stderr_file"; then
    fail_case "$name" "expected stderr containing '$expected_stderr'; got: $(cat "$stderr_file")"
    return
  fi

  if [[ -n "$expected_csv" ]]; then
    IFS=',' read -r -a expected_scripts <<< "$expected_csv"
    for exp in "${expected_scripts[@]}"; do
      local count
      count="$(grep -Fxc -- "$exp" "$log_file" || true)"
      if [[ "$count" -ne 1 ]]; then
        fail_case "$name" "expected '$exp' to run once, ran $count times; log: $(tr '\n' ' ' < "$log_file")"
        return
      fi
    done
  fi

  pass_case "$name"
}

run_hook_case "route-dependabot-yml" \
  ".github/dependabot.yml" \
  "scripts/check-dependabot-labels.sh,scripts/test-check-dependabot-labels.sh"

run_hook_case "route-labels-json" \
  ".github/labels.json" \
  "scripts/check-dependabot-labels.sh,scripts/test-check-dependabot-labels.sh"

run_hook_case "route-dependabot-dedup" \
  ".github/dependabot.yml,.github/labels.json,scripts/check-dependabot-labels.sh,scripts/test-check-dependabot-labels.sh" \
  "scripts/check-dependabot-labels.sh,scripts/test-check-dependabot-labels.sh"

run_hook_case "route-looping-yml" \
  ".github/workflows/looping.yml" \
  "scripts/check-looping-verify-parity.sh,scripts/test-check-looping-verify-parity.sh"

run_hook_case "route-looping-apply-verification" \
  "scripts/looping-apply-verification.sh" \
  "scripts/check-looping-verify-parity.sh,scripts/test-check-looping-verify-parity.sh,scripts/test-looping-apply-verification.sh"

run_hook_case "route-looping-validate-triage" \
  "scripts/looping-validate-triage.sh" \
  "scripts/test-looping-validate-triage.sh,scripts/test-looping-apply-verification.sh"

run_hook_case "route-mobile-yml" \
  ".github/workflows/mobile.yml" \
  "scripts/check-mobile-native-paths.sh,scripts/test-check-mobile-native-paths.sh"

run_hook_case "route-ci-yml" \
  ".github/workflows/ci.yml" \
  "scripts/check-ci-gate-lists.sh,scripts/check-looping-verify-parity.sh,scripts/check-pre-push-parity.sh,scripts/test-check-ci-gate-lists.sh,scripts/test-check-looping-verify-parity.sh"

run_hook_case "route-budget-action" \
  ".github/actions/budget/action.yml" \
  "scripts/test-budget-action.sh"

run_hook_case "route-main-ruleset" \
  ".github/rulesets/main.json" \
  "scripts/test-dependabot-auto-merge.sh,scripts/test-sync-main-ruleset.sh"

run_hook_case "route-dependabot-auto-merge-yml" \
  ".github/workflows/dependabot-auto-merge.yml" \
  "scripts/test-dependabot-auto-merge.sh"

run_hook_case "route-dependabot-wait-for-ci" \
  "scripts/dependabot-wait-for-ci.sh" \
  "scripts/check-ci-gate-lists.sh,scripts/test-check-ci-gate-lists.sh,scripts/test-dependabot-auto-merge.sh"

run_hook_case "route-test-check-ci-gate-lists" \
  "scripts/test-check-ci-gate-lists.sh" \
  "scripts/check-ci-gate-lists.sh,scripts/test-check-ci-gate-lists.sh"

run_hook_case "route-pr-preview-yml" \
  ".github/workflows/pr-preview.yml" \
  "scripts/test-pr-preview-ghcr-prune.sh"

run_hook_case "route-sync-ruleset-drift-issue" \
  "scripts/sync-ruleset-drift-issue.sh" \
  "scripts/test-sync-ruleset-drift-issue.sh"

run_hook_case "route-sync-dependabot-app-secrets-issue" \
  "scripts/sync-dependabot-app-secrets-issue.sh" \
  "scripts/test-sync-dependabot-app-secrets-issue.sh"

run_hook_case "route-dockerfile-pinning-script" \
  "scripts/check-dockerfile-pinning.sh" \
  "scripts/check-dockerfile-pinning.sh,scripts/test-check-dockerfile-pinning.sh"

run_hook_case "route-workflow-check-scripts" \
  "scripts/check-workflow-permissions.sh,scripts/check-workflow-concurrency.sh,scripts/check-workflow-cache-isolation.sh" \
  "scripts/check-workflow-permissions.sh,scripts/check-workflow-concurrency.sh,scripts/check-workflow-cache-isolation.sh,scripts/test-check-workflow-permissions.sh,scripts/test-check-workflow-concurrency.sh,scripts/test-check-workflow-cache-isolation.sh"

run_hook_case "route-lint-shell-and-workflows" \
  "scripts/lint-shell-and-workflows.sh" \
  "scripts/check-pre-push-parity.sh,scripts/test-pre-push.sh"

run_hook_case "failure-propagates-from-test-suite" \
  ".github/actions/budget/action.yml" \
  "scripts/test-budget-action.sh" \
  "$mock_bin:$PATH" \
  "scripts/test-budget-action.sh" \
  1 \
  "pre-push: test-budget-action failed"

run_hook_case "missing-jq-skips-dependabot-gracefully" \
  ".github/dependabot.yml,.github/workflows/looping.yml" \
  "scripts/check-looping-verify-parity.sh,scripts/test-check-looping-verify-parity.sh" \
  "$no_jq_bin" \
  "" \
  0 \
  "jq not found on PATH; skipping dependabot-labels"

if grep -Fq "scripts/check-dependabot-labels.sh" "$tmp_dir/missing-jq-skips-dependabot-gracefully.log" \
  || grep -Fq "scripts/test-check-dependabot-labels.sh" "$tmp_dir/missing-jq-skips-dependabot-gracefully.log"; then
  fail_case "missing-jq-did-not-run-jq-scripts" "jq-dependent scripts unexpectedly ran without jq"
else
  pass_case "missing-jq-did-not-run-jq-scripts"
fi

# Git exports GIT_DIR to its hooks; no check may see it.
if GIT_DIR="$repo_dir/.git" run_hook_case "git-env-not-passed-on" \
  "scripts/looping-validate-triage.sh" \
  "scripts/test-looping-validate-triage.sh" \
  && ! grep -Fq "GIT_DIR is set" "$tmp_dir/git-env-not-passed-on.log"; then
  pass_case "git-env-hidden-from-checks"
else
  fail_case "git-env-hidden-from-checks" "a check ran with GIT_DIR set"
fi

# 3. shellcheck --severity=style on hook and parity scripts when available
if [[ -n "$REAL_SHELLCHECK" ]]; then
  if "$REAL_SHELLCHECK" --severity=style "$PRE_PUSH" "$PARITY_CHECKER" "$LINT_SCRIPT" "$ROOT/scripts/test-pre-push.sh"; then
    pass_case "shellcheck-style"
  else
    fail_case "shellcheck-style" "shellcheck --severity=style failed"
  fi
fi

echo ""
echo "Results: $passed passed, $failed failed"
[[ "$failed" -eq 0 ]]
